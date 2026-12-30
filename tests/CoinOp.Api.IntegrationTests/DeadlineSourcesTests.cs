using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Subscriptions;
using CoinOp.Deadlines;
using CoinOp.Documents;
using CoinOp.Documents.Vault;
using CoinOp.Subscriptions;
using Marten;
using Marten.Services;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// Levels (#33): deadlines made from Inventory's DocumentExpiring and Lives' RenewalDue. The sweeps and "check now" look at
// the whole account, and the tests share one database, so each test pins the clock to its own far-off year. Made-up names
// and files only.
[Collection(ApiCollection.Name)]
public sealed class DeadlineSourcesTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    private IDisposable PinTo(DateOnly day)
    {
        var noon = day.ToDateTime(new TimeOnly(12, 0));
        return factory.Clock.Pin(new DateTimeOffset(noon, TimeZoneInfo.Local.GetUtcOffset(noon)));
    }

    private Task<ITrackedSession> Track(Func<Task> action) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => action());

    /// <summary>Delivers <paramref name="message"/> as if it were published again (a redelivery), and waits for it.</summary>
    private Task<ITrackedSession> Deliver(object message) =>
        factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync((IMessageContext context) => context.PublishAsync(message).AsTask());

    private async Task<string> Tenant() =>
        (await _client.GetFromJsonAsync<MeResponse>("/api/me", Ct))!.TenantId;

    private async Task<VaultDocumentResponse> Upload(Guid entity, string title, DateOnly expiresOn)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent("CertificateOfInsurance"), "type" },
            { new StringContent(title), "title" },
            { new StringContent(expiresOn.ToString("yyyy-MM-dd")), "expiresOn" },
        };
        var file = new ByteArrayContent(Encoding.ASCII.GetBytes($"%PDF-1.7\n% SAMPLE {title} for Acme LLC\n%%EOF\n"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"file\"", FileNameStar = "sample.pdf" };
        form.Add(file);
        var response = await _client.PostAsync($"/api/documents/vault?entityId={entity}", form, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<VaultDocumentResponse>(Ct))!;
    }

    private async Task<SubscriptionResponse> Subscribe(Guid entity, string vendor, DateOnly nextBill, DateOnly? lastUsedOn)
    {
        var details = new SubscriptionDetails(vendor, null, 1_500, BillingCycle.Monthly, nextBill, lastUsedOn);
        var response = await _client.PostAsJsonAsync("/api/subscriptions", new CreateSubscriptionRequest(entity, details), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<SubscriptionResponse>(Ct))!;
    }

    private async Task RunExpirySweep()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ExpirySweep>().RunAsync(Ct);
    }

    private async Task RunRenewalSweep()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<RenewalSweep>().RunAsync(Ct);
    }

    /// <summary>Every deadline of the entity (open, done and skipped) made from <paramref name="sourceId"/>.</summary>
    private async Task<List<DeadlineResponse>> FromSource(Guid entityId, Guid sourceId)
    {
        var all = new List<DeadlineResponse>();
        foreach (var status in new[] { DeadlineStatus.Open, DeadlineStatus.Done, DeadlineStatus.Skipped })
            all.AddRange((await _client.GetFromJsonAsync<List<DeadlineResponse>>($"/api/deadlines?entityId={entityId}&status={status}", Ct))!);
        return all.Where(d => d.SourceId == sourceId.ToString()).ToList();
    }

    private async Task<DeadlineSourcesCheckedResponse> CheckNow(Guid entityId)
    {
        DeadlineSourcesCheckedResponse? result = null;
        // Tracked, so the events the check also publishes are handled before the test looks.
        await Track(async () =>
        {
            var response = await _client.PostAsync($"/api/deadlines/sources/check?entityId={entityId}", null, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            result = await response.Content.ReadFromJsonAsync<DeadlineSourcesCheckedResponse>(Ct);
        });
        return result!;
    }

    private async Task Delete(DeadlineResponse d) =>
        (await _client.DeleteAsync($"/api/deadlines/{d.Id}?entityId={d.EntityId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

    [Fact]
    public async Task An_expiring_document_becomes_one_renewal_deadline_on_its_entity()
    {
        var today = new DateOnly(2161, 4, 10);
        using var _ = PinTo(today);
        var coi = await Upload(Business, "Sample COI for Sample Client", today.AddDays(20));

        var tracked = await Track(RunExpirySweep);
        var notice = tracked.Sent.MessagesOf<DocumentExpiring>().Single(m => m.DocumentId == coi.Id);

        var made = (await FromSource(Business, coi.Id)).ShouldHaveSingleItem();
        made.Title.ShouldBe("Renew Sample COI for Sample Client");
        made.Kind.ShouldBe(DeadlineKind.Renewal);
        made.DueDate.ShouldBe(coi.ExpiresOn!.Value);
        made.DaysLeft.ShouldBe(20);
        made.Recurrence.ShouldBe(DeadlineRecurrence.None);
        made.Status.ShouldBe(DeadlineStatus.Open);
        made.SourceModule.ShouldBe("Documents");
        made.SourceId.ShouldBe(coi.Id.ToString());
        made.Notes.ShouldBeNull();
        // Only on its own entity.
        (await FromSource(Personal, coi.Id)).ShouldBeEmpty();

        // Redelivered: still one.
        await Deliver(notice);
        await Deliver(notice);
        (await FromSource(Business, coi.Id)).ShouldHaveSingleItem().Id.ShouldBe(made.Id);
        await Delete(made);
    }

    [Fact]
    public async Task A_done_or_deleted_deadline_is_not_made_again_by_a_redelivery_but_a_new_date_is_a_new_deadline()
    {
        var today = new DateOnly(2162, 6, 1);
        using var _ = PinTo(today);
        var tenant = await Tenant();
        var docId = Guid.NewGuid();
        var notice = new DocumentExpiring(docId, tenant, Personal, "Sample license", "License", today.AddDays(9), DateTimeOffset.UtcNow);

        await Deliver(notice);
        var first = (await FromSource(Personal, docId)).ShouldHaveSingleItem();
        (await _client.PostAsync($"/api/deadlines/{first.Id}/complete?entityId={Personal}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await Deliver(notice);
        (await FromSource(Personal, docId)).ShouldHaveSingleItem().Status.ShouldBe(DeadlineStatus.Done);

        await Delete(first);
        await Deliver(notice);
        (await FromSource(Personal, docId)).ShouldBeEmpty();

        // The renewed license runs out a year later: that is a new deadline.
        await Deliver(notice with { ExpiresOn = today.AddYears(1) });
        var renewed = (await FromSource(Personal, docId)).ShouldHaveSingleItem();
        renewed.DueDate.ShouldBe(today.AddYears(1));
        await Delete(renewed);
    }

    [Fact]
    public async Task A_renewal_due_becomes_one_deadline_and_a_drained_one_says_so()
    {
        var today = new DateOnly(2163, 2, 3);
        using var _ = PinTo(today);
        var kept = await Subscribe(Personal, "Sample Streaming", today.AddDays(5), today.AddDays(-2));
        var drained = await Subscribe(Business, "Sample Cloud Storage", today.AddDays(7), today.AddDays(-SubscriptionRules.DrainedAfterDays));

        var tracked = await Track(RunRenewalSweep);
        tracked.Sent.MessagesOf<RenewalDue>().Where(m => m.SubscriptionId == kept.Id || m.SubscriptionId == drained.Id).Count().ShouldBe(2);

        var streaming = (await FromSource(Personal, kept.Id)).ShouldHaveSingleItem();
        streaming.Title.ShouldBe("Sample Streaming renews");
        streaming.Kind.ShouldBe(DeadlineKind.Renewal);
        streaming.DueDate.ShouldBe(today.AddDays(5));
        streaming.SourceModule.ShouldBe("Subscriptions");
        streaming.Notes.ShouldBeNull();
        (await FromSource(Business, kept.Id)).ShouldBeEmpty();

        var storage = (await FromSource(Business, drained.Id)).ShouldHaveSingleItem();
        storage.Title.ShouldBe("Sample Cloud Storage renews");
        storage.Notes!.ShouldContain("Unused for 60 days");
        (await FromSource(Personal, drained.Id)).ShouldBeEmpty();

        // The same notice again: nothing new.
        var tenant = await Tenant();
        await Deliver(new RenewalDue(kept.Id, tenant, Personal, kept.Vendor, 1_500, "USD", today.AddDays(5), false, DateTimeOffset.UtcNow));
        (await FromSource(Personal, kept.Id)).ShouldHaveSingleItem();

        await Delete(streaming);
        await Delete(storage);
        await _client.PostAsync($"/api/subscriptions/{kept.Id}/cancel", null, Ct);
        await _client.PostAsync($"/api/subscriptions/{drained.Id}/cancel", null, Ct);
    }

    [Fact]
    public async Task The_same_notice_twice_at_once_still_makes_one_deadline()
    {
        var today = new DateOnly(2164, 9, 9);
        using var _ = PinTo(today);
        var tenant = await Tenant();
        var docId = Guid.NewGuid();
        var source = DeadlineSources.From(new DocumentExpiring(docId, tenant, Business, "Sample permit", "License", today.AddDays(3), DateTimeOffset.UtcNow));
        var store = factory.Services.GetRequiredService<IDeadlinesStore>();

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => DeadlineSources.Add(store, source, factory.Clock, Ct)));

        // One deadline, and every caller gets that one back.
        var made = (await FromSource(Business, docId)).ShouldHaveSingleItem();
        results.ShouldAllBe(r => r != null && r.Id == made.Id);
        await Delete(made);
    }

    [Fact]
    public async Task Check_now_adds_the_deadlines_at_once_and_only_once()
    {
        var today = new DateOnly(2165, 11, 15);
        using var _ = PinTo(today);
        var coi = await Upload(Business, "Sample COI, check now", today.AddDays(12));
        var personalCoi = await Upload(Personal, "Sample renters insurance", today.AddDays(25));
        var life = await Subscribe(Business, "Sample Design Tool", today.AddDays(2), today);

        var result = await CheckNow(Business);

        result.Added.Select(d => d.Title).ShouldBe(["Sample Design Tool renews", "Renew Sample COI, check now"]);
        result.Added.ShouldAllBe(d => d.EntityId == Business);
        result.AddedForOtherPlayers.ShouldBe(1);
        (await FromSource(Business, coi.Id)).ShouldHaveSingleItem();
        (await FromSource(Business, life.Id)).ShouldHaveSingleItem();
        var personal = (await FromSource(Personal, personalCoi.Id)).ShouldHaveSingleItem();

        // Nothing new the second time, and the sweeps find nothing left to send.
        var again = await CheckNow(Business);
        again.Added.ShouldBeEmpty();
        again.AddedForOtherPlayers.ShouldBe(0);
        await Track(RunExpirySweep);
        (await FromSource(Business, coi.Id)).ShouldHaveSingleItem();

        foreach (var d in result.Added) await Delete(d);
        await Delete(personal);
        await _client.PostAsync($"/api/subscriptions/{life.Id}/cancel", null, Ct);
    }

    [Fact]
    public async Task Check_now_refuses_a_player_that_is_not_on_the_account()
    {
        var stranger = Guid.NewGuid();
        (await _client.PostAsync($"/api/deadlines/sources/check?entityId={stranger}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// Deadlines never reads another module's schema. Two checks:
    /// 1. Statically, everything the Deadlines store maps (documents and their tables) is in the "deadlines" schema.
    /// 2. At run time, a Marten logger is put on the Deadlines store and every SQL statement it sends is captured while the
    ///    event handlers, "check now" and the deadline routes run. No statement may name a table in another schema: Marten
    ///    always qualifies its tables (deadlines.mt_doc_deadline), so a read of documents.* or subscriptions.* would show.
    ///    This is the store any code in the module gets; the architecture tests make sure the module has no other way in
    ///    (no reference to another module, nor to Npgsql directly).
    /// The other modules' handlers that "check now" invokes run on their own stores, which are not logged here.
    /// </summary>
    [Fact]
    public async Task Deadlines_only_touches_its_own_schema()
    {
        var store = factory.Services.GetRequiredService<IDeadlinesStore>();
        store.Options.DatabaseSchemaName.ShouldBe("deadlines");
        var tables = store.Storage.Database.AllObjects().Select(o => o.Identifier.Schema).Distinct().ToList();
        tables.ShouldNotBeEmpty();
        tables.ShouldAllBe(s => s == "deadlines");

        var today = new DateOnly(2166, 3, 3);
        using var _ = PinTo(today);
        var tenant = await Tenant();
        var capture = new SqlCapture();
        // The store's own options: a logger set on them is used by every session opened from then on.
        var options = store.Options.ShouldBeOfType<StoreOptions>();
        var original = options.Logger();
        options.Logger(capture);
        try
        {
            var docId = Guid.NewGuid();
            var subId = Guid.NewGuid();
            await Deliver(new DocumentExpiring(docId, tenant, Business, "Sample bond", "Other", today.AddDays(4), DateTimeOffset.UtcNow));
            await Deliver(new RenewalDue(subId, tenant, Business, "Sample Hosting", 900, "USD", today.AddDays(1), false, DateTimeOffset.UtcNow));
            await Upload(Business, "Sample COI, schema check", today.AddDays(6));
            var checkedNow = await CheckNow(Business);
            var made = (await FromSource(Business, docId)).Concat(await FromSource(Business, subId)).Concat(checkedNow.Added).ToList();
            made.Count.ShouldBe(3);
            (await _client.PostAsync($"/api/deadlines/{made[0].Id}/complete?entityId={Business}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await _client.GetAsync($"/api/deadlines/summary?entityId={Business}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
            foreach (var d in made) await Delete(d);
        }
        finally
        {
            options.Logger(original);
        }

        var statements = capture.Statements;
        statements.ShouldNotBeEmpty();
        statements.ShouldContain(s => s.Contains("deadlines.mt_doc_deadlinesourcenotice"));
        // The tables Marten reads and writes (mt_doc_*) and its write functions (mt_upsert_* and the like), with their schema.
        var schemas = statements
            .SelectMany(s => MartenObject.Matches(s).Select(m => m.Groups["schema"].Value.ToLowerInvariant()))
            .Distinct().ToList();
        schemas.ShouldBe(["deadlines"], "Deadlines sent: " + string.Join(" | ", statements));
        // And no statement names any other schema of the app's database.
        foreach (var other in new[] { "documents", "subscriptions", "ledger", "clients", "payroll", "coinop", "wolverine", "public" })
            statements.ShouldNotContain(s => Regex.IsMatch(s, $@"(?<![\w.]){other}\s*\.", RegexOptions.IgnoreCase), $"a statement names {other}.*");
    }

    /// <summary>A Marten table or write function, qualified with its schema: deadlines.mt_doc_deadline, deadlines.mt_upsert_deadline.</summary>
    private static readonly Regex MartenObject =
        new(@"(?<![\w.])""?(?<schema>[a-z_][a-z0-9_]*)""?\.""?mt_(doc|upsert|insert|update|overwrite)_[a-z0-9_]+", RegexOptions.IgnoreCase);

    /// <summary>Keeps the text of every SQL statement a store's sessions send.</summary>
    private sealed class SqlCapture : IMartenLogger, IMartenSessionLogger
    {
        private readonly List<string> _statements = [];

        public IReadOnlyList<string> Statements
        {
            get { lock (_statements) return _statements.ToList(); }
        }

        private void Add(string sql)
        {
            lock (_statements) _statements.Add(sql);
        }

        public IMartenSessionLogger StartSession(IQuerySession session) => this;
        public void SchemaChange(string sql) => Add(sql);
        public void LogSuccess(NpgsqlCommand command) => Add(command.CommandText);
        public void LogFailure(NpgsqlCommand command, Exception ex) => Add(command.CommandText);
        public void LogSuccess(NpgsqlBatch batch)
        {
            foreach (var c in batch.BatchCommands) Add(c.CommandText);
        }
        public void LogFailure(NpgsqlBatch batch, Exception ex)
        {
            foreach (var c in batch.BatchCommands) Add(c.CommandText);
        }
        public void LogFailure(Exception ex, string message)
        {
        }
        public void RecordSavedChanges(IDocumentSession session, IChangeSet commit)
        {
        }
        public void OnBeforeExecute(NpgsqlCommand command)
        {
        }
        public void OnBeforeExecute(NpgsqlBatch batch)
        {
        }
    }
}
