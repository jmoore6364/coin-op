using System.Text;
using System.Text.RegularExpressions;
using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Intake;
using CoinOp.Intake.Worker.Documents;

namespace CoinOp.Intake.Eval.Tests;

// The made-up samples (#51) and the PDF writer that prints them. Files go to a temporary folder, never the real eval folder.
public sealed partial class SampleSetTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "coinop-eval-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void The_pdf_is_well_formed_with_a_correct_cross_reference_table()
    {
        var pdf = Encoding.ASCII.GetString(SimplePdf.Write(["Heading", "A line (with brackets) and a \\ backslash", "", "Last"]));

        pdf.ShouldStartWith("%PDF-1.4\n");
        pdf.ShouldEndWith("%%EOF\n");
        var startXref = int.Parse(XrefStart().Match(pdf).Groups[1].Value);
        pdf[startXref..].ShouldStartWith("xref\n0 7\n");
        var offsets = XrefEntry().Matches(pdf[startXref..]).Select(m => int.Parse(m.Groups[1].Value)).ToList();
        offsets.Count.ShouldBe(6);
        for (var i = 0; i < offsets.Count; i++) pdf[offsets[i]..].ShouldStartWith($"{i + 1} 0 obj\n");
        pdf.ShouldContain(@"(A line \(with brackets\) and a \\ backslash) '");

        var length = int.Parse(StreamLength().Match(pdf).Groups[1].Value);
        var start = pdf.IndexOf("stream\n", StringComparison.Ordinal) + "stream\n".Length;
        pdf.Substring(start + length).ShouldStartWith("endstream");
    }

    [Fact]
    public void The_pdf_writer_keeps_to_one_plain_page()
    {
        SimplePdf.Escape("Café – 5€").ShouldBe("Caf? ? 5?");
        Should.Throw<ArgumentException>(() => SimplePdf.Write([]));
        Should.Throw<ArgumentException>(() => SimplePdf.Write(Enumerable.Repeat("x", SimplePdf.MaxLines + 1).ToList()));
        Should.Throw<ArgumentException>(() => SimplePdf.Write([new string('x', SimplePdf.MaxLineLength + 1)]));
    }

    public static TheoryData<string> Samples => new(SampleSet.All.Select(s => s.Name));

    [Theory]
    [MemberData(nameof(Samples))]
    public void Each_sample_expects_only_fields_its_kind_has_and_fits_its_page(string name)
    {
        var sample = SampleSet.All.Single(s => s.Name == name);
        var expected = ExpectedDocument.Parse(SampleSet.ExpectedJson(sample));

        sample.Name.ShouldStartWith(SampleSet.Prefix);
        expected.Kind.ShouldBe(sample.Kind);
        expected.DeclaredType.ShouldBe(sample.DeclaredType);
        var names = DocumentFields.For(sample.Kind).Select(s => s.Name).ToList();
        expected.Fields.ShouldAllBe(f => names.Contains(f.Name));
        // Never a personal ID type: those are never sent, so such a sample would never be read.
        IntakeDocumentKinds.IsPersonalId(sample.DeclaredType).ShouldBeFalse();
        Should.NotThrow(() => SimplePdf.Write(sample.Lines));
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void No_sample_prints_anything_that_looks_like_a_real_number(string name)
    {
        // Masking changes nothing: no account, card, tax ID or ID number, only dates, amounts, short numbers and last fours.
        foreach (var line in SampleSet.All.Single(s => s.Name == name).Lines) AccountNumbers.Mask(line).ShouldBe(line);
    }

    [Fact]
    public void The_samples_cover_every_kind_the_classifier_names() =>
        SampleSet.All.Select(s => s.Kind).Distinct().Order().ShouldBe(IntakeDocumentKinds.Classified.Order());

    [Fact]
    public void Seeding_writes_one_folder_per_sample_and_leaves_your_own_documents_alone()
    {
        var mine = Path.Combine(_root, "mine", "lease");
        Directory.CreateDirectory(mine);
        File.WriteAllText(Path.Combine(mine, "expected.json"), """{ "kind": "Other" }""");
        File.WriteAllText(Path.Combine(mine, "lease.pdf"), "my own");
        var stale = Path.Combine(_root, "sample-w9");
        Directory.CreateDirectory(stale);
        File.WriteAllText(Path.Combine(stale, "old.pdf"), "old");

        var written = SampleSet.Seed(_root);

        written.Count.ShouldBe(SampleSet.All.Count);
        File.Exists(Path.Combine(stale, "old.pdf")).ShouldBeFalse();
        File.ReadAllText(Path.Combine(mine, "lease.pdf")).ShouldBe("my own");
        var samples = EvalFolder.Load(_root);
        samples.Count.ShouldBe(SampleSet.All.Count + 1);
        samples.ShouldAllBe(s => s.Error == null);
        samples.Select(s => s.Name).ShouldContain("mine/lease");
        var w9 = samples.Single(s => s.Name == "sample-w9");
        w9.ContentType.ShouldBe("application/pdf");
        File.ReadAllBytes(w9.DocumentPath!).Take(5).ShouldBe("%PDF-"u8.ToArray());
    }

    [GeneratedRegex(@"startxref\n(\d+)\n")]
    private static partial Regex XrefStart();

    [GeneratedRegex(@"(\d{10}) 00000 n \n")]
    private static partial Regex XrefEntry();

    [GeneratedRegex(@"/Length (\d+)")]
    private static partial Regex StreamLength();
}
