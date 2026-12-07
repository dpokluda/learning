# Running services, chapter 4: choose an Azure host by its unit of work

Chapter 2 asked an orchestrator to keep two copies alive. In an Azure design review, "two copies" is still ambiguous.
Two VMs, two running containers, two app revisions, and two deliveries of a queue message are different units.
To choose a host, name what you **deliver**, what the platform **maintains**, and what your team must **recover** if it disappears.

## Start with the service, not the product

The Bookshelf catalog is a long-lived HTTP application. It needs a stable address, independent copies, a controlled release, and access to an external data store.
It doesn't need a custom kernel, an application-level replication protocol, or authority to schedule other teams' workloads.
Its background publisher, on the other hand, consumes queue messages. Its useful capacity is completed publications per second, not accepted HTTP connections.
The two components can share code and still need different hosts or scaling rules.

| Azure option | What the team asks the platform for | Where the team's responsibility starts |
| --- | --- | --- |
| Virtual Machine Scale Sets (VMSS) | Maintain a fleet of VMs from a model. | Install, start, patch, and monitor the application in the guest; VM count alone doesn't establish readiness. |
| App Service | Run a web app on the capacity of an App Service plan. | Publish working code and settings; size the plan and account for other apps sharing it. |
| Azure Container Apps | Run a containerized app as revisions with replicas and scaling rules. | Supply the image, probes, resource requests, scale limits, and traffic policy; you don't administer a Kubernetes cluster. |
| Azure Kubernetes Service (AKS) | Provide a Kubernetes control plane and node pools. | Describe workloads and Services, manage pool capacity and policies, and diagnose Pods. Pod count and node count are separate controls. |
| Azure Functions | Invoke function code through a trigger, such as a queue message, under a hosting plan. | Choose trigger and plan behavior, bound concurrency, and make processing safe to retry. An invocation isn't a durable worker identity. |

These are not mandatory rungs on a maturity ladder. A simple HTTP API may fit App Service even if the rest of the organization uses AKS.
Choose AKS when a requirement needs its API or cluster controls, not merely because the software is in a container.
Likewise, choose Service Fabric's stateful model when you need its service and replication semantics; moving a stateless executable there doesn't give its local files those guarantees.

## Scaling the wrong thing can make an incident worse

Suppose queue depth grows while the publisher's CPU usage is low. More replicas might help if each is waiting on independent storage calls and there is unused downstream capacity.
But if the storage service is throttling one hot partition, more parallel requests can raise retries without increasing completed publications.
Look at **completion rate, oldest message age, and downstream errors** together before deciding what to scale.
Scaling out adds concurrent attempts, not a guarantee of linear throughput. A worker that dies after storing a result but before acknowledging the message may receive that work again.
Moving from a VM to a managed trigger doesn't remove the need for a stable publication ID or another way to make repetition safe.

**Try it.** One team wants no cluster to operate and needs a small queue-driven container. Another must run a monitoring agent on every node and control node-pool placement.
Would "both teams deliver an image" be a good reason to choose the same host?

<details><summary>Reason it through</summary>

No. Container Apps is a plausible fit for the first team if its scaling and networking features meet the requirements.
The second team's per-node agent and scheduling requirements point toward a host with explicit node control, such as AKS or VMSS, depending on the software.
The difference is the operating contract, not the image format. Neither choice settles where business state lives or who authorizes access to it.

</details>

**Next:** [Follow a Container Apps release](./05-follow-a-container-apps-release.md). [Book contents](./README.md).
