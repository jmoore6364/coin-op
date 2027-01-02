# Coin-Op

Business and personal operations app for an owner-run LLC: money, contracts, documents,
deadlines and subscriptions, with an arcade theme. Runs locally today; built to become a
multi-tenant SaaS without a rewrite.

Design doc: https://claude.ai/artifact/Czstth6svLWRxLJwu33LJQ

## Run it

Requires the .NET 11 SDK, Node 22 and Docker.

```
dotnet run --project src/CoinOp.AppHost
```

Aspire starts Postgres, RabbitMQ, Azurite, the API, the intake worker and the Angular app,
and prints the dashboard link. The app's URL is on the `web` row of the dashboard.

## Architecture

- **Modular monolith** (`src/CoinOp.Api` hosts six modules in `src/Modules`). Each module owns
  its own Postgres schema through its own Marten store, and talks to other modules only through
  messages in `CoinOp.Contracts`.
- **Event sourcing** for Ledger (Coins) and Clients (Worlds) only.
- **Wolverine** for messaging, with a durable outbox and inbox in Postgres.
- **One extracted service**, `CoinOp.Intake.Worker`, reached over RabbitMQ. It references
  Contracts only: no modules, no shared database.
- **Tenant id and entity id on everything** (conjoined tenancy). `ICurrentUser` and `IFileStore`
  hide identity and storage so SaaS can swap them.
- **Angular 22** (standalone, signals, zoneless), Tailwind 4 and Angular CDK. The API client
  in `web/coinop-app/src/app/api` is generated from the OpenAPI document.

The rules are enforced by `tests/CoinOp.ArchitectureTests` (NetArchTest).

## Tests

```
dotnet test --solution CoinOp.slnx            # architecture, unit, integration (Docker)
cd web/coinop-app && npx ng test --watch=false
```

Integration tests run the real API against a Testcontainers Postgres.

End-to-end tests (Playwright) start the whole app through Aspire as a preview copy, with throwaway
containers and the committed sample data, so your local data and real names are never touched:

```
cd e2e && npm install && npx playwright install chromium   # once
npm test                                                    # or npm run test:ui
```

Each phase adds a spec in `e2e/tests` for its Done line.

CI (`.github/workflows/ci.yml`) runs the same tests plus a secret scan. It runs only when started
by hand: Actions tab → CI → Run workflow, or `gh workflow run ci.yml`.

## Backups

`scripts/backup/` backs up the database and uploaded files and restores them. See
[docs/backup.md](docs/backup.md).

## Checking document reading

`tools/CoinOp.Intake.Eval` scores the intake worker's Claude classifier and readers against a small set of
sample documents kept outside git (`%LOCALAPPDATA%\CoinOp\eval`). Run it before and after changing a prompt. It needs
the worker's API key and never runs in `dotnet test`. See [docs/intake-eval.md](docs/intake-eval.md).

## Changing the API

The OpenAPI document is snapshotted at `web/coinop-app/openapi/coinop.json`, and a test fails
when it drifts. After an API change:

```
UPDATE_OPENAPI_SNAPSHOT=1 dotnet test --project tests/CoinOp.Api.IntegrationTests
cd web/coinop-app && npm run api
```

## Changing a message handler

The Wolverine handler code of the API and the intake worker is pre-generated and committed. After adding, removing or
changing a handler, run `./scripts/codegen.ps1` and commit the files under `Internal/Generated`; a test, CI and the
preview fail when it is stale. See [docs/generated-code.md](docs/generated-code.md).

## Decisions

See `docs/adr`.
