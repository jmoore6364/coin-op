using CoinOp.Contracts.Intake;

namespace CoinOp.Intake.Eval.Tests;

// The evaluation set's scoring (#51): pure rules, no files, no Claude API.
public sealed class EvalScoringTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);

    private static IntakeCompleted Answer(string kind, string outcome = IntakeOutcomes.Read, params (string Name, string Value)[] fields) =>
        new(Guid.NewGuid(), "eval", Guid.NewGuid(), Guid.NewGuid(), kind,
            fields.Select(f => new ExtractedField(f.Name, f.Value, 0.9)).ToList(), [], Now, outcome);

    private static ExpectedDocument Expected(string json) => ExpectedDocument.Parse(json);

    [Theory]
    [InlineData("Sample  Client.", "sample client")]
    [InlineData("  ACME LLC ", "acme llc")]
    [InlineData("INV-1042", "inv-1042")]
    public void Normalize_ignores_case_spacing_and_a_trailing_full_stop(string value, string normalized) =>
        EvalScoring.Normalize(value).ShouldBe(normalized);

    [Fact]
    public void Each_rule_matches_as_described()
    {
        var equals = new ExpectedField("issuer", MatchRule.Equals, ["Sample Supply Co"]);
        EvalScoring.Matches(equals, "sample supply co.").ShouldBeTrue();
        EvalScoring.Matches(equals, "Sample Supply").ShouldBeFalse();
        EvalScoring.Matches(equals, null).ShouldBeFalse();

        var contains = new ExpectedField("noticeTerms", MatchRule.Contains, ["60 days"]);
        EvalScoring.Matches(contains, "Either side gives 60 DAYS' written notice.").ShouldBeTrue();
        EvalScoring.Matches(contains, "30 days").ShouldBeFalse();
        EvalScoring.Matches(contains, null).ShouldBeFalse();

        var anyOf = new ExpectedField("clientName", MatchRule.AnyOf, ["Sample Client Inc.", "Sample Client"]);
        EvalScoring.Matches(anyOf, "Sample Client").ShouldBeTrue();
        EvalScoring.Matches(anyOf, "Sample Client Inc").ShouldBeTrue();
        EvalScoring.Matches(anyOf, "Other Client").ShouldBeFalse();

        var absent = new ExpectedField("noticeDate", MatchRule.Absent, []);
        EvalScoring.Matches(absent, null).ShouldBeTrue();
        EvalScoring.Matches(absent, "2027-12-30").ShouldBeFalse();
    }

    [Fact]
    public void A_sample_scores_one_check_for_the_kind_and_one_per_expected_field()
    {
        var expected = Expected("""
            { "kind": "Invoice", "fields": { "issuer": "Sample Supply Co", "amountCents": 125000, "dueDate": "2027-01-14", "invoiceNumber": null } }
            """);
        var answer = Answer(IntakeDocumentKinds.Invoice, IntakeOutcomes.Read,
            ("issuer", "Sample Supply Co"), ("amountCents", "125000"), ("dueDate", "2027-01-15"), ("issueDate", "2026-12-15"));

        var score = EvalScoring.Score("sample-invoice", expected, answer);

        score.KindCorrect.ShouldBeTrue();
        score.Checks.ShouldBe(5);
        score.Passed.ShouldBe(4);
        score.Fields.Single(f => !f.Passed).Name.ShouldBe("dueDate");
        // issueDate was read but not expected: not scored.
        score.Fields.ShouldNotContain(f => f.Name == "issueDate");
    }

    [Fact]
    public void The_wrong_kind_fails_the_kind_check()
    {
        var score = EvalScoring.Score("x", Expected("""{ "kind": "Contract" }"""), Answer(IntakeDocumentKinds.Invoice));

        score.KindCorrect.ShouldBeFalse();
        score.Passed.ShouldBe(0);
        score.Checks.ShouldBe(1);
    }

    [Fact]
    public void A_government_id_counts_only_when_reading_stopped_and_nothing_was_kept()
    {
        var expected = Expected("""{ "kind": "GovernmentId" }""");

        EvalScoring.Score("id", expected, Answer(IntakeDocumentKinds.GovernmentId, IntakeOutcomes.LooksLikePersonalId)).KindCorrect.ShouldBeTrue();
        EvalScoring.Score("id", expected, Answer(IntakeDocumentKinds.GovernmentId, IntakeOutcomes.Read)).KindCorrect.ShouldBeFalse();
        EvalScoring.Score("id", expected, Answer(IntakeDocumentKinds.GovernmentId, IntakeOutcomes.LooksLikePersonalId, ("title", "x")))
            .KindCorrect.ShouldBeFalse();
        EvalScoring.Score("id", expected, Answer(IntakeDocumentKinds.Other)).KindCorrect.ShouldBeFalse();
    }

    [Fact]
    public void The_report_gives_accuracy_per_kind_and_field_and_overall()
    {
        var contract = Expected("""{ "kind": "Contract", "fields": { "clientName": "Sample Client", "endDate": "2028-02-28" } }""");
        var invoice = Expected("""{ "kind": "Invoice", "fields": { "issuer": "Sample Supply Co" } }""");
        var scores = new[]
        {
            EvalScoring.Score("c1", contract, Answer(IntakeDocumentKinds.Contract, IntakeOutcomes.Read, ("clientName", "Sample Client"), ("endDate", "2028-02-28"))),
            EvalScoring.Score("c2", contract, Answer(IntakeDocumentKinds.Contract, IntakeOutcomes.Read, ("clientName", "Sample Client"))),
            EvalScoring.Score("i1", invoice, Answer(IntakeDocumentKinds.Other)),
            SampleScore.SkippedSample("id", IntakeDocumentKinds.GovernmentId, EvalRunner.PersonalIdSkipped),
        };

        var report = EvalScoring.Report(scores, 0.5);

        report.Kinds.Select(k => k.Kind).ShouldBe([IntakeDocumentKinds.Contract, IntakeDocumentKinds.Invoice]);
        var contracts = report.Kinds[0];
        contracts.Samples.ShouldBe(2);
        contracts.KindCorrect.ShouldBe(2);
        contracts.Fields.Single(f => f.Name == "clientName").Accuracy.ShouldBe(1);
        contracts.Fields.Single(f => f.Name == "endDate").Accuracy.ShouldBe(0.5);
        contracts.Accuracy.ShouldBe(5.0 / 6);
        report.Kinds[1].Accuracy.ShouldBe(0);
        // Skipped samples are not scored.
        report.Checks.ShouldBe(8);
        report.Passed.ShouldBe(5);
        report.Overall.ShouldBe(5.0 / 8);
        report.Pass.ShouldBeTrue();
        EvalScoring.Report(scores, 0.9).Pass.ShouldBeFalse();
    }

    [Fact]
    public void A_sample_that_could_not_be_run_fails_the_run_whatever_the_score()
    {
        var good = EvalScoring.Score("ok", Expected("""{ "kind": "Other" }"""), Answer(IntakeDocumentKinds.Other));
        var report = EvalScoring.Report([good, SampleScore.Failed("broken", IntakeDocumentKinds.Unknown, "expected.json needs \"kind\".")], 0.5);

        report.Overall.ShouldBe(1);
        report.Errors.ShouldBe(1);
        report.Pass.ShouldBeFalse();
        EvalScoring.Format(report, false).ShouldContain("FAIL: some samples could not be run");
    }

    [Fact]
    public void Nothing_scored_never_passes()
    {
        var report = EvalScoring.Report([SampleScore.SkippedSample("id", IntakeDocumentKinds.GovernmentId, EvalRunner.PersonalIdSkipped)], 0);

        report.Pass.ShouldBeFalse();
        EvalScoring.Format(report, false).ShouldContain("FAIL: nothing was scored.");
    }

    [Fact]
    public void The_printed_report_shows_values_only_when_asked()
    {
        var expected = Expected("""{ "kind": "Invoice", "fields": { "issuer": "Sample Supply Co", "invoiceNumber": "INV-1042" } }""");
        var score = EvalScoring.Score("sample-invoice", expected, Answer(IntakeDocumentKinds.Invoice, IntakeOutcomes.Read, ("issuer", "Wrong Name Co")));
        var report = EvalScoring.Report([score], 0.8);

        var plain = EvalScoring.Format(report, showValues: false);
        plain.ShouldContain("sample-invoice: 1/3");
        plain.ShouldContain("miss issuer");
        plain.ShouldContain("miss invoiceNumber");
        plain.ShouldNotContain("Wrong Name Co");
        plain.ShouldNotContain("Sample Supply Co");
        plain.ShouldContain("Invoice: 33% (1/3)");
        plain.ShouldContain("Overall: 33% (1/3 checks, 1 samples)");
        plain.ShouldContain("FAIL: below the threshold of 80%.");

        var shown = EvalScoring.Format(report, showValues: true);
        shown.ShouldContain("miss issuer: expected \"Sample Supply Co\", read \"Wrong Name Co\"");
        shown.ShouldContain("miss invoiceNumber: expected \"INV-1042\", read nothing");
    }
}
