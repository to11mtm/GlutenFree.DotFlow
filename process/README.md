# The process solution

**New here? [Start here](start.md)**: one command, and you approve something.

Approvals and business processes for people, on top of DotFlow. It is a product of its own that lives in this repository: it shares the build
rules, but **no code**. The two talk over HTTP. `IndependenceTests` fails when a project of one side uses one of the other.

Plans: [the whole](../docs/architecture/plans/12-process-engine-solution.md), [cases and products](../docs/architecture/plans/12a-cases-and-products.md),
[templates](../docs/architecture/plans/12b-templates.md), [task service](../docs/architecture/plans/12c-task-service.md),
[designers](../docs/architecture/plans/12d-designer-requirements.md). There is a
[mock-up to click](../docs/architecture/mockups/process/README.md).

| Project | What |
| --- | --- |
| `Processes.Templates` | What people see: turns a template and values into blocks to show. No dependencies |
| `Processes.Core` | The rules of tasks: who may decide, when enough people did, what a rejection does, several tasks about one subject, looking up again who decides. No database and no clock |
| `Processes.Types` | Task types: who decides, what they see and what follows, as [files](api.md#task-types) |
| `Processes.Api` | The [API](api.md) for systems and people, the [workers](work.md) that send answers, mails and reminders, [signing in](sign-in.md), and the [pages](pages.md) |
| `Processes.Store` | Keeps tasks on Postgres or SQLite: [how it works](store.md) |
| `Processes.Tests` | Tests of templates, rules and types. The shared template examples are the ones of the mock-up |
| `Processes.Tests.Store` | Tests of the store, on both databases. Postgres needs Docker |
| `Processes.Tests.Api` | Tests of the API and the workers, with the real server |
| `Processes.Tests.DotFlow` | The whole way with a real DotFlow server, while both are killed. Not in the solution: [how to run it](work.md#tests) |
| `Dockerfile`, `compose.yaml` | The image, and everything together with DotFlow to try it: [how](start.md#try-it-with-dotflow-one-command-with-docker) |
| `Processes.Measure` | Measures how fast the store is |

```powershell
dotnet test process/Processes.sln
```

Warnings are errors here.

## Using a template

```csharp
var template = Template.Read(text);                    // never throws for a bad template
var problems = template.Check(parts);                  // mistakes, with their line, before publishing
var page = template.Render(values, parts);             // values: a JsonElement
var mail = PlainText.Write(page);
```

A page is **text in blocks, not HTML**. Whoever draws it has to encode it; Blazor does.

## Working with the rules

```mermaid
flowchart LR
    E[(Events)] --> F["TaskState.From"] --> S[State]
    S --> D["TaskDecisions.Answer,<br/>Refresh, Tick, …"]
    W["What somebody wants"] --> D
    D --> N["New events<br/>or a refusal"]
    N --> E
```

- **Everything is a function:** state and wish in, events out. The caller brings the time, the people and their groups, and stores the events.
- **Events are for ever.** `TaskEventJson` has their names. A property can be added with a default; one that has to mean something else needs a new event.
  `stored-events.json` in the tests is what the first version wrote: add to it, never change it.
- `RandomTasksTests` does random things to 10,000 tasks and checks each promise after every step. A new rule belongs there too.
