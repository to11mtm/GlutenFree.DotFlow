# The process solution

Approvals and business processes for people, on top of DotFlow. It is a product of its own that lives in this repository: it shares the build
rules, but **no code**. The two talk over HTTP. `IndependenceTests` fails when a project of one side uses one of the other.

Plans: [the whole](../docs/architecture/plans/12-process-engine-solution.md), [cases and products](../docs/architecture/plans/12a-cases-and-products.md),
[templates](../docs/architecture/plans/12b-templates.md), [task service](../docs/architecture/plans/12c-task-service.md). There is a
[mock-up to click](../docs/architecture/mockups/process/README.md).

| Project | What |
| --- | --- |
| `Processes.Templates` | What people see: turns a template and values into blocks to show. No dependencies |
| `Processes.Tests` | Its tests. The shared examples are the ones of the mock-up |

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
