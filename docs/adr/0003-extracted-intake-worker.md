# 3. AI intake runs as its own service

**Status:** accepted, 2026-12-16

Document extraction (Claude, in phase 4) is slow, bursty and depends on an external API, so it
runs as `CoinOp.Intake.Worker` behind RabbitMQ. It references only `CoinOp.Contracts`, has no
database, and can be deployed and scaled on its own. The API sends `IntakeRequested` through
Wolverine's durable outbox; a request sent while the worker is down waits in the queue. A failure
that may pass (the Claude API busy or not reached) is retried with a cooldown, then dead-lettered
and answered as not read (#52, docs/document-intake.md).

Production note: Wolverine 7 expects pre-generated handler code outside Development
(`dotnet run -- codegen write`). Both hosts now commit that code and load it statically outside
Development and in previews (#53): run `scripts/codegen.ps1` after adding or changing a handler
(docs/generated-code.md).
