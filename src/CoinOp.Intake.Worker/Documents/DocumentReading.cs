using CoinOp.Contracts.Intake;
using CoinOp.Intake.Worker.Receipts;

namespace CoinOp.Intake.Worker.Documents;

/// <summary>
/// What a reader made of one document, before it is checked: nothing is masked yet. <see cref="DocumentReadings.ToMessage"/>
/// checks and masks it.
/// </summary>
public sealed record DocumentReading(
    string DocumentKind,
    IReadOnlyList<ExtractedField> Fields,
    IReadOnlyList<SuggestedDeadline> SuggestedDeadlines,
    string? Note)
{
    /// <summary>Nothing was read: the kind is not known and there are no fields.</summary>
    public static DocumentReading Nothing(string note) => new(IntakeDocumentKinds.Unknown, [], [], note);
}

/// <summary>Reads the kind, fields and deadlines of a document. Real extraction comes with #48; tests use a fake.</summary>
public interface IDocumentReader
{
    Task<DocumentReading> ReadAsync(DocumentFile file, IntakeRequested request, CancellationToken ct);
}

/// <summary>Until a reader is set up (#48): every document comes back as Unknown with no fields. Nothing fails.</summary>
public sealed class NoDocumentReader : IDocumentReader
{
    public const string Note = "Automatic reading of documents is not set up yet.";

    public Task<DocumentReading> ReadAsync(DocumentFile file, IntakeRequested request, CancellationToken ct) =>
        Task.FromResult(DocumentReading.Nothing(Note));
}

/// <summary>The pure rules between a reader and the message sent back: check every value, mask every text.</summary>
public static class DocumentReadings
{
    public const int MaxKindLength = 60;
    public const int MaxFieldNameLength = 60;
    public const int MaxFieldValueLength = 300;
    public const int MaxFields = 50;
    public const int MaxDeadlines = 20;
    public const int MaxNoteLength = 300;

    /// <summary>The message for a file that was read (or that the reader could make nothing of).</summary>
    public static IntakeCompleted ToMessage(IntakeRequested request, DocumentReading reading, DateTimeOffset completedAt)
    {
        var fields = reading.Fields
            .Select(f => (Name: ReceiptReadings.Clean(f.Name, MaxFieldNameLength), Value: ReceiptReadings.Clean(f.Value, MaxFieldValueLength), f.Confidence))
            .Where(f => f.Name is not null && f.Value is not null)
            .Take(MaxFields)
            .Select(f => new ExtractedField(f.Name!, f.Value!, Confidence(f.Confidence)))
            .ToList();
        var deadlines = reading.SuggestedDeadlines
            .Select(d => (Title: ReceiptReadings.Clean(d.Title, ReceiptReadings.MaxMerchantLength), d.DueOn, Reason: ReceiptReadings.Clean(d.Reason, MaxNoteLength)))
            .Where(d => d.Title is not null)
            .Take(MaxDeadlines)
            .Select(d => new SuggestedDeadline(d.Title!, d.DueOn, d.Reason ?? ""))
            .ToList();
        var kind = ReceiptReadings.Clean(reading.DocumentKind, MaxKindLength) ?? IntakeDocumentKinds.Unknown;
        var read = fields.Count > 0;
        return Message(request, read ? kind : IntakeDocumentKinds.Unknown, read ? fields : [], read ? deadlines : [],
            read ? IntakeOutcomes.Read : IntakeOutcomes.NotRead,
            ReceiptReadings.Clean(reading.Note, MaxNoteLength) ?? (read ? null : "Nothing could be read from this document."),
            completedAt);
    }

    /// <summary>The message when the file was not read at all: <paramref name="outcome"/> says why.</summary>
    public static IntakeCompleted NotRead(IntakeRequested request, string outcome, string note, DateTimeOffset completedAt) =>
        Message(request, IntakeDocumentKinds.Unknown, [], [], outcome, ReceiptReadings.Clean(note, MaxNoteLength), completedAt);

    private static IntakeCompleted Message(IntakeRequested request, string kind, IReadOnlyList<ExtractedField> fields,
        IReadOnlyList<SuggestedDeadline> deadlines, string outcome, string? note, DateTimeOffset completedAt) =>
        new(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, kind, fields, deadlines, completedAt, outcome, note);

    private static double Confidence(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
}
