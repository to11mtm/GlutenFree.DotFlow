# Plan 10: clustering and failover (Phase 4.4)

Refines [Phase 4.4](../../../phases/Phase4-4-Clustering.md) after reading the code. Where the two differ, this wins.

## Decisions

- **2026-12-18, owner:** when a node dies its runs are marked **Failed**; a workflow can opt in to **resume** (`WorkflowDefinition.ResumeOnFailover`), which may repeat the step that was in flight (Q2, option c). Executions are placed with Akka cluster sharding (Q1).
- Clustering is off by default, and then nothing below is active.

## Corrections to the phase plan

- F7 is wrong: `WebhookDispatcher` handles inbound HTTP, so a request reaches one node. There is no double dispatch to prevent.
- `WorkflowExecutionContext` snapshots can't resume a run (no node outputs, skipped nodes or edge decisions, and not written while nodes run). They stay as they are; resume uses a separate checkpoint.

## Ownership

Every clustered run has one row in `execution_ownership` (`IExecutionOwnershipStore`) from before it starts until it is terminal: execution id, owner (`host:port#uid`, so a restarted process is a different owner), resumable flag, checkpoint sequence, checkpoint bytes.

- Every write is conditional on the owner. A write that matches no row means another node took over: that executor stops at once, starts nothing more, and writes no status.
- Checkpoint bytes contain variables and outputs, including secrets. They are encrypted (Data Protection) before they reach the store.

## Checkpoint and resume

For a resumable run, **no node starts until a checkpoint containing everything that led to it is durable**. A checkpoint is also taken whenever something settles, even if nothing can start yet (a branch waiting at a join). So after a crash only nodes that aren't recorded complete can repeat: those that were running, and one that finished in the moment before its checkpoint was saved.

Accepted limits: a retry's remaining backoff is skipped (its attempt count is kept), the `MaxConsecutiveErrors` streak starts again, and a paused run resumes running (the API has no pause).

The checkpoint holds: format version, definition, inputs, start options, start time, variables, completed/failed/skipped nodes, node outputs, inactive edges, activated nodes, retry attempts, and the nodes cleared to start.

On resume: rebuild that state, don't create a second history record, then start the nodes that were cleared to start but not settled. The run is **Failed** with a clear reason instead when:

- the checkpoint is missing, unreadable, or another format version;
- a loop, parallel, try/catch, transaction, error-handler path or streaming region was in flight. Their inner progress isn't checkpointed, so resuming would repeat all of it.

A run that kills its process (an out-of-memory node, say) must not take down node after node. The checkpoint counts `ResumesWithoutProgress`: 0 for a run that wasn't resumed or has completed a node since, otherwise the checkpoint it resumed from plus one. The executor sets it when it builds a checkpoint; the first checkpoint after a resume is taken before any node starts, so a node that crashes the process is counted. Recovery fails the run once the stored value reaches `RecoveryPlanner.MaxResumesWithoutProgress` (3). It is part of format version 1: nothing was released with the old layout, and a missing value reads as 0. A run handed over by a planned stop (its row says `released`) starts that count again, so rolling restarts can't fail a run with a long step.

Non-resumable runs write no checkpoints and have no extra latency per node.

## Placement

