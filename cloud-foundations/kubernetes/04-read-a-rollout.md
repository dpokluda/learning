# Kubernetes foundations, chapter 4: read a rollout like an operator

The team changes the Deployment's image from `bookshelf:1` to `bookshelf:2`. You want to know whether readers can still borrow and browse books during the change.
Don't start by asking whether the command "worked." There are at least three milestones: the API server accepted the change, the new Pods started,
and those Pods safely served the intended application behavior. Let's look at a rollout that reaches the first two but not the third.

## How two versions come to coexist

Changing the Pod template creates a new revision. The Deployment arranges for a new ReplicaSet and scales the new version up and the old one down.
Give it a rolling update policy that allows one extra Pod (`maxSurge: 1`) and no unavailable desired copies (`maxUnavailable: 0`).
With two desired replicas initially available, it can start a third Pod and wait for it to become available before reducing the old set.
This requires spare capacity. The policy constrains the controller's update actions; it does not prevent an unrelated node from failing.

Add a **readiness probe**, for example an HTTP check on `/ready`, to the Pod template so the node can tell whether a running copy should receive traffic.
A failed readiness check normally removes a Pod from the ready backend set without restarting its container.
A **liveness probe** instead detects conditions that should trigger a container restart. If startup itself legitimately takes a while, a separate *startup probe*
can protect a slow starter from premature liveness failures. Each check should answer its own question; don't restart every Pod just because shared storage is briefly slow.

Assume the probes are configured and the following is a snapshot after the new container has started:

```text
ReplicaSet     Desired Pods    Running Pods    Ready Pods
bookshelf-v1         2               2              2
bookshelf-v2         1               1              0
Service ready backends: v1-A, v1-B
v2 event: readiness check on port 8080 returned HTTP 404
```

The cluster found a node, pulled the image, started the container, and reached an HTTP listener. The new copy is not ready.
With these update settings the Deployment should not intentionally remove a healthy old copy to advance this stalled rollout.
Compare the configured probe path with the path implemented by v2; a typo can produce exactly this evidence.
A missing image or scheduler capacity wouldn't explain an HTTP response from the new Pod.

## What a successful rollout would still not prove

Suppose the team fixes `/ready`, all Pods are available, and `GET /books/42` returns the correct description through the reader-facing gateway.
Now add a loan operation. If each Pod records the borrower only in its own memory, Alice can borrow through A and Ben can borrow the same copy through B.
Replacing a Pod also erases its record. A Deployment replicates **execution**, not application transactions.
One straightforward design keeps loan records in an external database and makes the check-and-record operation atomic there.
A Kubernetes **StatefulSet** can give Pods stable identities and help attach persistent volumes, but neither a stable name nor a persistent disk decides which competing loan should win.
You still need a data system or protocol that provides the guarantee.

**Work the incident.** After v2 is fully available, catalog reads work from both Pods. Two concurrent loan requests on different Pods both return "confirmed" for a single physical copy.
Would you change Service routing to prefer one Pod? Which observation would test whether the problem is in storage rather than routing?

<details><summary>Reason it through</summary>

Using one Pod might hide a cross-Pod race but wouldn't preserve the loan when that Pod failed. Trace where each request read and wrote the borrower's record.
If neither operation left its process, there is no shared source of truth. If both reached a shared database, check whether eligibility and the update formed one atomic decision.
The Service delivered the requests and the Deployment maintained healthy processes. Neither owns the library's promise about a single physical copy.

</details>

**Next:** [Operate a workload on AKS](./05-operate-a-workload-on-aks.md).
The upstream references for these examples are [Deployments](https://kubernetes.io/docs/concepts/workloads/controllers/deployment/),
[Services](https://kubernetes.io/docs/concepts/services-networking/service/), and [probes](https://kubernetes.io/docs/concepts/workloads/pods/probes/). [Book contents](./README.md).
