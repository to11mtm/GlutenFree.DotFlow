# Change pages

One page per step of the run groundwork and what follows it: what it does, what changed, and what happens
when things fail.

| Step | What it does | Page |
| --- | --- | --- |
| G3 | A run is recorded before it runs, and every run gets an end | [g3-run-record.md](g3-run-record.md) |
| G4 | A completed run keeps its outputs | [g4-final-outputs.md](g4-final-outputs.md) |
| G5 | A repeated start is the same run; runs keep a correlation id and who they are for | [g5-idempotent-start.md](g5-idempotent-start.md) |
| G6 | A configured endpoint is told when a run ends | [g6-completion-notices.md](g6-completion-notices.md) |
| W1 | Checkpoints can hold waits and stay readable after an upgrade | [w1-checkpoint-upgrades.md](w1-checkpoint-upgrades.md) |
| W2 | The store for waiting runs: park, answer, wake | [w2-wait-store.md](w2-wait-store.md) |
| W3 | A node that waits for an answer or a deadline | [w3-wait-node.md](w3-wait-node.md) |
| W4 | Waiting runs leave memory and are continued by one server (cluster) | [w4-park-and-wake.md](w4-park-and-wake.md) |
| W5 | Waiting runs on a single server | [w5-single-server.md](w5-single-server.md) |
| W6 | Other systems answer a wait; designer and monitor | [w6-signal-address.md](w6-signal-address.md) |
| Waits | A run whose server dies right after taking it goes on | [run-just-taken.md](run-just-taken.md) |
| HTTP | The HTTP Request node fills in `{{…}}` in its body and headers | [http-body-bindings.md](http-body-bindings.md) |
| JSON | The JSON node emits what the designer's JSON editor stores, with `{{…}}` filled in | [json-node-values.md](json-node-values.md) |
| Stores | The SQL stores use linq2db like their neighbours | [linq2db-stores.md](linq2db-stores.md) |
| Stores | The last raw SQL in the Postgres and SQLite stores is linq2db; saving variables in Postgres takes one round trip | [linq2db-postgres-sqlite.md](linq2db-postgres-sqlite.md) |
| Stores | Ids in SQLite ignore case, and writes at the same time no longer fail | [sql-store-ids-and-races.md](sql-store-ids-and-races.md) |
| Stores | On Postgres, a run that fails with a long error ends | [long-errors.md](long-errors.md) |
| Stores | With NATS, encryption keys and settings survive a restart | [nats-blobs.md](nats-blobs.md) |
| Stores | With NATS, runs see global variables | [nats-global-variables.md](nats-global-variables.md) |
| Stores | Variables: no lost writes, no wrong versions, any name, and nothing left after a purge | [variable-stores.md](variable-stores.md) |
| Stores | A new value of a secret replaces the old one in one step: no run misses it, and a failure doesn't lose it | [secret-replacement.md](secret-replacement.md) |
| Stores | Fewer round trips to the database; tags are searched right; node records are saved together | [sql-round-trips.md](sql-round-trips.md) |
| Stores | SQL Server as a store, and as a target of the database modules | [sql-server.md](sql-server.md) |
| Stores | SQLite is 20 times faster: a write-ahead log, and one writer at a time | [sqlite-write-ahead-log.md](sqlite-write-ahead-log.md) |
| Engine | Throughput stays level under steady load | [steady-load.md](steady-load.md) |
| T0 | With sign-in required, every route needs a role unless it is open on purpose | [t0-endpoint-policies.md](t0-endpoint-policies.md) |
| T1 | Waits are listed and answered through the API and the monitor, and a type says who may answer | [t1-wait-types.md](t1-wait-types.md) |
| T2 | One step asks for an approval and goes on as approved, rejected or timed out; own references, replacing, reminders | [t2-approval-step.md](t2-approval-step.md) |
| T3 | Signed messages of other systems start a workflow once, or answer a run that waits | [t3-message-sources.md](t3-message-sources.md) |
| T4 | Messages from NATS start workflows or answer runs that wait, and approvals can ask there | [t4-nats.md](t4-nats.md) |
| T5 | S3 signs in to AWS with the identity of the server, or with a role; SQS and SNS can follow | [t5-aws-sign-in.md](t5-aws-sign-in.md) |
| Fixes | Loops may use their whole limit, and pass-through stops repeating history | [loop-limit-and-passthrough.md](loop-limit-and-passthrough.md) |
