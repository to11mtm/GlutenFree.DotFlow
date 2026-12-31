# Plan 12: templates for what people see

**Status:** 2026-12-27. Built twice: in .NET for the product ([Processes.Templates](../../../process/README.md)), and in the browser for the
[mock-up](../mockups/process/README.md) and later the editor ([template.js](../mockups/process/template.js)). A designer comes later.

## What it does

A task or request arrives with values. A **template** says which of them to show, and how. It is short text that belongs to a process and is
published with it.

```mermaid
flowchart LR
    D["Values<br/>from the form, DotFlow<br/>or another system"] --> E
    T["Template<br/>of the process"] --> E
    P["Shared parts<br/>budget, supplier"] --> T
    E["Engine"] --> W[Page in the inbox]
    E --> M["E-mail"]
    E --> X[Export]
    E --> R["Problems,<br/>with their line"]
```

```text
input amount number
input supplier text
input budget group
input orders list

title Order for {{amount | money}}
summary {{amount | money}} from {{supplier}}.

use budget amount=amount left=budget.left
when amount > 5000
  note Please add a second offer.
otherwise
  text No second offer is needed.
section Earlier orders
  table orders first 3
    What = {{what}}
    Cost = {{cost | money}}
```

## The language

| Line | Shows |
| --- | --- |
| `input name kind` | Nothing. Names a value the template expects: `text`, `number`, `list`, `yes/no`, `group` |
| `title …`, `summary …` | The headline, and one sentence for the e-mail |
| `text …`, `note …` | A paragraph; a highlighted one |
| `figures` | Large numbers. Below it, lines such as `cost = {{amount | money}}` |
| `facts` | Pairs of label and value, written the same way |
| `table items first 5` | One row per item. Below it, one line per column |
| `bar amount of total Label` | A share as a bar |
| `link Text to {{url}}` | A link, `https` only |
| `section Heading` | A heading with the lines below it |
| `when condition`, `otherwise` | The lines below, only in some cases. `>`, `<`, `>=`, `<=`, `=`, `!=`, `and`, `or`, `not`, `has`, brackets |
| `each items` | The lines below, once per item. Inside, `{{name}}` is the item's own value first, `{{item}}` the item |
| `use part a=b` | A shared part, with exactly the values it is given |

What belongs together is indented. A line that starts with `#` is a remark.

`{{…}}` looks as in DotFlow, with ways to show a value: `number`, `money`, `percent`, `days` ("tomorrow"), `plus`, `minus`, `times`,
`count`, `join`, `plural`, `default`. It isn't DotFlow's binding: scripts can't be used here.

## Custom pieces

| Want | Do |
| --- | --- |
| Something of your own that several processes use | **A shared part.** It has its own inputs and sees nothing else, so it can be changed safely. The editor names the processes that use it |
| Another view for one step | **A page of its own**, chosen at the step. The new colleague in the mock-up sees one |
| A value from another system | The caller sends it, or DotFlow fetches it in a step before |
| A new kind of block or format | A developer adds it to the engine, for everybody. Not in version 1: plug-ins |

## Rules

1. **A template can't contain HTML or code.** So an author can't break the page, every page works on a phone and with a screen reader, and one
   template serves page, e-mail and export.
2. **Values are only shown, never interpreted,** neither as HTML nor as a template.
3. **Nothing is silently missing.** A value that wasn't given shows as "(missing)" and is reported. `default` allows it.
4. **Mistakes stop publishing.** The check knows unknown names, formats and parts, and tries the example values.
5. **It always ends.** Repeats only over a list that was given: 200 rows, 2,000 blocks, parts 5 deep, nested 20 deep, 500,000 characters.
6. **A running request keeps its template and parts,** so an approval always shows what was approved. Together with the values they belong into the
   [fingerprint](12a-cases-and-products.md#what-changes-in-plan-12) of the approval.
7. **A bad template never blocks a decision.** If one can't be shown, the task lists its values plainly.

Rule 7 isn't in the mock-up.

## Why not something that exists

| | Good | Why not |
| --- | --- | --- |
| **Liquid** ([Fluid](https://github.com/sebastienros/fluid), .NET) | Known, made for templates by users | Makes text: every author would write HTML for the page and again for the e-mail, and own its safety, phone layout and accessibility |
| **[Adaptive Cards](https://learn.microsoft.com/adaptive-cards/templating/language)** | Blocks as here, values kept apart, templating for .NET and JavaScript | Nested JSON is hard to write by hand, and our own blocks would be extensions. A good **output** later, to show tasks in Teams |
| **Razor, or DotFlow's scripts** | Everything is possible | Everything is possible: it is code, and belongs to developers |

The cost is a small language of our own. It stays small: under 250 lines, no functions, no variables, no loops except over lists.

## In .NET

- A library without dependencies: read, check, render. Rendering gives blocks, not HTML. The Blazor page, the e-mail and the export each draw them.
- **The same examples decide.** [template.examples.json](../mockups/process/template.examples.json) has templates, values and expected results. The
  .NET engine passes them too, so the preview in the browser and the real page show the same. 60,000 random templates gave no difference either.
- **Numbers are exact** (`decimal`), and only plain ones count: digits with a point, no exponent. Nothing depends on the server's language.
- The language of numbers, dates and money comes from the installation, later from the person. The mock-up has English and euros only.

## The designer, later

It edits the same blocks by dragging and writes the same text, so nothing made now is lost. Remarks have to survive that. The editor in the
mock-up is the step before it: buttons insert blocks, values are clicked in, and the preview follows each key.

## Not yet

Pictures, columns, dates (only "in 3 days"), sorting and filtering lists, translations, input fields in a template (the form is part of the
process), and plug-ins.
