using System.Globalization;
using Anthropic;
using CoinOp.Intake.Worker.Documents;
using CoinOp.Intake.Worker.Receipts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CoinOp.Intake.Eval;

/// <summary>
/// The commands of the evaluation tool (#51): <c>seed</c> writes the made-up samples, <c>run</c> scores the real Claude
/// classifier and readers against them. Without a key, <c>run</c> stops before reading anything and says so.
/// </summary>
public static class EvalCommands
{
    public const int Ok = 0;
    public const int BelowThreshold = 1;
    public const int CannotRun = 2;

    public const string NeedsKey =
        "The evaluation needs a Claude API key, and none is set up, so nothing was read. Set it the way the worker takes it " +
        "(dotnet user-secrets set \"Anthropic:ApiKey\" \"<your key>\" --project src/CoinOp.Intake.Worker, or ANTHROPIC_API_KEY) " +
        "and run again. See docs/intake-eval.md.";

    public const string Usage = """
        CoinOp.Intake.Eval: the extraction evaluation set (docs/intake-eval.md)

          seed [--folder <path>]
              Write the made-up sample documents and their expected.json into the folder.
          run  [--folder <path>] [--threshold <0..1>] [--model <model>] [--only <text>] [--show-values]
              Read every sample with the real Claude classifier and readers (needs an API key; each sample costs
              about two API calls), then print accuracy per kind and field and an overall score.
              Exits 1 below the threshold (default 0.8), 2 when it cannot run.

        The folder is %LOCALAPPDATA%\CoinOp\eval unless --folder or COINOP_INTAKE_EVAL_DIR says otherwise.
        """;

    /// <summary>Makes the real reader from a key and a model. Tests pass a fake, so they never reach the Claude API.</summary>
    public delegate IDocumentReader ReaderFactory(string apiKey, string model);

    public static async Task<int> RunAsync(string[] args, IConfiguration configuration, TextWriter output, ReaderFactory readers,
        TimeProvider clock, CancellationToken ct)
    {
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            await output.WriteLineAsync(Usage);
            return args.Length == 0 ? CannotRun : Ok;
        }

        Arguments options;
        try
        {
            options = Arguments.Parse(args.Skip(1).ToArray());
        }
        catch (FormatException e)
        {
            await output.WriteLineAsync(e.Message);
            await output.WriteLineAsync(Usage);
            return CannotRun;
        }
        var folder = EvalFolder.Resolve(options.Folder, configuration[EvalFolder.FolderVariable]);

        switch (args[0])
        {
            case "seed":
                var written = SampleSet.Seed(folder);
                await output.WriteLineAsync($"Wrote {written.Count} made-up samples to {folder}.");
                return Ok;
            case "run":
                return await Run(options, folder, configuration, output, readers, clock, ct);
            default:
                await output.WriteLineAsync($"Unknown command: {args[0]}");
                await output.WriteLineAsync(Usage);
                return CannotRun;
        }
    }

    private static async Task<int> Run(Arguments options, string folder, IConfiguration configuration, TextWriter output,
        ReaderFactory readers, TimeProvider clock, CancellationToken ct)
    {
        // The key is checked first: without one nothing is loaded, let alone read.
        if (ReceiptReadingOptions.ApiKey(configuration) is not { } key)
        {
            await output.WriteLineAsync(NeedsKey);
            return CannotRun;
        }

        var samples = EvalFolder.Load(folder)
            .Where(s => options.Only is null || s.Name.Contains(options.Only, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (samples.Count == 0)
        {
            await output.WriteLineAsync($"No samples in {folder}. Run \"seed\" first, or add your own (docs/intake-eval.md).");
            return CannotRun;
        }

        var model = options.Model
            ?? (configuration["CoinOp:DocumentIntake:Model"] is { Length: > 0 } documentModel ? documentModel : null)
            ?? (configuration["CoinOp:Receipts:Model"] is { Length: > 0 } receiptModel ? receiptModel : null)
            ?? new ReceiptReadingOptions().Model;
        await output.WriteLineAsync($"Reading {samples.Count} samples from {folder} with {model}.");
        var scores = await EvalRunner.RunAsync(samples, readers(key, model), clock, output, ct);
        var report = EvalScoring.Report(scores, options.Threshold ?? EvalScoring.DefaultThreshold);
        await output.WriteLineAsync();
        await output.WriteAsync(EvalScoring.Format(report, options.ShowValues));
        return report.Pass ? Ok : BelowThreshold;
    }

    /// <summary>The worker's real readers: the document reader, with the receipt reader for receipts.</summary>
    public static IDocumentReader ClaudeReaders(string apiKey, string model)
    {
        var client = new AnthropicClient { ApiKey = apiKey, OpenTelemetry = false };
        var receipts = new ClaudeReceiptReader(client, new ReceiptReadingOptions { Model = model }, NullLogger<ClaudeReceiptReader>.Instance);
        return new ClaudeDocumentReader(client, new DocumentReadingOptions { Model = model }, receipts, TimeProvider.System,
            NullLogger<ClaudeDocumentReader>.Instance);
    }

    internal sealed record Arguments(string? Folder, double? Threshold, string? Model, string? Only, bool ShowValues)
    {
        public static Arguments Parse(string[] args)
        {
            string? folder = null, model = null, only = null;
            double? threshold = null;
            var showValues = false;
            for (var i = 0; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : throw new FormatException($"{args[i]} needs a value.");
                switch (args[i])
                {
                    case "--folder": folder = Next(); break;
                    case "--model": model = Next(); break;
                    case "--only": only = Next(); break;
                    case "--show-values": showValues = true; break;
                    case "--threshold":
                        var text = Next();
                        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var t) || t is < 0 or > 1)
                            throw new FormatException($"--threshold must be a number from 0 to 1, not {text}.");
                        threshold = t;
                        break;
                    default: throw new FormatException($"Unknown option: {args[i]}");
                }
            }
            return new Arguments(folder, threshold, model, only, showValues);
        }
    }
}
