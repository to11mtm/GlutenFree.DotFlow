# SQLite: a write-ahead log, and one writer at a time

SQLite did 7 to 14 runs a second. Now it does 160 to 350, and reading no longer waits for writing.

Two things were in the way, and removing only one of them doesn't help: see the [performance analysis](../performance-analysis.md#where-the-time-of-a-run-goes).

| Problem | Now |
| --- | --- |
| SQLite lets one connection write at a time. The others try again after a pause, and mostly waited for that | Writers of a process queue up before they go to the database |
| Each commit wrote to the database file itself, and locked out all readers | It is added to a log beside the file. SQLite moves it into the file from time to time |

```mermaid
flowchart LR
    R[Stores that read] -->|Create| DB[(runs.db)]
    W[Stores that write] -->|CreateForWritingAsync| T{One at a time,<br/>for each file}
    T --> L[runs.db-wal]
    L -. "from time to time, and at the end" .-> DB
    R --> L
```

Commits still wait for the disk (`synchronous` is `FULL`), so what is saved survives a power cut, as before.

## For whoever runs it

- **There is nothing to do.** An existing file gets the log at the next start.
- **While the server runs, there are three files:** `runs.db`, `runs.db-wal` and `runs.db-shm`. Under load the log stayed at about 4 MB.
- **Backups:** stop the server and copy `runs.db`, which has everything then. If a server was killed, copy all files that are there. While it runs, don't copy
  the files, but let SQLite make the copy: `sqlite3 runs.db "VACUUM INTO 'copy.db'"`.
- **To switch it off,** set `Persistence:WriteAheadLog` to `false` (in a composite, beside the part's `ConnectionString`). The next start takes it out of the
  file. It is much slower then.

| Where | What happens |
| --- | --- |
| Network drive | The log can't work there and could damage the database, so the server doesn't use it, and logs a warning. If the operating system doesn't say that it is one, for example for some folders shared with containers, switch it off yourself |
| Another process has the file open at the start | It may stay without the log until the next start. The server logs a warning |
| `:memory:` | No log and no files. Writers queue up there too |
| Several servers on one machine with one file | They wait for each other as before. The queue is only within a process |

An older version of DotFlow can open the file too.

## For whoever writes a store

- A method that writes gets its connection from `CreateForWritingAsync`. Until it is disposed, nobody else in the process writes: do everything else before, and
  don't ask for a second one meanwhile, or it waits for ever.
- `Create` is for reading. In a debug build, such a connection refuses to write, so that the tests find a mistake.

## Measured

Runs of 10 nodes that do nothing, before and after in turn, on a laptop, 2026-12-28. Runs per second, from two passes:

| Runs at once | Before | After | Only one writer, without the log |
| ---: | ---: | ---: | ---: |
| 1 | 8 to 14 | 163 | 29 to 32 |
| 8 | 9 to 10 | 209 to 352 | 11 to 12 |
| 32 | 12 | 203 to 292 | 12 |
| 128 | 7 | 304 to 327 | 26 to 28 |

The passes differ a lot at 8 and 32. With 128 runs at once, one was saved after 2.3 to 2.5 seconds, and now after 0.8 (p50).

## Tests

[SqliteWriteAheadLogTests](../../../Workflow.Tests/Persistence/SqliteWriteAheadLogTests.cs)
