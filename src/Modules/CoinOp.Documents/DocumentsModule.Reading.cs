using System.Security.Cryptography;
using System.Text.Json;
using CoinOp.Contracts.Documents;
using CoinOp.SharedKernel.Files;
using CoinOp.SharedKernel.Tenancy;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace CoinOp.Documents;

// Receipts: reading in the intake worker (#19). ReceiptReceived goes to the worker over RabbitMQ with a short-lived
// read link to the file (the worker has no access to the file store). The worker reads merchant, date and total and
// sends ReceiptRead back; the receipt then waits in the review queue (NeedsReview, or NeedsManualEntry when nothing
// could be read) until the owner confirms or corrects the figures.
public sealed partial class DocumentsModule
{
    private static void AddReceiptReading(IServiceCollection services)
    {
        services.AddDataProtection();
        services.AddSingleton<ReceiptReadLinks>();
    }

    private static void MapReadingRoutes(RouteGroupBuilder receipts)
    {
        // For the intake worker: the token is the permission, so no sign-in. It names the tenant and this one receipt.
        receipts.MapGet("/{id:guid}/read-file", async Task<Results<FileStreamHttpResult, ProblemHttpResult, NotFound>> (
            Guid id, string? token, ReceiptReadLinks links, IVaultStore store, IFileStore files, HttpResponse response, CancellationToken ct) =>
        {
            if (links.Check(token) is not { } grant || grant.ReceiptId != id)
                return TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "That read link is not valid or has run out.");

            await using var session = store.QuerySession(grant.Tenant);
            if (await session.LoadAsync<Receipt>(id, ct) is not { } receipt) return TypedResults.NotFound();

            if (await OpenStored(files, receipt.FileKey, ct) is not { } content) return TypedResults.NotFound();

            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers.CacheControl = "no-store";
            return TypedResults.Stream(content, receipt.ContentType);
        })
        .ExcludeFromDescription();

        receipts.MapPost("/{id:guid}/confirm", async Task<Results<Ok<ReceiptResponse>, ValidationProblem, NotFound, ProblemHttpResult>> (
            Guid id, ConfirmReceiptRequest request, ICurrentUser user, IMessageBus bus, IVaultStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (await Load(id, user, store, ct) is not { } receipt) return TypedResults.NotFound();
            if (!user.CanAccess(new EntityId(receipt.EntityId))) return NotYourPlayer();
            // The match was made on these figures (#20).
            if (receipt.MatchedTransactionId is not null)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "This receipt is matched to a charge. Unmatch it first.");

            var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
            if (ReceiptReview.Check(request, today) is { Count: > 0 } errors) return TypedResults.ValidationProblem(errors);

            var confirmed = await bus.InvokeForTenantAsync<ReceiptResponse>(user.TenantId.Value, new ConfirmReceipt(id, request), ct);
            return TypedResults.Ok(confirmed);
        }).WithName("ConfirmReceipt");

        receipts.MapPost("/{id:guid}/read-again", async Task<Results<Accepted<ReceiptResponse>, NotFound, ProblemHttpResult>> (
            Guid id, ICurrentUser user, IMessageBus bus, IVaultStore store, CancellationToken ct) =>
        {
            if (await Load(id, user, store, ct) is not { } receipt) return TypedResults.NotFound();
            if (!user.CanAccess(new EntityId(receipt.EntityId))) return NotYourPlayer();
            if (receipt.Status == ReceiptStatus.Confirmed)
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "This receipt is already confirmed.");

            var again = await bus.InvokeForTenantAsync<ReceiptResponse>(user.TenantId.Value, new ReadReceiptAgain(id), ct);
            return TypedResults.Accepted($"/api/documents/receipts/{id}", again);
        }).WithName("ReadReceiptAgain");
    }

    private static async Task<Receipt?> Load(Guid id, ICurrentUser user, IVaultStore store, CancellationToken ct)
    {
        await using var session = store.QuerySession(user.TenantId.Value);
        return await session.LoadAsync<Receipt>(id, ct);
    }
}

/// <summary>The owner's figures for a receipt: what the reader suggested, confirmed or corrected.</summary>
public sealed record ConfirmReceiptRequest(string? Merchant, DateOnly? Date, long? TotalCents, string? Currency);

public static class ReceiptReview
{
    public const int MaxMerchantLength = 120;

    /// <summary>The problems with <paramref name="request"/>, by field; none when it can be saved.</summary>
    public static Dictionary<string, string[]> Check(ConfirmReceiptRequest request, DateOnly today)
    {
        var errors = new Dictionary<string, string[]>();
        var merchant = request.Merchant?.Trim();
        if (string.IsNullOrEmpty(merchant)) errors["merchant"] = ["Enter the merchant."];
        else if (merchant.Length > MaxMerchantLength) errors["merchant"] = [$"Keep the merchant to {MaxMerchantLength} characters."];

        if (request.Date is not { } date) errors["date"] = ["Enter the receipt date."];
        else if (date > today.AddDays(1)) errors["date"] = ["The date is in the future."];
        else if (date.Year < 2000) errors["date"] = ["The date is too far back."];

        if (request.TotalCents is not { } total) errors["totalCents"] = ["Enter the total."];
        else if (total < 0) errors["totalCents"] = ["The total cannot be negative."];

        if (request.Currency is { Length: > 0 } currency && !(currency.Trim().Length == 3 && currency.Trim().All(char.IsAsciiLetter)))
            errors["currency"] = ["Use a three-letter currency code, such as USD."];
        return errors;
    }

