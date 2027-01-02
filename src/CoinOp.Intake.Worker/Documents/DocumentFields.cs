using System.Globalization;
using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Intake;

namespace CoinOp.Intake.Worker.Documents;

/// <summary>What kind of value a field holds, which decides its JSON type and how it is checked.</summary>
public enum FieldType
{
    /// <summary>A short line of text, such as a name.</summary>
    Text,
    /// <summary>A sentence or two, such as renewal terms.</summary>
    LongText,
    /// <summary>YYYY-MM-DD, any year from 2000 to 2100.</summary>
    Date,
    /// <summary>YYYY-MM-DD that has already happened (a receipt's date, a W-9's signature).</summary>
    PastDate,
    /// <summary>A whole number of cents, not negative.</summary>
    Cents,
    /// <summary>One of <see cref="FieldSpec.Choices"/>.</summary>
    Choice,
    /// <summary>A day of the month, 1 to 31.</summary>
    DayOfMonth,
    /// <summary>The last four digits of a tax ID, never more: the reader is never asked for the whole number.</summary>
    LastFour,
}

/// <summary>One field a document type's reader fills in. <see cref="Description"/> goes into the schema sent to the Claude API.</summary>
public sealed record FieldSpec(string Name, FieldType Type, string Description, IReadOnlyList<string>? Choices = null);

/// <summary>A value as a reader gave it, before it is checked: text, not masked yet.</summary>
public sealed record RawField(string Name, string? Value, double Confidence);

/// <summary>What a reader made of a document before it is checked: the kind it named, how sure it is, and the raw fields.</summary>
public sealed record DocumentExtraction(string Kind, double KindConfidence, IReadOnlyList<RawField> Fields, string? Note);

/// <summary>
/// The fields of each document type (#48) and the pure rules that check them and suggest deadlines. One list drives both the
/// schema sent to the Claude API and the checks, so the two cannot drift apart.
/// </summary>
public static class DocumentFields
{
    public static class Names
    {
        public const string ClientName = "clientName";
        public const string Title = "title";
        public const string StartDate = "startDate";
        public const string EndDate = "endDate";
        public const string RenewalTerms = "renewalTerms";
        public const string NoticeTerms = "noticeTerms";
        public const string NoticeDate = "noticeDate";
        public const string BillingKind = "billingKind";
        public const string AmountCents = "amountCents";
        public const string RetainerEvery = "retainerEvery";
        public const string DueDay = "dueDay";
        public const string HourlyRateCents = "hourlyRateCents";
        public const string InvoiceCadence = "invoiceCadence";

        public const string Name = "name";
        public const string BusinessName = "businessName";
        public const string TaxClassification = "taxClassification";
        public const string TinLastFour = "tinLastFour";
        public const string SignedDate = "signedDate";

        public const string Insurer = "insurer";
        public const string InsuredName = "insuredName";
        public const string PolicyType = "policyType";
        public const string EffectiveDate = "effectiveDate";
        public const string ExpiryDate = "expiryDate";

        public const string Issuer = "issuer";
        public const string InvoiceNumber = "invoiceNumber";
        public const string IssueDate = "issueDate";
        public const string DueDate = "dueDate";

        public const string Merchant = "merchant";
        public const string Date = "date";
        public const string TotalCents = "totalCents";
        public const string Currency = "currency";

        public const string PeriodStart = "periodStart";
        public const string PeriodEnd = "periodEnd";
        public const string ClosingBalanceCents = "closingBalanceCents";

        public const string DocumentDate = "documentDate";
    }

    /// <summary>The billing kinds of a contract in Worlds.</summary>
    public static readonly IReadOnlyList<string> BillingKinds = ["Retainer", "Hourly", "Milestone"];

