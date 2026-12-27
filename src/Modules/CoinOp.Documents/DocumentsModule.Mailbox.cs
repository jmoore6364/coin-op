using CoinOp.Contracts.Documents;
using CoinOp.Documents.Mail;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Marten.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Documents;

// Receipts: Gmail pickup (#18). The owner connects Gmail read-only from the settings screen (only when they
// click Connect); after that, messages under the Receipts label become receipts like uploads do. No password
// of any mailbox is stored: other mailboxes forward receipts into that label. Off until configured.
public sealed partial class DocumentsModule
{
    private static void AddMailbox(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MailOptions>().Bind(configuration.GetSection(MailOptions.Section));
        services.AddDataProtection();
        services.AddSingleton<MailboxSecrets>();
        services.AddHttpClient<GmailProvider>();
        services.AddSingleton<SampleMailProvider>();
        services.AddScoped<IMailProvider>(sp =>
            string.Equals(sp.GetRequiredService<IOptions<MailOptions>>().Value.Provider, "Sample", StringComparison.OrdinalIgnoreCase)
                ? sp.GetRequiredService<SampleMailProvider>()
                : sp.GetRequiredService<GmailProvider>());
        services.AddScoped<MailPickup>();

        if (configuration.GetValue($"{MailOptions.Section}:{nameof(MailOptions.PickupMinutes)}", new MailOptions().PickupMinutes) > 0)
            services.AddHostedService<MailPickupService>();
    }

    private static void ConfigureMailbox(StoreOptions opts)
    {
        opts.Schema.For<MailboxConnection>().Identity(x => x.Id);
        opts.Schema.For<PickedUpMail>().Identity(x => x.Id);
        opts.Schema.For<Receipt>().Index(x => x.SourceMessageId);
    }

    private static void MapMailboxRoutes(RouteGroupBuilder group)
    {
        var mailbox = group.MapGroup("/mailbox");

        mailbox.MapGet("/", async Task<Ok<MailboxResponse>> (
            ICurrentUser user, IVaultStore store, IMailProvider provider, IOptions<MailOptions> options, CancellationToken ct) =>
        {
            await using var session = store.QuerySession(user.TenantId.Value);
            var connection = await session.LoadAsync<MailboxConnection>(MailboxConnection.KeyOf(user.TenantId.Value), ct);
            return TypedResults.Ok(MailboxResponse.From(provider, options.Value, connection));
        }).WithName("GetMailbox");

        mailbox.MapPost("/connect", Results<Ok<MailboxConnectResponse>, ProblemHttpResult> (
            Guid entityId, ICurrentUser user, IMailProvider provider, MailboxSecrets secrets, IOptions<MailOptions> options, HttpRequest request) =>
        {
            if (!user.CanAccess(new EntityId(entityId))) return NotYourPlayer();
            if (!provider.IsConfigured)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                    title: "Gmail is not set up yet: add the OAuth client id and secret first (docs/gmail-setup.md).");

            var redirectUri = RedirectUri(options.Value, request);
            var (verifier, challenge) = MailboxSecrets.NewPkce();
            var state = secrets.ProtectState(new MailboxSignIn(user.TenantId.Value, entityId, redirectUri, verifier));
            return TypedResults.Ok(new MailboxConnectResponse(provider.AuthorizationUrl(state, redirectUri, challenge).ToString()));
        }).WithName("ConnectMailbox");

        // Where the provider sends the browser back. Not part of the client: only the browser comes here.
        mailbox.MapGet("/callback", async Task<RedirectHttpResult> (
            string? code, string? state, string? error, ICurrentUser user, IVaultStore store, IMailProvider provider,
            MailboxSecrets secrets, TimeProvider clock, ILoggerFactory loggers, CancellationToken ct) =>
        {
            var signIn = secrets.UnprotectState(state);
            // A callback the app did not start, for another account, or for a player no longer on it.
            if (signIn is null || signIn.Tenant != user.TenantId.Value || !user.CanAccess(new EntityId(signIn.EntityId)))
                return TypedResults.Redirect("/settings?mailbox=failed");

            var back = (string outcome) => TypedResults.Redirect(new Uri(new Uri(signIn.RedirectUri), $"/settings?mailbox={outcome}").ToString());
            if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code)) return back("cancelled");

            MailAuthorization authorization;
            try
            {
                authorization = await provider.ExchangeCodeAsync(code, signIn.RedirectUri, signIn.Verifier, ct);
            }
            catch (Exception e) when (e is MailboxException or HttpRequestException)
            {
                loggers.CreateLogger<DocumentsModule>().LogWarning("Connecting the mailbox failed: {Error}", e.Message);
                return back("failed");
            }

