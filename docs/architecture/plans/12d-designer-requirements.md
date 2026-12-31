# Plan 12: what the designers have to do

**Status:** requirements, 2026-12-27. Gathered from [plan 12](12-process-engine-solution.md), [cases and products](12a-cases-and-products.md),
[templates](12b-templates.md), the [task service](12c-task-service.md), the [mock-up](../mockups/process/README.md) and the owner's answers. The designers are milestone
5; the files and API that they will edit come before. Not about DotFlow's own designer, which is for developers ([designer](../../designer.md)).

There are two, which share one frame:

```mermaid
flowchart LR
    BA[Business analyst] --> PD
    BA --> TD
    subgraph Designer
        PD["Process designer<br/>steps, people, rules"]
        TD["Template designer<br/>what people see"]
        PD --- TD
    end
    Designer --> DR[Draft]
    DR --> CH{"Checks and<br/>examples"}
    CH -- wrong --> DR
    CH -- fine --> P2[Second person<br/>publishes]
    P2 --> V["Version that<br/>never changes"]
    V --> NEW[New requests]
    V -. "only who decides,<br/>if chosen" .-> OPEN[Open tasks]
```

**Who it is for:** somebody who knows the process and doesn't write code. The measure is a person, not a feature list: *a business analyst changes the approval limit and
publishes it without a developer.*

**Must**: milestone 5 isn't done without it. **Should**: planned for it, can follow. **Later**: only so that nothing blocks it. The column *Mock-up* says whether it can be
tried there today.

## Both

| # | Requirement | | Mock-up |
| --- | --- | --- | :-: |
| D1 | Words of the business: step, approval, "who", "by when". No ports, JSON, expressions or BPMN symbols | Must | ● |
| D2 | Work on a draft. The published version runs on until the new one is published | Must | ● |
| D3 | Undo each change, and discard all | Must | ● |
| D4 | Say what changed in sentences: "The limit went from €5,000 to €10,000" | Must | ● |
| D5 | Name mistakes at once, where they are, in words that say what to do. A mistake that would stop a task blocks publishing; a warning doesn't | Must | ● |
| D6 | Examples that must still work: "an order for €7,500 goes to Finance". One that goes another way blocks publishing until somebody says it is meant | Must | ● |
| D7 | A second person publishes, if the installation wants it; always in strict mode. They see the sentences and the examples, not only a button | Must | ● |
| D8 | Published versions never change. Any old one can be seen, compared, and taken as a new draft | Must | |
| D9 | Everything works by keyboard and with a screen reader; no step needs dragging | Must | ○ |
| D10 | Usable at 1,280 pixels; on a phone at least read, comment and publish | Must | ● |
| D11 | Two people change one process: the second is told, nothing is silently overwritten | Must | |
| D12 | Who may design, publish and see each process is a right of its own | Must | |
| D13 | Who changed and published what, and when, is in the audit trail | Must | |
| D14 | Export and import as a file that can be read, compared and kept in Git. The file is what milestones 1 to 4 use, and nothing is lost on the way through the designer, remarks included | Must | |
| D15 | Start from an example: the four cases as patterns | Should | |
| D16 | Notes for colleagues on a step | Should | |
| D17 | Language and names can be translated | Later | |

## Process designer

