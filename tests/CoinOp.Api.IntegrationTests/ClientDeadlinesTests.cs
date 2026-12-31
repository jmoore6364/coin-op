using System.Net;
using System.Net.Http.Json;
using CoinOp.Clients;
using CoinOp.Contracts.Clients;
using CoinOp.Deadlines;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// Worlds (#42): contract renewals and client requirements become Levels deadlines through ContractRenewalDue and
// ClientRequirementDue. The sweep and "check now" look at the whole account, and the tests share one database, so each test
// pins the clock to its own far-off year and removes what it made. Made-up names only.
[Collection(ApiCollection.Name)]
public sealed class ClientDeadlinesTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private static readonly BillingTerms Retainer = BillingTerms.Retainer(150_000, RetainerPeriod.Monthly, 1);
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private static string Tag() => Guid.NewGuid().ToString("N")[..8];

    private IDisposable PinTo(DateOnly day)
    {
        var noon = day.ToDateTime(new TimeOnly(12, 0));
        return factory.Clock.Pin(new DateTimeOffset(noon, TimeZoneInfo.Local.GetUtcOffset(noon)));
    }

    private Task<ITrackedSession> Track(Func<Task> action) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => action());

    private Task<ITrackedSession> Deliver(object message) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync((IMessageContext context) => context.PublishAsync(message).AsTask());

    private async Task RunSweep()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ClientDeadlineSweep>().RunAsync(Ct);
    }

    private async Task<ClientResponse> CreateClient(Guid entityId, string name)
    {
        var response = await _client.PostAsJsonAsync($"/api/clients?entityId={entityId}", new ClientDetails(name, [], null), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<ClientResponse>(Ct))!;
    }

    private async Task<ContractResponse> Contract(ClientResponse client, string title, DateOnly start, DateOnly? end, bool sign = true)
    {
        var response = await _client.PostAsJsonAsync($"/api/clients/{client.Id}/contracts?entityId={client.EntityId}",
            new DraftContractRequest(title, start, end, Retainer), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var contract = (await response.Content.ReadFromJsonAsync<ContractResponse>(Ct))!;
        if (sign) contract = await Act(contract, "sign", new SignContractRequest(start));
        return contract;
    }

    private async Task<ContractResponse> Act(ContractResponse c, string action, object body)
    {
        var response = await _client.PostAsJsonAsync($"/api/clients/contracts/{c.Id}/{action}?entityId={c.EntityId}", body, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ContractResponse>(Ct))!;
    }

    private async Task<ClientRequirementResponse> Require(ClientResponse c, RequirementType type, string? name, DateOnly renewBy, Guid? documentId = null)
    {
        var response = await _client.PostAsJsonAsync($"/api/clients/{c.Id}/requirements?entityId={c.EntityId}",
            new RequirementDetails(type, name, renewBy, RequirementRecurrence.Yearly, documentId, null), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ClientRequirementResponse>(Ct))!;
    }

    private async Task<List<ClientRequirementResponse>> Requirements(ClientResponse c) =>
        (await _client.GetFromJsonAsync<List<ClientRequirementResponse>>($"/api/clients/{c.Id}/requirements?entityId={c.EntityId}", Ct))!;

    /// <summary>Every deadline of the entity (open, done and skipped) made from <paramref name="sourceId"/>.</summary>
    private async Task<List<DeadlineResponse>> FromSource(Guid entityId, Guid sourceId)
    {
        var all = new List<DeadlineResponse>();
        foreach (var status in new[] { DeadlineStatus.Open, DeadlineStatus.Done, DeadlineStatus.Skipped })
            all.AddRange((await _client.GetFromJsonAsync<List<DeadlineResponse>>($"/api/deadlines?entityId={entityId}&status={status}", Ct))!);
        return all.Where(d => d.SourceId == sourceId.ToString()).ToList();
    }

    private async Task Delete(DeadlineResponse d) =>
        (await _client.DeleteAsync($"/api/deadlines/{d.Id}?entityId={d.EntityId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

    private async Task<DeadlineSourcesCheckedResponse> CheckNow(Guid entityId)
    {
        DeadlineSourcesCheckedResponse? result = null;
        await Track(async () =>
        {
            var response = await _client.PostAsync($"/api/deadlines/sources/check?entityId={entityId}", null, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            result = await response.Content.ReadFromJsonAsync<DeadlineSourcesCheckedResponse>(Ct);
        });
        return result!;
    }

    /// <summary>Removes what a test made: its deadlines and requirements, ends its contracts, and deletes a client without any.</summary>
    private async Task CleanUp(ClientResponse client, IEnumerable<ContractResponse> contracts, IEnumerable<Guid> sources)
    {
        foreach (var source in sources)
            foreach (var d in await FromSource(client.EntityId, source)) await Delete(d);
        foreach (var c in contracts)
        {
            var now = (await _client.GetFromJsonAsync<ContractResponse>($"/api/clients/contracts/{c.Id}?entityId={c.EntityId}", Ct))!;
            if (now.Status != ContractStatus.Ended) await Act(now, "end", new EndContractRequest(now.SignedOn ?? now.StartDate, "Test done"));
        }
        foreach (var r in await Requirements(client))
            (await _client.DeleteAsync($"/api/clients/requirements/{r.Id}?entityId={client.EntityId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        if (!contracts.Any())
            (await _client.DeleteAsync($"/api/clients/{client.Id}?entityId={client.EntityId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_contract_ending_within_30_days_becomes_one_renewal_deadline_per_end_date()
    {
        var today = new DateOnly(2167, 3, 10);
        using var _ = PinTo(today);
        var client = await CreateClient(Business, $"Sample Client {Tag()}");
        var ending = await Contract(client, "Retainer", today.AddDays(-60), today.AddDays(20));
        var later = await Contract(client, "Later", today.AddDays(-60), today.AddDays(31));
        var draft = await Contract(client, "Unsigned", today, today.AddDays(10), sign: false);
        var open = await Contract(client, "Open-ended", today.AddDays(-60), null);
        try
        {
            var tracked = await Track(RunSweep);
            var mine = new[] { ending.Id, later.Id, draft.Id, open.Id };
            var notice = tracked.Sent.MessagesOf<ContractRenewalDue>().Where(m => mine.Contains(m.ContractId)).ShouldHaveSingleItem();
            notice.ContractId.ShouldBe(ending.Id);
            notice.EndsOn.ShouldBe(today.AddDays(20));
            notice.ClientName.ShouldBe(client.Name);
            notice.EntityId.ShouldBe(Business);

            var made = (await FromSource(Business, ending.Id)).ShouldHaveSingleItem();
            made.Title.ShouldBe($"Renew {client.Name}: Retainer");
            made.Kind.ShouldBe(DeadlineKind.Renewal);
            made.DueDate.ShouldBe(today.AddDays(20));
            made.SourceModule.ShouldBe("Clients");
            made.Recurrence.ShouldBe(DeadlineRecurrence.None);
            (await FromSource(Personal, ending.Id)).ShouldBeEmpty();
            foreach (var other in new[] { later, draft, open }) (await FromSource(Business, other.Id)).ShouldBeEmpty();

            // The sweep again sends nothing; a redelivery adds nothing, even once the deadline is done.
            (await Track(RunSweep)).Sent.MessagesOf<ContractRenewalDue>().Where(m => mine.Contains(m.ContractId)).ShouldBeEmpty();
            await Deliver(notice);
            (await FromSource(Business, ending.Id)).ShouldHaveSingleItem().Id.ShouldBe(made.Id);
            (await _client.PostAsync($"/api/deadlines/{made.Id}/complete?entityId={Business}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
            await Deliver(notice);
            (await FromSource(Business, ending.Id)).ShouldHaveSingleItem().Status.ShouldBe(DeadlineStatus.Done);

            // Renewed to a new end date within 30 days: a new deadline for that date.
            await Act(ending, "renew", new RenewContractRequest(today.AddDays(28), null));
            await Track(RunSweep);
            var both = await FromSource(Business, ending.Id);
            both.Count.ShouldBe(2);
            both.ShouldContain(d => d.DueDate == today.AddDays(28) && d.Status == DeadlineStatus.Open);
        }
        finally
        {
            await CleanUp(client, [ending, later, draft, open], [ending.Id, later.Id, draft.Id, open.Id]);
        }
    }

    [Fact]
    public async Task A_requirement_due_becomes_a_client_requirement_deadline_once_per_date()
    {
        var today = new DateOnly(2168, 7, 1);
        using var _ = PinTo(today);
        var client = await CreateClient(Business, $"Sample Client {Tag()}");
        var personalClient = await CreateClient(Personal, $"Sample Client Two {Tag()}");
        var docId = Guid.NewGuid();
        var coi = await Require(client, RequirementType.CertificateOfInsurance, null, today.AddDays(10), docId);
        var w9 = await Require(client, RequirementType.W9, null, today.AddDays(45));
        var bank = await Require(personalClient, RequirementType.BankProof, null, today.AddDays(3));
        try
        {
            var tracked = await Track(RunSweep);
            var mine = new[] { coi.Id, w9.Id, bank.Id };
            var notices = tracked.Sent.MessagesOf<ClientRequirementDue>().Where(m => mine.Contains(m.RequirementId)).ToList();
            notices.Select(n => n.RequirementId).ShouldBe([bank.Id, coi.Id], ignoreOrder: true);
            var coiNotice = notices.Single(n => n.RequirementId == coi.Id);
            coiNotice.DocumentId.ShouldBe(docId);
            coiNotice.Type.ShouldBe("CertificateOfInsurance");
            coiNotice.DueOn.ShouldBe(today.AddDays(10));

            var made = (await FromSource(Business, coi.Id)).ShouldHaveSingleItem();
            made.Title.ShouldBe($"Certificate of insurance for {client.Name}");
            made.Kind.ShouldBe(DeadlineKind.ClientRequirement);
            made.DueDate.ShouldBe(today.AddDays(10));
            made.SourceModule.ShouldBe("Clients");
            made.SourceId.ShouldBe(coi.Id.ToString());
            (await FromSource(Business, w9.Id)).ShouldBeEmpty();
            // On its own player only.
            (await FromSource(Personal, bank.Id)).ShouldHaveSingleItem().Title.ShouldBe($"Bank proof for {personalClient.Name}");
            (await FromSource(Business, bank.Id)).ShouldBeEmpty();
            (await Requirements(client)).Single(r => r.Id == coi.Id).OnLevels.ShouldBeTrue();
            (await Requirements(client)).Single(r => r.Id == w9.Id).OnLevels.ShouldBeFalse();

            // Redelivered: still one. Deleted: not made again.
            await Deliver(coiNotice);
            (await FromSource(Business, coi.Id)).ShouldHaveSingleItem().Id.ShouldBe(made.Id);
            await Delete(made);
            await Deliver(coiNotice);
            (await Track(RunSweep)).Sent.MessagesOf<ClientRequirementDue>().Where(m => m.RequirementId == coi.Id).ShouldBeEmpty();
            (await FromSource(Business, coi.Id)).ShouldBeEmpty();

            // Renewed a year on: nothing yet. Its date edited to next week: a new deadline for that date.
            (await _client.PostAsJsonAsync($"/api/clients/requirements/{coi.Id}/renew?entityId={Business}", new RenewRequirementRequest(null, null), Ct))
                .StatusCode.ShouldBe(HttpStatusCode.OK);
            await Track(RunSweep);
            (await FromSource(Business, coi.Id)).ShouldBeEmpty();
            (await _client.PutAsJsonAsync($"/api/clients/requirements/{coi.Id}?entityId={Business}",
                new RequirementDetails(RequirementType.CertificateOfInsurance, null, today.AddDays(7), RequirementRecurrence.Yearly, docId, null), Ct))
                .StatusCode.ShouldBe(HttpStatusCode.OK);
            await Track(RunSweep);
            (await FromSource(Business, coi.Id)).ShouldHaveSingleItem().DueDate.ShouldBe(today.AddDays(7));
        }
        finally
        {
            await CleanUp(client, [], [coi.Id, w9.Id]);
            await CleanUp(personalClient, [], [bank.Id]);
        }
    }

    [Fact]
    public async Task Check_now_on_levels_adds_the_client_deadlines_at_once_and_only_once()
    {
        var today = new DateOnly(2169, 9, 9);
        using var _ = PinTo(today);
        var client = await CreateClient(Business, $"Sample Client {Tag()}");
        var contract = await Contract(client, "Support", today.AddDays(-30), today.AddDays(15));
        // Added late: already overdue, still owed.
        var plan = await Require(client, RequirementType.Other, "Sample safety plan", today.AddDays(-3));
        try
        {
            var result = await CheckNow(Business);
            result.Added.Select(d => d.Title).ShouldBe([$"Sample safety plan for {client.Name}", $"Renew {client.Name}: Support"]);
            result.Added.Select(d => d.Kind).ShouldBe([DeadlineKind.ClientRequirement, DeadlineKind.Renewal]);
            result.Added.First().DaysLeft.ShouldBe(-3);
            result.AddedForOtherPlayers.ShouldBe(0);

            var again = await CheckNow(Business);
            again.Added.ShouldBeEmpty();
            (await Track(RunSweep)).Sent.MessagesOf<ContractRenewalDue>().Where(m => m.ContractId == contract.Id).ShouldBeEmpty();
            (await FromSource(Business, contract.Id)).ShouldHaveSingleItem();
            (await FromSource(Business, plan.Id)).ShouldHaveSingleItem();
        }
        finally
        {
            await CleanUp(client, [contract], [contract.Id, plan.Id]);
        }
    }
}
