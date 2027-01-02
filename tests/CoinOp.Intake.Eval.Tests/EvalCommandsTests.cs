using CoinOp.Contracts.Intake;
using CoinOp.Intake.Worker.Documents;
using Microsoft.Extensions.Configuration;

namespace CoinOp.Intake.Eval.Tests;

// The tool's commands and runner (#51), with a fake reader: never the Claude API, never the real eval folder, and the
// configuration is built here (no user secrets, no environment), so a key on the machine is never picked up.
public sealed class EvalCommandsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "coinop-eval-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static IConfiguration Config(string? key = null) => new ConfigurationBuilder()
        .AddInMemoryCollection(key is null ? [] : [new KeyValuePair<string, string?>("Anthropic:ApiKey", key)])
        .Build();

    /// <summary>Answers every seeded sample the way its expected.json says, or gets every field wrong.</summary>
    private sealed class SampleReader(bool right = true) : IDocumentReader
    {
        public List<string> Files { get; } = [];

        public Task<DocumentReading> ReadAsync(DocumentFile file, IntakeRequested request, CancellationToken ct)
        {
            Files.Add(file.FileName);
            var sample = SampleSet.All.Single(s => s.Name + ".pdf" == file.FileName);
            var expected = ExpectedDocument.Parse(SampleSet.ExpectedJson(sample));
            var raw = expected.Fields
                .Where(f => f.Rule != MatchRule.Absent)
                .Select(f => new RawField(f.Name, right ? f.Values[0] : "wrong", 0.9))
                .ToList();
            return Task.FromResult(DocumentFields.Check(new DocumentExtraction(sample.Kind, 0.9, raw, null), DateOnly.FromDateTime(Now.Date)));
        }
    }

    private async Task<(int Exit, string Output, List<(string Key, string Model)> Made)> Run(IConfiguration config, SampleReader reader, params string[] args)
    {
        var made = new List<(string, string)>();
        var output = new StringWriter();
        var exit = await EvalCommands.RunAsync(args, config, output, (key, model) =>
        {
            made.Add((key, model));
            return reader;
        }, new FixedClock(), CancellationToken.None);
        return (exit, output.ToString(), made);
    }

    [Fact]
    public async Task Without_a_key_it_stops_before_reading_anything_and_says_it_needs_one()
    {
        SampleSet.Seed(_root);
        var reader = new SampleReader();

        var (exit, output, made) = await Run(Config(), reader, "run", "--folder", _root);

        exit.ShouldBe(EvalCommands.CannotRun);
        output.ShouldContain(EvalCommands.NeedsKey);
        made.ShouldBeEmpty();
        reader.Files.ShouldBeEmpty();
    }

    [Fact]
    public async Task Seed_then_run_scores_every_sample_and_passes_when_all_is_read_right()
    {
        (await Run(Config(), new SampleReader(), "seed", "--folder", _root)).Exit.ShouldBe(EvalCommands.Ok);
        var reader = new SampleReader();

        var (exit, output, made) = await Run(Config("test-key"), reader, "run", "--folder", _root, "--model", "test-model");

        exit.ShouldBe(EvalCommands.Ok);
        made.ShouldBe([("test-key", "test-model")]);
        reader.Files.Count.ShouldBe(SampleSet.All.Count);
        output.ShouldContain("Overall: 100%");
        output.ShouldContain("PASS");
        output.ShouldContain("W9: 100% (6/6)");
        output.ShouldContain("tinLastFour");
        // The made-up ID counts as right: the worker's own rules kept nothing from it.
        output.ShouldContain("sample-id-lookalike: 1/1  kind GovernmentId, LooksLikePersonalId");
    }

    [Fact]
    public async Task A_score_below_the_threshold_exits_nonzero()
    {
        SampleSet.Seed(_root);

        var (exit, output, _) = await Run(Config("test-key"), new SampleReader(right: false), "run", "--folder", _root, "--threshold", "0.9");

        exit.ShouldBe(EvalCommands.BelowThreshold);
        output.ShouldContain("FAIL: below the threshold of 90%.");
        output.ShouldNotContain("wrong");
    }

    [Fact]
    public async Task Only_picks_samples_by_name_and_the_model_defaults_to_the_workers()
    {
        SampleSet.Seed(_root);
        var reader = new SampleReader();

        var (exit, _, made) = await Run(Config("test-key"), reader, "run", "--folder", _root, "--only", "invoice");

        exit.ShouldBe(EvalCommands.Ok);
        reader.Files.ShouldBe(["sample-invoice.pdf"]);
        made.Single().Model.ShouldBe("claude-opus-5-5");
    }

    [Fact]
    public async Task A_sample_filed_as_a_personal_id_is_never_sent()
    {
        var dir = Path.Combine(_root, "my-passport");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "expected.json"), """{ "kind": "GovernmentId", "declaredType": "Passport" }""");
        File.WriteAllText(Path.Combine(dir, "passport.pdf"), "%PDF-");
        var reader = new SampleReader();

        var (exit, output, _) = await Run(Config("test-key"), reader, "run", "--folder", _root);

        reader.Files.ShouldBeEmpty();
        output.ShouldContain($"my-passport: skipped ({EvalRunner.PersonalIdSkipped})");
        // Nothing else to score: the run cannot pass on skipped samples alone.
        exit.ShouldBe(EvalCommands.BelowThreshold);
    }

    [Fact]
    public async Task A_broken_sample_is_reported_and_fails_the_run()
    {
        SampleSet.Seed(_root);
        var broken = Path.Combine(_root, "broken");
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "expected.json"), """{ "kind": "Other" }""");

        var (exit, output, _) = await Run(Config("test-key"), new SampleReader(), "run", "--folder", _root);

        exit.ShouldBe(EvalCommands.BelowThreshold);
        output.ShouldContain("broken: ERROR needs exactly one document file beside expected.json, found 0.");
    }

    [Fact]
    public async Task An_empty_folder_says_to_seed_first()
    {
        var (exit, output, _) = await Run(Config("test-key"), new SampleReader(), "run", "--folder", _root);

        exit.ShouldBe(EvalCommands.CannotRun);
        output.ShouldContain("Run \"seed\" first");
    }

    [Theory]
    [InlineData(new string[0], EvalCommands.CannotRun, "seed [--folder <path>]")]
    [InlineData(new[] { "help" }, EvalCommands.Ok, "seed [--folder <path>]")]
    [InlineData(new[] { "score" }, EvalCommands.CannotRun, "Unknown command: score")]
    [InlineData(new[] { "run", "--threshold", "2" }, EvalCommands.CannotRun, "--threshold must be a number from 0 to 1")]
    [InlineData(new[] { "run", "--folder" }, EvalCommands.CannotRun, "--folder needs a value.")]
    [InlineData(new[] { "run", "--fast" }, EvalCommands.CannotRun, "Unknown option: --fast")]
    public async Task Usage_and_bad_arguments(string[] args, int code, string text)
    {
        var (exit, output, made) = await Run(Config("test-key"), new SampleReader(), args);

        exit.ShouldBe(code);
        output.ShouldContain(text);
        made.ShouldBeEmpty();
    }

    [Fact]
    public void The_folder_is_the_argument_else_the_variable_else_local_app_data()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        EvalFolder.Resolve(_root, "ignored").ShouldBe(Path.GetFullPath(_root));
        EvalFolder.Resolve(null, _root).ShouldBe(Path.GetFullPath(_root));
        EvalFolder.Resolve(null, null).ShouldBe(Path.GetFullPath(Path.Combine(local, "CoinOp", "eval")));
    }

    [Fact]
    public void A_sample_needs_one_readable_document()
    {
        void Sample(string name, params string[] files)
        {
            var dir = Path.Combine(_root, name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "expected.json"), """{ "kind": "Other" }""");
            foreach (var file in files) File.WriteAllText(Path.Combine(dir, file), "x");
        }
        Sample("two", "a.pdf", "b.pdf");
        Sample("word", "a.docx");
        Sample("photo", "a.JPG", ".DS_Store");

        var samples = EvalFolder.Load(_root);

        samples.Single(s => s.Name == "two").Error.ShouldBe("needs exactly one document file beside expected.json, found 2.");
        samples.Single(s => s.Name == "word").Error.ShouldBe("the document must be a .pdf, .png, .jpg or .txt file.");
        samples.Single(s => s.Name == "photo").ContentType.ShouldBe("image/jpeg");
        EvalFolder.Load(Path.Combine(_root, "missing")).ShouldBeEmpty();
    }
}