| # | Requirement | | Mock-up |
| --- | --- | --- | :-: |
| P1 | Steps from top to bottom. Add between any two, move, remove | Must | ● |
| P2 | Kinds of steps: somebody decides or does something; DotFlow does something; several things at the same time. Milestone 2 adds form, rule and waiting for a time | Must | ● |
| P3 | A step only in some cases, from the values of the form, by choosing: "only if *the amount* is above *5,000*" | Must | ● |
| P4 | **Who:** people, groups, or a person from the form such as the manager. Search by name | Must | ○ |
| P5 | **How many:** one, all, or a number. Whoever asked can be left out, and is by default | Must | ● |
| P6 | **By when,** also "2 days before" a date of the form; and who is asked too when it is late | Must | ● |
| P7 | **After a rejection:** end it (default), end it another way, ask others level by level, or keep asking. As one question, with what it means for this step in a sentence | Must | |
| P8 | **Several about the same subject:** newest only, in order, one at a time, side by side. Asked when the process has a subject; never guessed. In order: also "wait for the work" and "stop after a rejection" | Must | |
| P9 | **Refresh:** how often who decides is looked up again, and whether answers are checked again. When publishing: "also use the new people for the 12 tasks that are open", with their list | Must | |
| P10 | Answers and their buttons: text with values ("Load {{rows}} rows"), which one needs a reason | Must | ○ |
| P11 | Send back for changes, and to which step | Must | ○ |
| P12 | A list of tasks that depends on the form: "laptop only for engineers" | Must | ○ |
| P13 | Choose DotFlow workflows from a catalogue with name, description, inputs and outputs. The workflow itself stays out of sight | Must | ○ |
| P14 | Show the whole way for given values, before anything runs | Must | ● |
| P15 | Try it: play a request through with sample people, and with time that can be moved | Should | ● |
| P16 | Rules with several conditions as a table, with warnings for gaps and overlaps | Should | |
| P17 | Forms: fields, kinds, required, visible per step | Must | |
| P18 | Import and export of BPMN | Later | |

## Template designer

It edits the blocks of the [template language](12b-templates.md) and writes the same text. The engine is built.

| # | Requirement | | Mock-up |
| --- | --- | --- | :-: |
| T1 | Preview that follows each change, as page and as e-mail, with example values | Must | ● |
| T2 | Insert blocks and values by choosing; only values that exist are offered | Must | ● |
| T3 | Change blocks in place: drag, move by key, remove, settings beside them. Text stays available for those who like it, and both can be switched at any time | Must | |
| T4 | "Show only if …" and "for each …" without writing them | Must | ○ |
| T5 | How a value is shown, by choosing from examples: 7400 · 7,400 · €7,400 | Must | ○ |
| T6 | Shared parts: make, use, change; see who uses one before changing it | Must | ● |
| T7 | A page of its own for one step | Must | ● |
| T8 | Example values: several sets, among them an empty and a very large one. Taken from a real task on request, with personal data left out | Should | ○ |
| T9 | Say what would be missing or cut: a value without an example, a table with 4,000 rows | Must | ● |
| T10 | Preview at phone width, and as plain text | Should | |
| T11 | Limits of the engine can't be reached by accident: the designer says it before the page does | Must | ○ |
| T12 | Compare two versions side by side | Should | |
| T13 | Own blocks by developers appear in the list like the built-in ones | Later | |
| T14 | Pictures, columns, full dates, sorting | Later | |

● can be tried, ○ partly

## Not asked for

- Drawing freely: position and colour carry no meaning. The order does.
- Everything BPMN has. A new kind of step needs two real processes that can't do without it.
- Scripts or formulas in the designer. What needs one is a DotFlow workflow.

## How it is checked

| What | Measure |
| --- | --- |
| The aim | Two people who design processes, not developers, do the mock-up's tasks 8 and 9 alone. **Before milestone 5 is started,** with the mock-up |
| D14, T3 | Every template and process of the tests goes through the designer and comes out the same, remarks included |
| T1 | The preview in the browser and the real page show the same: both engines run the same examples |
| D9 | Each task of the mock-up is done by keyboard only, and with a screen reader |
| D5 | Every problem that the checks of the task service know (`TaskRulesCheck`, `Template.Check`) is shown at its step or line |

## Still open

| # | Question | Suggested answer |
| --- | --- | --- |
| 1 | Add P7, P8 and P9 to the mock-up before people try it? | Yes. They are the newest and hardest to explain, so the best to test |
| 2 | One designer for DotFlow and for processes later? | No. They have different users. A link from a DotFlow step to its workflow for those who may see it |
| 3 | Is a second person to publish on by default? | Off for new installations, on in strict mode |
