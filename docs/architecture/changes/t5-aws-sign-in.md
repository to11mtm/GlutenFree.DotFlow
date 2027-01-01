# AWS: signing in without stored keys

The S3 file storage and the S3 module can use the identity of the machine, container or pod that DotFlow runs on. No key is stored
anywhere. They can also take on another role, for a bucket in another account. This is the section "Signing in to AWS" of
[plan 15](../plans/15-answer-triggers.md), for S3. SQS and SNS get their sign-in from the same part later (T5).

## How it works

```mermaid
flowchart LR
    ST["S3 file storage<br/>S3Configuration"] --> SI
    MO["S3 module<br/>storage connection, or the node"] --> SI
    LATER["later: SQS, SNS"] -.-> SI
    SI["<b>AwsSignIn</b><br/>Workflow.Aws"] -->|keys| K[Access key and secret key]
    SI -->|hosted| H
    SI -->|role| R["Role in this or<br/>another account"]
    R -->|"is taken on by,<br/>with the external id"| H
    subgraph H ["Identity of the server: the SDK's own search"]
        direction TB
        E[Environment variables] --> W["Service account's role<br/>(EKS)"] --> P[Profile] --> C["Container<br/>(ECS, EKS Pod Identity)"] --> M["Machine<br/>(EC2)"]
    end
```

| `SignIn` | The rights come from | Settings |
| --- | --- | --- |
| `hosted` | The server itself | None |
| `role` | A role that the server takes on | `RoleArn`, and `ExternalId` if the role's owner asks for one |
| `keys` | An access key | `AccessKey` and `SecretKey` |

- **`SignIn` can be left out.** Then it is `keys` if keys are set, `role` if a role is set, and `hosted` otherwise.
- **Credentials renew themselves** before they expire, all three kinds that do: container, role and service account.
- **A role is taken on once for the whole server**, not again for each run of a node. In the logs of AWS (CloudTrail) the session is called `DotFlow`.

## What changed

| | Before | Now |
| --- | --- | --- |
| S3 file storage without keys | Refused to start | Uses the identity of the server |
| S3 module without keys | Identity of the server | The same |
| Keys | Used as they are | The same, also on a server with an identity |
| **Half a pair of keys** | File storage: refused. Module: silently the identity of the server | Refused everywhere. The identity can have other rights than the keys that were meant |
| A role in another account | Only through an AWS profile on the server | `RoleArn`, for the file storage and for storage connections |
| Settings that contradict each other, such as keys and a role | – | Refused, with what to change |

## Who can use the identity

**The identity belongs to the server, not to whoever uses it.** Every author can use it with an S3 node that has no keys, for every bucket it
can reach. That was so before this change too. So:

- Give it only the buckets that DotFlow needs, and only the actions: read, write, list.
- If the S3 file storage uses it as well, authors can reach that bucket with an S3 node, and what DotFlow keeps there. To prevent that, give
  the file storage keys of its own, or a role that the configuration doesn't name for a storage connection.
- **Roles are only for storage connections**, which an administrator configures. A node has no setting for a role. But every author can use
  every storage connection, as before.

## When it fails

The server starts in all of these cases except wrong settings of the file storage. The module's node fails with the message.

| What is wrong | What it says |
| --- | --- |
| Half a pair of keys, or contradicting settings | Which setting, and for the module which connection. The file storage says it at the start, the module when a node runs; a node's own keys are checked on saving too |
| The server has no identity | `No AWS credentials found for this server`, and where to give it one. What the SDK tried is in the inner exception |
| The server has an identity, but AWS refuses it | `This server has an AWS identity, but got no credentials for it`, and the reason from AWS |
| The role is refused | Which role, the reason from AWS, and to check whom the role trusts and the external id |

Outside AWS, the search ends with asking for EC2's metadata, which can take some seconds. `AWS_EC2_METADATA_DISABLED=true` skips that.

## The package `AWSSDK.SecurityToken`

**It is needed when the server runs, for `role` and for a service account's role on EKS.** No code of DotFlow names it, so it looks unused.

| Where | What it says |
| --- | --- |
| [AWS, for EKS](https://docs.aws.amazon.com/eks/latest/userguide/iam-roles-for-service-accounts-minimum-sdk.html) | .NET programs must include it |
| Source of the SDK (release 4.0.238.0, which is the one used here), `AssumeRoleWithWebIdentityCredentials.CreateClient` and `ServiceClientHelpers` | The package is loaded by its name at the first request |
| Test `WithoutThePackageSecurityToken_RolesFail_ButOnlyAtTheFirstRequest` | The same program without the package: the identity is found, and then each request fails. ECS and Pod Identity work without it |

Version 4.0.6.2 is from the same release as the `AWSSDK.S3` in use and needs the same `AWSSDK.Core`. Neither has a known vulnerability (checked
2027-01-01). Update the AWS packages together.

## Where it is

`Workflow.Aws` is a project of its own: one class to use, and two packages (`AWSSDK.SecurityToken`, and `AWSSDK.Core` with it).

- The S3 module also carries Azure and the modules, and the file storage the persistence. Neither should bring the other.
- `Workflow.Core` and `Workflow.Persistence` are used by servers without AWS.
- It doesn't know S3, so a project for SQS needn't carry S3.

A new client takes its credentials from it and keeps its own settings:

```csharp
var signIn = new AwsSignIn { Method = options.SignIn, AccessKey = options.AccessKey, SecretKey = options.SecretKey,
    RoleArn = options.RoleArn, ExternalId = options.ExternalId };
var sqs = new AmazonSQSClient(signIn.CreateCredentials(), new AmazonSQSConfig { RegionEndpoint = region });
```

- `CreateCredentials` checks the settings and doesn't call AWS. Call `Resolve` to check them at the start.
- Requests of the client throw `AwsSignInException` if AWS gives no credentials. Its message can be shown: it has no secrets.
- A listener can keep one client for as long as it runs.

## Tests

No AWS account is needed.

- **Each case runs in a program of its own** (`Workflow.Tests.AwsProbe`), because the SDK reads the environment and keeps what it found for
  the whole process. It uses the real file storage, the real module and the real configuration.
- **`AwsStandIn`** plays the container's credentials address, STS and an S3 that writes down who asked.
- **With MinIO** (Docker) the stand-in hands out temporary credentials that MinIO made, so a wrong session token would be refused.

Not tested: real AWS, EC2's metadata, and regions with addresses of their own, such as China.
