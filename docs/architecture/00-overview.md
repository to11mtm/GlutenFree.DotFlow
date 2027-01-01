# Architecture overview

> How DotFlow is put together: processes, the engine, the module system, the project graph and
> persistence. Drawn from the source, not from the phase plans, and updated on 2026-12-25 for clustering, workflow
> revisions and the audit log (branch `feature/g2-audit-log`). An older visual version of this page, from before those
> three, is in [`overview.html`](overview.html). Open it in a browser.

**Contents:** [System overview](#1-system-overview) · [Inside a run](#2-inside-a-run) ·
[Module system](#3-module-system) · [Project layers](#4-project-layers) ·
[Persistence](#5-persistence) · [From save to history](#6-from-save-to-history) ·
[Several nodes](#7-several-nodes) · [Observations](#8-observations)

DotFlow is a visual workflow engine on .NET 10:

- A Blazor WebAssembly designer builds workflow graphs.
- An ASP.NET Core process stores and runs them. Several of them can form a [cluster](#7-several-nodes).
- Each run becomes a tree of Akka.NET actors that call pluggable modules (HTTP, SQL, files, cloud
  storage, scripts).
- Persistence is swappable per store.

| | |
| --- | --- |
| Projects | 29 in `Workflow.sln` |
| Target | `net10.0` throughout |
| Tests | ~2,400 xUnit/bUnit test methods in 3 suites |
| Key libraries | Akka.NET 1.6 (beta), linq2db, Roslyn, Jint, MoonSharp, Polly, LanguageExt |

---

## 1. System overview

Two processes, one engine, pluggable edges. Everything that executes lives in `Workflow.Api`:

- the HTTP surface
- the SignalR hub
- the Akka actor system
- the module registry
- the scripting engines

`Workflow.UI` only serves the WebAssembly bundle. The SPA then talks to the API directly.

```mermaid
flowchart TB
    subgraph Browser["User's browser"]
        Client["<b>Workflow.UI.Client</b><br/>Blazor WASM SPA<br/>Designer · Script Studio · LINQ Studio<br/>Execution Monitor · Module Manager · Settings"]
    end
    UIHost["<b>Workflow.UI</b><br/>ASP.NET host for the bundle<br/>:5277 / :7188"]
    Callers["<b>API clients & webhook senders</b><br/>SDK samples · third parties"]

    subgraph Api["Workflow.Api — one ASP.NET Core process (:5213)"]
        direction TB
        Endpoints["<b>HTTP endpoints</b><br/>API key / JWT · role policies<br/>rate limiting · Swagger<br/>/api/v1/* · /api/database/* · /webhooks/{id}"]
        Hub["<b>SignalR hub</b><br/>/hubs/workflow"]
        Bridge["ExecutionEventBridge<br/>(hosted service)"]
        ExecSvc["<b>Execution service</b><br/>ActorWorkflowExecutionService<br/>WebhookDispatcher → IWorkflowLauncher"]
        Hosted["<b>Hosted services</b><br/>module hot-reload · spill cleanup<br/>health checks"]
        subgraph Engine["Workflow.Engine — ActorSystem &quot;dotflow&quot;"]
            direction TB
            ES["EventStream"]
            Sup["WorkflowSupervisor"]
            Exec["WorkflowExecutor<br/>(one per run)"]
            Kids["Node & construct actors<br/>Node · Loop · Parallel · TryCatch<br/>Transaction · SubGraph · StreamRegion"]
        end
        Registry["<b>Module registry</b><br/>IModuleRegistry + PropertyBinder"]
        Modules["<b>Modules</b><br/>Flow · Transform · HTTP · File<br/>Database · Cloud · Script · Stream"]
    end

    subgraph Persist["Workflow.Persistence — IPersistenceProvider"]
        Stores["Workflows + revisions · Audit log<br/>Execution history · Variables<br/>Blobs · Webhooks · DB connections"]
        Backends["SQLite (default) · PostgreSQL · SQL Server · NATS · Composite"]
    end
    Outside["<b>Systems workflows reach</b><br/>REST APIs · SQL (Postgres/SQLite/SQL Server/Oracle)<br/>S3 · Azure Blob · local files · spill store"]

    UIHost -- "serves bundle" --> Browser
    Client -- "① REST / JSON" --> Endpoints
    Callers -- "REST calls, inbound webhooks" --> Endpoints
    Endpoints --> ExecSvc
    ExecSvc -- "② CreateWorkflowInstance" --> Sup
    Sup -- "③ spawn" --> Exec
    Exec -- "④ spawn per node / construct" --> Kids
    Kids -- "⑤ resolve moduleId, bind, ExecuteAsync" --> Registry
    Registry --> Modules
    Modules -- "⑥ HTTP · SQL · blob · file I/O" --> Outside
    Exec -- "⑦ publish lifecycle events" --> ES
    ES -- "⑧" --> Bridge --> Hub
    Hub -- "⑨ SignalR push" --> Client
    Exec -- "loads definitions, writes runs, node results, variables" --> Stores
    Endpoints -- "CRUD" --> Stores
    Stores --- Backends
```

**The run path, step by step**

1. The designer, an SDK or a third-party webhook calls `POST /api/v1/workflows/{id}/execute`.
   Authentication (API key or JWT) runs first, then a role policy such as `WorkflowExecutePolicy`.
2. `ActorWorkflowExecutionService` sends `CreateWorkflowInstance` to the singleton
   `WorkflowSupervisor`. Webhooks take the same route through `WebhookDispatcher` and
   `ActorWorkflowLauncher`.
3. The supervisor resolves the definition from `IWorkflowRepository` and spawns one
   `WorkflowExecutor` for the run. The executor hydrates variables from `IVariableStore`.
4. The executor walks the graph with `DispatchCore` and spawns a child actor per ready node. Each
   loop, parallel block, try/catch, transaction and streaming region gets its own supervising actor.
5. A `NodeExecutor` looks the node's `ModuleId` up in `IModuleRegistry`. It binds properties through
   `PropertyBinder`, which expands `{{…}}` templates, and then calls `ExecuteAsync`.
6. The module does real I/O: HTTP with Polly resilience, SQL via linq2db, S3 or Azure Blob,
   sandboxed file access, or a JS / C# / Lua script.
7. The executor records node results and status in `IExecutionHistoryRepository`. It publishes
   `NodeStateChanged`, `ProgressUpdate` and similar events to the Akka `EventStream`.
8. `ExecutionEventBridge`, a hosted service, subscribes to those events. It queues them on a
   channel so a slow client never blocks the engine, then forwards them to hub groups.
9. The SPA's `RealTimeClient` receives the pushes. The designer run overlay and the Execution
   Monitor update live.

Full detail: [01 — Execution lifecycle](01-execution-lifecycle.md).

---

## 2. Inside a run

Every control construct is its own actor. In the graph, control flow is just more nodes
(`builtin.loop.foreach`, `builtin.trycatch`, …). In the engine, each of those nodes becomes a
dedicated actor that owns a scoped sub-graph. Each construct therefore gets its own:

- timeout
- cancellation token, linked to its parent's
- failure boundary

```mermaid
flowchart TB
    Sup["<b>WorkflowSupervisor</b><br/>one per process · tracks active runs"]
    Exec["<b>WorkflowExecutor</b><br/>one per run · node states, variables, scopes<br/>DispatchCore: port-aware routing"]
    Node["<b>Node</b><br/>NodeExecutor"]
    Loop["<b>Loop</b><br/>LoopExecutorActor"]
    Par["<b>Parallel</b><br/>ParallelExecutionCoordinator"]
    TC["<b>Try / catch</b><br/>TryCatchExecutorActor"]
    Txn["<b>Transaction</b><br/>TransactionExecutorActor"]
    SR["<b>Stream region</b><br/>StreamRegionExecutor"]
    Mod["IWorkflowModule<br/>bind {{templates}} → ExecuteAsync"]
    Sub["<b>SubGraphExecutor</b><br/>runs one scoped slice of the graph"]
    SubNode["NodeExecutor × each node in scope"]
    Runner["<b>StreamRegionRunner</b><br/>Akka.Streams graph"]
    SMod["IStreamingWorkflowModule<br/>spills to ISpillStore"]

    Sup -- "CreateWorkflowInstance → spawn" --> Exec
    Exec --> Node & Loop & Par & TC & Txn & SR
    Node --> Mod
    Loop -- per iteration --> Sub
    Par -- per branch --> Sub
    TC -- per block --> Sub
    Txn -- the body --> Sub
    Sub --> SubNode -.-> Mod
    SR --> Runner --> SMod
    Node -. "NodeExecutionCompleted | Failed" .-> Exec
    Sub -. "SubGraphCompleted | Failed" .-> Loop
```

**Batch by default.** A trigger produces one run that traverses the graph once. Node outputs are
stored per node and port, and downstream inputs bind from them (`{{input}}`, `{{nodeId.port}}`,
`{{Variable.x}}`). Template expansion is opt-in per schema field, so upstream data can't read your
secrets. See [02 — Data binding & variables](02-data-binding-and-variables.md).

**Streaming regions (Phase 5.1).** `StreamRegionDetector` finds maximal groups of nodes joined by
stream-typed ports. It works from schemas only and ignores the designer's `RegionId` hint. Each
region runs as one Akka.Streams pipeline, and overflow spills to the configured `ISpillStore`.
Streaming-capable modules today:

- CSV / JSON read and write
- DB query and bulk insert
- map, query and aggregate
- stream from-items / collect

See [03 — Streaming & spill](03-streaming-and-spill.md).

**Expressions.** The default `IExpressionEvaluator` is Jint (sandboxed JavaScript). DynamicExpresso
is registered under the `"csharp"` key. Both sit behind `KeyedExpressionEvaluatorFactory`. Jint
backs `{{…}}` expressions, `builtin.condition` and `builtin.loop.while`.
It also evaluates
the conditions on connections ([conditional edges](../conditional-edges.md)).

---

## 3. Module system

One schema, three consumers. A module is a .NET type that implements `IWorkflowModule` and
publishes a `ModuleSchema`: ports, properties and validation rules.

- Built-in modules register at startup.
- Third-party modules arrive as `.wfmod` packages and load into an isolated, collectible
  `AssemblyLoadContext`.

All modules end up in the same registry, and the designer, the validator and the engine all read
the same schema.

```mermaid
flowchart LR
    subgraph Install["Install path for a plugin"]
        direction LR
        Pkg[".wfmod package<br/>manifest + DLLs"] --> Up["Upload endpoint<br/>POST /api/v1/modules/upload<br/>ModulePackageInstaller"]
        Up --> Read["ModulePackageReader<br/>manifest · engine SemVer gate"]
        Read --> Check["Pre-flight checks<br/>dependency ranges · StrongNameVerifier"]
        Check --> Load["AssemblyModuleLoader<br/>PluginAssemblyLoadContext"]
        Load --> Disc["ModuleDiscovery<br/>public IWorkflowModule types<br/>([WorkflowModule] optional)"]
    end
    Builtin["Built-in registration<br/>AddWorkflowModules() + host-wired<br/>Database · Cloud · Database.Linq · Transform.Script"]
    Hot["Hot reload (opt-in)<br/>FileSystemModuleWatcher → ModuleReloadService"]
    Reg["<b>IModuleRegistry</b><br/>versions · enable/disable<br/>ModuleSchemaComparer · ModuleDependencyResolver"]

    Disc -- register --> Reg
    Builtin --> Reg
    Hot -- reload changed assemblies --> Load

    Reg -- ModuleSchema --> Designer["Designer<br/>palette · property editors<br/>GET /api/v1/modules"]
    Reg -- ModuleSchema --> Val["ModuleAwareWorkflowValidator<br/>on save / import"]
    Reg -- ModuleSchema --> NE["NodeExecutor<br/>PropertyBinder → ExecuteAsync"]
    Reg --> State["IModuleStateStore<br/>file or repository"]
```

| Project | Modules it contributes | Notes |
| --- | --- | --- |
| `Workflow.Modules` | **Flow:** start, end, condition, switch, foreach, while, break, continue, parallel, fan-out, fan-in, partition, try/catch, throw, delay, passthrough.<br/>**Transform:** map, join, aggregate, query, JSON query, XML query, JSON transform, string, validate, split.<br/>**HTTP:** request, webhook trigger.<br/>**File:** read/write, CSV, JSON, XML, compress/decompress.<br/>**Stream:** from-items, collect.<br/>**Misc:** set/get variable, JSON value, log, script. | Also hosts the plugin machinery, the `PropertyBinder`, and the streaming primitives (`SpillableItemBuffer`, `BoundedAccumulator`). |
| `Workflow.Modules.Database` | query, execute, bulk insert, transaction | Raw-SQL family on linq2db (Postgres, SQLite, SQL Server, Oracle). |
| `Workflow.Modules.Database.Linq` | typed LINQ query (`builtin.database.linq`) | Roslyn-compiled, HMAC-signed, cached in the blob store. |
| `Workflow.Modules.Cloud` | S3, Azure Blob | Named storage connections. |
| `Workflow.Modules.Transform.Script` | typed C# transform (`builtin.transform.script`) | Built on `Workflow.Scripting.Roslyn`. |
| `Workflow.Scripting` (+ `.Lua`, `.Roslyn`) | executors behind `builtin.script` | JS (Jint), C# (Roslyn), Lua (MoonSharp); deny-by-default capabilities. |

Full detail: [04 — Modules, plugins & scripting](04-modules-plugins-and-scripting.md).

---

## 4. Project layers

Each project sits at its dependency depth: the longest path down to `Workflow.Core`. A project only
references projects at a lower depth. The `Workflow.` prefix is dropped below.

```mermaid
flowchart BT
    Core["<b>Core</b> — depth 0<br/>WorkflowDefinition · NodeDefinition · ModuleSchema · StreamItem"]

    Scripting["Scripting — 1"]
    Persistence["Persistence — 1"]
    Aws["Aws — AWS sign-in<br/>(no project refs)"]

    Lua["Scripting.Lua — 2"]
    Roslyn["Scripting.Roslyn — 2"]
    Modules["Modules — 2"]
    Providers["Persistence.Nats / S3 — 2"]

    Database["Modules.Database — 3"]
    Cloud["Modules.Cloud — 3"]
    TScript["Modules.Transform.Script — 3"]
    Engine["Engine — 3"]

    Linq["Modules.Database.Linq — 4"]
    Sql["Persistence.Sqlite / Postgres / SqlServer — 4"]

    Api["<b>Api</b> — host"]
    UI["UI → UI.Client<br/>(no project refs)"]

    Scripting --> Core
    Persistence --> Core
    Lua --> Scripting
    Roslyn --> Scripting
    Roslyn -. "compiled-assembly cache" .-> Persistence
    Modules --> Core & Scripting
    Providers --> Persistence
    Providers -- "S3 only" --> Aws
    Cloud --> Aws
    Database --> Modules
    Cloud --> Modules
    TScript --> Modules & Roslyn
    Engine --> Modules & Persistence
    Linq --> Database & Persistence & Roslyn
    Sql --> Persistence
    Sql -. "persisted DB-connection registry" .-> Database
    Api --> Engine & Linq & TScript & Cloud & Sql & Lua
    Api -- "Nats only" --> Providers
```

The dotted edges are the two references that cross family lines in less obvious ways. `Api`
references 13 projects; only the highest-level ones are drawn.

| Project | Core | Scripting | Persistence | Modules | Mod.Database | Roslyn | Also references |
| --- | :-: | :-: | :-: | :-: | :-: | :-: | --- |
| Engine | ● | | ● | ● | | | Akka, Akka.Streams, Akka.Cluster (sharding, singleton, pub-sub), Jint, DynamicExpresso |
| Modules | ● | ● | | | | | Polly.Core, JsonPath.Net, JsonSchema.Net, CsvHelper |
| Modules.Database | ● | | | ● | | | linq2db (+PostgreSQL, Oracle), Npgsql, Microsoft.Data.Sqlite, Microsoft.Data.SqlClient |
| Modules.Database.Linq | | | ● | ● | ● | ● | Microsoft.CodeAnalysis.CSharp (own Roslyn host) |
| Modules.Cloud | ● | | | ● | | | Aws, AWSSDK.S3, Azure.Storage.Blobs |
| Modules.Transform.Script | | | | ● | | ● | |
| Messaging | | | | | | | none: what the host and the brokers have in common |
| Messaging.Nats | | | | | | | Messaging, NATS.Net (JetStream) |
| Scripting.Roslyn | | ● | ● | | | | Microsoft.CodeAnalysis.CSharp, Basic.Reference.Assemblies |
| Scripting.Lua | | ● | | | | | MoonSharp |
| Persistence.Sqlite | | | ● | | ● | | linq2db, FluentMigrator (16 migrations) |
| Persistence.Postgres | | | ● | | ● | | linq2db, Npgsql, FluentMigrator (15 migrations) |
| Persistence.SqlServer | | | ● | | ● | | linq2db, Microsoft.Data.SqlClient, FluentMigrator (1 migration) |
| Persistence.Nats | | | ● | | | | NATS.Net (KV + Object Store) |
| Persistence.S3 | | | ● | | | | Aws, AWSSDK.S3 |
| Aws | | | | | | | AWSSDK.SecurityToken. [Signs in](changes/t5-aws-sign-in.md) all AWS clients |
| UI.Client | | | | | | | Blazor WebAssembly, SignalR client, Monaco via JS interop |

Tests aren't drawn:

- `Workflow.Tests` references nearly everything.
- `Workflow.Tests.Integration` runs Testcontainers for NATS, Postgres, SQL Server, MinIO and Azurite.
- `Workflow.Tests.UI` uses bUnit on the client.

---

## 5. Persistence

This is the short version. [Persistence and the stores](05-persistence.md) has the details: what a run writes and when, what is
guaranteed, the whole schema, and how to add a store.

`Persistence:Provider` selects `sqlite`, `postgres`, `sqlserver`, `nats` or `composite`. A composite provider
assigns a backend to each of Workflows, ExecutionHistory, Variables and Blobs separately; without a `Blobs` part, blobs are in memory. When the
chosen provider has no webhook repository or connection registry, the API uses in-memory versions
instead. The Linq Studio table catalog is stored by SQLite, PostgreSQL and SQL Server (also as
part of a composite, except for SQLite), and is in memory otherwise.

| Backend | Workflows | Revisions | Audit log | Execution history | Variables | Blobs | Webhooks | DB connections | Notes |
| --- | :-: | :-: | :-: | :-: | :-: | :-: | :-: | :-: | --- |
| SQLite | ● | ● | ● | ● | ● | ● | ● | ● | Default. `appsettings.json` uses `:memory:`. Connection strings are encrypted with Data Protection. |
| PostgreSQL | ● | ● | ● | ● | ● | ● | ● | ● | FluentMigrator schema, linq2db entities. Connection strings are encrypted with Data Protection. |
| SQL Server | ● | ● | ● | ● | ● | ● | ● | ● | 2019 and later, and Azure SQL. See [SQL Server](changes/sql-server.md). |
| NATS | ● | ● | | ● | ● | ● | | | JetStream KV for documents, Object Store for blobs. |
| S3 | | | | | | ● | | | Integration-tested against MinIO. The API can't select it yet. |
| Composite | per store | with workflows | with workflows | per store | per store | per store | first provider that has it | the PostgreSQL or SQL Server part, if any | Sample config: Postgres for workflows and history, NATS for variables. |

The blob store does a lot of quiet work. It holds:

- compiled Roslyn assemblies for LINQ and transform scripts
- saved script libraries
- module state when `Modules:StateStore=repository`
- one of the spill-store options

**What is stored about workflows and runs** (SQLite and PostgreSQL; waits, notices and variables are in the [full diagram](05-persistence.md#6-the-schema-and-changing-it)). The lines are references by id, not database
constraints: audit rows, for example, outlive the workflow they name. NATS has no audit log and no run ownership, and keeps the rest as JSON
documents: a workflow's key holds its current revision, and each earlier one has its own key
([plan 13](plans/13-run-groundwork.md#revisions-in-nats)).

```mermaid
erDiagram
    workflows ||--|{ workflow_revisions : "every save adds one"
    workflows ||--o{ executions : "is run as"
    workflow_revisions |o--o{ executions : "is what ran"
    executions ||--o{ execution_nodes : "one per step run"
    executions ||--o| execution_ownership : "while unfinished, in a cluster or with a wait"
    workflows ||--o{ audit_log : "who changed it"
    executions ||--o{ audit_log : "who cancelled it"

    workflows {
        id id PK
        json definition "current"
        int revision "current"
        bool is_active "false: deleted, can be restored"
    }
    workflow_revisions {
        id workflow_id PK
        int revision PK
        json definition "never changed"
        text saved_by
    }
    executions {
        id id PK
        id workflow_id
        int workflow_revision "null: not known"
        text state
        text triggered_by
        text error
    }
    execution_nodes {
        int id PK
        id execution_id
        text node_id
        json inputs
        json outputs
    }
    execution_ownership {
        id execution_id PK
        text owner "the node that runs it, or waiting"
        bytes checkpoint "encrypted, if resumable or waiting"
    }
    audit_log {
        int id PK
        text actor
        bool actor_verified "false: only claimed"
        text action
        id target_id
    }
```

---

## 6. From save to history

What happens to a workflow from the designer to the run record, on one node. In a cluster only the start and the owner
of the run differ ([below](#7-several-nodes)).

```mermaid
flowchart TB
    subgraph Save["Save"]
        direction TB
        Edit["Designer or API client<br/>sends the workflow + the revision it is based on"]
        Valid{"Valid?"}
        Based{"Still the current<br/>revision?"}
        Tx["<b>One transaction</b><br/>workflows: revision + 1<br/>workflow_revisions: new row<br/>audit_log: who saved it"]
        E422["422 with the problems"]
        E409["409 — nothing is overwritten"]
        Edit --> Based
        Based -- no --> E409
        Based -- "yes, or none sent" --> Valid
        Valid -- no --> E422
        Valid -- yes --> Tx
    end
    subgraph Run["Run"]
        direction TB
        Start["Run button · API · webhook"]
        Load["WorkflowSupervisor loads the current revision,<br/>or exactly the one asked for"]
        Check{"Workflow and<br/>modules valid?"}
        Refuse["Refused — recorded as Failed"]
        Exec["WorkflowExecutor<br/>begins the run record, then runs the steps"]
        End(["Completed · Failed · Cancelled"])
        Start --> Load --> Check
        Check -- no --> Refuse
        Check -- yes --> Exec --> End
    end
    subgraph Look["Look back"]
        direction TB
        Hist["executions + execution_nodes<br/>state, revision, steps, errors"]
        View["Execution monitor · designer history<br/>drawn on the revision that ran"]
        Audit["GET /api/v1/audit<br/>who changed or cancelled what"]
        Hist --> View
    end
    Cancel["Cancel"]

    Tx --> Load
    Start -- "accept: Pending" --> Hist
    Exec -- "begin and end (must succeed),<br/>steps (best effort)" --> Hist
    Exec -. "live events (SignalR)" .-> View
    Tx --> Audit
    Cancel -- "audit row first" --> Audit
    Cancel -- "then" --> Exec
```

The **run record is strict**: no step runs before the record says the run began, and the end is written again until it is saved.
The records of single steps are **best effort**: if the store fails, the run continues and they can have gaps. The audit log is
strict too: if its row can't be written, the change or the cancel doesn't happen. With workflows in NATS there is no audit log, and
a save is two writes in an order that is safe to interrupt, instead of one transaction.

---

## 7. Several nodes

With `Cluster:Enabled`, several API processes form one Akka cluster over a shared PostgreSQL or SQL Server database. It is off by
default, and then none of this is started. Guide: [clustering](../clustering.md).

```mermaid
flowchart TB
    LB["Load balancer<br/>any node can answer"]

    subgraph A["Node A"]
        ASup["API + WorkflowSupervisor"]
        AReg["Shard region"]
        AHub["Event bridge + SignalR hub"]
    end
    subgraph B["Node B"]
        BReg["Shard region"]
        BEnt["<b>ExecutionEntity</b><br/>one per run, owns it"]
        BExec["WorkflowExecutor<br/>and its step actors"]
        BHub["Event bridge + SignalR hub"]
        BReg --> BEnt --> BExec
    end
    subgraph C["Node C"]
        Rec["<b>RecoveryCoordinator</b><br/>one in the whole cluster"]
        CReg["Shard region"]
    end
    DB[("PostgreSQL<br/>workflows · history · execution_ownership<br/>checkpoints · audit log · locks")]

    LB --> ASup
    ASup -- "PlaceExecution, status, cancel" --> AReg
    AReg -- "to the node that has the run's shard" --> BReg
    BEnt -- "claims the run before starting it" --> DB
    BExec -- "history, checkpoints" --> DB
    BExec --> BHub
    BHub -- "events to the other nodes (pub-sub)" --> AHub
    Rec -- "finds runs whose node is gone" --> DB
    Rec -- "RecoverExecution" --> CReg
```

- **One owner per run.** The `execution_ownership` row names the node, and it is written before the run starts. Only its
  owner may end the run.
- **A dead node's runs** are taken over by another entity. It continues from the last checkpoint if the workflow has
  `resumeOnFailover`, and marks the run Failed otherwise.
- **Roles:** a node without the `worker` role has only a proxy to the region: it answers requests but runs nothing.

---

## 8. Observations

These are the architectural observations. Each deep dive ends with a **Findings to verify**
section, which lists concrete code-level issues found while writing it. The
[index](README.md#findings-at-a-glance) collects them in one table.

- **WorkflowExecutor is the center of gravity.** At about 3,400 lines (plus 590 for checkpoints) it holds the run's state machine,
  persistence callbacks, scope stacks, retries and six spawn sites. `DispatchCore` already
  extracted the routing it shares with `SubGraphExecutor`. Scope handling and the persistence
  callbacks look like the next candidates to extract.
- **Defaults don't survive a restart.** Persistence defaults to SQLite `:memory:`, and
  `IExecutionStateStore` is always `InMemoryExecutionStateStore`. Configuring a real provider makes
  run history durable, but pause/resume snapshots still aren't.
- **The UI deliberately shares no code.** `Workflow.UI.Client` doesn't reference `Workflow.Core`,
  which keeps a future React port additive. DTOs and graph logic (`StreamGraph`, split preview) are
  mirrored and kept honest by drift-guard tests.
- **The run record decides who runs and how it ended; the rest of history is a copy.** The steps of a run live in its executor,
  and their records are best effort. See G3 in [plan 13](plans/13-run-groundwork.md).
- **Roslyn is quarantined.** Everything that compiles user C# (Scripting.Roslyn, Database.Linq,
  Transform.Script) sits outside the core module assembly and is wired by the host.
  `AddDatabaseModules()` is also registered separately, to avoid a circular reference.
- **Some scaffolding is left over.**
  - `Workflow.Persistence.Sql.Base` contains only `Class1.cs`.
  - Template `Class1.cs` files remain in Engine, Modules, Nats and Postgres.
  - `Program.cs` still maps `/weatherforecast` (needs `WorkflowRead`).
  - About 20 phase and test-fix status markdown files sit at the repo root.
