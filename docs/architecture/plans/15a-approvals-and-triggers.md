# Plan 15a: approvals, and messages that start or resume a workflow

**Status:** accepted by the owner, 2026-12-30, with the suggested answers to all questions. T1 to T4 are built, and the AWS sign-in of T5. The start rule became a *Message* step, so that it is visible in the workflow. It belongs to [plan 15](15-answer-triggers.md), and answers the owner's wish that
messages (webhooks, SQS/SNS, NATS, rows in a SQL table) can start a workflow or resume it at an approval, and that this is easy to set up.

## The case it is made for

A workflow asks another system for a decision. Two days later somebody signs in there and approves, and the workflow goes on. DotFlow may have been
restarted or upgraded in between.

```mermaid
sequenceDiagram
    participant W as Workflow
    participant DB as DotFlow's database
    participant X as Other system
    participant P as Person
    Note over W: Monday
    W->>DB: approval "refund" is open, reference r-81
    W->>X: message: refund 120 €? reference r-81
    W->>DB: save the run, stop executing it
    Note over W,DB: nothing runs. Servers can restart
    Note over P: Wednesday
    P->>X: signs in, reviews, approves
    X->>DB: message: approved, reference r-81
    DB->>W: load the run, go on after the approval
    W->>W: pay the refund
```

Saving, restarting and going on **is built** ([plan 14](14-durable-wait.md)). What is missing: the message back by anything but a secret address, and an easy
way to set it up.

## The approval step

Today an approval takes three steps that have to fit together: *Address for an answer*, *HTTP request* and *Wait*, plus conditions behind it. One step
replaces them.

```mermaid
flowchart LR
    A[Check the refund] --> B{{"<b>Approval</b><br/>type: refund<br/>ask by: SQS, queue refunds<br/>deadline: 3 days"}}
    B -- approved --> C[Pay]
    B -- rejected --> D[Tell the customer]
    B -- timedOut --> E[Tell the team lead]
```

