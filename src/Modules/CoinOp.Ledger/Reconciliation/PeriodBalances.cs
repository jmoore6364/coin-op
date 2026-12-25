using System.Text.Json.Serialization;

namespace CoinOp.Ledger.Reconciliation;

/// <summary>Where one account's month stands against its bank or card statement.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PeriodStatus>))]
public enum PeriodStatus
{
    /// <summary>No statement ending balance entered yet.</summary>
    Open,
    /// <summary>A statement ending balance is entered but the month does not add up to it (or has no opening balance).</summary>
    OutOfBalance,
    /// <summary>Opening balance plus the month's rows equals the statement's ending balance.</summary>
    Reconciled,
    /// <summary>Reconciled and closed: no imports, categorizing or moves until it is reopened.</summary>
    Closed,
}

/// <summary>What is recorded on one account-period stream, as the balance chain needs it.</summary>
/// <param name="OpeningCents">The opening balance the user entered for this month, if any.</param>
/// <param name="ActivityCents">The sum of the month's statement rows.</param>
public sealed record PeriodFacts(
    string Period,
    long? OpeningCents,
    long ActivityCents,
    long? StatementEndingCents,
    bool Reconciled,
    bool Closed);

/// <summary>A month's cash balance worked out along the account's chain of months.</summary>
/// <param name="OpeningCents">Entered for this month, or else the previous month's closing. Null when neither is known.</param>
/// <param name="ClosingCents">Opening plus the month's rows: the cash balance at the end of the month.</param>
/// <param name="DifferenceCents">The statement's ending balance less the closing balance. Zero when it reconciles.</param>
public sealed record PeriodBalance(
    string Period,
    long? OpeningCents,
    bool OpeningEntered,
    long ActivityCents,
    long? ClosingCents,
    long? StatementEndingCents,
    long? DifferenceCents,
    PeriodStatus Status);

public static class PeriodBalances
{
    /// <summary>$100 million: any balance bigger is a typo.</summary>
    public const long MaxBalanceCents = 100_000_000_00;
    public const int MaxReasonLength = 200;

    /// <summary>
    /// Walks one account's months oldest first. Each month opens with the balance entered for it, or else where the
    /// month before closed; months with no stream had no rows, so the balance carries straight over them.
    /// </summary>
    public static List<PeriodBalance> Chain(IEnumerable<PeriodFacts> periods)
    {
        var result = new List<PeriodBalance>();
        long? carry = null;
        foreach (var p in periods.OrderBy(p => p.Period, StringComparer.Ordinal))
        {
            var opening = p.OpeningCents ?? carry;
            var closing = opening + p.ActivityCents;
            var difference = p.StatementEndingCents - closing;
            result.Add(new PeriodBalance(p.Period, opening, p.OpeningCents is not null, p.ActivityCents, closing,
                p.StatementEndingCents, difference, StatusOf(p, difference)));
            // With no opening known, the statement is the best word on where the month ended.
            carry = closing ?? p.StatementEndingCents;
        }
        return result;
    }

    /// <summary>The opening balance a month would have if none were entered for it: where the latest earlier month closed.</summary>
    public static long? CarriedInto(IEnumerable<PeriodFacts> periods, string period)
    {
        var before = periods.Where(p => string.CompareOrdinal(p.Period, period) < 0).ToList();
        if (before.Count == 0) return null;
        var last = Chain(before)[^1];
        return last.ClosingCents ?? last.StatementEndingCents;
    }

    private static PeriodStatus StatusOf(PeriodFacts p, long? difference)
    {
        if (p.Closed) return PeriodStatus.Closed;
        if (p.StatementEndingCents is null) return PeriodStatus.Open;
        // A month marked reconciled falls out of balance again if an earlier month changes under it.
        return p.Reconciled && difference == 0 ? PeriodStatus.Reconciled : PeriodStatus.OutOfBalance;
    }

    /// <summary>Why a balance can't be used, or null.</summary>
    public static string? BalanceProblem(long? cents, string what) =>
        cents is { } c && Math.Abs(c) > MaxBalanceCents ? $"That {what} is too big for an account balance." : null;

    /// <summary>Why a reopen reason can't be used, or null.</summary>
    public static string? ReasonProblem(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "Say why the month is being reopened.";
        return reason.Trim().Length > MaxReasonLength ? $"Keep the reason to {MaxReasonLength} characters." : null;
    }
}
