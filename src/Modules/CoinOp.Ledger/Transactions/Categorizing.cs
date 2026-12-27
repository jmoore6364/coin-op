using System.Security.Cryptography;
using System.Text;
using CoinOp.SharedKernel.Tenancy;

namespace CoinOp.Ledger.Transactions;

/// <summary>One category's share of a transaction. A whole transaction is one line; a split is several.</summary>
public sealed record CategoryLine(string Category, long AmountCents);

/// <summary>The category set a new entity starts with. Editable per entity.</summary>
public static class DefaultCategories
{
    public static readonly IReadOnlyList<string> Business =
        ["Income", "Software", "Contractors", "Travel", "Meals", "Office", "Fees", "Taxes"];

    public static readonly IReadOnlyList<string> Personal =
        ["Income", "Groceries", "Dining", "Housing", "Utilities", "Transport", "Health", "Entertainment", "Shopping"];

    public static IReadOnlyList<string> For(EntityKind kind) => kind == EntityKind.Personal ? Personal : Business;
}

public static class CategoryRules
{
    public const int MaxCategories = 60;
    public const int MaxNameLength = 40;
    public const int MaxSplitLines = 20;

    /// <summary>Trims names; errors for blanks, long names, duplicates (ignoring case) and too many.</summary>
    public static (List<string> Names, Dictionary<string, string[]> Errors) CleanSet(IEnumerable<string>? names)
    {
        var errors = new Dictionary<string, string[]>();
        var cleaned = (names ?? []).Select(n => (n ?? "").Trim()).ToList();
        if (cleaned.Count == 0) errors["categories"] = ["Keep at least one category."];
        else if (cleaned.Count > MaxCategories) errors["categories"] = [$"Keep {MaxCategories} categories or fewer."];
        else if (cleaned.Any(n => n.Length == 0)) errors["categories"] = ["A category needs a name."];
        else if (cleaned.FirstOrDefault(n => n.Length > MaxNameLength) is { } longName)
            errors["categories"] = [$"\"{longName[..20]}…\" is too long: {MaxNameLength} characters at most."];
        else if (cleaned.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } dup)
            errors["categories"] = [$"\"{dup.Key}\" is listed twice."];
        return (cleaned, errors);
    }

    /// <summary>
    /// Checks the lines for a transaction of <paramref name="amountCents"/> against the entity's categories.
    /// No lines clears the category. Several lines are a split: each the same sign as the total, and their cents
    /// add up to the total exactly. Category names come back spelled as in the set.
    /// </summary>
    public static (List<CategoryLine> Lines, Dictionary<string, string[]> Errors) CleanLines(
        long amountCents, IReadOnlyList<CategoryLine>? lines, IReadOnlyList<string> categories)
    {
        var errors = new Dictionary<string, string[]>();
        var input = lines ?? [];
        if (input.Count > MaxSplitLines)
        {
            errors["lines"] = [$"Split into {MaxSplitLines} lines or fewer."];
            return ([], errors);
        }

        var cleaned = new List<CategoryLine>();
        foreach (var line in input)
        {
            var name = (line.Category ?? "").Trim();
            var match = categories.FirstOrDefault(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                errors["lines"] = [name.Length == 0 ? "Pick a category for every line." : $"\"{name}\" is not one of this player's categories."];
                return ([], errors);
            }
            cleaned.Add(new CategoryLine(match, line.AmountCents));
        }

        if (cleaned.GroupBy(l => l.Category).FirstOrDefault(g => g.Count() > 1) is { } dup)
            errors["lines"] = [$"\"{dup.Key}\" is used on more than one line. Put it on one line."];
        else if (cleaned.Count > 1 && cleaned.Any(l => l.AmountCents == 0 || Math.Sign(l.AmountCents) != Math.Sign(amountCents)))
            errors["lines"] = [amountCents == 0 ? "A zero amount cannot be split." : "Every split line needs an amount with the same sign as the transaction."];
        else if (cleaned.Count > 0 && cleaned.Sum(l => l.AmountCents) != amountCents)
            errors["lines"] = [$"The lines add up to {Cents(cleaned.Sum(l => l.AmountCents))}, not {Cents(amountCents)}."];

        return errors.Count > 0 ? ([], errors) : (cleaned, errors);
    }

    private static string Cents(long cents) => (cents / 100m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>Per-category sums for one entity, account and month. The empty key is "uncategorized".</summary>
public static class CategoryTotals
{
    public const string Uncategorized = "";

    /// <summary>The lines a transaction counts under: its own, or the whole amount as uncategorized.</summary>
    public static IEnumerable<CategoryLine> Effective(long amountCents, IReadOnlyList<CategoryLine> lines) =>
        lines.Count > 0 ? lines : [new CategoryLine(Uncategorized, amountCents)];

    /// <summary>Adds (sign 1) or takes away (sign -1) lines. A category with nothing left drops out.</summary>
    public static void Apply(Dictionary<string, long> cents, Dictionary<string, int> counts, IEnumerable<CategoryLine> lines, int sign) =>
        Apply(cents, counts, null, null, lines, sign);

    /// <summary>
    /// As above, also keeping money in and money out apart per category, so a refund never hides a charge.
    /// A line counts as in when its amount is positive, out when negative.
    /// </summary>
    public static void Apply(Dictionary<string, long> cents, Dictionary<string, int> counts,
        Dictionary<string, long>? inCents, Dictionary<string, long>? outCents, IEnumerable<CategoryLine> lines, int sign)
    {
        foreach (var line in lines)
        {
            cents[line.Category] = cents.GetValueOrDefault(line.Category) + sign * line.AmountCents;
            counts[line.Category] = counts.GetValueOrDefault(line.Category) + sign;
            var side = line.AmountCents >= 0 ? inCents : outCents;
            if (side is not null && line.AmountCents != 0)
                side[line.Category] = side.GetValueOrDefault(line.Category) + sign * line.AmountCents;
            if (counts[line.Category] <= 0 && cents[line.Category] == 0
                && inCents?.GetValueOrDefault(line.Category) is null or 0
                && outCents?.GetValueOrDefault(line.Category) is null or 0)
            {
                cents.Remove(line.Category);
                counts.Remove(line.Category);
                inCents?.Remove(line.Category);
                outCents?.Remove(line.Category);
            }
        }
    }
}

public static class TransactionIds
{
    /// <summary>A statement row's transaction id: the same row on the same account always gets the same id.</summary>
    public static Guid For(Guid accountId, string rowHash)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"coinop:ledger:transaction:{accountId:N}:{rowHash}"));
        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80); // version 8: name-based, custom hash
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(bytes, bigEndian: true);
    }
}
