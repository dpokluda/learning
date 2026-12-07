# Running services, chapter 5: follow a Container Apps release

Choose **Azure Container Apps (ACA)** for this Bookshelf deployment. The team wants to ship an image and control traffic during a release without operating a cluster.
In the Azure resource inventory the **environment** is the shared hosting boundary for container apps. The **container app** is the named workload with ingress and application settings.
A **revision** is an immutable snapshot of the app's revision-scoped configuration, including its image and template.
A **replica** is a running copy of a revision. Two revisions can exist with the same app hostname; a revision can also exist without a currently running replica.

```text
Management: release -> container app template -> new revision -> replica(s) started from image
Traffic:    reader -> app hostname / ingress -> revision selected by weight -> ready replica -> storage
Scaling:    traffic or event signal -> scaling rule -> desired copies within revision's limits
```

These arrows are independent. Changing an image creates a new revision. Changing traffic weights is an application-level routing decision, not a rebuild of either image.
With a minimum replica count of zero, a supported scaling signal may need to activate a replica on demand; the first request can wait for startup.
Keeping a minimum above zero can trade cost for less cold-start latency, but it doesn't make the process crash-proof.
The team still owns readiness, concurrency, and what happens to an interrupted request.

## In Azure: a release that's ready but returns bad results

Use **multiple revision mode**, so the team, rather than automatic single-revision cutover, chooses how to divide HTTP traffic.
Stage v2 alongside v1. A readiness probe checks `/ready` and both revisions have at least one ready replica.
The team then assigns a small share of normal traffic to v2. These illustrative observations come from distinct views:

| Evidence | What it establishes |
| --- | --- |
| Portal, revision management | Old and new revisions are active, point to different image versions, and have the intended traffic weights. |
| System logs and replica state | v2 pulled its image, started, and passed the configured check. There is no evidence of an image-pull or placement failure. |
| Application telemetry grouped by revision | Given the same book, v1 returns the title. v2 reaches the same account, reads the blob successfully, then logs a parsing error for its `title` field. |

Simply checking the public URL once can miss v2. Looking at the app's average success rate can hide the fact that **every** sampled request to one revision fails.
Make one representative lookup against each revision, or correlate requests by revision in telemetry. Don't assume a ten-percent weight gives exactly one v2 request in every ten.
The experiment distinguishes a traffic-policy issue, a readiness issue, and a business-compatibility issue. In this case only the third fits the observations.

Returning the HTTP traffic weight to the good revision can protect new readers while the team fixes v2. It doesn't undo any writes v2 already made or replay requests that failed.
Nor is HTTP traffic weighting a switch for a queue consumer: an active worker revision may pull messages without receiving a single ingress request.
If the publisher runs in another app, manage its rollout and message compatibility separately. This is the operational consequence of choosing the wrong unit of work.

## Readiness check: a queue worker in Meridian

In [Azure Essentials: compute and execution models](../../azure-essentials/02-compute-hosting-and-execution-models.md), Meridian's provisioning workers can scale with queue depth.
Suppose a new worker version repeats an external provisioning action after a message is redelivered. The API's HTTP error rate is still zero.
An operator proposes adding workers and sending all HTTP traffic to the old revision. Which user operation could those actions protect, and which guarantee is still missing?

<details><summary>Reason it through</summary>

HTTP weights affect incoming web requests, not which active consumer receives a redelivered message.
Adding workers might reduce queue delay, but it doesn't prevent two attempts at the same provisioning action.
Trace the message ID, the external effect, and when completion was acknowledged. A durable operation record or an idempotency contract at the target can let a retry recognize prior success.
You need worker-specific release controls and evidence of successful, nonduplicated provisioning. A healthy API graph measures a different outcome.

</details>

**Go deeper:** [Azure compute choices](../../azure-essentials/02-compute-hosting-and-execution-models.md), [Service Fabric foundations](../service-fabric/README.md),
or [Kubernetes foundations](../kubernetes/README.md). Reference: [revisions in Azure Container Apps](https://learn.microsoft.com/azure/container-apps/revisions). [Book contents](./README.md).
