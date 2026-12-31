using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Ledger;
using Marten.Metadata;

namespace CoinOp.Clients;

// Worlds (#40): matching deposits to expected payments. The ledger publishes TransactionRecorded for every transaction it
// records; Clients keeps its own copy of each deposit (money in) and never reads the ledger. Suggestions are worked out when
// asked (PaymentMatching.Suggest), so they follow new contracts, terms and payer names. Nothing is matched until the owner
// confirms: then PaymentReceived goes on the contract's stream and out through the outbox.

/// <summary>A deposit (money in) the ledger recorded, as Clients keeps it. The id is the ledger's transaction id.</summary>
public sealed class Deposit : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    /// <summary>The entity it is under now (the ledger may move it to another).</summary>
    public Guid EntityId { get; set; }
    public Guid AccountId { get; set; }
    public DateOnly PostedOn { get; set; }
    /// <summary>Whole cents, more than zero.</summary>
    public long AmountCents { get; set; }
    /// <summary>As the statement describes it, long digit runs masked.</summary>
    public string Description { get; set; } = "";
    public DateTimeOffset RecordedAt { get; set; }
    /// <summary>Expected payments the owner said this deposit is not for: never suggested again.</summary>
    public List<Guid> Rejected { get; set; } = [];

    public static Deposit From(TransactionRecorded e) => new()
    {
        Id = e.TransactionId,
        EntityId = e.EntityId,
        AccountId = e.AccountId,
        PostedOn = e.PostedOn,
        AmountCents = e.AmountCents,
        Description = AccountNumbers.MaskFolded(e.Description) ?? "",
        RecordedAt = e.RecordedAt,
    };
}

/// <summary>A deposit confirmed against an expected payment. The id is the deposit's, so a deposit pays one payment at most.</summary>
public sealed class PaymentMatch : ITenanted
{
    public Guid Id { get; set; }
    public string? TenantId { get; set; }
    public Guid EntityId { get; set; }
    public Guid ClientId { get; set; }
    public Guid ContractId { get; set; }
    public Guid ExpectedPaymentId { get; set; }
    public long AmountCents { get; set; }
    public DateOnly ReceivedOn { get; set; }
    /// <summary>It pays only part: the rest is still expected.</summary>
    public bool Partial { get; set; }
    public DateTimeOffset MatchedAt { get; set; }
}

/// <summary>Why a deposit may be an expected payment, and how strongly (a higher score is likelier).</summary>
/// <param name="CloseToEstimate">The amount is near an hourly estimate, not exact: check it before confirming.</param>
/// <param name="DaysFromDue">Days the deposit posted after the due date (negative: before).</param>
/// <param name="CanBePartial">The deposit is less than what is still expected, so it can be confirmed as part of it.</param>
public sealed record MatchScore(int Score, List<string> Reasons, bool CloseToEstimate, int DaysFromDue, bool CanBePartial);

/// <summary>
/// Pure rules for suggesting which expected payment a deposit is. Only a deposit (money in) under the same entity as an
/// open expected payment (expected or overdue, not waived or received), posted from <see cref="DaysBefore"/> days before its
/// due date to <see cref="DaysAfter"/> days after, and not rejected for it. Then at least one of these must hold:
/// <list type="bullet">
/// <item>The amount is exactly what is still expected (<see cref="ExactAmount"/> points), or, for an hourly estimate,
/// within <see cref="EstimateTolerancePercent"/>% of it (<see cref="NearEstimate"/>, flagged).</item>
/// <item>One of the client's payer names is in the description, ignoring case and spacing (<see cref="PayerName"/>).</item>
/// <item>The payment's invoice number is in the description (<see cref="InvoiceNumber"/>, the strongest sign).</item>
/// </list>
/// The date adds points too: most on the due date, fewer further away. A deposit keeps its <see cref="MaxSuggestions"/> best.
/// Nothing is ever confirmed without the owner.
/// </summary>
public static class PaymentMatching
{
    public const int DaysBefore = 10;
    public const int DaysAfter = 30;
    public const int EstimateTolerancePercent = 10;
    public const int MaxSuggestions = 3;

