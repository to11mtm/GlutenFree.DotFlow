# With NATS, the API keeps its blobs in NATS

An API with `Persistence:Provider` = `nats`, or a composite whose `Blobs` part is NATS, kept its blobs in memory. A restart lost them, and
with them the keys that decrypt stored secrets.

## What went wrong

The API decides which blob store to use while it registers its services. NATS created its own later, in `InitializeAsync`.

```mermaid
sequenceDiagram
    participant P as Program.cs
    participant N as NatsPersistenceProvider
    P->>N: Blobs?
    alt before
        N-->>P: null
        Note over P: uses InMemoryBlobStore
    else now
        N-->>P: a store whose bucket opens later
    end
    P->>N: InitializeAsync: open the bucket
    P->>N: create or read the encryption keys
```

## What changed

| Area | Change |
| --- | --- |
| Kept in NATS now | Data Protection keys, which variables are secret, outbound HTTP policy, trusted publishers, script libraries and approvals, module packages, compiled scripts |
| Module state | Also, if `Modules:StateStore` is `repository` |
| Spill | `Streaming:Spill:Store` = `Blob` works with NATS. Before, the server didn't start |
| Startup warning | The one about keys that will be lost is gone with NATS |
| Before `InitializeAsync` | Using the store fails with a message that says so |
| Configuration, stored formats | None |

- **Secrets stored before this change** were encrypted with keys that a restart lost. They stay unreadable: enter them again.
- **NATS must keep JetStream on disk.** DotFlow can't check that.
- **NATS has no lock across servers.** If several start at the same time on an empty NATS, each can create a first key and overwrite the other's.
  Start one first.

## Tests

[NatsKeyRingTests](../../../Workflow.Tests.Integration/Persistence/NatsKeyRingTests.cs) starts the API twice on one NATS server, alone and as part of
a composite.