    public static string CurrencyOf(string? currency) =>
        string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();
}

/// <summary>
/// Short-lived links the intake worker reads one receipt's file through (ASP.NET Data Protection, time limited).
/// A link names the tenant and the receipt, and runs out after <see cref="Lifetime"/>.
/// </summary>
public sealed class ReceiptReadLinks(IDataProtectionProvider protection)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private readonly ITimeLimitedDataProtector _links =
        protection.CreateProtector("CoinOp.Documents.Receipts.ReadLink").ToTimeLimitedDataProtector();

    public string Create(string tenant, Guid receiptId, TimeSpan? lifetime = null)
    {
        var token = _links.Protect(JsonSerializer.Serialize(new ReceiptReadGrant(tenant, receiptId)), lifetime ?? Lifetime);
        return $"/api/documents/receipts/{receiptId}/read-file?token={Uri.EscapeDataString(token)}";
    }

    /// <summary>What the token allows, or null when it was not made here, was changed or has run out.</summary>
    public ReceiptReadGrant? Check(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        try
        {
            return JsonSerializer.Deserialize<ReceiptReadGrant>(_links.Unprotect(token));
        }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}

public sealed record ReceiptReadGrant(string Tenant, Guid ReceiptId);

/// <summary>What the intake worker read: the receipt joins the review queue. Never overwrites confirmed figures.</summary>
public static class ReceiptReadHandler
{
    public static async Task Handle(ReceiptRead message, IVaultStore store, CancellationToken ct)
    {
        await using var session = store.LightweightSession(message.TenantId);
        var receipt = await session.LoadAsync<Receipt>(message.ReceiptId, ct);
        if (receipt is null || receipt.EntityId != message.EntityId || receipt.Status == ReceiptStatus.Confirmed) return;

        var read = message.Outcome == ReceiptRead.Read;
        // Masked by the worker already; masked again here, so nothing longer than four digits is ever stored.
        receipt.Merchant = AccountNumbers.Mask(message.Merchant);
        receipt.PurchaseDate = message.Date;
        receipt.TotalCents = message.TotalCents;
        receipt.Currency = message.TotalCents is null ? null : message.Currency;
        receipt.Confidence = read ? message.Confidence : null;
        receipt.ReadNote = AccountNumbers.Mask(message.Note);
        receipt.ReadAt = message.ReadAt;
        receipt.Status = read ? ReceiptStatus.NeedsReview : ReceiptStatus.NeedsManualEntry;
        session.Store(receipt);
        await session.SaveChangesAsync(ct);
    }
}

/// <summary>Save the owner's figures for a receipt. Run for the receipt's tenant.</summary>
public sealed record ConfirmReceipt(Guid ReceiptId, ConfirmReceiptRequest Figures);

/// <summary>Send a receipt to the intake worker again, with a fresh read link. Run for the receipt's tenant.</summary>
public sealed record ReadReceiptAgain(Guid ReceiptId);

[MartenStore(typeof(IVaultStore))]
public static class ConfirmReceiptHandler
{
    [Transactional]
    public static async Task<ReceiptResponse> Handle(ConfirmReceipt command, IDocumentSession session, TimeProvider clock, CancellationToken ct)
    {
        var receipt = await session.LoadAsync<Receipt>(command.ReceiptId, ct)
            ?? throw new InvalidOperationException("Unknown receipt.");
        var f = command.Figures;
        receipt.Merchant = AccountNumbers.Mask(f.Merchant!.Trim());
        receipt.PurchaseDate = f.Date;
        receipt.TotalCents = f.TotalCents;
        receipt.Currency = ReceiptReview.CurrencyOf(f.Currency);
        receipt.Status = ReceiptStatus.Confirmed;
        receipt.ConfirmedAt = clock.GetUtcNow();
        session.Store(receipt);
        return ReceiptResponse.From(receipt);
    }
}

[MartenStore(typeof(IVaultStore))]
public static class ReadReceiptAgainHandler
{
    [Transactional]
    public static async Task<(ReceiptResponse, OutgoingMessages)> Handle(
        ReadReceiptAgain command, IDocumentSession session, ReceiptReadLinks links, CancellationToken ct)
    {
        var receipt = await session.LoadAsync<Receipt>(command.ReceiptId, ct)
            ?? throw new InvalidOperationException("Unknown receipt.");
        receipt.Status = ReceiptStatus.New;
        receipt.ReadNote = null;
        session.Store(receipt);
        return (ReceiptResponse.From(receipt), new OutgoingMessages { ReceiptBook.Received(receipt, session.TenantId, links) });
    }
}
