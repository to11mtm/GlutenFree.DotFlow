# Plan 14: a run that waits

**Status:** accepted 2026-12-26. W1 to W6 are built. This is step 2 of [plan 11](11-business-process-options.md#order). It builds on
[plan 10](10-clustering.md) (checkpoints, ownership) and [plan 13](13-run-groundwork.md) (run record). Code facts are from
`feature/g6-completion-notices` @ `d42e0c5`, by reading the code.

## Goal

An automation can stop at a node until another system answers or a deadline passes, for minutes or for weeks:

1. a waiting run uses no memory, only rows in the database;
2. it survives restarts, crashes and upgrades;
3. an answer or a deadline continues it exactly once, on one server;
4. an answer that comes too early or twice does no harm.

DotFlow knows nothing about people. An approval is "tell somebody" followed by "wait".

## What the author sees

```mermaid
flowchart LR
    A[Import file] --> B["Signal address<br/>for: approval"]
    B --> C["HTTP request<br/>ask for approval,<br/>send the address"]
    C --> D{{"Wait: approval<br/>deadline 2 days"}}
    D -- received --> E[Load the data]
    D -- timedOut --> F[Send a reminder]
```

| Node | Settings | Outputs |
| --- | --- | --- |
| **Wait** (`builtin.wait`) | `deadline`: a duration (`2d 6h`) or a time with its time zone; or `noDeadline` | `received`: the answer. `receivedAt`. `timedOut`: when |
| **Signal address** (`builtin.signal-address`) | `for`: the wait node | `address`: a URL that answers this wait of this run |

- **Top level only.** The validator refuses a wait inside a loop, parallel block, try/catch, transaction, error-handler path or
  streaming region: their progress isn't checkpointed.
- Branches beside a wait go on. The run leaves memory only when nothing but waits is left.
- The run's state is then **`Waiting`**, a new state in the API and the monitor. The node's state is `Waiting` too.

## A waiting run is a row

The main idea: ownership rows already say which server has a run, and a claim already lets exactly one server take it over. So a
waiting run is an ownership row whose owner is the word `waiting`, with a checkpoint.

```mermaid
stateDiagram-v2
    [*] --> Owned: placed
    Owned --> Waiting: only waits left (park)
    Waiting --> Owned: answer or deadline (claim)
    Owned --> Released: planned stop
    Released --> Owned: recovery
    Owned --> [*]: ended
    Waiting --> [*]: cancelled
```

```text
run_waits
  execution_id, node_id   primary key
  open                    the run is parked at this wait
  since, deadline
  answered_at, payload    the answer (encrypted by the caller)
  timed_out_at
```

| Step | What happens in one transaction | If it can't |
| --- | --- | --- |
| **Park** | owner → `waiting`, last checkpoint, `run_waits` rows, history `Running` → `Waiting` | An answer is already there, or the run was taken over: don't park, go on |
| **Answer** | store it, if the wait has no answer and hasn't timed out | The first answer stays |
| **Settle** | the executor asks how a wait ended; if its deadline has passed, that ends it here | An answer that was faster counts |
| **Claim** | owner `waiting` → this server, history `Waiting` → `Running` | Another server has it |
| **End, cancel** | as today, plus: delete the run's waits and answers | |
| **Put back** | a claim that went wrong before anything ran: owner → `waiting` again | |

- **Every step locks the run's history record first**, as ending a run does. So an answer is either seen by Park or finds the run
  parked, and none is stored for a run that has ended.
- **A wait ends in one way.** Its answer and its deadline can't both win, and asking again after a crash gives the same result.
- **After an answer** the server claims the run, if it is parked, or tells its executor, if it isn't. If that message is lost, the
  scan below finds a parked run, and an executing one looks for itself every 30 seconds.
- **A scan every 5 seconds** claims parked runs that have an answer or a passed deadline. It is the only thing that has to work;
  the direct way is only faster. It runs in the recovery singleton, or without a cluster in the clean-up service.
- **Recovery leaves `waiting` rows alone**, and its list of rows leaves them out: there can be thousands.
- **Continuing isn't a failed resume.** The count of resumes without progress starts again.

### When a server dies

| The run was | Result |
| --- | --- |
| Waiting | Nothing happens to it. This doesn't depend on "resume on failover", because no step was in flight |
| Running a step beside or after a wait | As today: resumed if the workflow says so, otherwise `Failed` |

A workflow without "resume on failover" saves one checkpoint, when it parks. One with it saves them all the time, as today.

### Without a cluster

The supervisor does what the cluster entity does: it creates the row, parks, claims and removes. A run gets a row when it
reaches its first wait, so nothing changes for the others. The owner is an id that is new for every process. Needs SQLite or Postgres; with NATS a
workflow with a wait is refused at the start.

## The address

`https://{Signals:PublicUrl}/api/v1/signals/{token}`

- **The token is the run and the node, encrypted and signed with Data Protection.** So nothing has to be stored before the wait,
  tokens can't be guessed or listed, and each is good for one wait of one run.
- **`POST` with a JSON body, no sign-in**: the token is the permission. Up to 1 MB.

| The wait | Answer |
| --- | --- |
| Open, or not reached yet | `202`, stored |
| Already answered | `200`, nothing changes |
| Timed out, or the run ended | `410` |
| Token not readable | `404` |

- **The address is a secret.** Who has it can answer. It is masked in history, events and logs like a secret variable, also after
  the run was continued.
- `GET` answers `405`: mail programs and chat tools open links to preview them, and that must not approve anything.

## Upgrades

A run can wait for weeks, so its checkpoint can be older than the server that reads it. Today another format version fails the run.

- **A server reads every older format**, and a stored example of each is a test.
- **A checkpoint is written in the oldest format that can hold it.** During a rolling upgrade, older servers can still continue
  every run that doesn't use anything new.
- **Every server must be upgraded before a wait is used.** An older one can't read a checkpoint with waits.
- The definition in the checkpoint is the one the run started with. If a module was removed or its settings no longer fit, the
  run fails with that reason when it continues.
- **A value that can't be stored** (an object of a script's own class, an enum) fails the run at the wait, and the error names the
  value. It isn't left waiting for something that couldn't continue.

