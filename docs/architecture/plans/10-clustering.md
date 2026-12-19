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

Non-resumable runs write no checkpoints and have no extra latency per node.

## Placement

- `WorkflowSupervisor` validates and creates the id as today. With clustering on, it sends the run to the `execution` shard region instead of `Context.ActorOf`. The entity (`ExecutionEntity`, id = execution id) owns the row and is the parent of an ordinary `WorkflowExecutor`.
- Status and cancel go through the region. An entity with no run replies "not found", so the API falls back to history as today.
- `remember-entities` is off, idle passivation is off, and an entity passivates only once its run is over. Shard count is fixed at 100 (`ExecutionShards.NumberOfShards`); never change it in a running cluster. Shard state is `ddata`, on the `worker` role; other nodes run a proxy.
- The row is removed only after the executor has stopped in a terminal state (the executor stays up for its terminal grace period, 60s by default, so the row lives that long after the run ends; a crash then only leaves a row whose history is terminal).
- Rebalancing must never kill a run: new shards go to the worker with the fewest shards, and a rebalance moves only shards that `GetClusterShardingStats` shows with no entities (incomplete stats: nothing moves). A shard that gets its first entity between the stats and the handoff is still stopped; its run is then released and recovered, not lost.

## Recovery

A cluster singleton (on worker nodes) compares ownership rows with current members, on `MemberRemoved`, at startup and on a slow timer. A row is orphaned when its owner is `released` (the entity stopped with the run unfinished and gave the row back) or is not a current member by full unique address. For an orphan it sends `RecoverExecution` to the region. The entity claims the row (compare-and-swap on the old owner), then:

- history already terminal: removes the row;
- resumable with a usable checkpoint: restarts the executor from it;
- otherwise: writes **Failed** (end time, reason "The node running this execution stopped ...") to history, creating the record if missing, publishes the normal terminal events, then removes the row. If history can't be written the row is released, so the next scan retries.

Only members **removed** by the split-brain resolver count as gone, never merely unreachable ones. An owner must have been absent for the down-removal margin (25s by default, a little over the resolver's `stable-after`) before its rows are acted on; this counts from the removal, or from the first scan that missed it, so a singleton that has just moved or started waits too.

A node that is downed stops its host process, so the orchestrator restarts it.

## Not covered here

Per-node state that doesn't follow the cluster: in-memory blob store and webhook registrations (Postgres has no webhook store), installed modules, metrics, rate limits.
