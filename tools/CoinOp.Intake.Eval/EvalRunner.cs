using CoinOp.Contracts.Intake;
using CoinOp.Intake.Worker;
using CoinOp.Intake.Worker.Documents;
using Microsoft.Extensions.Logging.Abstractions;

namespace CoinOp.Intake.Eval;

/// <summary>
/// Runs each sample through the worker's own path (#51): <see cref="IntakeRequestedHandler.Answer"/> with the given reader, so
/// what is scored is exactly what the worker would send back, checked and masked. The file comes from disk instead of a read
/// link. A sample filed as a personal ID is never sent to the reader: it is skipped, as the API and the worker skip it.
/// </summary>
public static class EvalRunner
{
    public const string PersonalIdSkipped = "filed as a personal ID: never sent";

    public static async Task<IReadOnlyList<SampleScore>> RunAsync(
        IReadOnlyList<EvalSample> samples, IDocumentReader reader, TimeProvider clock, TextWriter progress, CancellationToken ct)
    {
        var scores = new List<SampleScore>(samples.Count);
        foreach (var sample in samples)
        {
            var kind = sample.Expected?.Kind ?? IntakeDocumentKinds.Unknown;
            if (sample.Error is not null || sample.Expected is null || sample.DocumentPath is null || sample.ContentType is null)
            {
                scores.Add(SampleScore.Failed(sample.Name, kind, sample.Error ?? "not usable."));
                continue;
            }
            if (IntakeDocumentKinds.IsPersonalId(sample.Expected.DeclaredType))
            {
                scores.Add(SampleScore.SkippedSample(sample.Name, kind, PersonalIdSkipped));
                continue;
            }

            await progress.WriteLineAsync($"Reading {sample.Name} ...");
            var file = new DocumentFile(Path.GetFileName(sample.DocumentPath), sample.ContentType, await File.ReadAllBytesAsync(sample.DocumentPath, ct));
            var now = clock.GetUtcNow();
            var request = new IntakeRequested(Guid.NewGuid(), "eval", Guid.NewGuid(), Guid.NewGuid(), file.FileName, file.ContentType, now,
                ReadLink: "local-file", ReadLinkExpiresAt: now.AddHours(1), DeclaredType: sample.Expected.DeclaredType);
            var handler = new IntakeRequestedHandler(new OneFile(file), reader, clock, NullLogger<IntakeRequestedHandler>.Instance);
            IntakeCompleted answer;
            try
            {
                answer = await handler.Answer(request, ct);
            }
            catch (IntakeUnavailableException e)
            {
                // The worker would retry this (#52); here the sample simply counts as not read, with the reason.
                answer = (IntakeCompleted)IntakeFailures.GiveUp(request, e.Reason, clock.GetUtcNow())!;
            }
            scores.Add(EvalScoring.Score(sample.Name, sample.Expected, answer));
        }
        return scores;
    }

    /// <summary>The sample's file, in place of the read link.</summary>
    private sealed class OneFile(DocumentFile file) : IDocumentFileSource
    {
        public Task<DocumentFile?> FetchAsync(IntakeRequested request, CancellationToken ct) => Task.FromResult<DocumentFile?>(file);
    }
}
