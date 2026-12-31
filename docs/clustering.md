# Clustering: run DotFlow on several nodes

With clustering on, several DotFlow processes form one system. Runs are spread over the nodes, any node
can answer for any run, and a node that dies doesn't leave runs stuck in *Running*.

Clustering is **off by default**. With it off, DotFlow behaves as a single node.

---

## What you get

| | |
| --- | --- |
| **Runs spread over nodes** | A new run starts on one of the worker nodes, whichever node received the request. |
| **Any node answers** | Status, cancel and live events work on every node, wherever the run executes. |
| **A dead node is cleaned up** | Its unfinished runs are marked **Failed** with a reason, or continue on another node if the workflow opts in. |
| **Webhooks, database connections and table definitions are shared** | With Postgres or SQL Server, one added, changed or deleted on any node applies on all of them at once. Table definitions are the table list in Linq Studio. |
| **Locks and migrations are shared** | Nodes can start at the same time on an empty database. |

---

## What you need

1. **Three nodes or more.** When nodes lose contact, the side with the majority continues and the other side
   stops. Two nodes can't form a majority after a split, so they give no high availability. DotFlow
   logs a warning below three.
2. **One shared Postgres or SQL Server database.** NATS and S3 can't be used to track runs, and DotFlow refuses to start with
   them. SQLite works only when all nodes run on one machine, for trying things out.
3. **Shared Data Protection keys.** Checkpoints and secrets are encrypted with them. The default,
   `DataProtection:KeyStorage = PersistenceStore`, keeps them in the shared database. With `Folder`, use a
   volume that every node mounts. See [secrets](secrets.md).
4. **The same DotFlow version, modules and configuration on every node.** Install a module on every
   node. DotFlow doesn't check this: a run that lands on a node without the module fails.
5. **A private network for the cluster port** (default 4053). It isn't authenticated or encrypted: anyone who
   can reach it can join the cluster. Never expose it to the internet.
6. **A process manager that restarts stopped nodes** (Kubernetes, systemd, a Windows service). A node that the
   others removed stops itself so that it can start clean.

---

## Configuration

```json
"Cluster": {
  "Enabled": true,
  "Hostname": "10.0.0.11",
  "Port": 4053,
  "SeedNodes": [
    "akka.tcp://dotflow@10.0.0.11:4053",
    "akka.tcp://dotflow@10.0.0.12:4053",
    "akka.tcp://dotflow@10.0.0.13:4053"
  ],
  "MinimumMembers": 3
}
```

| Setting | Meaning |
| --- | --- |
| `Hostname`, `Port` | The address this node listens on. |
| `PublicHostname` | The address other nodes use, when it differs from `Hostname` (containers, NAT). |
| `SeedNodes` | Addresses a node contacts to join. Use the same list, in the same order, on every node. |
| `MinimumMembers` | How many nodes must be present before the cluster takes work. |
| `DrainTimeoutSeconds` | How long a stopping node waits for its runs. Default 30. |
| `Roles` | `worker` executes runs, `api` serves requests. Leave it empty for both. |

**Database connections:** with Postgres or SQL Server, connections added in the UI are stored in the shared database, encrypted.
`Workflow:Database:ConnectionStore` (a file on one node) is then ignored, with a warning at startup. Connections
in the configuration (`Workflow:Database:Connections`) are copied to the shared database whenever a node starts, and replace
a stored connection with the same name, so keep them the same on every node.

As environment variables: `Cluster__Enabled=true`, `Cluster__SeedNodes__0=...`.

**Load balancer:** send traffic to nodes whose `/api/v1/health/ready` returns 200. A node reports ready only
while it is a full member of the cluster. `/api/v1/status` lists the members.

---

## What happens when a node dies

1. After about 20 seconds without contact, the remaining majority removes the node.
2. They wait 25 seconds more, so that a node that was only cut off has stopped as well.
3. Each unfinished run of that node is marked **Failed** ("The node running this execution stopped…"), or resumed.

Expect **one to two minutes** in total. Runs on the other nodes aren't affected.

### Resuming a run

In the designer, open the workflow's settings and turn on **Resume on another node if this one fails**
(`resumeOnFailover` in the API). DotFlow then saves a checkpoint as steps finish and continues from the last one.

> ⚠️ **A step can run twice.** Steps that were running when the node died start again, and so does a step
> that finished just before its checkpoint was saved. Turn this on only if every step is safe to repeat: a
> payment or an e-mail may be sent twice.

A run can't be resumed, and is marked Failed instead, when one of its values can't be stored:

- results of the one-step **database transaction** module;
- objects of classes defined in your own C# scripts, and enums.

The server logs a warning that names the step and the output when this happens. The run itself continues normally
as long as its node is up.

A run also can't be resumed while a loop, parallel block, try/catch, transaction, error handler path or streaming region is in progress:
it is marked Failed. A paused run continues as running.

A run that is resumed three times without finishing a step is marked Failed, so a run that crashes its node can't take
down one node after another.

---

## Stopping or updating a node

A node that is asked to stop:

1. takes no new runs; other nodes take those that belong to them, and the rest wait for this node to leave (see below);
2. waits for its own runs to finish, up to `Cluster:DrainTimeoutSeconds` (default 30);
3. leaves the cluster. Runs that still aren't finished are marked Failed or resumed by another node within seconds.

For a rolling update, stop one node at a time and wait until it is back and ready before the next.

- **Give the process enough time:** the termination grace period (`terminationGracePeriodSeconds` in Kubernetes,
  `TimeoutStopSec` in systemd) must be at least the drain timeout **plus 30 seconds**. A node that is killed earlier is
  treated as a dead node.
- **Long runs:** set the drain timeout above your longest normal run, or turn on resume for those workflows.
- **Starts during a stop:** a new run that belongs to the stopping node is tried again for 15 seconds. If the node still isn't
  gone, the caller gets `503`, the run hasn't started, and it is later marked Failed as "never started". Callers should repeat a
  start that gets `503`, with an [`Idempotency-Key`](rest-api.md#repeating-a-start-safely) so that it stays one run.
- Requests that wait for a run (`/execute/sync`) keep the process alive until they are answered or the time is up.

---

## Limits

- **A frozen node that wakes up** (a paused virtual machine, for example) may start another step of its runs in the seconds before it
  notices that it was removed. It can't change the recorded result or variables of a run that another node took over.
- **Metrics are per node.** Add the nodes up in your monitoring system.
- **A module change on one node** doesn't reach the others.
- **The shard count is fixed.** Upgrading to a version that changes it needs a full stop of the cluster.
  Release notes will say so.
