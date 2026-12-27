# With NATS, runs see global variables

With variables in NATS, a global variable could be set and read by its name, but it was missing from every list. A run reads its stored
variables as a list, so it never had one.

## What went wrong

```mermaid
flowchart LR
    Set["Set apiHost"] --> Key["key global.apiHost"]
    List["List the global scope"] -->|"before: keys that start with global.."| None[None]
    List -->|"now: keys that start with global."| Key
```

## What changed

- **Runs get global variables**, with the usual [order of precedence](../../variables.md#where-a-value-comes-from-precedence): a workflow variable or a run
  input of the same name wins.
- **`GET /api/v1/variables?scope=global` and Settings** show them.
- The stored keys are the same, so variables that were set earlier appear without doing anything.

> **Check your global variables after the upgrade.** A workflow that ran with a declared default may now get a stored value. A secret one that was
> stored before [the keys were kept in NATS](nats-blobs.md) can't be read any more, and then a run gets **none** of its stored variables, only a warning in
> the log. Set such secrets again, or delete them.

## Tests

`Variable_GetAll_OfOneScope_HasItsVariablesAndNoOthers` in [NatsProviderTests](../../../Workflow.Tests.Integration/Persistence/NatsProviderTests.cs).
