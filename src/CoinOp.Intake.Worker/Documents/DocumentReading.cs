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
    string? Note,
    double KindConfidence = 0)
{
    /// <summary>Nothing was read: the kind is not known and there are no fields.</summary>
    public static DocumentReading Nothing(string note) => new(IntakeDocumentKinds.Unknown, [], [], note);
}

/// <summary>
/// Reads the kind, fields and deadlines of a document (#48). The real one classifies the document, then reads it with that
/// type's schema through the Claude API (<see cref="ClaudeDocumentReader"/>); previews use <see cref="SampleDocumentReader"/>
/// and tests a fake.
/// </summary>
public interface IDocumentReader
{
    Task<DocumentReading> ReadAsync(DocumentFile file, IntakeRequested request, CancellationToken ct);
}

/// <summary>When no Claude API key is set up: every document comes back as Unknown with no fields. Nothing fails.</summary>
public sealed class NoKeyDocumentReader : IDocumentReader
{
    public const string Note = "Automatic reading is not set up (no Claude API key). Fill in the details by hand.";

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

    /// <summary>What the owner is told when a document turns out to look like a personal ID (#48).</summary>
    public const string LooksLikePersonalIdNote =
        "This looks like a personal ID, so nothing was read from it or kept. Enter its expiry date yourself.";

    /// <summary>
    /// The message for a file that was read (or that the reader could make nothing of). A document that looks like a personal
    /// ID keeps nothing: no fields, no deadlines, whatever the reader gave. A statement counts as read on its kind alone.
    /// </summary>
    public static IntakeCompleted ToMessage(IntakeRequested request, DocumentReading reading, DateTimeOffset completedAt)
    {
        var kind = ReceiptReadings.Clean(reading.DocumentKind, MaxKindLength) ?? IntakeDocumentKinds.Unknown;
        var kindConfidence = Confidence(reading.KindConfidence);
        if (string.Equals(kind, IntakeDocumentKinds.GovernmentId, StringComparison.OrdinalIgnoreCase))
            return Message(request, IntakeDocumentKinds.GovernmentId, [], [], IntakeOutcomes.LooksLikePersonalId, LooksLikePersonalIdNote,
                completedAt, kindConfidence);

        var fields = reading.Fields
            .Select(f => (Name: ReceiptReadings.Clean(f.Name, MaxFieldNameLength), f.Value, f.Confidence))
            .Select(f => (f.Name, Value: f.Name is null ? null : RawAmount(f.Name, f.Value) ?? ReceiptReadings.Clean(f.Value, MaxFieldValueLength), f.Confidence))
            .Where(f => f.Name is not null && f.Value is not null)
            .Take(MaxFields)
            .Select(f => new ExtractedField(f.Name!, f.Value!, Confidence(f.Confidence)))
            .ToList();
        var deadlines = reading.SuggestedDeadlines
            .Select(d => (Title: ReceiptReadings.Clean(d.Title, ReceiptReadings.MaxMerchantLength), d.DueOn, Reason: ReceiptReadings.Clean(d.Reason, MaxNoteLength), d.Kind))
            .Where(d => d.Title is not null)
            .Take(MaxDeadlines)
            .Select(d => new SuggestedDeadline(d.Title!, d.DueOn, d.Reason ?? "", DeadlineKind(d.Kind)))
            .ToList();
        var read = fields.Count > 0 || IntakeDocumentKinds.ClassifyOnly.Contains(kind);
        return Message(request, read ? kind : IntakeDocumentKinds.Unknown, read ? fields : [], read ? deadlines : [],
            read ? IntakeOutcomes.Read : IntakeOutcomes.NotRead,
            ReceiptReadings.Clean(reading.Note, MaxNoteLength) ?? (read ? null : "Nothing could be read from this document."),
            completedAt, read ? kindConfidence : 0);
    }

    /// <summary>
    /// What goes back on the results queue (#50), from the checked answer: for a document that was read,
    /// <see cref="DocumentClassified"/> and one <see cref="DeadlineSuggested"/> per suggested deadline; for anything else (not
    /// read, a run-out link, a personal ID or one that looks like it) only <see cref="IntakeCompleted"/>, with its outcome and
    /// note and never a field. One path each, so nothing read can travel on <see cref="IntakeCompleted"/>.
    /// </summary>
    public static IReadOnlyList<object> Outgoing(IntakeCompleted answer)
    {
        if (answer.Outcome != IntakeOutcomes.Read || answer.DocumentKind == IntakeDocumentKinds.GovernmentId)
            return [answer with { Fields = [], SuggestedDeadlines = [] }];

        var messages = new List<object>(answer.SuggestedDeadlines.Count + 1)
        {
            new DocumentClassified(answer.RequestId, answer.TenantId, answer.EntityId, answer.DocumentId, answer.DocumentKind,
                answer.KindConfidence, answer.Fields, answer.SuggestedDeadlines.Count, answer.CompletedAt, answer.Note),
        };
        messages.AddRange(answer.SuggestedDeadlines.Select((d, i) => new DeadlineSuggested(answer.RequestId, answer.TenantId,
            answer.EntityId, answer.DocumentId, i, answer.DocumentKind, d.Title, d.DueOn, d.Reason, d.Kind, answer.CompletedAt)));
        return messages;
    }

    /// <summary>The Levels kind a suggestion may have: Renewal or Task, anything else a Task.</summary>
    private static string DeadlineKind(string? kind) =>
        string.Equals(kind, IntakeDeadlineKinds.Renewal, StringComparison.OrdinalIgnoreCase) ? IntakeDeadlineKinds.Renewal : IntakeDeadlineKinds.Task;

    /// <summary>An amount field's value when it is a plain whole number of cents, which masking would spoil; else null.</summary>
    private static string? RawAmount(string name, string? value) =>
        IntakeFields.IsAmount(name) && value?.Trim() is { Length: > 0 } v && IntakeFields.MaskValue(name, v) == v ? v : null;

    /// <summary>The message when the file was not read at all: <paramref name="outcome"/> says why.</summary>
    public static IntakeCompleted NotRead(IntakeRequested request, string outcome, string note, DateTimeOffset completedAt) =>
        Message(request, IntakeDocumentKinds.Unknown, [], [], outcome, ReceiptReadings.Clean(note, MaxNoteLength), completedAt, 0);

    private static IntakeCompleted Message(IntakeRequested request, string kind, IReadOnlyList<ExtractedField> fields,
        IReadOnlyList<SuggestedDeadline> deadlines, string outcome, string? note, DateTimeOffset completedAt, double kindConfidence) =>
        new(request.RequestId, request.TenantId, request.EntityId, request.DocumentId, kind, fields, deadlines, completedAt, outcome, note,
            kindConfidence);

    private static double Confidence(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
}
