# Ids in SQLite ignore case, and writes at the same time don't fail

Four problems in the SQL stores, all from before they used linq2db. Each was reproduced with a failing test first.

| Problem | Now |
| --- | --- |
| In SQLite, a webhook or database connection stored as `Ab` wasn't found as `AB`. In Postgres it was | Ids ignore case in both. SQLite migration 16 |
| In SQLite, registering one webhook, or saving one connection, twice at the same time could fail with `UNIQUE constraint failed` | One registration succeeds and the others are a conflict; the last save of a connection wins |
| In Postgres, writing a new blob twice at the same time could fail with `duplicate key value violates unique constraint "PK_blobs"` | Both succeed, and the last one is kept |
| In SQLite, the same could fail with `UNIQUE constraint failed: blob_store.key` | The same |

## Which row an id means

Before migration 16, `Ab` and `ab` could both be stored in SQLite, with different workflows, secrets or connection strings.
Nothing in the data says which one `AB` means, so the migration keeps both and an exact match wins.

```mermaid
flowchart TD
    Ask["An id, e.g. AB"] --> Rows["Rows with that id, ignoring case"]
    Rows -->|none| None[Not found]
    Rows -->|"one has exactly this casing"| Exact[That row]
    Rows -->|"no exact one"| Count{How many rows?}
    Count -->|one| Only[That row]
    Count -->|"several, from before migration 16"| None
```

| With `Ab` and `ab` from before | What happens |
| --- | --- |
| Get, change or delete `Ab` | Only `Ab`, as before |
| Get, change or delete `AB` | Not found, as before |
| Register a webhook `AB` | Conflict. Before, it became a third one |
| Save a connection `AB` | It becomes a third one, as before. Overwriting one of the others would lose it, and an error would stop a server that has `AB` in its configuration from starting |
| Delete `Ab` | `ab` is left as an ordinary row, found by any casing |

Whoever wants to be rid of such a pair deletes one of the two. Postgres never allowed them. The Linq Studio table
definitions already ignored case, so connections `Ab` and `ab` share them, and deleting one through the API deletes them.

## The migration

SQLite can't change the collation of a column, so migration 16 builds `webhook_registrations` and `db_connections` again:
the id is `COLLATE NOCASE`, and the key is the id with a new column, `case_twin`. That is 0, except for rows from before that
differ from another only in case: the first one stored has 0, the others 1, 2 and so on. No other value changes, and the
migration can be undone without losing a row.

A new row has 0, so the key refuses a new twin. For that, every id needs a row with 0: when that row is deleted and twins
are left, the next one gets 0 in the same transaction.

To find old pairs:

```sql
SELECT webhook_id FROM webhook_registrations WHERE webhook_id IN (SELECT webhook_id FROM webhook_registrations WHERE case_twin > 0);
SELECT connection_id FROM db_connections WHERE connection_id IN (SELECT connection_id FROM db_connections WHERE case_twin > 0);
```

`NOCASE` only knows the letters A to Z: `É` and `é` are still two ids in SQLite. In Postgres that depends on the database's
locale.

## Writes at the same time

| Write | How |
| --- | --- |
| Register a webhook in SQLite | One statement: `InsertOrUpdateAsync` without an update, which is `ON CONFLICT DO NOTHING`. Its row count says whether it is a conflict |
| Save a connection, change or delete either, in SQLite | A transaction that takes the write lock before it reads (`BEGIN IMMEDIATE`), because which row is meant depends on all rows with that id |
| Write a blob, in both | `InsertOrUpdateAsync`, which is `ON CONFLICT DO UPDATE`. Postgres had `Merge`, and SQLite read first and then wrote. As before, `created_at` stays |

Changing a webhook or connection under another casing also stores that casing, as in Postgres.

## Tests

`SqliteRegistrationTests` has the ids, the old pairs, the upgrade and its undoing, and the writes at the same time.
`SqliteBlobStoreTests` and `PostgresBlobStoreTests` have the blobs.
