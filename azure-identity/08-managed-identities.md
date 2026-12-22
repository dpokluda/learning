# 08 — Managed Identities in Depth

> *Prereq: modules 02 and 07. You know a managed identity is a service principal with no application
> object; this module makes that sentence pay for itself.*
>
> *Scope note: enabling an identity on an Azure resource and granting it access are separate operations.
> See the [managed identity overview](https://learn.microsoft.com/entra/identity/managed-identities-azure-resources/overview) for the resource lifecycle.
> This module is the identity view: what exists in Entra, how a token is obtained, what the credential
> really is, and how it fails.*

---

## What Azure is actually doing for you

The scheduler in module 07 had to prove its identity with a secret, a signing key or an external assertion.
The inventory worker runs on Azure. Can it read its resource group without deploying any of those credentials?

Yes. With a **managed identity**, Azure manages the underlying credential and exposes a way for code on the host to request tokens.[^faq]
Entra represents the identity as a service principal. There is no app registration for you to manage.
The worker still needs an access token for the right API and a grant that API recognises.

For a user-assigned identity, three different operations explain the three identifiers:

1. **Attach it.** The deployment uses the identity's Azure **resource ID** to associate it with a supported host.
2. **Grant it access.** The administrator uses the **principal ID** to give that service principal Reader on the inventory resource group.
3. **Use it.** The worker selects the identity by **client ID** when it constructs `ManagedIdentityCredential`. The Azure SDK requests a token for ARM.

Attaching the identity without a grant can leave the worker able to authenticate but unable to read the group.
Granting Reader without attaching the identity leaves the host unable to use that identity at all.
The distinction tells you which configuration to inspect when a deployment fails.

---

## System-assigned versus user-assigned

| | System-assigned | User-assigned |
|---|---|---|
| Lifecycle | Created with the resource, deleted with it. | Standalone Azure resource; independent lifetime. |
| Sharing | One resource, one identity. | Many resources can share one identity. |
| Identified by | `principalId` on the resource's `identity` block. | Its own ARM resource ID, plus `clientId` and `principalId`. |
| What if the host is deleted? | The identity goes away. Azure role assignments at surviving scopes can remain unresolved. | The identity and its grants remain available to other attached hosts. |
| Good for | A single workload with a single, resource-shaped identity boundary. | Fleets, pre-provisioned RBAC, blue/green, and anything where the identity should outlive an instance. |

The decisive practical difference is **pre-provisioning**. With user-assigned identities you can
create the identity, assign its roles, wait out replication, and only then create the compute that
uses it — which removes an entire class of race condition from deployment pipelines. With
system-assigned identities the identity does not exist until the resource does, so every role
assignment is necessarily after the fact.

The user-assigned hazard is the mirror image: deleting a virtual machine does not delete the identity
or its role assignments, so a fleet churned enough times accumulates identities with standing access
and no owner. Module 13's least-privilege review should include "user-assigned identities with role
assignments and nothing attached to them."

Parcel Desk provisions `parcel-reader` before deploying the inventory API. During an upgrade the old and new hosts can both use it.
A separate worker uses `parcel-exchange` for customer access, as you will see in module 11.
Attaching both identities to every host would preserve the separate names but give each host both capabilities.
If the separation matters, check where the code runs, not just how many identities you created.

---

## Using the identity on a host

On a VM with `parcel-reader` attached, an application can select it explicitly.
Here `clientId` comes from `az identity show`, not from the role assignment:

```csharp
var credential = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId));
var arm = new ArmClient(credential);
var group = arm.GetResourceGroupResource(new ResourceIdentifier(resourceGroupId));
var response = await group.GetAsync();
Console.WriteLine(response.Value.Data.Location);
```

The last two lines are the test. Constructing the credential or the client does not contact the resource group.
`GetAsync` requires both a token and permission for the read. Module 10 builds a runnable client with this same separation.

On a VM the SDK talks to the local Instance Metadata Service (IMDS). You can inspect the response metadata without printing the bearer token.[^vmtoken]
In a PowerShell session **on the VM**, set `$clientId` to the attached identity's client ID:

```powershell
$endpoint = 'http://169.254.169.254/metadata/identity/oauth2/token'
$query = "api-version=2018-02-01&resource=https://management.azure.com/&client_id=$clientId"
Invoke-RestMethod -Uri "${endpoint}?$query" -Headers @{ Metadata = 'true' } -NoProxy |
  Select-Object client_id, resource, expires_on
```

The endpoint uses `resource=https://management.azure.com/`. An SDK request for that token uses the scope `https://management.azure.com//.default`.
Do not append `.default` to IMDS's `resource` parameter.
The response proves the host can obtain a token. It does not prove the group read will succeed.

App Service and Functions expose a different local endpoint through `IDENTITY_ENDPOINT` and require an injected header.
Azure Arc uses a local challenge. On AKS with workload identity, the SDK instead exchanges a projected service account token using module 07's federation model.
Use the SDK for the actual deployment. A command that works on a VM is not a portable authentication implementation.

---

## The twenty-four-hour surprise

Here is the managed-identity fact that costs the most time in production, and almost nobody knows it
until it bites them.

**Azure's managed identity infrastructure caches tokens per resource URI for up to about 24 hours, and
you cannot force a refresh.**[^faq] The cache lives in the platform, not in your process, so restarting
the application does not clear it. Microsoft's own guidance states the consequence plainly: it can take
**several hours** for changes to a managed identity's group or role membership to take effect. That
produces a specific and maddening symptom: the group now contains the identity, the group has the right role,
and the service still gets 403 because the credential being presented predates the membership change.

Do not confuse that case with a direct Azure RBAC assignment. ARM looks up assignments outside the token.
An older `iat` alone does not explain why a new direct assignment failed. Compare the effective scope and the principal first.
For predictable deployments, grant a user-assigned identity the necessary role directly and verify its access before shifting traffic.
Detaching and reattaching the same identity is not a documented cache flush.

Two related timing facts complete the picture. Role assignment changes themselves take a few minutes to
propagate globally, and freshly created principals may not be visible to Microsoft Graph immediately —
which is why `az role assignment create` offers `--assignee-object-id` with
`--assignee-principal-type ServicePrincipal` to bypass the Graph lookup entirely.[^rbactrouble]

---

## Lifecycle, deletion and the orphans

**Deleting a managed identity does not clean up its Azure role assignments.**[^faq]
Think about where the two objects live. The identity is represented in a directory; the role assignment lives at an Azure resource scope.
After deletion the assignment can still contain the old principal ID even though the display name no longer resolves.
An unresolved name by itself is not proof of deletion. Check your directory read access and compare the ID with the deployment record.

Now recreate `parcel-reader` under the same name. The resource path may look familiar, but the new principal gets a new ID.
The old assignment does not follow the name. Record the assignments before retirement, remove them deliberately and verify the replacement separately.

Two movement restrictions are documented and absolute. Moving a user-assigned managed identity to a
different resource group or subscription is **not supported**. And moving a subscription to a different
directory requires re-creating every managed identity in it and re-doing every role assignment,
because the identities are tenant-scoped objects and the tenant is changing underneath them. Both
facts belong in any migration plan you review.

IMDS also limits request rates. Reuse your credential and SDK client rather than forcing a token acquisition on every request (module 10).

---

## What changes at a tenant boundary

Green wants to grant the worker access to one resource group. Which principal would Green put on the assignment?
Blue's managed identity has no corresponding service principal in Green. Attaching it to another host in Blue does not change that.[^faq]

For a local resource, use the managed identity directly.
For Green, the worker can instead use its local identity to authenticate a multi-tenant application that Green has provisioned.
The distinction is between **the identity proving who is running** and **the identity Green authorises**.
[Module 11](11-cross-tenant-and-multitenant.md) follows both tokens and both directories.

---

## What a managed identity token looks like

Here is an illustrative payload. Read it next to the identity resource, rather than treating a downstream token as a contract for your client:

```json
{
  "aud": "https://management.azure.com",
  "iss": "https://sts.windows.net/11111111-1111-4111-8111-111111111111/",
  "iat": 1786650000, "nbf": 1786650000, "exp": 1786736400,
  "appid": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
  "appidacr": "2",
  "idtyp": "app",
  "oid": "dddddddd-dddd-4ddd-8ddd-dddddddddddd",
  "sub": "dddddddd-dddd-4ddd-8ddd-dddddddddddd",
  "tid": "11111111-1111-4111-8111-111111111111",
  "ver": "1.0"
}
```

The `appid` matches the client ID used to choose an identity on the host.
The `oid` matches its principal ID in that directory, which is the key you will find on the Azure role assignment.
Look up the third identifier on the Azure resource itself:

```powershell
az identity show -g rg-parcel-lab -n parcel-reader --query "{resource:id, client:clientId, principal:principalId}"
```

The resource ID is a path under `Microsoft.ManagedIdentity/userAssignedIdentities`. Use it to attach the identity to a host.
It is not a fourth spelling of the principal ID. Nor can it tell you which replica made a particular request when two hosts share the identity.
That is the distinction between the identity inventory and the deployment telemetry we needed in module 04.

Note also the long `exp`: managed-identity tokens are frequently issued with multi-hour lifetimes,
consistent with the platform's 24-hour caching behaviour, which is another reason not to build logic
around an assumed one-hour lifetime.

---

## Granting a managed identity access to Microsoft Graph

The worker reads group membership through Microsoft Graph. Reader on the resource group does not grant that operation.
There is no client app registration on which to select **API permissions**.
Instead, an authorised administrator assigns the approved Graph role directly to the managed identity's service principal.

Here is how to prepare the three IDs from module 05 for review, without granting access.
Assume Blue needs only member IDs from [List group members](https://learn.microsoft.com/graph/api/group-list-members#permissions).
Check the **Application** permission for that operation and the required fields before choosing a role.

```powershell
$miObjectId = az identity show -g rg-parcel-lab -n parcel-reader --query principalId -o tsv
$graph = az ad sp show --id 00000003-0000-0000-c000-000000000000 -o json | ConvertFrom-Json
$role = $graph.appRoles | Where-Object { $_.value -eq 'GroupMember.ReadBasic.All' -and $_.allowedMemberTypes -contains 'Application' }
if (!$role) { throw "Check the current Graph permission and the available application roles in this tenant." }
[pscustomobject]@{ principalId = $miObjectId; resourceId = $graph.id; appRoleId = $role.id }
```

These are the fields of the [app role assignment](https://learn.microsoft.com/graph/api/serviceprincipal-post-approleassignments).
The managed identity is the client. Graph is the resource. Neither ID identifies the administrator who approves the operation.
The chapter 8 exercise reads ARM only and needs no Graph grant.

---

## Failure modes, and what each one means

| Symptom | Real cause | Fix |
|---|---|---|
| `IdentityNotFoundError` / no token from IMDS | No identity attached to this host, or you are running on a host that has none (your laptop). | Attach the identity; locally, use a developer credential and expect different permissions. |
| Token acquired but the resource returns 401 | Wrong audience — usually the `resource` versus `.default` trap. | Translate the parameter for the endpoint you are calling. |
| Multiple identities attached, request fails | IMDS will not guess. | Pass `client_id`, `object_id`, or `msi_res_id`. |
| Role assigned, still 403 | Wrong principal or scope, propagation, or cached group membership. | Check the principal, direct and inherited grants, and when membership changed. |
| 403 that never resolves | Assignment made against the wrong GUID — the identity's *client* ID instead of its *principal* ID. | Role assignments take the principal (object) ID. |
| Works in one region, fails in another | Role assignment scope narrower than you thought, or resource-level policy. | Inspect `az role assignment list --assignee <principalId> --all`. |
| Throttling under load | IMDS 20 rps / 5 concurrent. | Cache tokens in-process; use one credential instance. |
| Cross-tenant call fails no matter what | Not supported, by design. | Use the MI-as-FIC pattern or a multi-tenant app. |

---

## Things that will bite you

**Assigning roles to the client ID.** RBAC wants the **principal ID**. Both are GUIDs on the same
identity, and only one works.

**Assuming that deleting an identity cleaned up its grants.** Compare role assignments by principal ID, not by display name.
Recreating an identity is not the same operation as restoring its access.

**Expecting local development to behave like production.** On your laptop there is no IMDS; whichever
developer credential the SDK picks has *your* permissions, which are usually broader. Module 10 gives
this trap its name.

**Building a design that needs a managed identity in another tenant.** It does not exist. Design
around it early rather than discovering it at integration time.

**Creating a system-assigned identity for a workload that will be re-deployed.** Every re-creation
means new role assignments and a new propagation wait.

**Treating "managed identity" as a synonym for "secure."** It removes credential storage — a large
win — and changes nothing about over-privilege. An identity with Contributor at subscription scope is
a large standing grant no matter how well its key is managed.

---

## Before you move on

The worker can obtain a token for ARM but cannot read a resource group.
Identify the host attachment, the identity selected by the code and the principal and scope on the role assignment.
Then explain what changes if Blue replaces the host but keeps the same user-assigned identity.

In [module 09](09-authorization-models.md) you will decide which system grants each of those permissions.

---

### Sources

[^faq]: **Managed identities for Azure resources — FAQ and overview** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity/managed-identities-azure-resources/managed-identities-faq>
and <https://learn.microsoft.com/entra/identity/managed-identities-azure-resources/overview> — the
90-day certificate rolled at 45 days, the ~24-hour backend token cache per resource with no forced
refresh, 30-day soft delete, role assignments not deleted with the identity, unsupported moves, no
cross-tenant support, and IMDS throttling limits.

[^vmtoken]: **How to use managed identities to acquire an access token** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity/managed-identities-azure-resources/how-to-use-vm-token> —
the IMDS endpoint, the mandatory `Metadata: true` header, the `resource` parameter, and the
`client_id` / `object_id` / `msi_res_id` disambiguation parameters. App Service and Arc variants are
documented on their respective pages.

[^rbactrouble]: **Troubleshoot Azure RBAC** (Microsoft Learn):
<https://learn.microsoft.com/azure/role-based-access-control/troubleshooting> — replication delay,
`PrincipalNotFound`, and the `--assignee-object-id` / `--assignee-principal-type` guidance.
