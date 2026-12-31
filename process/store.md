# How tasks are stored

`Processes.Store` keeps tasks on Postgres or SQLite. The rules are in `Processes.Core`; the store knows nothing about who may decide.
Design: [task service](../docs/architecture/plans/12c-task-service.md#where-it-is-stored).

## A change is one transaction

```mermaid
sequenceDiagram
    participant C as Caller
    participant S as TaskStore
    participant R as Rules (Core)
    participant D as Database
    C->>S: ChangeAsync(task, "Anna approves")
    S->>D: lock the subject, if there is one
    S->>D: lock the task
    S->>D: read its events
    S->>R: decide
    R-->>S: new events, or a refusal
    S->>D: events, people, messages, task (one statement each)
    S->>D: commit
    S-->>C: the task as it is now
```

- **The events are the truth.** `tasks` and `task_people` are made from them, so that lists never read events.
- **First the subject, then the task.** Always in this order, so two changes can't block each other for good.
- **Messages are written with the events.** An answer that is saved will be sent, and none is sent for something that wasn't saved.

| Table | What |
| --- | --- |
| `task_events` | What happened, in order |
| `tasks` | One row per task: where it is, when it is due, headline |
| `task_people` | Who is asked, whose place is taken, who answered |
| `task_content` | What the caller sent, once and as it was sent; the address for the answer |
| `task_keys` | The caller's own names: the same name is the same task |
| `subjects` | One row per subject, only to lock it |
| `outbox` | What has to be sent, and when to try again |

## Trips to the database

Every command is a trip, and over a network the trips are what takes time. So whatever belongs together goes in one statement. The tests count them:

| | Commands |
| --- | :-: |
| Create a task, also with 30 people | up to 6 |
| Answer | up to 6 |
| Inbox, for oneself and three others | 1 |
| Read a task | 2 |
| Take 100 messages | 2, or 1 when there are none |
| Reject the first of 40 tasks in order, which stops the rest | under 20 |

Workers take work with one statement that skips what others have locked. Several servers can take at once, and each piece goes to one. Whoever takes something has it for
a while; if they die, it is handed out again.

## Postgres and SQLite

`ProcessesDatabase` is the only class that knows which one it is.

| | Postgres | SQLite |
| --- | --- | --- |
| Servers | Several | One |
| Writers | Wait only for the same task or subject | One after the other, in a queue inside the process |
| Readers | Never wait | Never wait (write-ahead logging) |

SQLite needs both, write-ahead logging **and** one writer: colliding writers wait far longer than writing takes ([measured in DotFlow](../docs/architecture/performance-analysis.md)).
Write-ahead logging keeps two more files beside the database. Copy the database while the server is stopped, and don't put it on a network drive.

**Write-ahead logging needs a file on a local disk.** A SQLite database in memory has none and quietly keeps its own mode, and on a network drive it doesn't work. So a test of it, or
of speed or crashes, has to use a file. Such a test makes a folder of its own for the file and deletes the whole folder at the end, also when a server was killed: next to the
database there can be `-wal` and `-shm` files. A backup needs these too, or the server has to be stopped before.

## How fast

`dotnet run -c Release --project process/Processes.Measure -- sqlite` (or `postgres`), 2026-12-27, one laptop, 200,000 tasks of which 4,000 are open. Postgres runs in a
container on the same computer. Other programs were running, so take these as an order of magnitude.

| | SQLite | Postgres |
| --- | ---: | ---: |
| Create a task | 1.0 ms | 5.0 ms |
| Answer | 1.6 ms | 5.9 ms |
| Inbox with 614 tasks, the first 50 | 7.9 ms | 9.3 ms |
| Read a task | 0.4 ms | 1.6 ms |
| Look for work, when there is none | 0.04 ms | 0.8 ms |
| Create, 1 at a time | 1,000 a second | 190 a second |
| Create, 32 at once | 1,000 a second | 2,900 a second |
| Create and decide by two people, 16 at once | 290 a second | 600 a second |

SQLite doesn't get faster with more at once, but not slower either. Far more than a demo needs. The tool also prints how the database runs the inbox.

## Rules for changing it

- **Use linq2db,** and look at the SQL it makes. Things that went wrong here:
  - A text column that can't be null has to say so (`CanBeNull = false`). Otherwise linq2db compares two such columns with "or both are null", which can keep an index from being used.
  - **Never build a query with a nested check in a loop.** When two rounds have equal values in the first call, linq2db (6.3 and 6.6) keeps one parameter for both,
    and later calls silently ask about the wrong person. Put the values in as a table: `list.AsQueryable(db)`.
  - Take rows with a named subquery (`AsCte()`) and a join, so that Postgres locks once and not more than the limit.
- **Look at the plan of a new list, on both databases.** Finished tasks pile up for years, so a list may only read rows of the person it is for. SQLite went through all
  open tasks for every inbox until its order was fixed (`OneWay`): 80 ms instead of 8. `TheInbox_ReadsOnlyWhatSomebodyIsAsked` checks the plan.
- **A new list is checked against the rules.** `TheInbox_ShowsExactlyWhatSomebodyCanDecide` compares the inbox with `TaskDecisions` for random people and tasks. It found two mistakes
  that no written example had.
- **A new operation goes into** `AFailureAtAnyMoment_LeavesNothingHalfDone`, which makes it fail at each of its commands in turn, and into `EachThing_TakesFewTrips`.
- Migrations are only added. The SQL has to run on both databases.

```powershell
dotnet test process/Processes.Tests.Store --filter Category!=Docker
```

runs the tests on SQLite only; without the filter they need Docker for Postgres.
