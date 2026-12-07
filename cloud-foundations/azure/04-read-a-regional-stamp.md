# Azure foundations, chapter 4: read a regional deployment stamp

The library has grown. It wants to release Bookshelf in one region without changing the environment serving another set of readers.
The team chooses to repeat a small, independently deployable group of resources in each region. That group is a **deployment stamp**.
A stamp is an architectural decision, not an Azure resource type. A resource group can contain part of one, and creating a second resource group doesn't create a working second stamp.

## Read the production inventory three ways

Suppose this version uses **App Service** rather than a team-managed VM. Here is the west stamp; the east stamp has its own corresponding resources.

```text
Management scope       Subscription library-west / resource group bookshelf-west
Execution capacity     Microsoft.Web/serverfarms    bookshelf-west-plan
Running application    Microsoft.Web/sites          bookshelf-west-api
Stored catalog         Microsoft.Storage/storageAccounts  shelfweststore

Reader -> library's routing endpoint -> west web app -> shelfweststore / books / 42.json
```

`serverfarms` is the resource provider's type name for an **App Service plan**. The plan supplies regional compute capacity at a chosen pricing tier;
the **web app** holds the site configuration, hostname, deployment, and identity. Two web apps can share a plan.
They can have distinct release histories and identities while competing for the same workers. Two differently named apps therefore don't necessarily isolate capacity.
Blob Storage, in turn, is neither part of the release package nor a disk attached to one worker. A request to that account crosses a network and authorization boundary.

Now put three questions to the drawing. **What can I administer together?** Read the subscription and resource groups.
**What might fail together?** Inspect the actual region, zone support, plan, data redundancy, and dependencies.
**What serves this reader?** Trace the bottom line, including how the routing endpoint chose the stamp.
One subscription per stamp, as in the detailed guide's Meridian example, helps isolate deployment permissions and some quotas.
It does not replicate the catalog, supply a failover route, or make a shared global dependency independent.

## In Azure: the east deployment succeeded, but its books are old

The release is intended to publish a corrected title. West returns it; east returns yesterday's title.
These are illustrative observations of a design where publishing the API and publishing the catalog are separate release steps:

| View | East stamp evidence |
| --- | --- |
| Azure portal: deployment history and Activity Log | The expected web app configuration change succeeded in `library-east`. This is a management operation. |
| Running app: release identifier and dependency trace | A request routed to east was served by the new app version. Its storage read went to the expected **east** account and returned `200`. |
| Blob data: object properties and contents | The east blob still contains the old title. Its last-modified time predates the catalog publication; the west object contains the correction. |

The old title is a successful data-plane response containing stale *business data*. The traces rule out several superficially plausible explanations:
the reader didn't land in west, the app isn't an old binary, and a denied read didn't force it to use a fallback.
Inspect the publisher's destination and per-stamp completion record. Redeploying the app won't update a blob a separate publisher owns.
Conversely, an Activity Log entry showing a configuration write tells you nothing about which bytes a later blob read returned.

## Readiness check: management failure or customer outage?

In [Azure Essentials, module 1](../../azure-essentials/01-azure-hierarchy-regions-and-arm-fundamentals.md), Meridian serves established customers from regional data stores,
but onboarding creates resources through a separate management path. Imagine ARM throttles the identity provisioning new workspaces in one subscription.
Predict the effect on an established customer's ingestion, a new customer's onboarding, and the decision to divert traffic to another stamp.

<details><summary>Reason it through</summary>

If existing ingestion uses only its running compute and regional data endpoints, an ARM throttle need not interrupt it. Check an actual ingestion request to confirm.
New onboarding that requires ARM operations can stall or need retry even while ingestion is healthy.
Diverting traffic might help a genuine data-plane outage only if the target has the data, capacity, identity grants, and routing needed for those customers.
It doesn't by itself complete pending provisioning operations in the original subscription.
You are ready for the detailed guide when you can identify the failing operation, its scope, and which customer path actually depends on it.

</details>

**Go deeper:** [Azure hierarchy, regions, and ARM](../../azure-essentials/01-azure-hierarchy-regions-and-arm-fundamentals.md) and
[deployment stamps and safe rollouts](../../azure-essentials/08-deployment-stamps-safe-rollouts-and-observability.md).
References: [App Service plans](https://learn.microsoft.com/azure/app-service/overview-hosting-plans) and
[App Service monitoring](https://learn.microsoft.com/azure/app-service/monitor-app-service). [Book contents](./README.md).
