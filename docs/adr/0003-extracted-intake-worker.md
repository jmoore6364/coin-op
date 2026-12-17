# 3. AI intake runs as its own service

**Status:** accepted, 2026-12-16

Document extraction (Claude, in phase 4) is slow, bursty and depends on an external API, so it
runs as `CoinOp.Intake.Worker` behind RabbitMQ. It references only `CoinOp.Contracts`, has no
database, and can be deployed and scaled on its own. The API sends `IntakeRequested` through
Wolverine's durable outbox; a request sent while the worker is down waits in the queue.

Production note: Wolverine 7 expects pre-generated handler code outside Development
(`dotnet run -- codegen write`). Add that to the build before the first deployment.
