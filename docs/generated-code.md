# Pre-generated Wolverine code

Wolverine builds a small C# class for every message handler: it opens the Marten session, calls the handler, sends the
messages it returns and saves. By default that code is generated and compiled with Roslyn when the host starts, which
is slow and, outside Development, not what Wolverine 7 expects (ADR 3). So the code of both hosts is generated ahead of
time and committed (#53):

| Host | Generated code |
| --- | --- |
| API (`src/CoinOp.Api`), with the handlers of every module | `src/CoinOp.Api/Internal/Generated/WolverineHandlers` |
| Intake worker (`src/CoinOp.Intake.Worker`) | `src/CoinOp.Intake.Worker/Internal/Generated/WolverineHandlers` |

Marten 10 generates no code for the module stores, so there is nothing for Marten in these folders.

## When to run it

Run the script after you add, remove or rename a message handler, or change one's parameters, return values or the
services it takes, and commit what it writes:

```
./scripts/codegen.ps1           # writes both folders
./scripts/codegen.ps1 -Check    # regenerates, then fails if the result differs from what is committed
```

The script runs `dotnet run -- codegen write` in each host. It needs no database, broker or storage (the connection
strings it sets are placeholders that nothing connects to) and skips `appsettings.Local.json`, so the output depends on
the code alone and holds no settings. It deletes the old folders first, because code for a handler that no longer exists
would stop the host from compiling.

If you forget:

- a removed or changed handler usually breaks the build, since the old generated code no longer compiles;
- an added handler is caught by `GeneratedCodeTests` in the API integration tests and the worker tests, which compare the
  handlers each host finds with the generated classes and the generated handler registry;
- CI runs `scripts/codegen.ps1 -Check` as well;
- a preview (`COINOP_INSTANCE`, so also the Playwright tests) and a deployed host refuse to start when a handler they know
  has no generated class.

## How the hosts load it

| Where | Mode |
| --- | --- |
| Development (`dotnet run` of the AppHost, the integration and worker tests) | Dynamic: generated at run time, as before |
| Previews and the Playwright tests (the AppHost sets `CoinOp__GeneratedCode=Static`) | Static |
| Any other environment (a deployment) | Static |

In Static mode a host takes its handlers from the generated `GeneratedHandlerRegistry` instead of scanning the
assemblies, loads the generated classes, and checks at start-up that every handler has one
(`AssertAllPreGeneratedTypesExist`). It never compiles code and never writes source files.

`CoinOp:GeneratedCode` (`Dynamic`, `Auto` or `Static`) overrides the mode for a host, for example to try Static loading in
your own Development run: `CoinOp__GeneratedCode=Static`.
