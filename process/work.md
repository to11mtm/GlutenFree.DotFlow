# Answers, mails and reminders

What the server does by itself: it tells callers how their tasks ended, tells people that they are asked, reminds them, and looks up again who decides.

```mermaid
flowchart LR
    T["Something happens to a task"] --> O[("Outbox, in the same<br/>transaction")]
    O -->|answer| A[AnswerWorker] -->|POST| C["The caller,<br/>such as DotFlow"]
    O -->|mail| S[MailSplitter] -->|"one per person"| M[MailWorker] -->|SMTP| P[People]
    D[("Tasks that are due")] --> W[DueWorker] -->|"reminders, others to ask,<br/>who decides now"| T
```

**Nothing gets lost when a server dies.** Whatever has to be sent is stored together with what caused it. A worker takes it for a while; if the worker dies, somebody else gets
it after that. So any number of servers can do this at once. Whoever changes something wakes the workers of its server, so usually it is sent at once. Otherwise they look every
2 seconds.

## Answers

```json
POST {answerTo}
X-Processes-Message-Id: 01a2ba06116b7fc5b1d4ddcda0d0e944

{ "taskId": "…", "outcome": "approve", "agreed": true, "comment": "Looks right",
  "by": [{ "person": "local:anna", "for": null, "at": "2027-01-14T09:00:00+00:00", "verified": true }],
  "content": "sha256:…", "correlationId": "import-2027-01-14" }
```

`outcome` can also be `withdrawn` or `replaced`; then `agreed` is `false`.

| The caller says | What happens |
| --- | --- |
| `2xx` | Delivered |
| `410` | Nobody was waiting any more: the run is over. Noted, and done |
| `408`, `429`, `5xx`, nothing within 10 seconds, or it can't be reached | Again after 5 seconds, then twice as long each time, up to an hour, for 7 days. Then it is given up |
| Anything else, also a redirect | Given up at once: the same again wouldn't help |

- **It arrives at least once, so it can arrive twice:** if the server dies after sending and before noting it. The id in the header stays the same. DotFlow takes the first and answers
  `200` to the second.
- **What came of it is in the task's history** (`caller-told`). What was given up is on the page [What needs help](pages.md), where an administrator can try it again.
- **`Answers:Allowed` is checked again when sending**, so an address that was removed there gets nothing, not even for older tasks.

### With DotFlow

**One node:** *Approval* with *Ask by* `task` ([how](../docs/architecture/changes/t2-approval-step.md#with-the-task-service)). It goes on as `approved` or `rejected`.

**Or three nodes,** if you need every field of a task: *Signal Address* for the wait, an *HTTP Request* to `POST /api/v1/tasks` with `"answerTo": "{{address.address}}"`, and the *Wait*. What comes out of `received` is the
answer above. Two complete workflows are in [examples/dotflow](examples/dotflow).

**One gap is on DotFlow's side.** If a single DotFlow server is killed while it is going on with an answer, the run is `Failed`, as any run that was in the middle of something
([plan 14](../docs/architecture/plans/14-durable-wait.md#when-a-server-dies)). The task shows the answer as delivered. In a cluster, "resume on failover" prevents that.

## Mails

| When | Who gets one |
| --- | --- |
| A task is opened | Everybody who can decide it |
| It is handed over, goes to others after a rejection, or others are asked too | Those who couldn't decide it before |
| A reminder | Everybody who still can |

- **"Can decide" is asked of the rules**, for each person. So whoever asked gets no mail if they may not decide it, and neither does somebody who already answered.
- **Who, is looked up when it is sent**, because groups change. Each person gets their own mail: one bad address holds nobody up, and nobody sees the others.
- **A task that has ended sends no more mails**, also if the mail server was down until then.
- The mail has the page as text and a link. Nobody can decide by answering it: a sender is easy to fake.
- At most 1,000 people get a mail about one task. The log says when there are more.
- **A mail can arrive twice** if the server dies right after sending it.

The link leads to the [page](pages.md) of the task, `{PublicUrl}/tasks/{id}`.

### Whom the server knows

Names, addresses and groups, from [signing in](sign-in.md) or from an administrator. On the command line:

```powershell
dotnet run --project process/Processes.Api -- person set local:anna --name "Anna Berg" --email anna@example.com --groups local:data-owners
```

Whoever [stands in](sign-in.md#being-away) for somebody gets a mail as well. `person list` shows the people, and `person erase local:anna` removes name, address and groups. What Anna decided stays in the history, with the id only.

## Reminders and who decides

- **Late** (`within`): others are asked too, and reminders go out as the type says.
- **`refreshEvery`**: who decides is looked up again with the newest version of the type. If that doesn't work, for example because the new version needs a value the task doesn't have,
  the task stays as it is, the log says why, and it is tried again in an hour.
- With `recheckAnswers`, an answer stops counting when its person isn't asked any more. **Somebody whose groups the server doesn't know keeps their answer:** it can't tell that they left one.

## Settings

| Setting | |
| --- | --- |
| `PublicUrl` | Where people find this service, for the link. Needed for mails |
| `Mail:Host`, `Mail:Port` | The mail server; port 587 if not set. **Without a host no mails are sent**, and none are kept for later |
| `Mail:Security` | `startTls` (default), `tls`, or `none`. `none` isn't possible with a password |
| `Mail:From` | Such as `Approvals <approvals@example.com>` |
| `Mail:User`, `Mail:Password` | If the server asks. Better as the environment variable `Mail__Password` than in a file |
| `Work:Enabled` | `false`: this server only has the API, and another one does the work |
| `Work:EverySeconds` | How often the workers look by themselves; 2 if not set |

A wrong mail setting stops the server at the start and names itself.

## Tests

| What | Where |
| --- | --- |
| Each rule above, with a real receiver and a small mail server | `Processes.Tests.Api/WorkerTests.cs` |
| Taking, splitting and postponing, on SQLite and Postgres | `Processes.Tests.Store` |
| The whole way with a real DotFlow server, while both are killed again and again | `dotnet build Workflow.Api`, then `dotnet test process/Processes.Tests.DotFlow`: about 80 seconds. It isn't in `Processes.sln`, whose tests don't need DotFlow |
