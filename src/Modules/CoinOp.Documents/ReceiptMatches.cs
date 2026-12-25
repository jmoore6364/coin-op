using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Ledger;
using Marten;

namespace CoinOp.Documents;

// Receipts: matching to transactions (#20). The ledger owns the match: it records ReceiptMatched on the charge and
// publishes ReceiptMatchedToTransaction; these handlers mark the receipt matched (or not) and answer the ledger's
// questions about receipts. Matches and unmatches go through one sequential local queue, in order.

/// <summary>Answers <see cref="FindReceipt"/> for the ledger.</summary>
public static class FindReceiptHandler
{
    public static async Task<FoundReceipt> Handle(FindReceipt query, IVaultStore store, CancellationToken ct)
    {
        await using var session = store.QuerySession(query.TenantId);
        var r = await session.LoadAsync<Receipt>(query.ReceiptId, ct);
        if (r is null) return new FoundReceipt(query.ReceiptId, false, Guid.Empty, false, null, null, null);
        var confirmed = r.Status == ReceiptStatus.Confirmed;
        return new FoundReceipt(r.Id, true, r.EntityId, confirmed,
            confirmed ? r.PurchaseDate : null, confirmed ? r.TotalCents : null, confirmed ? r.Currency : null);
    }
}

/// <summary>Answers <see cref="ListConfirmedReceipts"/>: one entity's confirmed receipts, oldest first.</summary>
public static class ListConfirmedReceiptsHandler
{
    public static async Task<ConfirmedReceipts> Handle(ListConfirmedReceipts query, IVaultStore store, CancellationToken ct)
    {
        await using var session = store.QuerySession(query.TenantId);
        var list = await session.Query<Receipt>().Where(r => r.EntityId == query.EntityId).ToListAsync(ct);
        // The status is filtered here: enums are stored as strings.
        return new ConfirmedReceipts(list
            .Where(r => r.Status == ReceiptStatus.Confirmed && r.PurchaseDate is not null && r.TotalCents is not null)
            .OrderBy(r => r.PurchaseDate).ThenBy(r => r.UploadedAt)
            .Select(r => new ConfirmedReceipt(r.Id, r.EntityId, r.FileName, r.Merchant, r.PurchaseDate!.Value, r.TotalCents!.Value,
                ReceiptReview.CurrencyOf(r.Currency)))
            .ToList());
    }
}

public static class ReceiptMatchHandler
{
    public static async Task Handle(ReceiptMatchedToTransaction message, IVaultStore store, CancellationToken ct)
    {
        await using var session = store.LightweightSession(message.TenantId);
        var r = await session.LoadAsync<Receipt>(message.ReceiptId, ct);
        // The ledger only matches within one entity; anything else is ignored rather than mixing entities.
        if (r is null || r.EntityId != message.EntityId) return;
        r.MatchedTransactionId = message.TransactionId;
        r.MatchedPostedOn = message.PostedOn;
        r.MatchedDescription = AccountNumbers.Mask(message.Description);
        r.MatchedAt = message.MatchedAt;
        session.Store(r);
        await session.SaveChangesAsync(ct);
    }

    public static async Task Handle(ReceiptUnmatchedFromTransaction message, IVaultStore store, CancellationToken ct)
    {
        await using var session = store.LightweightSession(message.TenantId);
        var r = await session.LoadAsync<Receipt>(message.ReceiptId, ct);
        if (r is null || r.MatchedTransactionId != message.TransactionId) return;
        r.MatchedTransactionId = null;
        r.MatchedPostedOn = null;
        r.MatchedDescription = null;
        r.MatchedAt = null;
        session.Store(r);
        await session.SaveChangesAsync(ct);
    }
}
