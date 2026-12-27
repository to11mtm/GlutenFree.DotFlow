# Loops may use their whole limit, and pass-through stops repeating history

Two defects found by the performance analysis. Each was reproduced with a failing test first.

| Problem | Now |
| --- | --- |
| A loop that needed exactly `maxIterations` rounds did all of them and then failed with "exceeded maxIterations limit" | It completes. One more round fails, as before |
| `builtin.passthrough` handed on everything it was given, also what the engine adds. The stored history doubled with each one in a row: 8 KB, 127 KB, 2 MB and 32 MB per run for 4, 8, 12 and 16 | Each one stores the same amount, however many are in a row |
| `builtin.passthrough` declared a port `output` but never filled it, so the next node's `input` was empty | `output` has the value of `input` |

## The loop limit

The limit was checked before the loop looked whether there was anything left to do. Now it is checked when another round
is due. That holds for `builtin.loop.foreach` and `builtin.loop.while`.

```mermaid
flowchart TD
    Next[A round is over] --> More{"For each: another item?<br/>While: condition still true?"}
    More -->|no| Done[Loop completes]
    More -->|yes| Limit{"Already maxIterations rounds?"}
    Limit -->|no| Run[Run the body] --> Next
    Limit -->|yes| Fail[Loop fails]
```

A while loop therefore evaluates its condition once more after the last allowed round. If that evaluation fails, the
loop fails with that error and not with the one about the limit.

## What pass-through hands on

The engine gives every node more than its ports: the outputs of the nodes before it as `node.port`, and the same again in
`__incomingBranches__`. Pass-through repeated all of that as its own output, and the next node got it twice.

A setting on the node, `passOn`, says what it hands on:

| Given to the node | `all` (default) | `inputOnly` |
| --- | --- | --- |
| `input` | as `input` and `output` | as `input` and `output` |
| Other plain names: the run's inputs, `item` and `index` in a loop, `error` in a catch | yes | no |
| `node.port` copies | no | no |
| `__incomingBranches__`, `__incomingBranchMeta__` | no | no |

In a loop the outputs of each round are given to the next one as `body.port`, so a pass-through in the body grew with each
round too. These names are left out by the same rule: a dot inside the name, which is how the engine recognises a
`node.port` input itself.

## What looks different

- A run that ends in a pass-through no longer shows the copies in its result, e.g. `last.http.statusCode`. The same goes for
  a loop's `results` and for what a fan-in collects. Later nodes can still use `{{http.statusCode}}`, since any earlier node
  that has run can be referred to.
- The result has a new entry, `last.output`.
- A run input with a dot inside its name, e.g. `customer.name`, isn't handed on. The other nodes still get it from the run.
- With `inputOnly`, a loop whose body is only a pass-through has empty `results`: the current item arrives as `item`, not
  through the port.

Records from before keep what they have.

Not changed: the engine still stores a value in the next node's inputs three times (port, `node.port`,
`__incomingBranches__`).

## Tests

- `SubGraphParityTests`: one less than the limit, exactly the limit and one more, for both loops.
- `PassThroughModuleTests`: what is handed on for each `passOn`.
- `PassThroughHistoryTests`: the value reaches the end of a chain, every step stores the same amount, and so does every round.
