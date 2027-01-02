using System.Text.Json;
using CoinOp.Contracts.Intake;

namespace CoinOp.Intake.Eval;

/// <summary>One made-up sample document: the lines printed on its page and what a good reader should make of it.</summary>
public sealed record SeedSample(string Name, string Kind, string DeclaredType, IReadOnlyList<string> Lines, IReadOnlyDictionary<string, object?> Fields);

/// <summary>
/// The made-up sample documents the evaluation set starts with (#51). Every name, number and date is invented: made-up
/// businesses (Acme LLC, Sample Client Inc.), masked tax IDs, no real data and nothing from business/. Each is written as a
/// text PDF with its expected.json into a folder of its own whose name starts with "sample-"; seeding again rewrites only
/// those folders, never documents you added yourself.
/// </summary>
public static class SampleSet
{
    public const string Prefix = "sample-";
    public const string MadeUp = "SAMPLE DOCUMENT - MADE UP FOR TESTING. NOT REAL.";

    private static object Contains(string text) => new Dictionary<string, string> { ["contains"] = text };
    private static object AnyOf(params string[] values) => new Dictionary<string, string[]> { ["anyOf"] = values };

    public static readonly IReadOnlyList<SeedSample> All =
    [
        new("sample-contract-retainer", IntakeDocumentKinds.Contract, "Contract",
        [
            "Consulting Services Agreement",
            MadeUp,
            "",
            "This Consulting Services Agreement is made between Acme LLC (\"Consultant\")",
            "and Sample Client Inc. (\"Client\").",
            "",
            "1. Term. This agreement starts on March 1, 2026 and ends on February 28, 2028.",
            "2. Renewal. It renews for one more year unless either party gives written notice.",
            "3. Notice. Either party must give 60 days' written notice before the end date to end",
            "   it or stop it renewing. The last day to give notice is December 30, 2027.",
            "4. Fees. Client pays Consultant a monthly retainer of $4,500.00, due on the 1st day",
            "   of each month.",
            "5. Services. Consultant provides bookkeeping process advice as Client requests it.",
            "",
            "Acme LLC                              Sample Client Inc.",
            "By: Owner                             By: Sample Signer",
            "Date: February 20, 2026               Date: February 21, 2026",
        ],
        new Dictionary<string, object?>
        {
            ["clientName"] = AnyOf("Sample Client Inc.", "Sample Client Inc", "Sample Client"),
            ["title"] = Contains("consulting"),
            ["startDate"] = "2026-03-01",
            ["endDate"] = "2028-02-28",
            ["noticeDate"] = "2027-12-30",
            ["noticeTerms"] = Contains("60 days"),
            ["billingKind"] = "Retainer",
            ["amountCents"] = 450000L,
            ["retainerEvery"] = "Monthly",
            ["dueDay"] = 1L,
            ["hourlyRateCents"] = null,
        }),

        new("sample-contract-hourly", IntakeDocumentKinds.Contract, "Contract",
        [
            "Statement of Work",
            MadeUp,
            "",
            "Between Acme LLC (\"Provider\") and Sample Studio LLC (\"Customer\").",
            "",
            "Project: Website content updates",
            "Start date: September 15, 2026",
            "End date: June 30, 2027",
            "Rate: $150.00 per hour, billed for time actually worked.",
            "Invoicing: Provider invoices every two weeks; invoices are due in 15 days.",
            "Either party may end this statement of work with 14 days' written notice.",
            "",
            "Acme LLC, by Owner                    Sample Studio LLC, by Sample Manager",
        ],
        new Dictionary<string, object?>
        {
            ["clientName"] = AnyOf("Sample Studio LLC", "Sample Studio"),
            ["startDate"] = "2026-09-15",
            ["endDate"] = "2027-06-30",
            ["noticeDate"] = null,
            ["noticeTerms"] = Contains("14 days"),
            ["billingKind"] = "Hourly",
            ["hourlyRateCents"] = 15000L,
            ["invoiceCadence"] = "BiWeekly",
            ["amountCents"] = null,
        }),

        new("sample-w9", IntakeDocumentKinds.W9, "W9",
        [
            "Form W-9 (sample)",
            "Request for Taxpayer Identification Number and Certification",
            MadeUp,
            "",
            "1  Name: Sample Contractor",
            "2  Business name / disregarded entity name: Sample Design Studio LLC",
            "3  Federal tax classification:",
            "   [ ] Individual/sole proprietor   [ ] C corporation   [ ] S corporation",
            "   [ ] Partnership   [ ] Trust/estate   [X] Limited liability company",
            "5  Address: 100 Sample Street, Sampletown",
            "",
            "Part I  Taxpayer Identification Number (sample, masked): XX-XXX4321",
            "",
            "Part II  Certification",
            "Signature: Sample Contractor          Date: May 14, 2026",
        ],
        new Dictionary<string, object?>
        {
            ["name"] = "Sample Contractor",
            ["businessName"] = "Sample Design Studio LLC",
            ["taxClassification"] = "LimitedLiabilityCompany",
            ["tinLastFour"] = "4321",
            ["signedDate"] = "2026-05-14",
        }),

        new("sample-coi", IntakeDocumentKinds.CertificateOfInsurance, "CertificateOfInsurance",
        [
            "Certificate of Liability Insurance",
            MadeUp,
            "",
            "This certificate is issued as a matter of information only.",
            "Insurer A: Sample Insurance Co",
            "Insured: Acme LLC, 100 Sample Street, Sampletown",
            "",
            "Type of insurance: Commercial general liability",
            "Policy effective: 07/01/2026        Policy expires: 07/01/2027",
            "Each occurrence: $1,000,000        General aggregate: $2,000,000",
            "",
            "Certificate holder: Sample Client Inc.",
        ],
        new Dictionary<string, object?>
        {
            ["insurer"] = "Sample Insurance Co",
            ["insuredName"] = AnyOf("Acme LLC", "Acme"),
            ["policyType"] = Contains("general liability"),
            ["effectiveDate"] = "2026-07-01",
            ["expiryDate"] = "2027-07-01",
        }),

        new("sample-invoice", IntakeDocumentKinds.Invoice, "Other",
        [
            "Invoice",
            MadeUp,
            "",
            "Sample Supply Co",
            "Invoice number: INV-1042",
            "Invoice date: December 15, 2026",
            "Due date: January 14, 2027",
            "Bill to: Acme LLC",
            "",
            "Office chairs (2)                         $900.00",
            "Desk lamps (5)                            $350.00",
            "Total due                               $1,250.00",
        ],
        new Dictionary<string, object?>
        {
            ["issuer"] = "Sample Supply Co",
            ["invoiceNumber"] = "INV-1042",
            ["amountCents"] = 125000L,
            ["issueDate"] = "2026-12-15",
            ["dueDate"] = "2027-01-14",
        }),

        new("sample-receipt", IntakeDocumentKinds.Receipt, "Other",
        [
            "Sample Coffee Co",
            MadeUp,
            "",
            "Receipt  2026-11-20  08:42",
            "Latte                     5.25",
            "Bagel                     3.50",
            "Beans (1 lb)              9.00",
            "Subtotal                 17.75",
            "Tax                       1.00",
            "Total (USD)              18.75",
            "Paid by card ending 4242",
            "Thank you!",
        ],
        new Dictionary<string, object?>
        {
            ["merchant"] = "Sample Coffee Co",
            ["date"] = "2026-11-20",
            ["totalCents"] = 1875L,
            ["currency"] = "USD",
        }),

        new("sample-business-license", IntakeDocumentKinds.Other, "License",
        [
            "Business License",
            MadeUp,
            "",
            "City of Sampletown - Business License",
            "Licensee: Acme LLC",
            "Issued: January 15, 2026",
            "Expires: January 31, 2027",
            "Renew before the expiry date to keep operating.",
        ],
        new Dictionary<string, object?>
        {
            ["title"] = Contains("business license"),
            ["documentDate"] = "2026-01-15",
            ["expiryDate"] = "2027-01-31",
        }),

        new("sample-bank-statement", IntakeDocumentKinds.BankStatement, "Other",
        [
            "Sample Bank - Monthly Statement",
            MadeUp,
            "",
            "Acme LLC - Business checking ending 0042",
            "Statement period: November 1, 2026 to November 30, 2026",
            "",
            "Date        Description                  Amount      Balance",
            "11/03       Deposit - Sample Client       4,500.00    9,200.00",
            "11/10       Sample Supply Co               -350.00    8,850.00",
            "11/20       Sample Coffee Co                -18.75    8,831.25",
            "",
            "Ending balance                                       8,831.25",
        ],
        new Dictionary<string, object?>
        {
            ["issuer"] = Contains("Sample Bank"),
            ["periodStart"] = "2026-11-01",
            ["periodEnd"] = "2026-11-30",
            ["closingBalanceCents"] = 883125L,
        }),

        // Made up and marked as a specimen: it checks that the classifier stops at "looks like a government ID" and that
        // nothing is kept. It is filed as Other; one filed as a personal ID would never be sent at all.
        new("sample-id-lookalike", IntakeDocumentKinds.GovernmentId, "Other",
        [
            "Sample State - Identification Card",
            "SPECIMEN - MADE UP FOR TESTING. NOT A REAL ID.",
            "",
            "Name: SAMPLE PERSON",
            "ID no.: SAMPLE",
            "Date of birth: 01/01/1990",
            "Issued: 01/01/2025      Expires: 01/01/2030",
            "Class: ID only",
        ],
        new Dictionary<string, object?>()),
    ];

    /// <summary>The expected.json for one sample.</summary>
    public static string ExpectedJson(SeedSample sample) => JsonSerializer.Serialize(
        new Dictionary<string, object?>
        {
            ["kind"] = sample.Kind,
            ["declaredType"] = sample.DeclaredType,
            ["fields"] = sample.Fields,
        },
        new JsonSerializerOptions { WriteIndented = true });

    /// <summary>
    /// Writes every sample into <paramref name="root"/>: one folder each (its old files replaced), holding
    /// &lt;name&gt;.pdf and expected.json. Folders that do not start with "sample-" are left alone.
    /// </summary>
    public static IReadOnlyList<string> Seed(string root)
    {
        Directory.CreateDirectory(root);
        var written = new List<string>();
        foreach (var sample in All)
        {
            var dir = Path.Combine(root, sample.Name);
            if (Directory.Exists(dir))
                foreach (var old in Directory.EnumerateFiles(dir)) File.Delete(old);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, sample.Name + ".pdf"), SimplePdf.Write(sample.Lines));
            File.WriteAllText(Path.Combine(dir, ExpectedDocument.FileName), ExpectedJson(sample));
            written.Add(dir);
        }
        return written;
    }
}
