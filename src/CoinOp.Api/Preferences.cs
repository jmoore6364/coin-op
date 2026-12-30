using CoinOp.SharedKernel.Tenancy;
using Marten;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CoinOp.Api;

/// <summary>
/// One user's display preferences (#35), kept in the host's own store: not a module's data. Arcade mode is on unless the
/// user turned it off, for example for an invited CPA who wants plain labels.
/// </summary>
/// <remarks>
/// Not <c>ITenanted</c>, unlike module documents: the host's main store (which also holds Wolverine's inbox and outbox) is
/// not conjoined-tenanted. Tenants are kept apart by the id instead, "{tenant}:{user}", built only from the signed-in
/// <see cref="ICurrentUser"/>: no route takes an id, so a user can only ever load or save their own document, never another
/// account's. Moving it to conjoined tenancy would put a tenant column on rows already saved under the default tenant, and
/// every user's saved choice would silently reset, so that waits for real multi-tenant hosting (move it with a data fix then).
/// </remarks>
public sealed class UserPreferences
{
    /// <summary>"{tenant}:{user}", so the same user id in another account is another document.</summary>
    public string Id { get; set; } = "";
    public bool ArcadeMode { get; set; } = true;
    public DateTimeOffset UpdatedAt { get; set; }

    public static string IdFor(ICurrentUser user) => $"{user.TenantId.Value}:{user.UserId}";
}

public sealed record PreferencesResponse(bool ArcadeMode)
{
    /// <summary>What a user who never chose anything gets: arcade names on.</summary>
    public static PreferencesResponse Default { get; } = new(true);

    public static PreferencesResponse From(UserPreferences? saved) => saved is null ? Default : new(saved.ArcadeMode);
}

/// <summary>A change to the preferences. ArcadeMode is required.</summary>
public sealed record UpdatePreferencesRequest(bool? ArcadeMode);

public static class PreferencesEndpoints
{
    public static void MapPreferences(this RouteGroupBuilder api)
    {
        api.MapGet("/me/preferences", async Task<Ok<PreferencesResponse>> (
            ICurrentUser user, IQuerySession session, CancellationToken ct) =>
        {
            var saved = await session.LoadAsync<UserPreferences>(UserPreferences.IdFor(user), ct);
            return TypedResults.Ok(PreferencesResponse.From(saved));
        }).WithName("GetPreferences");

        api.MapPut("/me/preferences", async Task<Results<Ok<PreferencesResponse>, ValidationProblem>> (
            UpdatePreferencesRequest request, ICurrentUser user, IDocumentSession session, TimeProvider clock, CancellationToken ct) =>
        {
            if (request.ArcadeMode is not { } arcade)
                return TypedResults.ValidationProblem(new Dictionary<string, string[]>
                {
                    [nameof(UpdatePreferencesRequest.ArcadeMode)] = ["Say whether arcade mode is on (true) or off (false)."],
                });

            var id = UserPreferences.IdFor(user);
            var saved = await session.LoadAsync<UserPreferences>(id, ct) ?? new UserPreferences { Id = id };
            saved.ArcadeMode = arcade;
            saved.UpdatedAt = clock.GetUtcNow();
            session.Store(saved);
            await session.SaveChangesAsync(ct);

            return TypedResults.Ok(PreferencesResponse.From(saved));
        }).WithName("UpdatePreferences");
    }
}
