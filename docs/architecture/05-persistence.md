# Persistence and the stores

> How the engine uses its stores: what each store is for, what is written during a run and in which order, what each
> provider can do, and how to change the schema. Written from the source at commit `a9b00d7`
> (`feature/workflow-engine`, 2026-12-27). Source of truth:
> [`Workflow.Persistence/Abstractions`](../../Workflow.Persistence/Abstractions),
> the provider projects `Workflow.Persistence.*`, and the registration in [`Program.cs`](../../Workflow.Api/Program.cs).

**Contents:** [The parts](#1-the-parts) · [Choosing a provider](#2-choosing-a-provider) ·
[The life of a run](#3-the-life-of-a-run-as-store-calls) · [What each provider supports](#4-what-each-provider-supports) ·
[Guarantees](#5-what-is-guaranteed-and-what-isnt) · [Schema](#6-the-schema-and-changing-it) ·
[How to add something](#7-how-to-add-something)

**In short:**

- One object, `IPersistenceProvider`, gives access to all stores. A store that a provider doesn't have is `null`.
- A run is on record before it runs. Its begin and its end are single conditional writes, so of several callers one wins.
- Steps are recorded as they finish, but a lost step record doesn't stop a run.
- A waiting run is only rows in the database. No process has it in memory.
- SQLite, Postgres and SQL Server have everything. NATS has the basics, S3 only blobs.

---

## 1. The parts

```mermaid
flowchart LR
    subgraph Users["Who uses them"]
        API["API endpoints"]
        ST["RunStarter<br/>API and webhook starts"]
        SUP["WorkflowSupervisor"]
        EX["WorkflowExecutor<br/>SubGraphExecutor"]
        CL["ExecutionEntity<br/>RecoveryCoordinator<br/>(cluster)"]
        CU["SingleNodeRunCleanupService<br/>(no cluster)"]
        SND["CompletionNoticeSender"]
        HOST["Host: keys, settings,<br/>modules, scripts"]
    end
    subgraph Provider["IPersistenceProvider"]
        W["Workflows"]
        AU["Audit"]
        H["ExecutionHistory"]
        O["ExecutionOwnership"]
        RW["RunWaits"]
        CN["CompletionNotices"]
        V["Variables"]
        B["Blobs"]
        WH["Webhooks"]
        L["Locks"]
    end
    subgraph Extra["Made by the SQL providers"]
        DC["Connection registry<br/>Table catalog"]
    end
    API --> W & AU & H & RW & V & WH & CN & DC
    ST --> H
    SUP --> W & H & O & RW
    EX --> H & V & O & RW
    CL --> O & H & RW
    CU --> L & H & O
    SND --> CN
    HOST --> B & L & DC
```

| Store | Interface | What it keeps | Who uses it |
| --- | --- | --- | --- |
| Workflows | `IWorkflowRepository` | The current definition of each workflow and, if `SupportsRevisions`, every saved revision | Workflow endpoints; `WorkflowSupervisor` loads the definition of each run |
| Audit log | `IAuditLog` | Who changed a workflow or cancelled a run | Written by the workflow store itself, and by `ActorWorkflowExecutionService` before a cancel. Read by `/api/v1/audit` |
| Execution history | `IExecutionHistoryRepository` | One record per run, and one per outcome of a node | `RunStarter` (accept), `WorkflowExecutor` (begin, nodes, end), `SubGraphExecutor` (nodes in bodies), clean-up and recovery, status and history endpoints |
| Ownership | `IExecutionOwnershipStore` | Which server has an unfinished run, and the run's last checkpoint | `ExecutionEntity`, `RecoveryCoordinator`, `ExecutionCheckpointSink`. On a single server only for runs that wait |
| Run waits | `IRunWaitStore` | What a run waits for, and the answers | `WorkflowExecutor.Waits.cs`, the signal endpoint, whoever wakes runs |
| Completion notices | `ICompletionNotices` | Messages to send because a run ended | Written by the history store with the end; sent by `CompletionNoticeSender` |
| Variables | `IVariableStore` | Global, workflow and execution variables, one row per version | Variable endpoints; the executor reads them at the start and writes updates |
| Blobs | `IBlobStore` | Files by key: Data Protection keys, settings, module packages and state, script libraries and approvals, compiled assemblies, spill | The host and the modules. The engine doesn't use it directly |
| Webhooks | `IWebhookRegistrationRepository` | Webhook id, workflow, methods, signing secret | `WebhookDispatcher` and the webhook endpoints |
| Locks | `IDistributedLock` | Named leases with a fencing token | `single-node-host` (clean-up without a cluster) and `dataprotection-keys` (first key) |
| Database connections | `IDbConnectionRegistry` | Named connection strings for the database modules | Connection endpoints, database modules |
| Table catalog | `IWorkflowTableCatalog` | Table definitions for Linq Studio | Linq endpoints and compiler |

- The last two aren't members of `IPersistenceProvider`, so that the abstraction doesn't depend on the database modules.
  The SQL providers have `CreateDbConnectionRegistry` and `CreateTableCatalog` instead, and the host calls them.
- `IExecutionStateStore` (snapshots of paused and ended runs) is not part of persistence. It is always in memory.

---

## 2. Choosing a provider

`BuildPersistenceProvider` in `Program.cs` reads `Persistence:Provider`.

| Value | Provider | Needs |
| --- | --- | --- |
| `sqlite` (default) | `SqlitePersistenceProvider` | `Persistence:ConnectionString`. `appsettings.json` has `:memory:`, which is lost when the process ends. A file has a [write-ahead log](changes/sqlite-write-ahead-log.md) unless `Persistence:WriteAheadLog` is `false` |
| `postgres` | `PostgresPersistenceProvider` | `Persistence:ConnectionString` |
| `sqlserver` | `SqlServerPersistenceProvider` | `Persistence:ConnectionString` of an existing database, and optionally `Persistence:ServerVersion`: [SQL Server](changes/sql-server.md) |
| `nats` | `NatsPersistenceProvider` | `Persistence:ConnectionString`, a NATS URL with JetStream |
| `composite` | `CompositePersistenceProvider` | `Persistence:Composite:Workflows`, and optionally `ExecutionHistory`, `Variables`, `Blobs`, each with `Provider` and `ConnectionString` (and `ServerVersion` or `WriteAheadLog`) |
| anything else | none | The server doesn't start |

S3 can't be chosen here, also not for `Composite:Blobs`. `S3PersistenceProvider` exists for hosts that wire it up themselves.

### S3 as file storage

A host adds it with `AddS3BlobStore(new S3Configuration { … })` and calls `InitializeAsync`, which creates the bucket if it isn't there.

| Setting | For |
| --- | --- |
| `BucketName`, `Region` | Always with AWS |
| `EndpointUrl`, `UsePathStyle` | MinIO and other servers that speak S3 |
| `AccessKey`, `SecretKey` | Signing in with a key. Set both or neither |
| `RoleArn`, `ExternalId` | Signing in with a role that the identity of the server takes on |
| `SignIn` | `Hosted`, `Role` or `Keys`. Without it: what is set decides, and if nothing is, `Hosted` |

- **Without keys it uses the identity of the server**: the role of the machine, container or pod. See
  [Signing in to AWS](changes/t5-aws-sign-in.md).
- **That identity belongs to the server, and every author can use it** through an S3 node without keys. Then they can also read and change what
  DotFlow keeps in this bucket, such as its encryption keys. Use a key or a role that only the file storage has to keep it apart.

At startup, `InitializeAsync` runs the migrations (or creates the buckets) before the server takes requests. After that the
first Data Protection key is created, and connections from the configuration are stored.

### What the composite does

It keeps nothing itself. It passes each member on to one of its parts:

```mermaid
flowchart LR
    C[CompositePersistenceProvider]
    C -->|"Workflows, Audit"| PW["Workflows part"]
    C -->|"ExecutionHistory, ExecutionOwnership,<br/>RunWaits, CompletionNotices"| PH["ExecutionHistory part"]
    C -->|Variables| PV["Variables part"]
    C -->|Blobs| PB["Blobs part"]
    C -->|"Webhooks, Locks"| PF["the first part that has them"]
```

- **What changes together stays together.** The audit log goes with workflows, and ownership, waits and notices go with history,
  because they are written in one transaction.
- `ExecutionHistory` and `Variables` use the `Workflows` settings if they aren't given. **`Blobs` doesn't:** without it, blobs
  are in memory, and the Data Protection keys with them. Set it, or keep the keys in a folder ([secrets](../secrets.md)).
- Connections and the table catalog come from the first Postgres or SQL Server part. A SQLite part isn't used for them.
- There is no transaction across parts. Purging a workflow only removes what is in the workflows part's own database.

### What the host adds around the stores

| Wrapper | What it does |
| --- | --- |
| `SecretVariableStore` | Encrypts secret variables, and keeps no earlier values of them: `ReplaceVariableAsync` instead of one more version |
| `SecretWebhookRegistrationRepository` | Encrypts signing secrets |
| `InMemoryBlobStore`, `InMemoryWebhookRegistrationRepository`, `InProcessDistributedLock` and the in-memory connection registry and table catalog | Stand in for what the provider doesn't have |

---

## 3. The life of a run as store calls

### Which write decides

These kinds of write make the important decisions. All are safe with several servers on one database.

| Technique | Where | The answer |
| --- | --- | --- |
| **Conditional write**: one statement that only matches the expected state | Begin, end, claim, checkpoint, saving a workflow revision, taking a notice | The number of rows it changed |
| **Unique key** | Run id at accept, idempotency key, one notice per run, one ownership row per run | The insert goes through once |
| **Turn-taking**: writers of one variable wait for each other | Setting a variable: the write lock in SQLite, an advisory lock in Postgres, an application lock in SQL Server, a compare-and-set in NATS | Each write gets its own version |
| **Replacing in one step**: the new value and the end of the earlier versions | A new value of a secret: one transaction under the same lock in SQLite, Postgres and SQL Server, one rollup message in NATS ([how](changes/secret-replacement.md)) | Readers get the old value or the new one, never none |
| **Transaction that locks the run's record first** | Park, answer, settle, wake, put back; the end locks it with its update | What it reads under the lock can't change |

The order of locks is always the same: the run's row in `executions` first, then its waits, ownership row and notice. Another order can
deadlock on Postgres and SQL Server. On SQLite, `BeginTransactionAsync` takes the write lock of the whole database at once.

An answer such as "no, somebody else has it" is a return value. An exception means that nobody knows whether the write went through,
so these calls can be repeated.

### On a single server

```mermaid
sequenceDiagram
    participant C as Caller
    participant R as RunStarter
    participant S as WorkflowSupervisor
    participant X as WorkflowExecutor
    participant H as ExecutionHistory
    participant O as Ownership and RunWaits
    C->>R: start
    R->>H: AcceptExecutionAsync: Pending, without inputs
    Note over R,H: if this fails, nothing runs
    R->>S: CreateWorkflowInstance with the run's id
    S->>S: load the definition (Workflows), validate
    S->>X: create the executor
    S-->>C: execution id
    X->>X: read global and workflow variables
    X->>H: BeginExecutionAsync: Pending to Running
    Note over X,H: true for one executor, no step runs before it
    loop each node
        X->>H: RecordNodeExecutionAsync (not waited for)
    end
    opt a wait node is reached
        X->>O: TryCreateAsync: the ownership row
        X->>O: SettleAsync: is it answered already?
        X->>O: TryParkAsync, when only waits are left
        Note over X,O: checkpoint, owner "waiting", state Waiting
        Note over X: the executor stops
        C->>O: SignalAsync: the answer
        S->>O: TryWakeAsync: Waiting to Running
        S->>X: create an executor from the checkpoint
        X->>O: SettleAsync: how did it end?
    end
    X->>H: EndExecutionAsync: state, error, outputs
    Note over H: same transaction: waits removed, notice added
    S->>O: TryRemoveAsync, if there is an ownership row
```

1. **Start.** With an `Idempotency-Key`, `FindByRequestKeyAsync` looks for an earlier run first. The accept can still fail on the unique
   key if an equal request was faster; then its run is returned. Inputs are left out here, because it isn't known yet which are
   secret. Details: [G3](changes/g3-run-record.md), [G5](changes/g5-idempotent-start.md).
2. **Begin.** Each executor has its own begin token. If the answer of a begin got lost, asking again with the same token gives `true` again.
3. **Nodes.** Each outcome is a row of its own: every loop round, branch and retry attempt. Rows are never updated.
4. **Variables.** What a node sets goes to the execution scope, the workflow scope or both (`VariableWriteMode`).
5. **Wait.** An executor parks its run only when nothing but waits is left and all its writes are done. The answer and the parking lock the
   same row, so one of them sees the other. Details: [W2](changes/w2-wait-store.md), [W5](changes/w5-single-server.md).
6. **Wake.** The endpoint that stores an answer tells the supervisor at once. A scan every 5 seconds (`FindDueAsync`) finds deadlines,
   and answers whose message got lost.
7. **End.** The first end stays, whoever writes it. The executor waits up to 2 seconds for node records, so that they are normally there
   before the end is. Outputs: [G4](changes/g4-final-outputs.md).
8. **Notice.** `CompletionNoticeSender` takes due notices with a lease of 60 seconds and reports the result. Details: [G6](changes/g6-completion-notices.md).

### In a cluster

The calls to history are the same. What is new is the ownership row: it exists from before the start until after the end, and says which
server may write about the run.

```mermaid
sequenceDiagram
    participant R as RunStarter, any server
    participant E as ExecutionEntity, one server
    participant X as WorkflowExecutor
    participant H as ExecutionHistory
    participant O as Ownership and RunWaits
    participant K as RecoveryCoordinator
    R->>H: AcceptExecutionAsync
    R->>E: PlaceExecution (through the supervisor)
    E->>O: TryCreateAsync: this server is the owner
    E->>X: start
    X->>H: BeginExecutionAsync
    loop only if the workflow has resumeOnFailover
        X->>O: TrySaveCheckpointAsync, before the next nodes start
    end
    X->>O: TryClaimAsync(self, self): is it still mine?
    X->>H: EndExecutionAsync
    X->>E: ExecutionEndRecorded, then the executor stops
    E->>O: TryRemoveAsync
    Note over K,O: if the server dies, the row stays
    K->>O: ListAsync, every 15 s
    K->>E: RecoverExecution (a new entity)
    E->>O: TryClaimAsync(dead owner, self)
    alt resumable, and the checkpoint can be used
        E->>X: start from the checkpoint
    else
        E->>H: EndExecutionAsync: Failed
    end
```

- **Owner** is the server's address and an id that is new for every process. A restarted process is another owner.
- **"Still mine?"** is a claim from the owner to itself. It is asked before the end and before variables are written, so a server that was cut off
  can't overwrite what the new owner wrote.
- **A planned stop** sets the owner to `released`. Recovery takes such rows at once, and rows of dead servers 25 seconds after they left the cluster.
- **Parked runs** have the owner `waiting`. `ListAsync` leaves them out, so recovery doesn't touch them. The coordinator scans for due ones every
  5 seconds, and an entity takes them with `TryWakeAsync` ([W4](changes/w4-park-and-wake.md)).
- **A checkpoint** holds the definition, inputs, variables, outputs and the state of each node. While a loop, branch, try/catch or other construct is
  running, it only says that the run can't be resumed.

More: [clustering guide](../clustering.md), [plan 14](plans/14-durable-wait.md#a-waiting-run-is-a-row).

### After a crash

| The run was | Single server | Cluster |
| --- | --- | --- |
| `Pending` for more than 5 minutes | `Failed`, never started. By `SingleNodeRunCleanupService` | The same, by `RecoveryCoordinator` |
| `Running` | `Failed` after the next start, once the old process's lease on `single-node-host` is over (up to 60 s) | Resumed with `resumeOnFailover` and a usable checkpoint, otherwise `Failed` |
| `Waiting` | Nothing to repair. The next process wakes it when it is due | The same |
| Ended, but the end wasn't written yet | As `Running` | As `Running` |

Each of these writes names the state it expects (`onlyFrom`) or checks the owner, so a run that ended in the meantime keeps its own end.

---

## 4. What each provider supports

| | SQLite | Postgres | SQL Server | NATS | S3 | Composite | Without the store |
| --- | :-: | :-: | :-: | :-: | :-: | --- | --- |
| Workflows | ● | ● | ● | ● | throws | workflows part | – |
| Revisions | ● | ● | ● | ● | | workflows part | Starting a given revision is refused |
| Audit log | ● | ● | ● | | | workflows part | Changes happen unrecorded; `/api/v1/audit` answers `400` |
| Run and node records | ● | ● | ● | ● | throws | history part | – |
| Idempotency keys | ● | ● | ● | | | history part | A start with a key is refused (`400`) |
| Completion notices | ● | ● | ● | | | history part | A start with a callback is refused (`400`); a warning at startup if endpoints are configured |
| Ownership and checkpoints | ● one machine | ● | ● | | | history part | With `Cluster:Enabled` the server doesn't start |
| Run waits | ● | ● | ● | | | history part | The workflow starts, and the wait node fails and says why. So does the node that makes signal addresses |
| Variables | ● | ● | ● | ● up to 64 versions | throws | variables part | – |
| Blobs | ● | ● | ● | ● | ● | blobs part | In memory; the server warns that the keys will be lost, and spill to `Blob` is refused |
| Presigned blob URLs | | |  | | ● | blobs part | Throws `NotSupportedException` |
| Webhooks | ● | ● | ● | | | first part that has them | In memory |
| Locks | ● | ● | ● | | | first part that has them | Held in this process only: a second server on the same store would fail the first one's runs |
| Connections, table catalog | ● | ● | ● | | | the Postgres or SQL Server part | In memory. Connections can be kept in a file with `Workflow:Database:ConnectionStore` |

**In memory** means one of two things:

- **SQLite with `:memory:`** has all stores and behaves like a file, but its data ends with the process. This is the default setting.
- **The in-memory classes** replace single stores, as in the last column. `InMemoryExecutionOwnershipStore` is only used by tests. There is no
  in-memory provider, and an empty `Persistence:Provider` isn't a supported way to run the API.

**SQLite in a cluster** works only if all servers run on one machine and open the same file. The server warns about it. SQLite lets one
connection write at a time, so it does less than the servers do: see its [write-ahead log](changes/sqlite-write-ahead-log.md#measured).

**NATS** keeps JSON documents in key-value buckets and has no transactions across keys. Its conditional writes compare the key's revision. Queries
read all keys of a bucket, except for variables, which only read those of their scope. Keys only take some ASCII characters, so `NatsKeyText` encodes node ids and variable names.

---

## 5. What is guaranteed, and what isn't

| Write | How sure | If it fails |
| --- | --- | --- |
| Accept a run | Must succeed | The start is refused: `503`, or `500` for a webhook |
| Begin | Must succeed, tried for 1 minute | The run fails without having run a step |
| End | Tried until it is written, with pauses of 1 to 30 seconds | A single server's executor stays for it. In a cluster the entity goes on trying, then recovery. From the third attempt the outputs are left out |
| Save, delete, restore or purge a workflow | One transaction with its revision and audit row (not in NATS) | Nothing has changed |
| Cancel | The audit row first | The run goes on |
| Checkpoint | Must succeed, 3 attempts | The run fails; the nodes that waited for it don't start |
| Park a run | Tried until there is an answer | The run stays in memory |
| Answer to a wait | Must succeed | The caller gets `503` and sends it again |
| Notice about the end | Same transaction as the end | Then the run hasn't ended either, and it is tried again |
| Delivery of a notice | At least once, tried for 7 days | An administrator can retry it |
| Node record. The SQL stores save those that arrive at the same time together; one that is refused takes no other along | **Best effort**, once | A warning in the log; the run goes on, and its history has a gap |
| Record of a node in a loop, branch or other body | **Best effort**, once | **Not even logged.** The end of the run doesn't wait for it either |
| A new value of a secret variable | One step with dropping the earlier values, in NATS too | The old value is still there |
| Variables that a node sets. The SQL stores save all of them or none, for each scope | **Best effort**, once | A warning; the run goes on with the value in memory |
| Reading stored variables at the start | Once | A warning; the run goes on with declared values and inputs |

So the run record says for certain that a run happened and how it ended. The node records are a description, not proof.

### Encrypted and hidden

| Data | At rest |
| --- | --- |
| Checkpoints, answers to waits | Encrypted before they reach the store. They hold the real values, secrets included |
| Secret variables, webhook secrets, connection strings | Encrypted |
| Spill files | Encrypted, unless `Streaming:Spill:Encrypt` is off |
| Run inputs, outputs and errors, node records, execution variables | **Readable.** Values of secret variables and signal addresses are replaced with `••••••` first |
| Other variables, workflow definitions and revisions, the audit log, notices | Readable |
| Idempotent requests | Only a salted hash of the request is kept |

- The stores don't encrypt anything themselves, except the connection registry. Whoever calls them does.
- All of it uses ASP.NET Data Protection. **Without its keys, waiting runs can't go on and secrets can't be read.** Where the keys are:
  [secrets](../secrets.md#the-encryption-keys).
- `SecretRedactor` hides by name and by value. A secret that isn't declared as one is stored as it is.

### Nothing is cleaned up by age

There is no retention. Runs, node records, variable versions, revisions, audit rows and delivered notices stay for good. NATS only keeps the last
64 versions of a variable. These are the only things that are removed:

| What | When |
| --- | --- |
| Waits, and the ownership row of a parked run | The run ends |
| Other ownership rows | The run has ended and its executor has stopped |
| Earlier values of a secret variable | Each new value, in the same step |
| Spill | Some time after the run ends ([spill](03-streaming-and-spill.md#7-spill-stores-and-cleanup)) |
| A workflow with its revisions, runs, node records, waits, sent notices, and the variables of the workflow and its runs | Someone purges it (`DELETE …?purge=true`). Audit rows and notices still to be sent stay. NATS keeps the runs and variables too |
| Variables, webhooks, connections, blobs | Someone deletes them |

---

## 6. The schema, and changing it

```mermaid
erDiagram
    workflows ||--|{ workflow_revisions : "one per save"
    workflows ||--o{ executions : "is run as"
    executions ||--o{ execution_nodes : "one per outcome"
    executions ||--o| execution_ownership : "while unfinished"
    executions ||--o{ run_waits : "waits for"
    executions ||--o| completion_notices : "its end is told"
    workflows ||--o{ audit_log : "who changed it"
    executions ||--o{ audit_log : "who cancelled it"
    workflows ||--o{ variables : "workflow scope"
    executions ||--o{ variables : "execution scope"
    workflows ||--o{ webhook_registrations : "is started by"
    db_connections ||--o{ table_catalog : "has tables"

    workflows {
        id id PK
        json definition "the current one"
        int revision
        bool is_active "false: deleted, can be restored"
    }
    workflow_revisions {
        id workflow_id PK
        int revision PK
        json definition
        text saved_by
    }
    executions {
        id id PK
        id workflow_id
        int workflow_revision
        text state
        id begin_token "which executor began it"
        text request_caller UK "with request_key"
        text request_key UK
        text callback_endpoint
        json inputs
        json outputs
        text error
    }
    execution_nodes {
        int id PK
        id execution_id
        text node_id
        text state
        json inputs
        json outputs
        text loop_id
        int loop_iteration
    }
    execution_ownership {
        id execution_id PK
        text owner "a server, released or waiting"
        bool resumable
        int sequence "of the checkpoint"
        bytes checkpoint "encrypted"
    }
    run_waits {
        id execution_id PK
        text node_id PK
        bool open "parked at this wait"
        time deadline
        time answered_at
        bytes payload "encrypted"
        time timed_out_at
    }
    completion_notices {
        id id PK
        id execution_id UK
        text endpoint
        text state
        time next_attempt_at
        id lease
    }
    variables {
        int id PK
        text scope_kind UK
        id scope_id UK "null: global"
        text name UK
        int version UK
        json value
    }
    audit_log {
        int id PK
        text action
        id target_id
        text actor
        bool actor_verified
    }
    webhook_registrations {
        text webhook_id "unique, ignoring case"
        id workflow_def_id
        text secret_key "encrypted"
    }
    db_connections {
        text connection_id "unique, ignoring case"
        text connection_string_encrypted
    }
    table_catalog {
        text connection_id "unique with table_name"
        text table_name
        json columns
    }
```

- Two more tables stand alone: `blobs` (`blob_store` in SQLite) and `distributed_locks`.
- **The lines are ids, not foreign keys.** The database has no foreign keys. What belongs together is removed by code in `PurgeAsync`.
- The same data has other types in each database:

| | SQLite | Postgres | SQL Server |
| --- | --- | --- | --- |
| Ids | `TEXT` | `UUID` | `UNIQUEIDENTIFIER` |
| Times | `TEXT`, ISO 8601 in UTC, compared as text | `TIMESTAMPTZ` | `DATETIMEOFFSET(7)` |
| JSON | `TEXT` | `JSONB` | `NVARCHAR(MAX)`; lists of names `JSON` where the server has it |
| Yes or no | `INTEGER` | `BOOLEAN` | `BIT` |

### Migrations

FluentMigrator applies them in `InitializeAsync`. They are in `Migrations/` of each SQL provider, one class per file, named
`Migration_NNN_Name` with `[Migration(NNN)]`. Each has an `Up` and a `Down`.

**Each provider has its own numbers.** The same change has a different number in each:

| Change | SQLite | Postgres |
| --- | :-: | :-: |
| First tables, indexes, blobs, node context | 1–4 | 1–4 |
| Webhooks, database connections | 5, 6 | 7 |
| Locks | 7 | 5 |
| Ownership | 8 | 6 |
| Table catalog | 9 | 8 |
| Revisions | 10 | 9 |
| Audit log | 11 | 10 |
| Begin token | 12 | 11 |
| Idempotency key and correlation | 13 | 12 |
| Notices | 14 | 13 |
| Waits | 15 | 14 |
| [Ids ignore case](changes/sql-store-ids-and-races.md) | 16 | not needed |
| [Errors of any length](changes/long-errors.md) | not needed | 15 |

SQL Server came later. Its migration 1 has all of this at once; from then on it has numbers of its own.

- Never change a migration that has been released. Add a new one, and look at open branches for numbers that are taken.
- During a rolling update, old and new servers use one database. Add columns that can be null or have a default, and don't rename or drop any that
  an older version uses.
- On Postgres and SQL Server, a lock lets one server migrate while the others wait. SQLite has no such lock.
- The checkpoint format is versioned separately, in the bytes: see [W1](changes/w1-checkpoint-upgrades.md).

### Queries: linq2db is the rule

SQL stores use `WorkflowDataConnectionFactory.Create()`, one connection per call (or per batch, for what goes through a `WriteQueue` or `ReadQueue`), with the tables of `WorkflowDataConnection` and the entity classes in
`Data/Entities`. The stores have no raw SQL. What linq2db has no method for is a small function in `PostgresFunctions`, `SqliteFunctions` or `SqlServerFunctions`,
which linq2db puts into its own SQL. If you ever need more than that, only that statement is SQL, it runs through the same connection, and a comment says why.
`PRAGMA journal_mode` in `SqliteMigrationRunner` is a setting, not a query, and stays. Migrations are SQL too.
In SQL Server there is one exception: the part of `JsonTable` that reads rows from JSON is text, made from the mapping. These stores go through `RunAsync` of the factory instead of `Create()`, which repeats a call that the server ended to resolve a deadlock.
The pitfalls are listed in [linq2db stores](changes/linq2db-stores.md#for-whoever-writes-the-next-store).

### Contract tests

A contract is an abstract test class. Each provider has a subclass that supplies its store, so all of them must behave the same.

| Contract (in [`Workflow.Tests/Persistence`](../../Workflow.Tests/Persistence)) | Runs against |
| --- | --- |
| `ExecutionRecordContract`: accept, begin, end, outputs, request keys | SQLite, Postgres, SQL Server, NATS, and the tests' in-memory history |
| `WorkflowRevisionContract` | SQLite, Postgres, SQL Server, NATS |
| `AuditLogContract` | SQLite, Postgres, SQL Server |
| `CompletionNoticesContract` | SQLite (file and memory), Postgres, SQL Server |
| `RunWaitStoreContract` | SQLite (file and memory), Postgres, SQL Server |
| `ExecutionOwnershipStoreContract` | SQLite, Postgres, SQL Server, in memory |
| `Locks/DistributedLockContract` | SQLite, Postgres, SQL Server, in process |
| `VariableStoreContract` | SQLite, Postgres, SQL Server, NATS |

`PostgresRoundTripTests` and `SqlServerRoundTripTests` count the commands that some calls send, so that a loop around a query doesn't come back.

`SqlProviderContract` (all stores on the usual path) and `SharedRegistrationContract` (webhooks, connections and tables with several servers) run against
Postgres and SQL Server. SQLite and NATS have tests of their own (`SqliteProviderTests`, `NatsProviderTests`, the `*BlobStoreTests`). The subclasses for
Postgres, SQL Server and NATS are in `Workflow.Tests.Integration/Persistence` and need Docker.

Test stores, not stand-ins: an in-memory fake doesn't have the races and column limits of a database.

---

## 7. How to add something

### A store method

1. Add it to the interface. Say in its comment what each result means, and what a repeated call gives.
2. Decide which write decides. Prefer one conditional statement. If it takes more, use a transaction, and lock the run's row first if it is about a run.
3. If the schema changes, add a migration **to each SQL provider** and change the entity.
4. Implement it in SQLite, Postgres and SQL Server in the same way, with linq2db. In SQLite, a method that writes uses `CreateForWritingAsync`.
5. Decide what NATS does: implement it, or refuse. Never ignore a request that can't be kept. Say so in the start request, not in the middle of a run.
6. Update the test stand-ins, such as `InMemoryExecutionHistory`.
7. Add tests to the contract: the normal case, a repeated call, and several callers at once.
8. Does it store values from a run? Hide or encrypt them before the call.
9. Does it write rows that belong to a workflow or run? Remove them in `PurgeAsync` of each SQL provider.
10. Update this page, and add a [change page](changes/README.md).

### A provider

1. Create `Workflow.Persistence.<Name>`, referencing `Workflow.Persistence`, and implement `IPersistenceProvider`.
2. Implement `Workflows`, `ExecutionHistory` and `Variables`. They are required.
3. Return `null` for what you don't have, and `false` from `SupportsRevisions` and `SupportsRequestKeys`.
4. Offer the others only if you can keep these promises:

   | Member | Promise |
   | --- | --- |
   | `Audit` | Its rows are written in the transaction of the workflow change |
   | `CompletionNotices` | A notice is written in the transaction of the run's end |
   | `RunWaits` | One database with history and ownership; `EndExecutionAsync` removes the waits and a parked run's row |
   | `ExecutionOwnership` | Every change compares the owner, atomically, across machines |
   | `Locks` | They hold across processes, and are timed by the database's clock |

5. Make `InitializeAsync` safe when several servers start together and when it runs again.
6. Create the stores in the constructor. The host asks for optional stores before it calls `InitializeAsync`.
7. Add the name to `BuildPersistenceProvider` **and** `CreateProvider` (composite) in `Program.cs`.
8. Run every contract that applies, against the real server.
9. Add a column to the [table above](#4-what-each-provider-supports).

