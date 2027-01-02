using System.Globalization;
using System.Text;
using CoinOp.Contracts.Intake;

namespace CoinOp.Intake.Eval;

/// <summary>One field's check: did the reader get it, and (only shown when asked) what was expected and read.</summary>
public sealed record FieldResult(string Name, bool Passed, string Expected, string? Actual);

/// <summary>
/// How one sample went. <see cref="Skipped"/> (a personal ID, never sent) and <see cref="Error"/> (a sample that could not be
/// run) are not scored; an error fails the run, so a broken expected.json cannot quietly shrink the set.
/// </summary>
public sealed record SampleScore(
    string Name,
    string ExpectedKind,
    string? ActualKind,
    string? Outcome,
    bool KindCorrect,
    IReadOnlyList<FieldResult> Fields,
    string? Note = null,
    string? Skipped = null,
    string? Error = null)
{
    public bool Scored => Skipped is null && Error is null;
    public int Checks => Scored ? 1 + Fields.Count : 0;
    public int Passed => Scored ? (KindCorrect ? 1 : 0) + Fields.Count(f => f.Passed) : 0;

    public static SampleScore SkippedSample(string name, string kind, string reason) => new(name, kind, null, null, false, [], Skipped: reason);
    public static SampleScore Failed(string name, string kind, string error) => new(name, kind, null, null, false, [], Error: error);
}

/// <summary>Accuracy of one field across the samples of one kind.</summary>
public sealed record FieldAccuracy(string Name, int Passed, int Total)
{
    public double Accuracy => Total == 0 ? 0 : (double)Passed / Total;
}

/// <summary>Accuracy for the samples of one expected kind: the classification, then each field.</summary>
public sealed record KindAccuracy(string Kind, int Samples, int KindCorrect, IReadOnlyList<FieldAccuracy> Fields)
{
    public int Checks => Samples + Fields.Sum(f => f.Total);
    public int Passed => KindCorrect + Fields.Sum(f => f.Passed);
    public double Accuracy => Checks == 0 ? 0 : (double)Passed / Checks;
}

/// <summary>The whole run: per kind, overall, and whether it passes the threshold.</summary>
public sealed record EvalReport(IReadOnlyList<SampleScore> Samples, IReadOnlyList<KindAccuracy> Kinds, double Threshold)
{
    public int Checks => Samples.Sum(s => s.Checks);
    public int Passed => Samples.Sum(s => s.Passed);
    public double Overall => Checks == 0 ? 0 : (double)Passed / Checks;
    public int Errors => Samples.Count(s => s.Error is not null);
    /// <summary>At or above the threshold, with at least one scored sample and no sample that could not be run.</summary>
    public bool Pass => Checks > 0 && Errors == 0 && Overall >= Threshold;
}

/// <summary>
/// The pure scoring of the evaluation set (#51): each sample's answer (what the worker would send back, already checked and
/// masked) against its expected.json, then accuracy per kind and field and an overall score. One check for the kind, one per
/// expected field; fields that expected.json does not list are not scored.
/// </summary>
public static class EvalScoring
{
    public const double DefaultThreshold = 0.8;

    public static SampleScore Score(string name, ExpectedDocument expected, IntakeCompleted answer)
    {
        var read = answer.Fields
            .GroupBy(f => f.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal);

        var kindCorrect = string.Equals(answer.DocumentKind, expected.Kind, StringComparison.OrdinalIgnoreCase);
        // A government ID counts as right only when reading stopped there and nothing at all was kept.
        if (expected.Kind == IntakeDocumentKinds.GovernmentId)
            kindCorrect = kindCorrect && answer.Outcome == IntakeOutcomes.LooksLikePersonalId && answer.Fields.Count == 0
                && answer.SuggestedDeadlines.Count == 0;

        var fields = expected.Fields
            .Select(f => new FieldResult(f.Name, Matches(f, read.GetValueOrDefault(f.Name)), Describe(f), read.GetValueOrDefault(f.Name)))
            .ToList();
        return new SampleScore(name, expected.Kind, answer.DocumentKind, answer.Outcome, kindCorrect, fields, answer.Note);
    }

    public static bool Matches(ExpectedField expected, string? actual) => expected.Rule switch
    {
        MatchRule.Absent => actual is null,
        MatchRule.Equals => actual is not null && Normalize(actual) == Normalize(expected.Values[0]),
        MatchRule.Contains => actual is not null && Normalize(actual).Contains(Normalize(expected.Values[0]), StringComparison.Ordinal),
        MatchRule.AnyOf => actual is not null && expected.Values.Any(v => Normalize(v) == Normalize(actual)),
        _ => false,
    };

