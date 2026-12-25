using System.Net;
using System.Net.Http.Json;
using CoinOp.Ledger;
using Microsoft.AspNetCore.Mvc;

namespace CoinOp.Api.IntegrationTests;

// Coins (#10): bank and card accounts per entity, keeping only the last four digits.
[Collection(ApiCollection.Name)]
public sealed class AccountsTests(ApiFactory factory)
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly Guid Personal = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a02");
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    // Four digits that no other test uses, so tests sharing the database never collide.
    private static string NewLast4() => Random.Shared.Next(0, 10_000).ToString("D4");

    private Task<HttpResponseMessage> Post(Guid entityId, AccountDetails details) =>
        _client.PostAsJsonAsync("/api/ledger/accounts", new CreateAccountRequest(entityId, details), Ct);

    private async Task<AccountResponse> Create(Guid entityId, AccountDetails details)
    {
        var response = await Post(entityId, details);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<AccountResponse>(Ct))!;
    }

    private Task<List<AccountResponse>?> List(Guid entityId, bool includeClosed = false) =>
        _client.GetFromJsonAsync<List<AccountResponse>>($"/api/ledger/accounts?entityId={entityId}&includeClosed={includeClosed}", Ct);

    [Fact]
    public async Task Adds_an_account_and_lists_it_for_its_entity_only()
    {
        var name = $"Checking {Guid.NewGuid():N}";
        var created = await Create(Business, new AccountDetails(name, AccountKind.Checking, "First Bank", $" {NewLast4()} "));

        created.EntityId.ShouldBe(Business);
        created.Status.ShouldBe(AccountStatus.Open);
        created.Last4.Length.ShouldBe(4); // trimmed
        created.Currency.ShouldBe("USD");

        (await List(Business))!.ShouldContain(a => a.Id == created.Id && a.Name == name);
        (await List(Personal))!.ShouldNotContain(a => a.Id == created.Id);
    }

    [Fact]
    public async Task Keeps_only_the_last_four_digits_and_never_echoes_a_full_number()
    {
        const string fullNumber = "4111111111111111";
        var response = await Post(Personal, new AccountDetails("Everyday card", AccountKind.CreditCard, null, fullNumber));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync(Ct);
        body.ShouldNotContain(fullNumber);
        var problem = await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(Ct);
        problem!.Errors.Keys.ShouldContain("last4");

        foreach (var bad in new[] { "", "123", "12a4", "12 34" })
            (await Post(Personal, new AccountDetails("Card", AccountKind.CreditCard, null, bad))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Refuses_the_same_kind_of_account_with_the_same_digits_twice()
    {
        var last4 = NewLast4();
        var first = await Create(Personal, new AccountDetails($"Savings {Guid.NewGuid():N}", AccountKind.Savings, null, last4));

        (await Post(Personal, new AccountDetails("Again", AccountKind.Savings, null, last4))).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        // A different kind, or another entity, may end in the same digits.
        (await Post(Personal, new AccountDetails("Card", AccountKind.CreditCard, null, last4))).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await Post(Business, new AccountDetails("Savings", AccountKind.Savings, null, last4))).StatusCode.ShouldBe(HttpStatusCode.Created);

        // Editing an account keeps its own digits without tripping over itself.
        var edit = await _client.PutAsJsonAsync($"/api/ledger/accounts/{first.Id}",
            new AccountDetails("Renamed", AccountKind.Savings, "Credit Union", last4), Ct);
        edit.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await edit.Content.ReadFromJsonAsync<AccountResponse>(Ct))!.Institution.ShouldBe("Credit Union");
    }

    [Fact]
    public async Task Closing_hides_it_from_the_open_list_and_reopening_brings_it_back()
    {
        var account = await Create(Business, new AccountDetails($"Old card {Guid.NewGuid():N}", AccountKind.CreditCard, null, NewLast4()));

        var closed = await (await _client.PostAsync($"/api/ledger/accounts/{account.Id}/close", null, Ct))
            .Content.ReadFromJsonAsync<AccountResponse>(Ct);
        closed!.Status.ShouldBe(AccountStatus.Closed);
        closed.ClosedAt.ShouldNotBeNull();
        (await List(Business))!.ShouldNotContain(a => a.Id == account.Id);
        (await List(Business, includeClosed: true))!.ShouldContain(a => a.Id == account.Id);

        var reopened = await (await _client.PostAsync($"/api/ledger/accounts/{account.Id}/reopen", null, Ct))
            .Content.ReadFromJsonAsync<AccountResponse>(Ct);
        reopened!.Status.ShouldBe(AccountStatus.Open);
        reopened.ClosedAt.ShouldBeNull();
    }

    [Fact]
    public async Task Refuses_an_entity_that_is_not_on_the_account_and_has_no_all_view()
    {
        (await _client.GetAsync($"/api/ledger/accounts?entityId={Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await Post(Guid.NewGuid(), new AccountDetails("X", AccountKind.Checking, null, "1234"))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        // Money never mixes: listing without an entity is a bad request, not every entity's accounts.
        (await _client.GetAsync("/api/ledger/accounts", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _client.GetAsync($"/api/ledger/accounts/{Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