    public const int ExactAmount = 50;
    public const int NearEstimate = 25;
    public const int PayerName = 30;
    public const int InvoiceNumber = 40;
    public const int OnTheDay = 20;
    public const int WithinThreeDays = 15;
    public const int InTheWindow = 5;

    /// <summary>The score of <paramref name="d"/> as <paramref name="p"/>, or null when it can't be that payment.</summary>
    /// <param name="client">The payment's client, for its payer names.</param>
    public static MatchScore? Score(Deposit d, ExpectedPayment p, Client? client)
    {
        if (d.AmountCents <= 0 || d.EntityId != p.EntityId || p.Status != ExpectedPaymentStatus.Expected) return null;
        if (d.Rejected.Contains(p.Id)) return null;
        var days = d.PostedOn.DayNumber - p.DueDate.DayNumber;
        if (days < -DaysBefore || days > DaysAfter) return null;
        var unknown = p.AmountUnknown;
        var remaining = p.RemainingCents;
        if (!unknown && remaining <= 0) return null;

        var score = 0;
        var reasons = new List<string>();
        var signal = false;
        var near = false;
        if (!unknown && d.AmountCents == remaining)
        {
            score += ExactAmount;
            reasons.Add(p.ReceivedCents > 0 ? "Exact amount still expected" : "Exact amount");
            signal = true;
        }
        else if (!unknown && p.IsEstimate && Math.Abs(d.AmountCents - remaining) * 100 <= remaining * EstimateTolerancePercent)
        {
            score += NearEstimate;
            reasons.Add($"Within {EstimateTolerancePercent}% of the estimate");
            signal = near = true;
        }

        var text = Normalize(d.Description);
        if (client is not null && client.PayerNames.FirstOrDefault(n => Normalize(n) is { Length: > 0 } name && text.Contains(name, StringComparison.Ordinal)) is { } payer)
        {
            score += PayerName;
            reasons.Add($"Payer name \"{payer}\" in the description");
            signal = true;
        }

        if (p.InvoiceNumber is { } invoice && FindsInvoice(text, invoice))
        {
            score += InvoiceNumber;
            reasons.Add($"Invoice {invoice} in the description");
            signal = true;
        }

        if (!signal) return null;

        if (days == 0)
        {
            score += OnTheDay;
            reasons.Add("On the due date");
        }
        else
        {
            score += Math.Abs(days) <= 3 ? WithinThreeDays : InTheWindow;
            var n = Math.Abs(days);
            reasons.Add($"{n} day{(n == 1 ? "" : "s")} {(days < 0 ? "before" : "after")} the due date");
        }

        return new MatchScore(score, reasons, near, days, unknown || d.AmountCents < remaining);
    }

    /// <summary>
    /// The best expected payments for each deposit, at most <see cref="MaxSuggestions"/>, highest score first (then the
    /// nearest due date). Deposits already matched are left out by the caller; so are those with no suggestion.
    /// </summary>
    public static List<(Deposit Deposit, List<(ExpectedPayment Payment, MatchScore Score)> Suggestions)> Suggest(
        IEnumerable<Deposit> deposits, IReadOnlyList<ExpectedPayment> open, IReadOnlyDictionary<Guid, Client> clients)
    {
        var list = new List<(Deposit, List<(ExpectedPayment, MatchScore)>)>();
        foreach (var d in deposits)
        {
            var best = open
                .Select(p => (Payment: p, Score: Score(d, p, clients.GetValueOrDefault(p.ClientId))))
                .Where(x => x.Score is not null)
                .Select(x => (x.Payment, Score: x.Score!))
                .OrderByDescending(x => x.Score.Score).ThenBy(x => Math.Abs(x.Score.DaysFromDue)).ThenBy(x => x.Payment.DueDate)
                .ThenBy(x => x.Payment.Id)
                .Take(MaxSuggestions)
                .ToList();
            if (best.Count > 0) list.Add((d, best));
        }
        return list;
    }