    public static readonly IReadOnlyList<string> TaxClassifications =
        ["IndividualSoleProprietor", "CCorporation", "SCorporation", "Partnership", "TrustEstate", "LimitedLiabilityCompany", "Other"];

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<FieldSpec>> Specs = new Dictionary<string, IReadOnlyList<FieldSpec>>
    {
        [IntakeDocumentKinds.Contract] =
        [
            new(Names.ClientName, FieldType.Text, "The other party: the client or counterparty the contract is with, not the business it was written for."),
            new(Names.Title, FieldType.Text, "A short title for the contract, as printed if it has one (such as \"Consulting agreement\")."),
            new(Names.StartDate, FieldType.Date, "When the contract starts, YYYY-MM-DD."),
            new(Names.EndDate, FieldType.Date, "When the contract ends (or its current term ends), YYYY-MM-DD."),
            new(Names.RenewalTerms, FieldType.LongText, "How it renews, in one or two plain sentences (such as \"Renews yearly unless either side gives notice\")."),
            new(Names.NoticeTerms, FieldType.LongText, "The notice needed to end or not renew it, in one plain sentence (such as \"30 days' written notice\")."),
            new(Names.NoticeDate, FieldType.Date, "Only if the contract states a date: the last day to give notice, YYYY-MM-DD."),
            new(Names.BillingKind, FieldType.Choice, "How it bills, only where clear: Retainer (a fixed amount each month or quarter), Hourly (a rate per hour) or Milestone (named amounts on set dates).", BillingKinds),
            new(Names.AmountCents, FieldType.Cents, "Retainer only: the amount each period, in whole cents."),
            new(Names.RetainerEvery, FieldType.Choice, "Retainer only: Monthly or Quarterly.", ["Monthly", "Quarterly"]),
            new(Names.DueDay, FieldType.DayOfMonth, "Retainer only: the day of the month payment is due, 1 to 31."),
            new(Names.HourlyRateCents, FieldType.Cents, "Hourly only: the rate per hour, in whole cents."),
            new(Names.InvoiceCadence, FieldType.Choice, "Hourly only: invoiced Monthly or BiWeekly (every two weeks).", ["Monthly", "BiWeekly"]),
        ],
        [IntakeDocumentKinds.W9] =
        [
            new(Names.Name, FieldType.Text, "Line 1: the name, as printed."),
            new(Names.BusinessName, FieldType.Text, "Line 2: the business name or disregarded entity name, if any."),
            new(Names.TaxClassification, FieldType.Choice, "The federal tax classification box that is checked.", TaxClassifications),
            new(Names.TinLastFour, FieldType.LastFour, "Only the LAST FOUR digits of the taxpayer identification number (SSN or EIN). Never the whole number."),
            new(Names.SignedDate, FieldType.PastDate, "The date next to the signature, YYYY-MM-DD."),
        ],
        [IntakeDocumentKinds.CertificateOfInsurance] =
        [
            new(Names.Insurer, FieldType.Text, "The insurance company (insurer A if there are several)."),
            new(Names.InsuredName, FieldType.Text, "The insured business, as printed."),
            new(Names.PolicyType, FieldType.Text, "The type of coverage (such as \"General liability\")."),
            new(Names.EffectiveDate, FieldType.Date, "When the policy starts, YYYY-MM-DD."),
            new(Names.ExpiryDate, FieldType.Date, "When the policy expires, YYYY-MM-DD (the earliest if there are several)."),
        ],
        [IntakeDocumentKinds.Invoice] =
        [
            new(Names.Issuer, FieldType.Text, "Who sent the invoice, as printed (short, no address)."),
            new(Names.InvoiceNumber, FieldType.Text, "The invoice number, as printed."),
            new(Names.AmountCents, FieldType.Cents, "The total due, in whole cents (for example 1,250.00 becomes 125000)."),
            new(Names.IssueDate, FieldType.PastDate, "When it was issued, YYYY-MM-DD."),
            new(Names.DueDate, FieldType.Date, "When payment is due, YYYY-MM-DD."),
        ],
        // The same shape as the receipt reader's (#19).
        [IntakeDocumentKinds.Receipt] =
        [
            new(Names.Merchant, FieldType.Text, "The business that was paid, as printed (short, no address)."),
            new(Names.Date, FieldType.PastDate, "The purchase date, YYYY-MM-DD."),
            new(Names.TotalCents, FieldType.Cents, "The grand total paid, in whole cents."),
            new(Names.Currency, FieldType.Text, "The ISO 4217 code of the total, such as USD."),
        ],
        // The statement's summary only (Phase 4 Done line, #54): its rows are imported under Coins, never read here.
        [IntakeDocumentKinds.BankStatement] =
        [
            new(Names.Issuer, FieldType.Text, "The bank or card issuer, as printed (short, no address)."),
            new(Names.PeriodStart, FieldType.Date, "The first day of the statement period, YYYY-MM-DD."),
            new(Names.PeriodEnd, FieldType.PastDate, "The last day of the statement period (the statement date), YYYY-MM-DD."),
            new(Names.ClosingBalanceCents, FieldType.Cents, "The ending (closing or new) balance, in whole cents; null if it is below zero."),
        ],
        [IntakeDocumentKinds.GovernmentId] = [],
        [IntakeDocumentKinds.Other] =
        [
            new(Names.Title, FieldType.Text, "A short title for the document."),
            new(Names.DocumentDate, FieldType.Date, "The date the document was made or issued, YYYY-MM-DD."),
            new(Names.ExpiryDate, FieldType.Date, "When it expires or must be renewed, if it says, YYYY-MM-DD."),
        ],
    };

