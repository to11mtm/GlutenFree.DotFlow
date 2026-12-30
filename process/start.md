# Start here

Sometimes a system shouldn't go on alone: a price list would change 4,000 prices, or a new version of the shop is ready to go live. Then somebody has to say yes. This service asks the
right people, shows them what they decide about, and tells the system what they said.

```mermaid
flowchart LR
    S["A system,<br/>such as DotFlow"] -->|"may I load 4,212 prices?"| A["Approvals"]
    A -->|"asks the data owners"| P["Anna"]
    P -->|"yes, because …"| A
    A -->|"yes, from Anna"| S
```

## Try it: one command, no Docker

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download). From the top of the repository:

```powershell
dotnet run --project process/Processes.Api -- demo
```

The first time it takes a minute to build. When it says so, open <http://localhost:5080>.

1. Choose **Anna Berg**. One task waits for you: *Load 4,212 changed rows*.
2. Open it. It shows how many prices change, how many it was last time, and some examples. A flower pot goes from €8 to €80. Is that right?
3. Decide: **Load 4,212 rows**, or **Refuse the file** with a reason.
4. Open **The other system**. It plays the system that asked. It has your answer, and went on with it.

Then try what happens around it:

| Try this | What you see |
| --- | --- |
| Under **The other system**, let a price list arrive twice | The newer one takes the place of the older one, so nobody approves an old file |
| Let one with 12 changes arrive | Nobody is asked: the system decides when it needs somebody |
| **Be somebody else**: Sam. Then let a new build be ready, and open the task | Sam can't approve their own release |
| Be Tom, then Priya, and approve it | It takes two |
| Be Anna, and choose **Being away**. Then be the one who stands in | They decide for Anna, and the history says so |
| Be Anna, and open **Administration** | People, what needs help, and the task types |

`Ctrl+C` ends it. What you did is kept; `demo --again` begins from the start, and `--port 5081` takes another port.

## Try it with DotFlow: one command with Docker

You need Docker. This starts the approvals, DotFlow with its designer, and a Postgres database:

```powershell
docker compose -f process/compose.yaml up
```

The first time it builds everything, which takes some minutes. Wait for `Ready.`

1. Open <http://localhost:5277>, DotFlow's designer. Open **Price import**, press **Run** and then **Start**. It stops at *Wait for the answer*.
2. Open <http://localhost:5080> in a second tab, choose **Anna Berg**, and decide.
3. Go back to the first tab: the run went on, and loaded the prices or left them.

In the first step, *Read the price list*, change `rows` to 12, save, and run it again: nobody is asked. **Release a build** is the other example, and needs two people. (The
menu *Approvals* in DotFlow is about something else: which scripts may run.)

`Ctrl+C` stops it. To delete it with everything in it:

```powershell
docker compose -f process/compose.yaml down --volumes
```

Without Docker you can also start DotFlow (`./run-dev.ps1`) beside the approvals, and import the workflows from [examples/dotflow](examples/dotflow). They need two global variables in
DotFlow: `approvalsUrl`, and `approvalsKey` as a secret, with the key that `system add dotflow` shows. DotFlow also has to be [allowed to call](../docs/outbound-http.md) the approvals, and
needs `Signals:PublicUrl`.

## Make your own

A decision is described by a **task type**: a folder with two files. The easiest start is a copy of
[examples/types/import-approval](examples/types/import-approval).

| File | Says |
| --- | --- |
| `type.json` | Who decides, how many have to agree, until when, the answers, and what a newer one does to an older one |
| `page.template` | What people see. [How to write one](../docs/architecture/plans/12b-templates.md) |

```powershell
dotnet run --project process/Processes.Api -- types check process/examples/types
```

says what is wrong, with the line. Set `Types:Folder` to your folder, and the types are published at the next start.

Asking is one call, from anything that can make one:

```json
POST /api/v1/tasks
Authorization: Bearer prk_…

{ "type": "import-approval", "key": "import-2027-01-14", "askedBy": "local:sam",
  "answerTo": "https://my-system.example/answers/42", "values": { "rows": 4212 } }
```

The answer comes as a POST to `answerTo`. More in [the API](api.md) and [how answers are sent](work.md).

## For real use

The two ways above are for trying it out: nobody has to sign in, and the passwords in the compose file are in this repository. For a real one:

| Set | To |
| --- | --- |
| `SignIn` | Accounts, Windows or single sign-on: [how](sign-in.md). Leave out `SignIn:None` and `Demo` |
| `PublicUrl` | The https address that people use. Put a proxy in front that takes https |
| `Database` | Postgres, with a password of its own. SQLite is fine for one server and a small team: [the difference](store.md#postgres-and-sqlite) |
| `Answers:Allowed` | Where answers may go, and nowhere else |
| `Mail` | Your mail server, or nobody hears about new tasks: [settings](work.md#settings) |
| Keys for systems | `system add dotflow` shows one once. `Systems:dotflow:Key` sets one from outside, for containers: take 40 or more random characters after `prk_` |
| Backups | The database has everything, also the server's own keys |

`docker build -f process/Dockerfile -t approvals .` makes the image. It listens on port 8080, keeps SQLite in `/data`, and also takes the commands, such as
`docker run --rm approvals help`.

**Not finished yet:** see what is missing in [signing in](sign-in.md#not-there-yet) and [the pages](pages.md#not-there-yet).