## Steps

| Step | What | Usable alone |
| :-: | --- | --- |
| W1 | Checkpoint format 2: holds waits, and older formats are read | Upgrades no longer have to fail runs |
| W2 | Store: park, answer, claim, scan. Contract tests on SQLite and Postgres | |
| W3 | `builtin.wait` in the executor, validator, waiting beside running branches | |
| W4 | Park and continue in a cluster; state `Waiting`; cancel | Waits in a cluster, with a deadline only |
| W5 | The same without a cluster | Waits everywhere, with a deadline only |
| W6 | Signal address and endpoint, designer and monitor, docs | **Done** |

## W6: the address

**Built 2026-12-27.** Decisions made on the way:

- **Addresses are hidden by their form**, in every workflow that has a node making them. So nothing has to be remembered, and it works
  the same after a run was continued elsewhere.
- **The server must be told its own address** (`Signals:PublicUrl`). Guessing it from a request would let a caller choose where answers go.
- **An answer that a run couldn't use is refused** at the endpoint, where the sender still hears of it.
- **A gap, closed since:** the HTTP Request node could send the address in its URL only. Now it fills in `{{…}}` in its body and headers too
  ([page](../changes/http-body-bindings.md)).

How it works: [W6](../changes/w6-signal-address.md).

## W5: without a cluster

**Built 2026-12-26.** Decisions made on the way:

- **The row comes with the first wait**, and not with the start of a workflow that has one. So nothing has to know in advance which
  modules can wait.
- **While a run changes hands the supervisor answers nothing about it.** Otherwise the clean-up of an earlier process's runs could
  fail a run that was just being taken.
- **The supervisor does the scan**, not the clean-up service: taking a run is safe without the clean-up's lock.
- **The node is in the module list now**, so the designer offers it. Until W6 only its deadline can end a wait.

