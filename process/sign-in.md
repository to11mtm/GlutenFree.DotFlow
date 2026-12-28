# Signing in, and who stands in for whom

There are no pages yet (step S7). Everything here works through the [API](api.md), and is what the pages will use.

```mermaid
flowchart LR
    B[Browser] --> W{Which way?}
    W -->|name and password| A[Accounts here]
    W -->|Windows| N["Active Directory<br/>(Kerberos)"]
    W -->|single sign-on| O["OpenID Connect:<br/>Entra ID, Keycloak, Okta, …"]
    W -->|none| C["Choose who you are.<br/>Only to try it out"]
    A & N & O & C --> S[("Session")]
    S --> K["Cookie with a secret"]
    K -. "each request: who is it,<br/>which groups, whom do they stand in for?" .-> S
```

The cookie only holds a secret. Who that is and what they may do is asked from the database for each request, so **signing out, switching somebody off or taking a group
away works at once**. A session ends after 12 hours (`SignIn:Hours`).

## First start

There is no password that everybody knows. As long as nobody has an account, the server writes a link to its log at each start:

```text
There is no administrator yet. Whoever opens this link first becomes it, within a day: https://approvals.example.com/welcome#…
```

Until the page exists, use the part after `#`:

```powershell
Invoke-RestMethod http://localhost:5080/api/v1/sign-in/invitation/accept -Method Post -ContentType application/json -Body '{ "token": "…", "account": "anna", "name": "Anna Berg", "password": "…" }' -SessionVariable me
```

If the administrator is gone: `person set local:anna --name "Anna Berg" --groups local:administrators` and `person invite local:anna` on the server make a new one.

## The ways

Several can be on at the same time. **None** can't: anybody could choose to be somebody who signs in properly.

### Accounts (`SignIn:Accounts`, on if nothing else is said)

- An administrator makes a person and sends them a link. They choose the password themselves, so nobody else ever knows it. The link works once, for three days; a new one replaces it.
- A password has at least 12 characters. It is kept as PBKDF2 with SHA-512 and 210,000 rounds.
- After five wrong passwords the account has a pause: 30 seconds, then twice as long each time, up to 15 minutes. It is never locked for good, or anybody could lock anybody out.
  One address can try 30 times a minute (`SignIn:TriesPerMinute`).
- A wrong name and a wrong password get the same answer after the same work.

### Single sign-on (`SignIn:Sso`)

```json
"PublicUrl": "https://approvals.example.com",
"SignIn": { "Accounts": { "Enabled": false }, "Sso": { "company": {
  "Text": "Company account", "Authority": "https://login.microsoftonline.com/<tenant>/v2.0",
  "ClientId": "…", "ClientSecret": "…", "IdClaim": "oid", "GroupsClaim": "groups" } } }
```

- **`company` is our name for it.** It becomes part of every id (`company:42`), so don't change it later.
- Tell the sign-in server this address: `{PublicUrl}/sign-in/callback/company`.
- `IdClaim` has to be something that never changes and is never given to somebody else: `sub` if not set, `oid` for Entra ID. Never the mail address.
- **Too many groups:** Entra ID then sends a pointer instead. Signing in is refused and says so, because going on would look as if somebody had no groups. Let the application only
  get the groups that are assigned to it.
- A mail address that the sign-in server calls unverified isn't kept: mails about tasks would go to somebody else.
- `ClientSecret` is better set as an environment variable: `SignIn__Sso__company__ClientSecret`.
- If somebody is switched off *there*, they stay signed in *here* until their session ends. Switch them off here to end it at once.

### Windows (`SignIn:Windows`)

For a server on Windows in the domain. People are kept by their fixed id (`ad:S-1-5-21-…`), and so are groups. The address has to be in the browser's intranet zone, or Windows asks for a
password. On other systems, put Keycloak or AD FS in front of the directory and use single sign-on.

### None (`SignIn:None`)

Everybody chooses who they are from the people that are known (`person set`). For trying it out and closed test networks:

- It has to be switched on by name, and takes the place of accounts.
- It only works on the server's own computer. `AllowRemote` changes that.
- Every answer is kept as **not verified**, for ever. Once real sign-in is switched on, sessions without it are over.

## Groups

Types name groups such as `local:data-owners`. Somebody is in such a group because an administrator put them there, or because the settings connect it with a group of the provider:

```json
"Groups": { "data-owners": [ "ad:S-1-5-21-…-1105", "company:3f0c…" ] }
```

So no type has to change when the way to sign in does. What a provider says about groups is taken over at each sign-in; what an administrator gave stays.

| | Who | May |
| --- | --- | --- |
| Administrators | `Access:Administrators`, `local:administrators` if not set | Look after people, read all tasks, look up again who decides |
| Auditors | `Access:Auditors`, `local:auditors` | Read all tasks |

Neither may decide a task unless they are asked. An administrator can put themselves into a group; that is in the log about people, with their name.

## Being away

`PUT /api/v1/me/absence` with `{ "deputy": "local:tom", "from": "…", "until": "…" }`. An administrator can do it for somebody who fell ill.

- The deputy sees and decides what the other could, and gets their mails too. The history says who decided, and for whom.
- Whoever asked for something can't have it decided by their deputy, and a person counts once, for themselves or for somebody else.
- One step only: Tom doesn't pass it on when he is away himself.
- Nobody stands in for somebody who was switched off.

## When somebody leaves

| | What happens |
| --- | --- |
| **Switched off** | Sessions end. For open tasks that name them, it is looked up again who decides. The answer lists the tasks that still name them, because their type does |
| **Erased** | Name, address, groups and account are gone. What they decided stays, with their id. **The id is never used again:** whoever got it would get the history too |

## Routes

| Route | For | What |
| --- | --- | --- |
| `GET /api/v1/sign-in` | All | The ways there are |
| `POST /sign-in/password`, `/sign-in/none`; `GET /sign-in/sso/{name}`, `/sign-in/windows` | All | Sign in. The last two take `returnTo`, a page of this server |
| `POST /sign-in/invitation`, `/sign-in/invitation/accept` | Whoever has a link | Look at it, choose a password |
| `GET /me` | People | Who they are, and for whom they stand in |
| `POST /me/sign-out`, `/me/sign-out-elsewhere`, `/me/password` | People | |
| `GET`, `PUT`, `DELETE /me/absence`; `GET /me/people?search=` | People | Being away; finding a deputy |
| `GET /admin/people`, `/admin/people/log`; `PUT`, `DELETE /admin/people/{person}` | Administrators | |
| `POST /admin/people/{person}/invite`, `/switch-off`, `/switch-on`; `PUT`, `DELETE …/absence` | Administrators | |

## Behind a proxy

Set `PublicUrl`, and `Proxy:Trusted` to the proxy's address. Without the second, all people share one limit for wrong passwords. With an `https` address the cookie is only sent encrypted and
only to this host.

**Other sites can't act for somebody who is signed in:** the cookie isn't sent along (`SameSite`), and changes from a page of another site are refused.

## Not there yet

- Pages (S7).
- Connecting two ways to sign in of one person, for example when they move from an account to single sign-on. Until then they are two people. Hand over their open tasks.
- Signing in again to decide, for strict audit.
- A second factor for accounts here. With single sign-on, the sign-in server does that.

## Tests

`Processes.Tests.Api/SignInTests.cs` has the rules and the attacks above, also Windows sign-in over a real connection. `KeycloakTests.cs` goes the whole way with a real Keycloak (needs Docker).