- `WorkflowSupervisor` validates and creates the id as today. With clustering on, it sends the run to the `execution` shard region instead of `Context.ActorOf`. The entity (`ExecutionEntity`, id = execution id) owns the row and is the parent of an ordinary `WorkflowExecutor`.
- Status and cancel go through the region. An entity with no run replies "not found", so the API falls back to history as today. An entity that is finishing (writing the failure, finishing the history, removing the row) also answers "not found" but does not passivate: it passivates when that work is done, so its result is never dropped.
- The entity's supervision **always stops** the executor and publishes a `SupervisionEvent` (`ExecutorSupervision.CreateStopping`; `WorkflowSupervisor` keeps its own strategy). A restart would lose the executor's state and hang the run, and escalating would restart the entity.
- `remember-entities` is off, idle passivation is off, and an entity passivates only once its run is over. Shard count is fixed at 100 (`ExecutionShards.NumberOfShards`); never change it in a running cluster. Shard state is `ddata`, on the `worker` role; other nodes run a proxy.
- The row is removed only after the executor has stopped in a terminal state (the executor stays up for its terminal grace period, 60s by default, so the row lives that long after the run ends). Before removing it the entity reads history: if it is not terminal (the executor's own status write failed) the entity writes the terminal state, end time and the error it got from the executor's terminal event (already redacted); a status that is already terminal is never overwritten. That write and the removal are retried with growing backoff (1s, doubling, at most 30s) until they succeed or the entity stops; an entity that stops first releases the row, and recovery finishes the job.
- **An executor that stops with no terminal state on a healthy node is not resumed.** Resuming would repeat the crashing step on every scan. The entity confirms it still owns the row with `TryClaim(self -> self)`: if so it fails the run (reason "The workflow executor stopped unexpectedly...", not the "node stopped" text) through the same path recovery uses; if not (ownership was lost) it writes nothing and publishes no terminal event. A store error is retried with the same backoff. Resume is only for node failure.
- A run that leaves a node without a terminal event (its row released when the entity stopped, or ownership lost) is announced on that node's `EventStream` as `ExecutionLeftNode` (local only, never sent to another node). `ExecutionMetricsRecorder` drops the run from its running set and the active gauge without counting an outcome, and ignores a run it never counted.
- Rebalancing must never kill a run: new shards go to the worker with the fewest shards, and a rebalance moves only shards that `GetClusterShardingStats` shows with no entities (incomplete stats: nothing moves). A shard that gets its first entity between the stats and the handoff is still stopped; its run is then released and recovered, not lost.

## Recovery

A cluster singleton (on worker nodes) compares ownership rows with current members, on `MemberRemoved`, at startup and on a slow timer. A row is orphaned when its owner is `released` (the entity stopped with the run unfinished and gave the row back) or is not a current member by full unique address. For an orphan it sends `RecoverExecution` to the region. The entity claims the row (compare-and-swap on the old owner), then:

- history already terminal: removes the row;
- resumable with a usable checkpoint: restarts the executor from it;
- resumable with a checkpoint saying it was resumed three times without completing a node: **Failed**, naming that;
- otherwise: writes **Failed** (end time, reason "The node running this execution stopped ...") to history, creating the record if missing, publishes the normal terminal events, then removes the row. If history can't be written the row is released, so the next scan retries.

Only members **removed** by the split-brain resolver count as gone, never merely unreachable ones. An owner must have been absent for the down-removal margin (25s by default, a little over the resolver's `stable-after`) before its rows are acted on; this counts from the removal, or from the first scan that missed it, so a singleton that has just moved or started waits too.

A node that is downed stops its host process, so the orchestrator restarts it.

## Graceful shutdown (plan 4.4.6)

Configured by `Cluster:DrainTimeoutSeconds` (default 30, must be 0 or more; 0 skips the wait). It starts as soon as the host begins to stop (`ApplicationStopping`), not when `ClusterHostedService.StopAsync` gets its turn: the web server stops first and waits for open requests, so an "execute and wait" could use up the time the drain needs. Before CoordinatedShutdown:

1. The node is marked **draining** (`NodeDrain`). It then starts no run: an entity asked to place one sends it back to the region with a **new** execution id and the original requester (so it lands on another shard, and the caller gets the new id), and counts a hop in `PlaceExecution.Hops`. After 10 hops (a cluster that is all draining, or one node) the requester gets a `Status.Failure` saying the cluster is shutting down, instead of a loop. A `RecoverExecution` is ignored (the next scan asks again). Status and cancel keep working.
2. It waits until no run executing on the node is unfinished, or the timeout passes. Entities count themselves in when they accept a run and out when its end is **in history** (the executor announces the end first, saves it, then sends `ExecutionEndRecorded`; leaving in between would make recovery fail or repeat a finished run). A run that has ended and only waits out its grace period or its row removal doesn't hold the drain up. The wait is a `TaskCompletionSource`, not polling.
3. CoordinatedShutdown runs as before. A run still unfinished has its entity stop and release its row, and another node's recovery fails it (the default) or resumes it (`ResumeOnFailover`, from the last checkpoint, without repeating completed steps).

A node that was downed or removed (or is leaving already) skips the drain: its runs are being recovered elsewhere. The drain also ends if the node is removed while it waits.

Timeouts. `HostOptions.ShutdownTimeout` is raised to at least drain + 30s when clustering is on (a larger configured value is kept); the 30s covers the cluster leave and shard handoff. The shard `handoff-timeout` is set to 15s (entities stop in moments), and the `cluster-sharding-shutdown-region` shutdown phase to 20s, because Akka's default of 10s is shorter than a handoff may take and would abandon it. **An orchestrator's termination grace period (for example Kubernetes `terminationGracePeriodSeconds`) must be at least drain + 30s**, or the process is killed in the middle of the drain and its runs are recovered as for a crash, after the down-removal margin.

## Webhooks and database connections

Postgres migration 7 adds `webhook_registrations` and `db_connections`. Both repositories read the database on every call, and neither the dispatcher, the designer endpoints nor `DefaultDbConnectionFactory` caches, so there is nothing to invalidate between nodes. Ids are case-insensitive through a unique index on `lower(id)`; inserts are single `ON CONFLICT` statements, so two nodes can't both register an id.

- Connection strings are encrypted with `IConnectionStringProtector` (Data Protection), so the nodes must share their keys. A row that can't be decrypted is listed as disabled. Webhook signing secrets are encrypted with the same keys by `SecretWebhookRegistrationRepository`, which wraps any provider's repository; one that can't be decrypted makes every signed request fail with 401.
- **Postgres wins over `Workflow:Database:ConnectionStore`.** That SQLite file exists on one node, and a run can execute on any. The setting is ignored with a startup warning, and connections in an existing file aren't copied. A composite provider with a Postgres part uses that part.
- Configured connections are written to the table at each start and replace a stored one that differs, so a password changed in the configuration takes effect. One removed from the configuration stays until it is deleted through the API: a node with an outdated configuration must not remove it for the others.
- The first encryption key is created under the distributed lock (`DataProtectionKeys.EnsureKeysAsync`), before the connections are seeded. Otherwise nodes that start together would overwrite each other's key, or fail to start.

## Table catalog

The table definitions that Linq Studio imports or edits are in `table_catalog` (Postgres migration 8, `PostgresWorkflowTableCatalog`), one row per connection and table. The rules are those of the connections: every call reads the database, both parts of the key are case-insensitive through one unique index on `lower()`, and an upsert is a single statement. The composite provider uses its Postgres part. SQLite has the same table (migration 9), mainly so that definitions survive a restart.

- **Deleting a connection deletes its table definitions** (`RemoveConnectionAsync`, for every store). They describe the database behind the connection; kept, they would show up under a later connection with the same name. The two deletes aren't one transaction, and an import still running on another node can add rows after them: such leftovers show up only if the name is used again.
- There is no foreign key to `db_connections`: the API accepts table definitions for a connection that isn't saved.
- An import adds and updates tables but, as before, doesn't remove those that no longer exist in the database.

## A node that wakes up late

A frozen or cut-off process can continue after its runs were recovered. Before it writes a run's status or its variable updates, the executor (and the entity) asks the store whether the row still names this node (`TryClaim(self -> self)`); if not, nothing is written. The check and the write are two steps, so a freeze exactly between them isn't covered. Node history rows aren't checked: they record what really ran. A resumable run can't start another node (its checkpoint is refused); another run can, until the process notices its removal and stops.

## Not covered here

Per-node state that doesn't follow the cluster: in-memory blob store, installed modules, metrics, rate limits.