    /// <summary>Why the deposit can't be confirmed against the payment (409), or null.</summary>
    public static string? CannotMatch(Deposit d, ExpectedPayment p, bool depositTaken) =>
        depositTaken ? "That deposit is already matched to a payment. Unmatch it first."
        : ExpectedPaymentSchedule.CannotChange(p) is { } why ? why
        : d.AmountCents <= 0 ? "Only a deposit (money in) can pay an expected payment."
        : null;

    /// <summary>A partial match needs a deposit for less than what is still expected (when that is known).</summary>
    public static Dictionary<string, string[]> ValidateMatch(Deposit d, ExpectedPayment p, bool partial)
    {
        var errors = new Dictionary<string, string[]>();
        if (partial && !p.AmountUnknown && d.AmountCents >= p.RemainingCents)
            errors["partial"] = ["That deposit covers what is still expected, so it pays it in full."];
        return errors;
    }

    /// <summary>Upper case, runs of spaces as one: "Sample  client" and "SAMPLE CLIENT" read the same.</summary>
    public static string Normalize(string? text) =>
        string.Join(' ', (text ?? "").ToUpperInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// The invoice number is in the (normalized) description as written, or as the ledger masks it (a number with more than
    /// four digits keeps only its last four), so "INV 123456" still finds "INV ••••3456".
    /// </summary>
    private static bool FindsInvoice(string text, string invoice)
    {
        var plain = Normalize(invoice);
        if (plain.Length == 0) return false;
        if (text.Contains(plain, StringComparison.Ordinal)) return true;
        var masked = Normalize(AccountNumbers.MaskFolded(invoice));
        return masked != plain && masked.Length > 0 && text.Contains(masked, StringComparison.Ordinal);
    }
}

/// <param name="TransactionId">The ledger's transaction id of the deposit.</param>
/// <param name="Partial">It pays only part of the payment: the rest stays expected.</param>
public sealed record MatchPaymentRequest(Guid TransactionId, bool Partial = false);

/// <param name="TransactionId">The deposit.</param>
/// <param name="ExpectedPaymentId">The expected payment it is not for.</param>
public sealed record RejectSuggestionRequest(Guid TransactionId, Guid ExpectedPaymentId);

/// <summary>A deposit the ledger recorded under the entity. Amounts are whole cents, more than zero.</summary>
public sealed record DepositResponse(Guid TransactionId, Guid EntityId, Guid AccountId, DateOnly PostedOn, long AmountCents, string Description)
{
    public static DepositResponse From(Deposit d) => new(d.Id, d.EntityId, d.AccountId, d.PostedOn, d.AmountCents, d.Description);
}

/// <summary>A deposit confirmed against an expected payment.</summary>
public sealed record ReceivedDepositResponse(Guid TransactionId, long AmountCents, DateOnly ReceivedOn, string Description, bool Partial)
{
    public static ReceivedDepositResponse From(PaymentMatch m, Deposit? d) =>
        new(m.Id, m.AmountCents, m.ReceivedOn, d?.Description ?? "", m.Partial);
}

/// <summary>One expected payment a deposit may be, with why.</summary>
/// <param name="Score">Higher is likelier; see the reasons.</param>
/// <param name="CloseToEstimate">Near an hourly estimate, not the exact amount.</param>
/// <param name="CanBePartial">The deposit is less than what is still expected.</param>
public sealed record PaymentSuggestion(
    ExpectedPaymentResponse Payment,
    string ClientName,
    string ContractTitle,
    int Score,
    List<string> Reasons,
    bool CloseToEstimate,
    int DaysFromDue,
    bool CanBePartial);

/// <summary>A deposit not matched yet, with the expected payments it may be, best first.</summary>
public sealed record DepositSuggestions(DepositResponse Deposit, List<PaymentSuggestion> Suggestions);
