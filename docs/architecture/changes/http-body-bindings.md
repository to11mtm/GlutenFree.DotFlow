# HTTP Request: references in the body and headers

The HTTP Request node now fills in `{{…}}` in its body and headers, also deep inside objects and lists. The docs always said so, but
both were sent as literal text.

## How it works

```mermaid
flowchart TD
    A["body or headers,<br/>as the author wrote them"] --> S{"Send as written<br/>turned on?"}
    S -- yes --> L[Sent unchanged]
    S -- no --> W["Look at every text,<br/>also inside objects and lists"]
    W --> R{"Has a {{…}}?"}
    R -- no --> K["Stays<br/>(\\{\\{ becomes {{)"]
    R -- yes --> V{Resolves?}
    V -- no --> F["The node fails and names the place,<br/>such as body.lines[0].sku"]
    V -- yes --> P["The value is put in as it is<br/>and never searched again"]
```

- **Only authored text is filled in.** The walk goes over what the author wrote, not over what a reference brings in. A response that
  contains `{{Variable.apiKey}}` can't read that variable.
- **Types are kept.** `"{{input.count}}"` becomes a number if it is one.
- **Names stay as they are**, in JSON and in headers.

## Existing workflows

| A body or header with | Before | Now |
| --- | --- | --- |
| `{{Variable.x}}` or `{{node.port}}` that resolves | Sent literally | Filled in |
| `{{name}}`, `{{#items}}`, a typo | Sent literally | **The node fails**, and the error says how to send braces literally |
| `\{\{` | Sent literally | Sent as `{{` |

Saving such a workflow warns (`VB003`), and the designer shows an error with "escape as literal". **A workflow that nobody opens or saves
gets no warning**; it fails at its next run. This was decided on 2026-12-27, together with a setting for each of the two fields that sends it
exactly as written: `sendBodyAsWritten` and `sendHeadersAsWritten`, both off.

## What changed

| Area | Change |
| --- | --- |
| Modules | `body` and `headers` set `SupportsTemplates`. New: `ModulePropertyDefinition.TemplatesOffProperty`, the name of the setting that turns it off |
| Binder | Objects and lists are searched in every property that takes references and isn't declared as text. Among the built-in nodes only these two were; the [JSON node](json-node-values.md) followed |
| On save | `VB003`: braces that can't be filled in, in any field that takes references. `VB001` and `VB002` look inside objects too |
| Designer | Checks, quick fixes, renaming a variable and the import report look inside objects. The picker and ƒx insert at the cursor, so the body stays JSON |
| API | Creating and updating a workflow return `warnings` when there are any; before, only `/validate` did. Module descriptions have `templatesOffProperty` |
| Database, configuration | None |

**Modules of others:** a property that sets `SupportsTemplates` and isn't of type `string` now gets references inside objects filled in too.

**Fixed along the way:**

- A line break in a header value was sent as it was, so data could have added headers. Now the node fails. This also covers an API key.
- `{{request-1.body}}` failed on the server, because it was read as a subtraction. The designer gives nodes such names, so what its picker
  inserted didn't work.
- Saving failed for a node with metadata, such as a pinned module version, that has a field with references.
- `\{\{` inside data that was filled in lost its backslashes.

## What still doesn't work

- **In an expression, a node name with a hyphen** is still a subtraction: `{{request-1.statusCode == 200}}`.
- **An object inside a longer text** arrives as the name of its .NET type: `"Data: {{input}}"`. On its own, `"{{input}}"`, it works.

## Where to look

- [PropertyBinder.cs](../../../Workflow.Modules/Binding/PropertyBinder.cs), [TemplateText.cs](../../../Workflow.Modules/Binding/TemplateText.cs),
  [LiteralBraceChecker.cs](../../../Workflow.Modules/Validation/LiteralBraceChecker.cs)
- [TemplateFields.cs](../../../Workflow.UI/Workflow.UI.Client/Designer/State/TemplateFields.cs),
  [JsonTokenInsertion.cs](../../../Workflow.UI/Workflow.UI.Client/Designer/State/JsonTokenInsertion.cs)
- [NestedTemplateBindingTests.cs](../../../Workflow.Tests/Modules/Binding/NestedTemplateBindingTests.cs),
  [HttpTemplateTests.cs](../../../Workflow.Tests/Modules/Http/HttpTemplateTests.cs)
