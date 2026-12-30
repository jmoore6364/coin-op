using System.Net;
using System.Net.Http.Json;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace CoinOp.Api.IntegrationTests;

// Arcade-mode toggle (#35): the choice is kept per user on the server, and arcade names are on until the user turns them off.
[Collection(ApiCollection.Name)]
public sealed class PreferencesTests(ApiFactory factory) : IAsyncLifetime
{
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly HttpClient _client = factory.CreateClient();

    // Every test starts from a user who never chose, and leaves it that way for the other test classes.
    public ValueTask InitializeAsync() => Forget();

    public ValueTask DisposeAsync() => Forget();

    private async ValueTask Forget()
    {
        await using var session = factory.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.DeleteWhere<UserPreferences>(_ => true);
        await session.SaveChangesAsync();
    }

    private async Task<PreferencesResponse> Get() =>
        (await _client.GetFromJsonAsync<PreferencesResponse>("/api/me/preferences", Ct))!;

    private Task<HttpResponseMessage> Put(object body) => _client.PutAsJsonAsync("/api/me/preferences", body, Ct);

    [Fact]
    public async Task Arcade_mode_is_on_for_a_user_who_never_chose()
    {
        (await Get()).ArcadeMode.ShouldBeTrue();
    }

    [Fact]
    public async Task Turning_arcade_mode_off_is_kept_and_can_be_turned_back_on()
    {
        var off = await Put(new UpdatePreferencesRequest(false));
        off.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await off.Content.ReadFromJsonAsync<PreferencesResponse>(Ct))!.ArcadeMode.ShouldBeFalse();
        (await Get()).ArcadeMode.ShouldBeFalse();
        // A new client (a reload) reads the same choice.
        (await factory.CreateClient().GetFromJsonAsync<PreferencesResponse>("/api/me/preferences", Ct))!.ArcadeMode.ShouldBeFalse();

        var on = await Put(new UpdatePreferencesRequest(true));
        on.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Get()).ArcadeMode.ShouldBeTrue();
    }

    [Fact]
    public async Task The_choice_is_one_document_for_the_user_in_the_tenant()
    {
        await Put(new UpdatePreferencesRequest(false));
        await Put(new UpdatePreferencesRequest(false));

        await using var session = factory.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var saved = await session.Query<UserPreferences>().ToListAsync(Ct);
        saved.Count.ShouldBe(1);
        saved[0].Id.ShouldBe("local:owner");
        saved[0].ArcadeMode.ShouldBeFalse();
    }

    [Fact]
    public async Task A_change_without_the_arcade_mode_is_rejected()
    {
        var response = await Put(new { });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldContain("ArcadeMode");
        (await Get()).ArcadeMode.ShouldBeTrue();
    }
}
