# Trying the mock-up

**Status:** 2026-12-27. The clickable half of milestone 0 ([plan 12](../../plans/12-process-engine-solution.md),
[cases and products](../../plans/12a-cases-and-products.md)). Open [index.html](index.html) in a browser. It needs no server, but keep [template.js](template.js) beside it. Everything in it is
sample data and stays in that browser; "Start over" brings back the beginning.

It tests what the screens say and the order they come in. It proves nothing about the engine, sign-in or speed, and its look isn't final.

## What is in it

| Screen | Shows |
| --- | --- |
| **Inbox** | Tasks only for you, for your groups, and what you did. Each task shows what is decided about, so nobody has to look elsewhere |
| **Requests** | Every request as a line of steps: done, now with whom, next. Its history and its export |
| **New request** | Who will see it, while the amount is being typed |
| **Designer** | Steps from top to bottom, questions instead of settings, changes in sentences, examples that must still work, and a second person who publishes |
| **What people see** (in the designer) | The template behind each page, with a live preview as page and e-mail, and shared parts. See [templates](../../plans/12b-templates.md) |
| **Link by e-mail** | One step for somebody without an account (become *Jonas Falk*) |

The grey line at the top belongs to the mock-up, not to the product: become somebody else, let a day pass, send someone on holiday, switch on strict audit.
A change published in the designer really counts for new requests.

## A session with one person (30 minutes)

Five people are enough to find the big problems: two who would design processes, two who would only approve, one developer. Don't explain
the screens first. Ask them to say aloud what they expect before they click, and don't help.

| # | Task ("Things to try") | Watch for | Case |
| :-: | --- | --- | --- |
| 1 | Approve an import | Is the summary enough to decide? What else do they ask for? | 1 |
| 2 | Try to approve your own release | Do they understand why they can't? | 2 |
| 3 | Let a newer build arrive | Do they notice that an earlier approval no longer counts, and find that right? | 2 |
| 4 | Buy something for €7,000 | Do they look at "Who will see it"? Can they say who has it now? | 3 |
| 5 | Send a request back | Do they see the difference between sending back and rejecting? | 3 |
| 6 | Go on holiday | Where do they look for it? | 3 |
| 7 | Help a new colleague | Does the page for somebody without an account explain itself? | 4 |
| 8 | Change the rule | Can somebody who isn't a developer publish the change alone? What do they make of the example that "goes another way"? | 3 |
| 9 | Show something else | Can they add a sentence for some cases without help? Do they use the buttons or type? Do they understand a mistake that is named with its line? | 3 |

Ask at the end: What was missing? What would you do in your mail or a chat instead? Would you trust this to show who decided what?

## Good enough to go on

- Four of five people finish tasks 1, 4 and 5 without help.
- Both people who would design processes finish task 8 without a developer. **This is the riskiest assumption of plan 12.** If it fails, change
  the designer and try again before building it. The task service (milestone 1) doesn't depend on it.
- Everybody can say who has a request after opening it.

Write the results here, one line per person and task, without names:

| Person | 1 | 2 | 3 | 4 | 5 | 6 | 7 | 8 | 9 | What they said |
| --- | :-: | :-: | :-: | :-: | :-: | :-: | :-: | :-: | :-: | --- |

## The engine

[template.js](template.js) is the templating engine and knows nothing of the mock-up. The product has the same one in .NET, and both have to pass
[template.examples.json](template.examples.json). Its tests, with Node 20 or later:

```powershell
node --test docs/architecture/mockups/process/template.test.mjs
```

## Left out on purpose

Claiming a task from a group, saved filters, attachments, managing people and groups, dashboards, building forms, and deciding inside an e-mail.
