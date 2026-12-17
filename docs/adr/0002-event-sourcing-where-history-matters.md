# 2. Event sourcing only where history matters

**Status:** accepted, 2026-12-16

Ledger and Clients are event-sourced (Marten events): money and contract changes need a full,
replayable history ("why did this charge move from Personal to the business?"). Subscriptions,
Documents, Deadlines and Payroll use plain documents; event sourcing there would add cost without value.