            await using var session = store.LightweightSession(user.TenantId.Value);
            session.Store(new MailboxConnection
            {
                Id = MailboxConnection.KeyOf(user.TenantId.Value),
                Provider = provider.Name,
                Account = authorization.Account,
                EntityId = signIn.EntityId,
                ProtectedRefreshToken = secrets.ProtectRefreshToken(authorization.RefreshToken),
                ConnectedAt = clock.GetUtcNow(),
            });
            await session.SaveChangesAsync(ct);
            return back("connected");
        }).ExcludeFromDescription();

        mailbox.MapDelete("/", async Task<Results<NoContent, NotFound>> (ICurrentUser user, IVaultStore store, CancellationToken ct) =>
        {
            await using var session = store.LightweightSession(user.TenantId.Value);
            var key = MailboxConnection.KeyOf(user.TenantId.Value);
            if (await session.LoadAsync<MailboxConnection>(key, ct) is null) return TypedResults.NotFound();
            // The refresh token goes with it. Messages already picked up stay picked up.
            session.Delete<MailboxConnection>(key);
            await session.SaveChangesAsync(ct);
            return TypedResults.NoContent();
        }).WithName("DisconnectMailbox");

        mailbox.MapPost("/pickup", async Task<Results<Ok<MailPickupResponse>, ProblemHttpResult>> (
            ICurrentUser user, IMailProvider provider, MailPickup pickup, CancellationToken ct) =>
        {
            if (!provider.IsConfigured)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Gmail is not set up yet.");
            var result = await pickup.RunAsync(user.TenantId.Value, ct);
            if (result is null)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "No mailbox is connected.");
            if (result.EntityGone)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: MailPickup.EntityGoneError);
            if (result.Error is { } problem)
                return TypedResults.Problem(statusCode: StatusCodes.Status502BadGateway, title: problem);
            return TypedResults.Ok(new MailPickupResponse(result.Messages, result.Receipts));
        }).WithName("PickUpMail");
    }

    /// <summary>The configured redirect, or this app's own callback at the address the browser opened it at.</summary>
    private static string RedirectUri(MailOptions options, HttpRequest request)
    {
        if (!string.IsNullOrWhiteSpace(options.RedirectUri)) return options.RedirectUri;
        // The Angular dev server forwards /api here with its own host, so the browser's origin is the one to use.
        var origin = request.Headers.Origin.ToString();
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            uri = new Uri($"{request.Scheme}://{request.Host}");
        return new Uri(uri, "/api/documents/mailbox/callback").ToString();
    }
}

/// <summary>The account's connected mailbox. One per account; the refresh token is kept protected, never in plain text.</summary>
public sealed class MailboxConnection : ITenanted
{
    /// <summary>The tenant id: one connection per account.</summary>
    public string Id { get; set; } = "";
    public string? TenantId { get; set; }
    public string Provider { get; set; } = "";
    /// <summary>The mailbox's address, to show which one is connected.</summary>
    public string Account { get; set; } = "";
    /// <summary>The player picked-up receipts are filed under: the one selected when connecting.</summary>
    public Guid EntityId { get; set; }
    public string ProtectedRefreshToken { get; set; } = "";
    public DateTimeOffset ConnectedAt { get; set; }
    public DateTimeOffset? LastPickupAt { get; set; }
    public int? LastPickupCount { get; set; }
    public string? LastError { get; set; }

    public static string KeyOf(string tenant) => $"mailbox:{tenant}";
}

/// <summary>A message already picked up, so it is never picked up twice (even with no receipt in it).</summary>
public sealed class PickedUpMail : ITenanted
{
    public string Id { get; set; } = "";
    public string? TenantId { get; set; }
    public string MessageId { get; set; } = "";
    public Guid EntityId { get; set; }
    public int Receipts { get; set; }
    public DateTimeOffset PickedUpAt { get; set; }

    public static string KeyOf(string tenant, string messageId) => $"{tenant}:{messageId}";
}

public sealed record MailboxResponse(
    string Provider,
    bool Configured,
    bool Connected,
    string? Account,
    Guid? EntityId,
    string Label,
    int PickupMinutes,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset? LastPickupAt,
    int? LastPickupCount,
    string? LastError)
{
    public static MailboxResponse From(IMailProvider provider, MailOptions options, MailboxConnection? c) => new(
        provider.Name, provider.IsConfigured, c is not null, c?.Account, c?.EntityId, options.Label, Math.Max(0, options.PickupMinutes),
        c?.ConnectedAt, c?.LastPickupAt, c?.LastPickupCount, c?.LastError);
}

public sealed record MailboxConnectResponse(string AuthorizationUrl);

public sealed record MailPickupResponse(int Messages, int Receipts);

public sealed record StoredMailFile(string FileKey, string FileName, string ContentType, long Length);

/// <summary>Record the stored files of one message as receipts, unless the message was picked up before. Run for its tenant.</summary>
public sealed record RecordMailReceipts(Guid EntityId, string MessageId, List<StoredMailFile> Files);

public sealed record MailReceiptsRecorded(bool AlreadyPickedUp, int Receipts);

[MartenStore(typeof(IVaultStore))]
public static class RecordMailReceiptsHandler
{
    [Transactional]
    public static async Task<(MailReceiptsRecorded, OutgoingMessages)> Handle(
        RecordMailReceipts command, IDocumentSession session, TimeProvider clock, ReceiptReadLinks links, CancellationToken ct)
    {
        var key = PickedUpMail.KeyOf(session.TenantId, command.MessageId);
        if (await session.LoadAsync<PickedUpMail>(key, ct) is not null) return (new MailReceiptsRecorded(true, 0), []);

        // Insert, not store: if another run records the same message at once, one of the two fails.
        session.Insert(new PickedUpMail
        {
            Id = key,
            MessageId = command.MessageId,
            EntityId = command.EntityId,
            Receipts = command.Files.Count,
            PickedUpAt = clock.GetUtcNow(),
        });

        var messages = new OutgoingMessages();
        foreach (var f in command.Files)
        {
            var (_, received) = ReceiptBook.Record(session, command.EntityId, f.FileKey, f.FileName, f.ContentType, f.Length,
                ReceiptSource.Email, command.MessageId, clock, links);
            messages.Add(received);
        }
        return (new MailReceiptsRecorded(false, command.Files.Count), messages);
    }
}