| Setting | Default | Meaning |
| --- | --- | --- |
| **Type** | required | Who may answer and how, from [plan 15](15-answer-triggers.md#who-may-answer) |
| **Question** | required | A sentence and the values that are to be judged, such as amount and customer |
| **Ask by** | nobody is told | *HTTP*, *NATS*, *SQS*, *SNS* or the *task service*. With nobody told, it is only listed: in the monitor, and in the API for your own UI |
| **Reference** | made by DotFlow | What the answer has to bring back. Only a system that can't return ours needs its own, such as the order number |
| **Deadline** | required | Or *no deadline*, as for a wait |

| Port | Carries |
| --- | --- |
| `approved`, `rejected` | The answer, with comment and further fields; `answeredBy` and `answeredAt` beside it |
| `timedOut` | The time. **It never counts as approved** |

**What is sent** is the same for every way of asking:

```json
{
  "id": "0198…/approve", "type": "refund", "reference": "r-81",
  "question": "Refund 120 € to A. Miller?", "values": { "amount": 120, "order": "1234" },
  "deadline": "2027-01-02T09:00:00Z"
}
```

**What comes back**, by whichever way: `{ "reference": "r-81", "approved": true, "comment": "ok" }`. If a system has other names for these, the type says
where they are. An answer that is neither yes nor no is refused, and the approval stays open.

### How it works inside

1. Save that this approval is open. 2. Send the question. 3. Wait, as today.

- **An answer can't come too early**, because step 1 is saved before anybody is asked.
- **If the server dies between 2 and 3,** the question can be sent twice, with the same `id`. The first answer counts, so nothing worse happens than a
  second message.
- **Runs that are waiting keep their format.** Which port fires is decided from the workflow's own revision and the answer.
- **Only at the top level of a workflow,** like the wait. Not inside a loop or a parallel branch.
- **The question is shown in the list of waits.** Somebody who may only answer can't read workflows, and sees nothing but ids there since T1.
- **A type that doesn't exist lets nobody answer** (built in T1). Such a workflow can be saved, with a warning, but doesn't run.
- *Wait*, *Address for an answer* and *Expect a message* stay, for everything that isn't a yes or no.

### Why a step, and not a kind of pipeline?

| | A step (suggested) | A kind of workflow |
| --- | --- | --- |
| Two approvals in one workflow | Two steps | Needs stages of its own |
| Adding one to a workflow that exists | Drag it in | Convert the workflow |
| Seeing at once that this is an approval workflow | The list shows "waits for: refund" | Yes |

The easy start comes from **templates**: *New workflow → With an approval* gives a start, a step, an approval with its three ways out, and a sample message
to try. It is an ordinary workflow from then on.

## Messages that come in

Two things are kept apart, because different people set them up:

- A **source** is where messages come from: a webhook, a queue, a subject, a table. It has credentials, so **an administrator** sets it up, once.
- A **rule** says what a message does: start this workflow, or answer this type of approval. **Whoever writes the workflow** chooses a source by its name.

```mermaid
flowchart LR
    subgraph Sources["Sources (administrator)"]
        W["Webhook"]
        Q["SQS queue<br/>also SNS, EventBridge"]
        N["NATS subject"]
        T["SQL table<br/>(later)"]
    end
    Sources --> R{"Which rule<br/>fits the message?"}
    R -->|"start rule<br/>of a workflow"| S["Start a run<br/>once per message"]
    R -->|"answer rule<br/>of a type"| A["Resume the run that<br/>waits with this reference"]
    R -->|none| O["Counted, and<br/>shown at the source"]
```

| | Start rule | Answer rule |
| --- | --- | --- |
| Belongs to | the workflow, as its trigger | the type of approval or wait |
| Says | source; *only if*; what becomes the input | source; *only if*; where the reference and the yes or no are |
| Example | `orders`, only if `body.event = "created"`, input `body.order` | `refund-answers`, reference in `body.reference`, yes if `body.approved` |
| Counts from | the published revision | when it is saved |

The same for every source:

| Source | A message is | Known again by | Confirmed by |
| --- | --- | --- | --- |
| Webhook | one signed request | a header or field with the event's id | the reply `202` |
| SQS, SNS | one message; an SNS envelope is unwrapped | SNS's or SQS's message id | deleting it from the queue |
| NATS JetStream | one message | `Nats-Msg-Id`, otherwise its stream, number and time | ack |
| SQL table (later) | one row | its key | the row's state |

### What must not go wrong

- **One message starts a workflow once.** The message's id is the start's idempotency key ([G5](../changes/g5-idempotent-start.md)). *Webhooks don't do this
  today: a provider that repeats a delivery starts a second run.* A webhook without an id keeps today's behaviour, and its page says so.
- **A message is confirmed after the run or the answer is saved,** not before.
- **There is no "resume, or else start".** After a run has ended, a repeated answer would start a new one. If a source carries both kinds, *only if* tells them
  apart. When one message fits a start rule and an answer rule, DotFlow does neither, sets it aside and says why.
- **Several workflows can start from one message;** each starts once.
- **A type still decides who may answer.** A source only gets through if the type names it.
- **Who may use a source:** every author, unless the administrator limits it to certain workflows.

## Setting it up

A refund approval over SQS, from nothing:

| Who | Does |
| --- | --- |
| Administrator, once | Adds the source `refund-answers`: AWS, hosted identity, queue. *Test* shows whether it connects |
| Administrator, once | Adds the type `refund`: answered by the source `refund-answers` |
| Author | *New workflow → With an approval*, chooses the type, writes the question, chooses where to ask, publishes |

- **Try a message:** paste one, or take one of the last few, and see which rule fits, what it would start or resume, and why not. Nothing is changed.
- **For developers:** the step and the rules are plain JSON in the workflow, and sources and types can be in the server's settings, so all of it can be kept in
  Git. Example of the step:

```json
{
  "id": "approve", "moduleId": "builtin.approval",
  "properties": {
    "type": "refund", "question": "Refund {{check.result.amount}} € to {{check.result.customer}}?",
    "values": "{{check.result}}", "askBy": "sqs", "connection": "aws", "sendTo": "refunds", "deadline": "3d"
  }
}
```

- **Without any broker:** *ask by* HTTP, and answer by webhook or API. Everything else is the same.

## Two runs about the same thing

With DotFlow's own reference **this can't happen**: each approval has a different one. It matters only with an own reference, such as an order number. The
defaults:

| What happens | Default |
| --- | --- |
| The same start comes twice | The first run, no second one |
| A schedule is due and its last run is still going | Skip, and note it at the schedule |
| Another run waits with the same own reference | The new run fails at the approval, before anybody is asked. The error names the other run |
| The same, but the values changed (order now 150 € instead of 120 €) | The same, and the error lists what changed, and that the type could *replace* |

A type can choose otherwise: **replace** (the older approval ends as *replaced*, and that run goes on through a port of that name) or **in line** (the new run waits its turn).

### Warnings about changes

| Somebody… | DotFlow says |
| --- | --- |
| changes who may answer, or deletes a type | "4 runs wait with this type": they follow the new rule at once. Has to be confirmed |
| publishes a workflow while runs of it wait | How many runs wait and that they finish with their old revision. Only information |
| changes or removes a source that rules use | Which workflows and types use it. Has to be confirmed |
| sets *replace* on a type | That a late answer to the old question could be taken for the new one, if the other system returns only the order number |
| replaces or skips something at run time | A warning in the history of both runs, and in the metrics |

## Messages that fit no open approval

With DotFlow's own reference such a message is never too early, and never meant for another run. It is a repetition, comes after the end, or is wrong:

| | What DotFlow does |
| --- | --- |
| Already answered | Confirms it. Nothing happens |
| The deadline has passed, or the run is over | Confirms it, and counts it at the source |
| Unknown reference | Sets it aside, so that somebody can look |

Only for **own references with a plain *Wait*** can a message really be early. For those DotFlow tries again for 15 minutes first; a source can change that.

## Steps

They replace T2 to T8 of plan 15's first draft.

| Step | What | Then this works |
| :-: | --- | --- |
| T1 | Types, who may answer, API and UI. ✅ | Own UI answers |
| T2 ✅ | The approval step, asking by HTTP or task service; own references, replacing, reminders, warnings; the template ([built](../changes/t2-approval-step.md), without *in line*) | Approvals in one step, over API and secret address |
| T3 ✅ | Sources and rules ([built](../changes/t3-message-sources.md)), with webhooks: start once, and resume; *Try a message* | Other systems start and resume over HTTP |
| T4 ✅ | NATS: listen and ask ([built](../changes/t4-nats.md)) | |
| T5 | AWS sign-in without keys ([built for S3](../changes/t5-aws-sign-in.md)). Then SQS: listen and ask; SNS: ask | The whole example above |
| | *The first version ends here* | |
| T6 | Overriding, with a reason | |
| T7 | SQL table: listen and ask | Systems that only share a database |

## Decisions

By the owner, 2026-12-30.

| # | Question | Decision |
| --- | --- | --- |
| A1 | Nothing is connected to `rejected`. How does the run end? | As *Completed*, and the list shows "rejected". It isn't an error |
| A2 | Should DotFlow remind before the deadline? | Optional: it asks again once, at a time that you choose. Never approve by itself |
| A3 | May whoever approves change something, such as a lower amount? | Yes, as further fields in the answer. The workflow decides what to do with them; the original stays in the history |
| A4 | Does one approval need several people? | One answer per step. For two people use two steps, or the task service, which can do "two of five" |
| A5 | The thing changes while somebody is deciding. Is the old question void? | Not by itself, because DotFlow can't know. The type can say *replace* |
| A6 | May every author use every source? | Yes, unless the administrator limits it |
| A7 | A name is in the settings and in the UI. For types, the settings replace the saved one for good (T1). The same for sources? | Yes, so that both work alike. The UI says so before it happens |
| A8 | May every author ask through every connection to a broker? | Yes, unless the administrator limits it to some workflows, as for sources (decided and built 2027-01-01, [T4](../changes/t4-nats.md)) |