    public const int MaxTextLength = 120;
    public const int MaxLongTextLength = 300;
    /// <summary>Ten million dollars: more than any amount this app expects on one document.</summary>
    public const long MaxCents = 1_000_000_000;

    /// <summary>The fields of <paramref name="kind"/>; none for a kind that is not known.</summary>
    public static IReadOnlyList<FieldSpec> For(string kind) => Specs.GetValueOrDefault(kind) ?? [];

    /// <summary>
    /// Checks a reader's answer: only the kind's own fields, each value checked for its type, then the rules between fields
    /// (an end before a start is dropped), then the deadlines the fields suggest. Nothing is masked here:
    /// <see cref="DocumentReadings.ToMessage"/> does that.
    /// </summary>
    public static DocumentReading Check(DocumentExtraction extraction, DateOnly today)
    {
        var kind = IntakeDocumentKinds.Classified.FirstOrDefault(k => string.Equals(k, extraction.Kind?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? IntakeDocumentKinds.Unknown;
        var confidence = Confidence(extraction.KindConfidence);
        if (kind == IntakeDocumentKinds.GovernmentId)
            return new DocumentReading(kind, [], [], null, confidence);

        var raw = extraction.Fields
            .GroupBy(f => f.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var values = new Dictionary<string, (string Value, double Confidence)>(StringComparer.Ordinal);
        foreach (var spec in For(kind))
        {
            if (raw.TryGetValue(spec.Name, out var field) && CheckValue(spec, field.Value, today) is { } value)
                values[spec.Name] = (value, Confidence(field.Confidence));
        }

        var notes = new List<string>();
        if (extraction.Note is { Length: > 0 } note) notes.Add(note.Trim());
        Across(kind, values, notes);

        var fields = For(kind).Where(s => values.ContainsKey(s.Name))
            .Select(s => new ExtractedField(s.Name, values[s.Name].Value, values[s.Name].Confidence))
            .ToList();
        return new DocumentReading(kind, fields, Deadlines(kind, values, today), notes.Count == 0 ? null : string.Join(" ", notes), confidence);
    }

    /// <summary>The value in its one written form, or null when it is missing or cannot be right for its type.</summary>
    public static string? CheckValue(FieldSpec spec, string? value, DateOnly today)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        switch (spec.Type)
        {
            case FieldType.Text:
                return OneLine(text, MaxTextLength);
            case FieldType.LongText:
                return OneLine(text, MaxLongTextLength);
            case FieldType.Date:
            case FieldType.PastDate:
                if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return null;
                if (date.Year is < 2000 or > 2100) return null;
                // A day of slack for time zones.
                if (spec.Type == FieldType.PastDate && date > today.AddDays(1)) return null;
                return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            case FieldType.Cents:
                return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var cents) && cents <= MaxCents
                    ? cents.ToString(CultureInfo.InvariantCulture)
                    : null;
            case FieldType.Choice:
                return spec.Choices?.FirstOrDefault(c => string.Equals(c, text, StringComparison.OrdinalIgnoreCase));
            case FieldType.DayOfMonth:
                return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var day) && day is >= 1 and <= 31
                    ? day.ToString(CultureInfo.InvariantCulture)
                    : null;
            case FieldType.LastFour:
                // Whatever came back, only its last four digits are kept (and only if there are at least four).
                var digits = new string(text.Where(char.IsAsciiDigit).ToArray());
                return digits.Length >= 4 ? digits[^4..] : null;
            default:
                return null;
        }
    }

    /// <summary>The rules between fields: dates in order, and billing fields only for their kind.</summary>
    private static void Across(string kind, Dictionary<string, (string Value, double Confidence)> values, List<string> notes)
    {
        switch (kind)
        {
            case IntakeDocumentKinds.Contract:
                if (DropIfBefore(values, Names.EndDate, Names.StartDate))
                    notes.Add("The end date read was before the start date, so it was left out.");
                if (Day(values, Names.NoticeDate) is { } notice && Day(values, Names.EndDate) is { } end && notice > end)
                {
                    values.Remove(Names.NoticeDate);
                    notes.Add("The notice date read was after the end date, so it was left out.");
                }
                var billing = values.TryGetValue(Names.BillingKind, out var b) ? b.Value : null;
                if (billing != "Retainer")
                    foreach (var name in new[] { Names.AmountCents, Names.RetainerEvery, Names.DueDay }) values.Remove(name);
                if (billing != "Hourly")
                    foreach (var name in new[] { Names.HourlyRateCents, Names.InvoiceCadence }) values.Remove(name);
                break;
            case IntakeDocumentKinds.CertificateOfInsurance:
                if (DropIfBefore(values, Names.ExpiryDate, Names.EffectiveDate))
                    notes.Add("The expiry date read was before the effective date, so it was left out.");
                break;
            case IntakeDocumentKinds.BankStatement:
                if (DropIfBefore(values, Names.PeriodEnd, Names.PeriodStart))
                    notes.Add("The period's end read was before its start, so it was left out.");
                break;
            case IntakeDocumentKinds.Invoice:
                if (DropIfBefore(values, Names.DueDate, Names.IssueDate))
                    notes.Add("The due date read was before the issue date, so it was left out.");
                break;
            case IntakeDocumentKinds.Receipt:
                if (values.TryGetValue(Names.Currency, out var currency))
                {
                    var code = currency.Value.ToUpperInvariant();
                    if (code is { Length: 3 } && code.All(char.IsAsciiLetterUpper)) values[Names.Currency] = (code, currency.Confidence);
                    else values.Remove(Names.Currency);
                }
                break;
        }
    }

