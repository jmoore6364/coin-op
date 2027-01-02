using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using CoinOp.Contracts.Intake;
using static CoinOp.Intake.Worker.Documents.DocumentFields;

namespace CoinOp.Intake.Worker.Documents;

/// <summary>
/// For previews and the Playwright tests (CoinOp:DocumentIntake:Reader = Sample): made-up fields, never a call to any outside
/// service. The kind comes from the file name ("contract", "w9", "coi", "invoice", "receipt", "statement", "passport" ...),
/// else from a marker line in the file ("COINOP-KIND: Contract"), else from the type it was filed as, else Other. A name
/// containing "unreadable" reads nothing, to show that path too. A name containing "outage" acts out the Claude API being
/// down (#52): the first request for that document fails on every try, so it is dead-lettered and shown as "Couldn't read";
/// Read again (a new request) then reads it as usual. A line "COINOP-TITLE: ..." gives an Other document's title,
/// as if it were read from the page (the e2e tests use it to show that numbers read are masked, #49). Dates are counted from
/// today, so they always lie ahead. The answer goes through the same checks and masking as the real reader's.
/// </summary>
public sealed class SampleDocumentReader(TimeProvider clock) : IDocumentReader
{
    public const string OutageWord = "outage";

    /// <summary>The first request seen for each "outage" document: that one fails, any later one is read.</summary>
    private readonly ConcurrentDictionary<Guid, Guid> _outages = new();

    public const string Marker = "COINOP-KIND:";
    public const string TitleMarker = "COINOP-TITLE:";

    private static readonly char[] NonWord = [.. " -_.,()[]".ToCharArray()];

    private static readonly (string Word, string Kind)[] NameWords =
    [
        ("passport", IntakeDocumentKinds.GovernmentId),
        ("drivers", IntakeDocumentKinds.GovernmentId),
        ("id-card", IntakeDocumentKinds.GovernmentId),
        ("contract", IntakeDocumentKinds.Contract),
        ("agreement", IntakeDocumentKinds.Contract),
        ("w9", IntakeDocumentKinds.W9),
        ("w-9", IntakeDocumentKinds.W9),
        ("coi", IntakeDocumentKinds.CertificateOfInsurance),
        ("insurance", IntakeDocumentKinds.CertificateOfInsurance),
        ("invoice", IntakeDocumentKinds.Invoice),
        ("receipt", IntakeDocumentKinds.Receipt),
        ("statement", IntakeDocumentKinds.BankStatement),
    ];

