# 1. Modular monolith, ready to split

**Status:** accepted, 2026-12-16

One owner and a handful of users do not need microservices, but the code must be able to
split later. So: one API host, six modules, each with its own Postgres schema and Marten store,
communicating only through `CoinOp.Contracts` messages via Wolverine. Architecture tests fail
the build if a module references another module or the host.
