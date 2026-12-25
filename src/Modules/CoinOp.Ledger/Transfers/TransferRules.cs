using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace CoinOp.Ledger.Transfers;

/// <summary>The only ways money crosses between a business and Personal.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransferKind>))]
public enum TransferKind
{
    /// <summary>Personal puts money into the business.</summary>
    OwnerContribution,
    /// <summary>The business pays money out to its owner.</summary>
    OwnerDistribution,
    /// <summary>The business owes Personal for a business cost Personal paid.</summary>
    Reimbursement,
    /// <summary>The business owes Personal for business miles driven: miles times the rate per mile.</summary>
    Mileage,
}

[JsonConverter(typeof(JsonStringEnumConverter<TransferStatus>))]
public enum TransferStatus
{
    /// <summary>Contributions and distributions: done when recorded.</summary>
    Posted,
    /// <summary>A reimbursement or mileage the business still has to pay.</summary>
    Owed,
    Paid,
}

/// <summary>A mileage rate in whole cents per mile, applying from a day on until the next rate.</summary>
public sealed record MileageRate(DateOnly From, long CentsPerMile);

public static class TransferRules
{
    public const long MaxAmountCents = 100_000_000_00; // $100 million: anything bigger is a typo.
    public const decimal MaxMiles = 10_000m;
    public const int MaxMemoLength = 120;
    public const long MaxCentsPerMile = 1_000;
    public const int MaxRates = 50;

    /// <summary>
    /// A placeholder to start from, not an official figure: the user should confirm the current IRS standard
    /// mileage rate and change it.
    /// </summary>
    public static readonly MileageRate PlaceholderRate = new(new DateOnly(2000, 1, 1), 70);

    /// <summary>
    /// What each side's books get, in cents: positive is money in for that entity. The two sides always cancel out:
    /// a transfer moves money, it never makes any.
    /// </summary>
    public static (long Business, long Personal) Sides(TransferKind kind, long amountCents) => kind switch
    {
        TransferKind.OwnerContribution => (amountCents, -amountCents),
        _ => (-amountCents, amountCents),
    };

    /// <summary>The category the transfer counts under, on both sides.</summary>
    public static string Category(TransferKind kind) => kind switch
    {
        TransferKind.OwnerContribution => "Owner contribution",
        TransferKind.OwnerDistribution => "Owner distribution",
        TransferKind.Reimbursement => "Reimbursement",
        TransferKind.Mileage => "Mileage",
        _ => kind.ToString(),
    };

    /// <summary>Reimbursements and mileage are owed until the business pays them.</summary>
    public static TransferStatus StartingStatus(TransferKind kind) =>
        kind is TransferKind.Reimbursement or TransferKind.Mileage ? TransferStatus.Owed : TransferStatus.Posted;

    /// <summary>Miles times cents per mile, rounded to the cent (half away from zero).</summary>
    public static long MileageCents(decimal miles, long centsPerMile) =>
        (long)Math.Round(miles * centsPerMile, MidpointRounding.AwayFromZero);

    /// <summary>The rate that applies on a day: the latest one starting on or before it. Null before the first.</summary>
    public static MileageRate? RateOn(IReadOnlyList<MileageRate> rates, DateOnly day) =>
        rates.Where(r => r.From <= day).OrderByDescending(r => r.From).FirstOrDefault();

    /// <summary>Error for miles that can't be claimed, or null. Up to one decimal place, like an odometer.</summary>
    public static string? MilesProblem(decimal? miles)
    {
        if (miles is not { } m || m <= 0) return "Enter the miles driven.";
        if (m > MaxMiles) return $"Enter {MaxMiles:0} miles or fewer for one trip.";
        if (m * 10 != decimal.Truncate(m * 10)) return "Enter miles to one decimal place at most.";
        return null;
    }

    /// <summary>Sorted rates, one per start day; errors for bad rates or none.</summary>
    public static (List<MileageRate> Rates, Dictionary<string, string[]> Errors) CleanRates(IReadOnlyList<MileageRate>? rates)
    {
        var errors = new Dictionary<string, string[]>();
        var list = (rates ?? []).OrderBy(r => r.From).ToList();
        if (list.Count == 0) errors["rates"] = ["Keep at least one mileage rate."];
        else if (list.Count > MaxRates) errors["rates"] = [$"Keep {MaxRates} rates or fewer."];
        else if (list.Any(r => r.CentsPerMile <= 0 || r.CentsPerMile > MaxCentsPerMile))
            errors["rates"] = [$"A rate is whole cents per mile, from 1 to {MaxCentsPerMile}."];
        else if (list.GroupBy(r => r.From).FirstOrDefault(g => g.Count() > 1) is { } dup)
            errors["rates"] = [$"Two rates start on {dup.Key:yyyy-MM-dd}. Keep one."];
        return errors.Count > 0 ? ([], errors) : (list, errors);
    }

    /// <summary>The reimbursement for a business charge on a personal card: one per transaction, always the same id.</summary>
    public static Guid ReimbursementIdFor(Guid transactionId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"coinop:ledger:reimbursement:{transactionId:N}"));
        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80); // version 8: name-based, custom hash
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(bytes, bigEndian: true);
    }
}
