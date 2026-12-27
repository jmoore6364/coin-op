using System.Security.Cryptography;
using System.Text.Json;
using CoinOp.SharedKernel.Files;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine;

namespace CoinOp.Documents.Mail;

/// <summary>
/// Picks receipts up from the connected mailbox of one account (#18): every message under the label that was
/// not picked up before becomes receipts through the same path as an upload (#17): the file goes into
/// IFileStore, then a receipt is recorded with source Email and ReceiptReceived goes out through the outbox.
/// A message is picked up once: its id is recorded in the same transaction as its receipts.
/// </summary>
public sealed class MailPickup(
    IVaultStore store,
    IFileStore files,
    IMessageBus bus,
    IMailProvider provider,
    MailboxSecrets secrets,
    ICurrentUser account,
    IOptions<MailOptions> options,
    TimeProvider clock,
    ILogger<MailPickup> logger)
{
    // The timer and "Pick up now" never run at the same time in one process.
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    /// <summary>What one run did, or null when the account has no mailbox connected.</summary>
    public async Task<MailPickupResult?> RunAsync(string tenant, CancellationToken ct)
    {
        await OneAtATime.WaitAsync(ct);
        try
        {
            return await Run(tenant, ct);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    private async Task<MailPickupResult?> Run(string tenant, CancellationToken ct)
    {
        MailboxConnection? connection;
        await using (var query = store.QuerySession(tenant))
        {
            connection = await query.LoadAsync<MailboxConnection>(MailboxConnection.KeyOf(tenant), ct);
        }
        if (connection is null) return null;

        var label = options.Value.Label;
        int messages = 0, receipts = 0;
        string? error = null;
        var entityGone = !IsOnTheAccount(tenant, connection.EntityId);
        if (entityGone)
        {
            // Receipts are never filed under a player that is no longer on the account. Nothing is picked up, so the
            // messages wait under the label until the mailbox is connected again for a player that is.
            error = EntityGoneError;
            logger.LogWarning("Mail pickup for {Tenant} skipped: its player is no longer on the account", tenant);
        }
        else
        {
            try
            {
                var mailbox = provider.Open(secrets.UnprotectRefreshToken(connection.ProtectedRefreshToken));
                var ids = await mailbox.ListMessageIdsAsync(label, Math.Max(1, options.Value.MaxMessages), ct);

                HashSet<string> known;
                await using (var query = store.QuerySession(tenant))
                {
                    var keys = ids.Select(id => PickedUpMail.KeyOf(tenant, id)).ToArray();
                    known = (await query.Query<PickedUpMail>().Where(m => m.Id.IsOneOf(keys)).Select(m => m.MessageId).ToListAsync(ct)).ToHashSet();
                }

                // Oldest first, so receipts arrive in the order they were sent.
                foreach (var id in ids.Reverse().Where(id => !known.Contains(id)))
                {
                    var made = await PickUp(tenant, connection.EntityId, await mailbox.GetMessageAsync(id, ct), ct);
                    if (made is null) continue;
                    messages++;
                    receipts += made.Value;
                }
            }
            catch (MailboxException e)
            {
                error = e.Message;
                logger.LogWarning("Mail pickup for {Tenant} stopped: {Error}", tenant, e.Message);
            }
            catch (CryptographicException)
            {
                // The key that protected the refresh token is gone (another machine, keys removed).
                error = "The saved Gmail access can no longer be read. Disconnect and connect again.";
                logger.LogWarning("Mail pickup for {Tenant} stopped: the refresh token could not be unprotected", tenant);
            }
        }

        await using (var session = store.LightweightSession(tenant))
        {
            var current = await session.LoadAsync<MailboxConnection>(connection.Id, ct);
            // Disconnected meanwhile: nothing to note.
            if (current is not null && current.ConnectedAt == connection.ConnectedAt)
            {
                current.LastPickupAt = clock.GetUtcNow();
                current.LastPickupCount = receipts;
                current.LastError = error;
                session.Store(current);
                await session.SaveChangesAsync(ct);
            }
        }

        return new MailPickupResult(messages, receipts, error, entityGone);
    }

    public const string EntityGoneError = "The player this mailbox files receipts under is no longer on the account. Disconnect and connect again.";

    private bool IsOnTheAccount(string tenant, Guid entityId) =>
        account.TenantId.Value == tenant && account.CanAccess(new EntityId(entityId));

    /// <summary>The receipts made from one message, or null when another run picked it up first.</summary>
    private async Task<int?> PickUp(string tenant, Guid entityId, MailMessage message, CancellationToken ct)
    {
        var stored = new List<StoredMailFile>();
        try
        {
            foreach (var file in MailReceipts.FilesOf(message))
            {
                using var content = new MemoryStream(file.Content, writable: false);
                var saved = await files.SaveAsync(new TenantId(tenant), new EntityId(entityId), file.FileName, file.ContentType, content, ct);
                stored.Add(new StoredMailFile(saved.Key, file.FileName, file.ContentType, saved.Length));
            }

            var recorded = await bus.InvokeForTenantAsync<MailReceiptsRecorded>(tenant, new RecordMailReceipts(entityId, message.Id, stored), ct);
            if (!recorded.AlreadyPickedUp) return recorded.Receipts;
        }
        catch (Exception e) when (e.GetType().Name == "DocumentAlreadyExistsException")
        {
            // Picked up by another process at the same moment.
        }
        catch
        {
            await Forget(stored);
            throw;
        }

        await Forget(stored);
        return null;
    }

    private async Task Forget(List<StoredMailFile> stored)
    {
        // Nothing points at these files, so they are not kept.
        foreach (var f in stored) await files.DeleteAsync(f.FileKey, CancellationToken.None);
    }
}

/// <param name="EntityGone">True when nothing was picked up because the mailbox's player is no longer on the account.</param>
public sealed record MailPickupResult(int Messages, int Receipts, string? Error, bool EntityGone = false);

/// <summary>
/// Protects what the mailbox needs with ASP.NET Data Protection: the refresh token at rest (never stored in
/// plain text, never in the repo) and the sign-in's state on its way through Google (so a callback that the app
/// did not start is refused).
/// </summary>
public sealed class MailboxSecrets(IDataProtectionProvider protection)
{
    private static readonly TimeSpan SignInTime = TimeSpan.FromMinutes(15);

    private readonly IDataProtector _tokens = protection.CreateProtector("CoinOp.Documents.Mailbox.RefreshToken");
    private readonly ITimeLimitedDataProtector _state = protection.CreateProtector("CoinOp.Documents.Mailbox.State").ToTimeLimitedDataProtector();

    public string ProtectRefreshToken(string token) => _tokens.Protect(token);

    public string UnprotectRefreshToken(string token) => _tokens.Unprotect(token);

    public string ProtectState(MailboxSignIn signIn) => _state.Protect(JsonSerializer.Serialize(signIn), SignInTime);

    /// <summary>The sign-in the state belongs to, or null when it was not made here, was changed or is too old.</summary>
    public MailboxSignIn? UnprotectState(string? state)
    {
        if (string.IsNullOrEmpty(state)) return null;
        try
        {
            return JsonSerializer.Deserialize<MailboxSignIn>(_state.Unprotect(state));
        }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    /// <summary>A PKCE verifier and its S256 challenge.</summary>
    public static (string Verifier, string Challenge) NewPkce()
    {
        var verifier = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var challenge = System.Buffers.Text.Base64Url.EncodeToString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }
}

/// <summary>A sign-in on its way through the provider.</summary>
public sealed record MailboxSignIn(string Tenant, Guid EntityId, string RedirectUri, string Verifier);

/// <summary>Picks receipts up on a timer for every account with a mailbox connected. Registered only when the timer is on.</summary>
public sealed class MailPickupService(IServiceScopeFactory scopes, IOptions<MailOptions> options, ILogger<MailPickupService> logger) : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var every = TimeSpan.FromMinutes(Math.Max(1, options.Value.PickupMinutes));
        try
        {
            await Task.Delay(FirstRun, stoppingToken);
            using var timer = new PeriodicTimer(every);
            do
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    if (!scope.ServiceProvider.GetRequiredService<IMailProvider>().IsConfigured) continue;

                    List<string> tenants;
                    await using (var query = scope.ServiceProvider.GetRequiredService<IVaultStore>().QuerySession())
                    {
                        tenants = (await query.Query<MailboxConnection>().Where(c => c.AnyTenant()).ToListAsync(stoppingToken))
                            .Select(c => c.TenantId!).Distinct().ToList();
                    }

                    var pickup = scope.ServiceProvider.GetRequiredService<MailPickup>();
                    foreach (var tenant in tenants)
                    {
                        var result = await pickup.RunAsync(tenant, stoppingToken);
                        if (result is { Receipts: > 0 }) logger.LogInformation("Picked up {Receipts} receipt(s) from mail", result.Receipts);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Mail pickup failed; will try again in {Every}", every);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
