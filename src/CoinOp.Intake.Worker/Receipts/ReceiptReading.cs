using System.Globalization;
using CoinOp.Contracts.Documents;

namespace CoinOp.Intake.Worker.Receipts;

/// <summary>A receipt file the worker fetched through its read link.</summary>
public sealed record ReceiptFile(string FileName, string ContentType, byte[] Content);

/// <summary>
/// What a reader made of one receipt, before it is checked. Every field is as the reader gave it: <see cref="Date"/>
/// is text (YYYY-MM-DD) and nothing is masked yet. <see cref="ReceiptReadings.ToMessage"/> checks and masks it.
/// </summary>
public sealed record ReceiptReading(
    string? Merchant,
    string? Date,
    long? TotalCents,
    string? Currency,
    double Confidence,
    string? Note)
{
    /// <summary>Nothing could be read; the owner types the figures in.</summary>
    public static ReceiptReading Manual(string note) => new(null, null, null, null, 0, note);
}

/// <summary>Reads merchant, date and total from a receipt. The real one uses the Claude API; tests use a fake.</summary>
public interface IReceiptReader
{
    Task<ReceiptReading> ReadAsync(ReceiptFile file, CancellationToken ct);
}

/// <summary>The pure rules between a reader and the message sent back: check every figure, mask every text.</summary>
public static class ReceiptReadings
{
    public const int MaxMerchantLength = 120;
    public const int MaxNoteLength = 300;

    public static ReceiptRead ToMessage(ReceiptReceived receipt, ReceiptReading reading, DateTimeOffset readAt)
    {
        var merchant = Clean(reading.Merchant, MaxMerchantLength);
        var date = ParseDate(reading.Date, readAt);
        long? total = reading.TotalCents is >= 0 and <= 100_000_000_00 ? reading.TotalCents : null;
        var currency = ParseCurrency(reading.Currency);
        var confidence = double.IsFinite(reading.Confidence) ? Math.Clamp(reading.Confidence, 0, 1) : 0;
        var note = Clean(reading.Note, MaxNoteLength);

        var anything = merchant is not null || date is not null || total is not null;
        return new ReceiptRead(
            receipt.ReceiptId,
            receipt.TenantId,
            receipt.EntityId,
            anything ? ReceiptRead.Read : ReceiptRead.NeedsManualEntry,
            merchant,
            date,
            total,
            total is null ? null : currency ?? "USD",
            anything ? confidence : 0,
            note ?? (anything ? null : "Nothing could be read from this receipt."),
            readAt);
    }

    /// <summary>Trimmed, single line, at most <paramref name="max"/> characters, and masked (only last four digits of any number).</summary>
    public static string? Clean(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        // Mask before cutting, so a cut can never leave more of a number showing.
        var masked = AccountNumbers.Mask(line)!;
        return masked.Length <= max ? masked : masked[..max].TrimEnd();
    }

    /// <summary>A YYYY-MM-DD date that is not in the future (a day of slack for time zones) nor before 2000.</summary>
    public static DateOnly? ParseDate(string? text, DateTimeOffset readAt)
    {
        if (!DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return null;
        var latest = DateOnly.FromDateTime(readAt.UtcDateTime).AddDays(1);
        return date > latest || date.Year < 2000 ? null : date;
    }

    public static string? ParseCurrency(string? text)
    {
        var code = text?.Trim().ToUpperInvariant();
        return code is { Length: 3 } && code.All(char.IsAsciiLetterUpper) ? code : null;
    }
}