How it works: [W5](../changes/w5-single-server.md).

## W4: park and wake in a cluster

**Built 2026-12-26.** Decisions made on the way:

- **While a run is being parked, its executor holds back** cancels, pauses and answers, because it can't know whether the run is still
  its own. Once parked, they go to whoever has the run next.
- **A wake that goes wrong puts the run back** instead of releasing it. Recovery would fail a released run whose workflow doesn't
  resume on failover.
- **A run stays in memory if its deadline is less than 10 seconds away**, and while it is paused.
- **A gap that was closed later:** if a server died after it took a parked run, the run was treated as "running a step", even if no step
  had started. Now [it goes on](../changes/run-just-taken.md).
- `/status` and the metrics count a parked run as not active, and going on isn't another start.

How it works: [W4](../changes/w4-park-and-wake.md).

## W3: the wait node

**Built 2026-12-26** (`WaitModule`, `WorkflowExecutor.Waits.cs`). Decisions made on the way:

- **Only the store says how a wait ended.** Messages, the deadline's timer and a regular look are just reasons to ask it.
- **The node wasn't offered in the designer** until W5, because it worked only with clustering.
- **Without a store for waits** the node fails and says what is missing.
- A run that is paused takes the answer, but starts nothing until it goes on.

How it works: [W3](../changes/w3-wait-node.md).

## W2: the store

**Built 2026-12-26** (`IRunWaitStore`; SQLite migration 015, Postgres 014). Changed against the first design:

- **One table instead of two.** An answer that comes before the wait is a row that isn't `open` yet.
- **The lock is the history record**, not the ownership row: ending a run already goes through it.
- **A wait that is over keeps its row until the run ends**, to refuse or repeat a late answer. It doesn't wake a run that waits
  somewhere else by then.
- `Waiting` exists as a run state, and a workflow with a waiting run can't be purged. Nothing sets it before W4.

How it works: [W2](../changes/w2-wait-store.md).

## W1: checkpoints that survive upgrades

**Built 2026-12-26.**

- `ExecutionCheckpoint.Waits`: the waiting nodes with their deadlines. They aren't in `StartedNodes`: a wait isn't run again, it goes on.
- Format 2 is format 1 plus the waits. A checkpoint without waits is still written as format 1, byte for byte as before.
- A format this server doesn't know is still refused, with its number.
- Until W3 no node waits, so every checkpoint is still format 1. A checkpoint with waits is refused when resuming, not ignored.

## Tests that prove it

| Step | Test |
| --- | --- |
| W1 | A stored checkpoint of every format is read. One without waits is written byte for byte as before |
| W2 | 100 times: an answer and a park at the same moment. The answer is never left behind |
| W2 | 20 servers claim one waiting run: one gets it |
| W4 | All servers stop while a run waits; after a restart the answer continues it, and no step runs twice |
| W4 | A run waits through more restarts than the limit of resumes without progress, and isn't failed |
| W4 | The message after an answer is lost: the scan continues the run |
| W5 | A real process is killed while a run waits; after a restart the deadline fires |
| W6 | The address isn't in history, events or logs. `GET` changes nothing |
| W6 | Two answers at once: one is used, both callers get a success |

## Not in scope

Waiting inside constructs, one answer for several runs (events), waiting for a number of answers, and anything about people. More than
that is a process ([plan 12](12-process-engine-solution.md)).

## Decisions

Accepted as suggested on 2026-12-26.

| # | Question | Decision |
| --- | --- | --- |
| Q1 | Is the address enough to answer, without sign-in? | Yes. Most systems can only call a URL. Requiring a sign-in per wait can come later |
| Q2 | Must a wait have a deadline? | Yes, unless the author explicitly chooses "no deadline". Forgotten waits would pile up |
| Q3 | A new run state `Waiting` in the API? | Yes. Showing `Running` for weeks would be wrong. Clients that list states must know it |
| Q4 | Also without a cluster? | Yes (W5). Most installations have one server |
