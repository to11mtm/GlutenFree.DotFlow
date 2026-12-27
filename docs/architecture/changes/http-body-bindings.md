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
- `{{request-1.statusCode == 200}}` failed too, and so did such names in the conditions of connections: in an expression, the
  hyphen was still a minus.

## A hyphen in an expression

`a-b.x` can be the node `a-b`, or `a` minus `b.x`. **The nodes that have run decide**: the longest name that is one of them, and has that
output, is read as a node. Anything else stays a minus.

| Expression | Read as |
| --- | --- |
| `request-1.statusCode == 200` | The node `request-1` |
| `Variable.a-Variable.b`, `Variable.count-1.5` | Subtractions |
| `Variable.total-request-1.count` | The variable minus the output of `request-1` |
| `value-request-1.count` (condition) | `value` minus the output of `request-1` |
| `"request-1.statusCode"` in quotes | Text |

If the name can only be a node (`request-9.body`; `9.body` isn't a number) but can't be read, the error says why. The designer marks it,
and saving warns: `VB003` if there is no such node, `VB002` if it isn't upstream. Names without a hyphen aren't checked inside an
expression in a field, because they can also be a parameter there (`x => x.id`).

## A value inside a longer text

On its own, `"{{input}}"`, a value keeps its type. Inside a longer text, `"Data: {{input}}"`, it is written like this, in every field
that takes references and in the values of SQL parameters (decided on 2026-12-27):

| Value | Before | Now |
| --- | --- | --- |
| Object or list | Usually the name of its .NET type | Compact JSON: `{"id":5}` |
| Boolean | `True` | `true` |
| Decimal number | By the server's language: `1.5` or `1,5` | `1.5` |
| Date | By the server's language | ISO 8601: `2026-12-27T10:00:00Z` |
| Bytes | `System.Byte[]` | Base64 |
| Text, null | As it is, nothing | The same |

**Existing workflows** that compare such a text with `True`, or rely on the server's number or date format, see a different text.
An object that contains itself can't be written, so the node fails.

Run history and logs also hide a secret variable that is an object, or has quotes in it, when it was written into a text this way.

## Where to look

- [PropertyBinder.cs](../../../Workflow.Modules/Binding/PropertyBinder.cs), [TemplateText.cs](../../../Workflow.Modules/Binding/TemplateText.cs),
  [ReferenceTokens.cs](../../../Workflow.Modules/Binding/ReferenceTokens.cs) (the designer has a copy),
  [ValueText.cs](../../../Workflow.Modules/Binding/ValueText.cs),
  [LiteralBraceChecker.cs](../../../Workflow.Modules/Validation/LiteralBraceChecker.cs)
- [TemplateFields.cs](../../../Workflow.UI/Workflow.UI.Client/Designer/State/TemplateFields.cs),
  [JsonTokenInsertion.cs](../../../Workflow.UI/Workflow.UI.Client/Designer/State/JsonTokenInsertion.cs)
- [NestedTemplateBindingTests.cs](../../../Workflow.Tests/Modules/Binding/NestedTemplateBindingTests.cs),
  [HttpTemplateTests.cs](../../../Workflow.Tests/Modules/Http/HttpTemplateTests.cs),
  [HyphenatedNodeExpressionTests.cs](../../../Workflow.Tests/Modules/Binding/HyphenatedNodeExpressionTests.cs)