    /// <summary>Case, spacing and a trailing full stop do not count: "Sample  Client." reads as "sample client".</summary>
    public static string Normalize(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.').ToLowerInvariant();

    public static EvalReport Report(IReadOnlyList<SampleScore> samples, double threshold)
    {
        var kinds = samples.Where(s => s.Scored)
            .GroupBy(s => s.ExpectedKind)
            .OrderBy(g => IndexOf(g.Key))
            .Select(g => new KindAccuracy(
                g.Key,
                g.Count(),
                g.Count(s => s.KindCorrect),
                g.SelectMany(s => s.Fields)
                    .GroupBy(f => f.Name, StringComparer.Ordinal)
                    .Select(f => new FieldAccuracy(f.Key, f.Count(r => r.Passed), f.Count()))
                    .ToList()))
            .ToList();
        return new EvalReport(samples, kinds, threshold);
    }

    /// <summary>
    /// The report as plain text. Values are shown only when <paramref name="showValues"/> is set (for your own local
    /// documents, on your own screen); by default only field names, counts and scores.
    /// </summary>
    public static string Format(EvalReport report, bool showValues)
    {
        var text = new StringBuilder();
        text.AppendLine("Samples");
        foreach (var sample in report.Samples)
        {
            if (sample.Error is not null) { text.AppendLine($"  {sample.Name}: ERROR {sample.Error}"); continue; }
            if (sample.Skipped is not null) { text.AppendLine($"  {sample.Name}: skipped ({sample.Skipped})"); continue; }
            var kind = sample.KindCorrect ? sample.ExpectedKind : $"{sample.ActualKind} (expected {sample.ExpectedKind})";
            text.AppendLine($"  {sample.Name}: {sample.Passed}/{sample.Checks}  kind {kind}, {sample.Outcome}");
            foreach (var field in sample.Fields.Where(f => !f.Passed))
                text.AppendLine(showValues
                    ? $"    miss {field.Name}: expected {field.Expected}, read {(field.Actual is null ? "nothing" : $"\"{field.Actual}\"")}"
                    : $"    miss {field.Name}");
            if (showValues && sample.Note is { Length: > 0 } note) text.AppendLine($"    note: {note}");
        }

        text.AppendLine();
        text.AppendLine("Accuracy per kind");
        foreach (var kind in report.Kinds)
        {
            text.AppendLine($"  {kind.Kind}: {Percent(kind.Accuracy)} ({kind.Passed}/{kind.Checks})");
            text.AppendLine($"    {"kind",-18} {Percent((double)kind.KindCorrect / kind.Samples),6}  ({kind.KindCorrect}/{kind.Samples})");
            foreach (var field in kind.Fields)
                text.AppendLine($"    {field.Name,-18} {Percent(field.Accuracy),6}  ({field.Passed}/{field.Total})");
        }

        text.AppendLine();
        var skipped = report.Samples.Count(s => s.Skipped is not null);
        text.AppendLine($"Overall: {Percent(report.Overall)} ({report.Passed}/{report.Checks} checks, {report.Samples.Count(s => s.Scored)} samples"
            + (skipped > 0 ? $", {skipped} skipped" : "") + (report.Errors > 0 ? $", {report.Errors} with errors" : "") + ")");
        text.AppendLine(report.Pass
            ? $"PASS: at or above the threshold of {Percent(report.Threshold)}."
            : report.Errors > 0
                ? "FAIL: some samples could not be run. Fix them (see ERROR above) and run again."
                : report.Checks == 0
                    ? "FAIL: nothing was scored."
                    : $"FAIL: below the threshold of {Percent(report.Threshold)}.");
        return text.ToString();
    }

    private static string Describe(ExpectedField field) => field.Rule switch
    {
        MatchRule.Absent => "nothing",
        MatchRule.Contains => $"text containing \"{field.Values[0]}\"",
        MatchRule.AnyOf => $"one of {string.Join(", ", field.Values.Select(v => $"\"{v}\""))}",
        _ => $"\"{field.Values[0]}\"",
    };

    private static int IndexOf(string kind)
    {
        for (var i = 0; i < IntakeDocumentKinds.Classified.Count; i++)
            if (IntakeDocumentKinds.Classified[i] == kind) return i;
        return int.MaxValue;
    }

    private static string Percent(double value) => value.ToString("0%", CultureInfo.InvariantCulture);
}
