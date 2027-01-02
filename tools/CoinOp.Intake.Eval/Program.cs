using CoinOp.Intake.Eval;
using Microsoft.Extensions.Configuration;

// The extraction evaluation set (#51): see docs/intake-eval.md. The key comes from the worker's user secrets
// (Anthropic:ApiKey) or ANTHROPIC_API_KEY, never from the repo.
var configuration = new ConfigurationBuilder()
    .AddUserSecrets("coinop-intake-worker")
    .AddEnvironmentVariables()
    .Build();

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};
return await EvalCommands.RunAsync(args, configuration, Console.Out, EvalCommands.ClaudeReaders, TimeProvider.System, cancel.Token);