    private static bool DropIfBefore(Dictionary<string, (string Value, double Confidence)> values, string later, string earlier)
    {
        if (Day(values, later) is { } l && Day(values, earlier) is { } e && l < e)
        {
            values.Remove(later);
            return true;
        }
        return false;
    }

    /// <summary>
    /// The deadlines the fields suggest, only those from today on, each with the Levels kind it would be. Suggestions only:
    /// nothing is created from them in Levels until the owner picks them in the review queue (#50).
    /// </summary>
    public static IReadOnlyList<SuggestedDeadline> Deadlines(string kind, IReadOnlyDictionary<string, (string Value, double Confidence)> values, DateOnly today)
    {
        var deadlines = new List<SuggestedDeadline>();
        void Add(string title, DateOnly? on, string reason, string deadlineKind)
        {
            if (on is { } day && day >= today) deadlines.Add(new SuggestedDeadline(title, day, reason, deadlineKind));
        }
        string? Text(string name) => values.TryGetValue(name, out var v) ? v.Value : null;

        switch (kind)
        {
            case IntakeDocumentKinds.Contract:
                var contract = Text(Names.Title) ?? Text(Names.ClientName) ?? "contract";
                Add($"Give notice: {contract}", Day(values, Names.NoticeDate), "The last day to give notice, as the contract states it.", IntakeDeadlineKinds.Renewal);
                Add($"Contract ends: {contract}", Day(values, Names.EndDate),
                    Text(Names.RenewalTerms) is { } renewal ? $"The contract's end date. {renewal}" : "The contract's end date: renew it or wrap up.",
                    IntakeDeadlineKinds.Renewal);
                break;
            case IntakeDocumentKinds.CertificateOfInsurance:
                Add($"Certificate of insurance expires: {Text(Names.Insurer) ?? Text(Names.PolicyType) ?? "policy"}",
                    Day(values, Names.ExpiryDate), "Ask for a new certificate before this day.", IntakeDeadlineKinds.Renewal);
                break;
            case IntakeDocumentKinds.W9:
                // A yearly check that it is still current, a year after it was signed (today, if that year is already over).
                if (Day(values, Names.SignedDate) is { } signed)
                {
                    var next = signed.AddYears(1);
                    Add($"Check the W-9 is current: {Text(Names.BusinessName) ?? Text(Names.Name) ?? "W-9"}", next < today ? today : next,
                        "A yearly check that the details on file have not changed.", IntakeDeadlineKinds.Task);
                }
                break;
            case IntakeDocumentKinds.Invoice:
                Add($"Invoice due: {Text(Names.Issuer) ?? "invoice"}" + (Text(Names.InvoiceNumber) is { } number ? $" {number}" : ""),
                    Day(values, Names.DueDate), "The due date on the invoice.", IntakeDeadlineKinds.Task);
                break;
            case IntakeDocumentKinds.Other:
                Add($"Expires: {Text(Names.Title) ?? "document"}", Day(values, Names.ExpiryDate), "The expiry date on the document.", IntakeDeadlineKinds.Renewal);
                break;
        }
        return deadlines.OrderBy(d => d.DueOn).ToList();
    }

    private static DateOnly? Day(IReadOnlyDictionary<string, (string Value, double Confidence)> values, string name) =>
        values.TryGetValue(name, out var v) && DateOnly.TryParseExact(v.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : null;

    private static string? OneLine(string text, int max)
    {
        // Masked before it is cut, so a cut can never leave more of a number showing (ToMessage masks it again, which changes nothing).
        var line = AccountNumbers.Mask(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))!;
        return line.Length == 0 ? null : line.Length <= max ? line : line[..max].TrimEnd();
    }

    private static double Confidence(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
}
