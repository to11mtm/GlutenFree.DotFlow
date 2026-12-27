# T0: every route needs a role

With `Api:Auth:Require=true`, the older routes for database connections, LINQ, transform scripts and webhooks still answered everybody.
Now they need a role like the rest, and a test keeps new routes from slipping through. This is step T0 of plan 15 (answer triggers).

With `Require` off, which is the default, nothing changes.

## How it works

```mermaid
flowchart TD
    R[Request] --> P{"Does the route<br/>have a policy?"}
    P -- "no: health, metrics, status,<br/>signals, webhook trigger" --> A[Answered]
    P -- yes --> Q{"Api:Auth:Require?"}
    Q -- off --> A
    Q -- on --> S{"Valid API key or JWT?"}
    S -- no --> U[401]
    S -- yes --> L{"Has one of<br/>the policy's roles?"}
    L -- no --> F[403]
    L -- yes --> V{"?reveal=true on<br/>a connection?"}
    V -- "no" --> A
    V -- "yes, as Admin" --> A
    V -- "yes, as another role" --> F
```

| Routes | Read (Viewer and up) | Write (Developer, Admin) | Admin |
| --- | --- | --- | --- |
| `/api/database/connections` | List, get (masked) | Create, update, delete | `?reveal=true` |
| `/api/database/catalog` | List | Import, update, delete | |
| `/api/database/linq` | | Validate, preview, live preview, compile | |
| `/api/transform/script` | | Validate, preview, compile | |
| `/api/webhooks` | List, get | Create, update, delete | |
| `/weatherforecast` | Get | | |

- **`?reveal=true` is checked in the handler**, because a route's policy can't see the query.
- **Validate and preview need write access.** They compile and run C# on the server.
- **The `X-Trusted-Author` header is still needed** for compile and live preview, in addition to the role.

## What stays open

- **Health** and the **webhook trigger**: the callers have no credential. **Signals**: the token is the permission.
- **`/api/v1/metrics`**: counters only. Nothing in the repo reads them, but outside monitoring may.
- **`/api/v1/status`**: an earlier test expects it to answer without a sign-in. It no longer tells such callers where the encryption keys
  are, whether spilled data is encrypted, or how outbound HTTP is set up. The cluster members were hidden already.

`/status` also recognizes a JWT now. Before, a caller with a JWT didn't get the cluster members, only one with an API key.

The UI's Settings page now loads the saved credential before it asks for the key storage, so its warning still appears.

## A new route

`EndpointAuthorizationTests` goes over all mapped routes. It fails when one has neither a named policy nor an entry in its
`AnonymousRoutes`, and when an entry there has no open route any more. It also calls every other route without a credential and expects `401`.

A policy without a name doesn't count: it is ASP.NET's default one, which would ask for a sign-in even with `Require` off.

## Upgrading

- **Scripts that manage webhooks or connections without a credential get `401`** once `Require` is on. Give them a key with the
  `Developer` role.
- **The UI sends its credential to all of these routes.** A viewer who opens LINQ Studio sees connections and tables, but gets `403` for
  validating and running.
- **A remembered credential is only loaded when Settings is opened.** After reloading another page, the UI is signed out until then.
  That was already so for the rest of the UI, and now shows in LINQ Studio too.
