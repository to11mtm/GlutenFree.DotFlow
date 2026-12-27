# JSON node: objects, lists, numbers and booleans

The JSON node (`builtin.json.value`) now works with what the designer's JSON editor stores. Before, only JSON kept as text ran.

## What was wrong

The editor stores the JSON itself, not text. The node knew only text, so an object, list, number or boolean

- got a warning on save that it "isn't valid JSON" (a number didn't), and
- failed at run time with "the 'json' property is required but was empty".

## How it works now

| `json` holds | What comes out |
| --- | --- |
| An object, list, number or boolean | The same value. `{{…}}` in its texts is filled in, also deep inside |
| Text, such as `"{\"id\": {{input.id}}}"` | As before: references are filled in first, then the text is parsed |
| Text that is only a reference, `"{{input}}"` | The value it brings in. If that is text, it is parsed as before; if not, it is emitted (this failed before) |
| Nothing, `null` or empty text | The node fails, as before |

Inside objects the rules are those of the [HTTP body](http-body-bindings.md): types are kept (`"{{input.count}}"` becomes a number if it
is one), names aren't filled in, and what a reference brings in is never searched again. A reference that can't be filled in fails the
node and names the place, such as `json.lines[0].sku`. For literal braces, write `\\{\\{` in the JSON.

## Existing workflows

No run that worked changes: text behaves as before, and a node holding anything else always failed. That is also why there is no "as
written" setting like the one of the HTTP Request node.

## What changed

| Area | Change |
| --- | --- |
| Module | `json` is declared as `object` instead of `string`. That alone turns on filling in inside objects, on the server and in the designer |
| On save | No false warning any more; braces that can't be filled in are reported (`VB003`), also inside objects |
| Designer | No code change. The picker and ƒx insert at the cursor of an object or list, so it stays JSON |
| API | The module description gives `System.Object` as the type of `json` |

## Limits

- **Very large or very precise numbers** in an object lose digits, because the engine reads them as a 64-bit integer or a double. Kept as
  text, the JSON is passed on exactly.
- **A plain text as the whole value**, `"hello"`, still isn't accepted, because text is parsed as JSON. It works inside an object.

## Where to look

- [JsonValueModule.cs](../../../Workflow.Modules/Builtin/JsonValueModule.cs)
- [JsonNodeApiTests.cs](../../../Workflow.Tests/Api/V1/JsonNodeApiTests.cs),
  [JsonValueModuleTests.cs](../../../Workflow.Tests/Modules/JsonValueModuleTests.cs)
