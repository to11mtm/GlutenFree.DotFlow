# The pages

What people see: in `Processes.Api/Pages`, after the [mock-up](../docs/architecture/mockups/process/README.md).

| Page | For | What |
| --- | --- | --- |
| `/` | People | What waits for them, only by name, what they asked for, what they answered |
| `/tasks/{id}` | Those it concerns, administrators, auditors | What it is about, the answers, handing over, a comment, what happened |
| `/away` | People | Who stands in, from when to when |
| `/sign-in`, `/welcome`, `/password` | All; people | Signing in, choosing a password, changing it |
| `/admin` | Administrators | Tasks that nobody can decide, and what couldn't be sent, with "Try again" |
| `/admin/people`, `/admin/person` | Administrators | People, their groups, a link for a password, switching off, erasing, and what was changed |
| `/admin/types` | Administrators | The task types that count now, with their examples as people see them. They are changed as [files](api.md#task-types) |

## Try it

```powershell
$env:Types__Folder = "$PWD/process/examples/types"; $env:SignIn__None__Enabled = "true"
```

```powershell
dotnet run --project process/Processes.Api -- person set local:anna --name "Anna Berg" --groups local:data-owners,local:release-approvers,local:administrators
```

```powershell
dotnet run --project process/Processes.Api -- --urls http://localhost:5080
```

Then open <http://localhost:5080>. With this setting nobody has to [sign in](sign-in.md#none-signinnone).

## How they work

```mermaid
sequenceDiagram
    participant B as Browser
    participant P as Page
    participant D as TaskDesk
    B->>P: GET /tasks/…
    P->>D: may they see it? What can they answer?
    D-->>P: page, answers, fingerprint
    P-->>B: HTML with a form
    B->>P: POST: answer, fingerprint, reason
    P->>D: the same rules as the API
    alt done
        P-->>B: go to the inbox, "Your answer is saved"
    else refused
        P-->>B: the task as it is now, why, and what was typed
    end
```

- **Ordinary pages and forms** (Blazor, rendered on the server). There is no connection that stays open and nothing kept in memory per person, so a restart doesn't disturb anybody.
- **Everything works without scripts.** The small script shows times in the browser's zone, asks before switching off and erasing, takes the secret out of an invitation's address, and
  moves to what went wrong.
- **API and pages share the rules.** `TaskDesk` and `PeopleDesk` say who may see and do what. A page never decides that itself.
- **After a change the browser loads a page anew**, so loading again doesn't send an answer twice.
- **Somebody else was faster:** the page shows what they decided instead of an error.

## Safety

| Against | How |
| --- | --- |
| Text that is really HTML or a script | Everything others wrote is encoded; the policy allows no script but ours |
| Another site showing these pages inside its own, to make somebody click "Approve" | `frame-ancestors 'none'` |
| Another site sending a form | A secret in each form, and the [check of the origin](sign-in.md#behind-a-proxy) |
| Words in a link that look like ours | Messages in addresses are names, and the text is always ours |
| The next person at the same computer | Pages aren't kept by the browser |

## For a new page

- It needs `@attribute [Authorize(Policy = Access.…)]`. `EveryRoute_HasARule_AndRefusesStrangers` fails without it.
- **A form that isn't always shown needs an empty, hidden one with the same `@formname` in the other case.** Blazor looks for the form before it does anything, and somebody can still have the
  old page open. Otherwise they get an error instead of an explanation.
- No `style` attributes, scripts in the page, or pictures from elsewhere: the policy blocks them. Every field goes into a `<label>`. `PageTests` looks at each page it gets for this, for one
  headline, and for buttons without a name.
- Times go through `<When>`, and names through `Words.NamesAsync`.

## Not there yet

- Another language than English.
- Publishing a type in the browser; the [designer](../docs/architecture/plans/12d-designer-requirements.md) comes later.
- Giving keys to systems: `system add` on the [command line](api.md#systems).
- Finding a task without its link, for auditors.
- Nobody but its makers has tried it. The [session with five people](../docs/architecture/mockups/process/README.md#a-session-with-one-person-30-minutes) is still to come.