    public Task<DocumentReading> ReadAsync(DocumentFile file, IntakeRequested request, CancellationToken ct)
    {
        if (file.FileName.Contains(OutageWord, StringComparison.OrdinalIgnoreCase)
            && _outages.GetOrAdd(request.DocumentId, request.RequestId) == request.RequestId)
            throw new IntakeUnavailableException(IntakeFailures.ClaudeUnavailable, "SampleOutage");

        if (file.FileName.Contains("unreadable", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(DocumentReading.Nothing("The sample reader could not read this one."));

        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var kind = KindOf(file, request.DeclaredType);
        return Task.FromResult(Check(Sample(kind, today, TitleOf(file)), today));
    }

    /// <summary>The kind the sample reader gives a file.</summary>
    public static string KindOf(DocumentFile file, string? declaredType)
    {
        // Whole words of the name only, so "coi" is not found in "coinop". A word with a dash is looked for as it is.
        var name = file.FileName.ToLowerInvariant();
        var words = name.Split(NonWord, StringSplitOptions.RemoveEmptyEntries);
        foreach (var (word, kind) in NameWords)
        {
            if (word.Contains('-') ? name.Contains(word, StringComparison.Ordinal)
                : words.Any(w => w == word || (word.Length >= 6 && w.StartsWith(word, StringComparison.Ordinal))))
                return kind;
        }

        var text = Encoding.ASCII.GetString(file.Content, 0, Math.Min(file.Content.Length, 4096));
        var at = text.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
        if (at >= 0)
        {
            var named = new string(text[(at + Marker.Length)..].TrimStart().TakeWhile(char.IsAsciiLetterOrDigit).ToArray());
            if (IntakeDocumentKinds.Classified.FirstOrDefault(k => string.Equals(k, named, StringComparison.OrdinalIgnoreCase)) is { } marked)
                return marked;
        }

        return declaredType switch
        {
            "Contract" or "Agreement" => IntakeDocumentKinds.Contract,
            "W9" => IntakeDocumentKinds.W9,
            "CertificateOfInsurance" => IntakeDocumentKinds.CertificateOfInsurance,
            _ => IntakeDocumentKinds.Other,
        };
    }

    /// <summary>The text of a "COINOP-TITLE:" line in the file, or null. Not masked here: the checks mask it like any value read.</summary>
    public static string? TitleOf(DocumentFile file)
    {
        var text = Encoding.ASCII.GetString(file.Content, 0, Math.Min(file.Content.Length, 4096));
        var at = text.IndexOf(TitleMarker, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var line = new string(text[(at + TitleMarker.Length)..].TakeWhile(c => c is not ('\r' or '\n')).ToArray()).Trim();
        return line.Length == 0 ? null : line;
    }

    private static DocumentExtraction Sample(string kind, DateOnly today, string? title = null)
    {
        static string D(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        static RawField F(string name, string value, double confidence = 0.9) => new(name, value, confidence);

        var end = today.AddMonths(11);
        IReadOnlyList<RawField> fields = kind switch
        {
            IntakeDocumentKinds.Contract =>
            [
                F(Names.ClientName, "Sample Client", 0.95),
                F(Names.Title, "Sample consulting agreement"),
                F(Names.StartDate, D(today.AddMonths(-1))),
                F(Names.EndDate, D(end)),
                F(Names.RenewalTerms, "Renews for another year unless either side gives notice.", 0.7),
                F(Names.NoticeTerms, "30 days' written notice before the end date.", 0.7),
                F(Names.NoticeDate, D(end.AddDays(-30)), 0.6),
                F(Names.BillingKind, "Retainer", 0.85),
                F(Names.AmountCents, "250000", 0.85),
                F(Names.RetainerEvery, "Monthly", 0.85),
                F(Names.DueDay, "1", 0.8),
            ],
            IntakeDocumentKinds.W9 =>
            [
                F(Names.Name, "Owner"),
                F(Names.BusinessName, "Acme LLC"),
                F(Names.TaxClassification, "LimitedLiabilityCompany", 0.8),
                // Made up; only its last four digits are kept.
                F(Names.TinLastFour, "00-0001234", 0.9),
                F(Names.SignedDate, D(today.AddDays(-10)), 0.8),
            ],
            IntakeDocumentKinds.CertificateOfInsurance =>
            [
                F(Names.Insurer, "Sample Insurance Co"),
                F(Names.InsuredName, "Acme LLC"),
                F(Names.PolicyType, "General liability", 0.8),
                F(Names.EffectiveDate, D(today.AddMonths(-1))),
                F(Names.ExpiryDate, D(end)),
            ],
            IntakeDocumentKinds.Invoice =>
            [
                F(Names.Issuer, "Sample Vendor"),
                F(Names.InvoiceNumber, "INV-1042", 0.8),
                F(Names.AmountCents, "125000"),
                F(Names.IssueDate, D(today.AddDays(-5))),
                F(Names.DueDate, D(today.AddDays(25))),
            ],
            IntakeDocumentKinds.Receipt =>
            [
                F(Names.Merchant, "Sample Coffee Co"),
                F(Names.Date, D(today)),
                F(Names.TotalCents, "1250"),
                F(Names.Currency, "USD"),
            ],
            // Last month, as a statement would be.
            IntakeDocumentKinds.BankStatement =>
            [
                F(Names.Issuer, "Sample Bank"),
                F(Names.PeriodStart, D(new DateOnly(today.Year, today.Month, 1).AddMonths(-1))),
                F(Names.PeriodEnd, D(new DateOnly(today.Year, today.Month, 1).AddDays(-1))),
                F(Names.ClosingBalanceCents, "883125", 0.85),
            ],
            IntakeDocumentKinds.Other => [F(Names.Title, title ?? "Sample document", 0.6), F(Names.DocumentDate, D(today), 0.6)],
            _ => [],
        };
        var note = kind == IntakeDocumentKinds.BankStatement ? ClaudeDocumentReader.StatementNote : null;
        return new DocumentExtraction(kind, 0.9, fields, note);
    }
}
