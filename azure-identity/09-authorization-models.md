# 09 — Authorization Models: RBAC, Entra Roles, App Roles

> *Prereq: modules 02 and 05. You know what a principal is and how permissions are declared on an
> application; this module is about the four different systems that decide whether a request is
> allowed.*
>
> *Scope note: [Azure RBAC](https://learn.microsoft.com/azure/role-based-access-control/overview) describes how assignments are evaluated.
> An Azure grant and a permission exposed by an application answer different questions.
> Here the question is which authorization system you should be reaching for at all, and how the four
> of them interact.*

---

## Four systems, one word

You own an Azure subscription. Can you grant the scheduler `Inventory.Refresh.All` on `parcel-ops`?
Not on the strength of subscription ownership. An administrator with the right Entra permissions can grant the app role.
The subscription Owner can grant Reader on a resource group. The same person may have both jobs, but neither permission implies the other.

Start with **which system receives the request**. Then identify the principal and operation.

| Request | Where to look | What to check |
|---|---|---|
| Worker reads a resource group | Azure RBAC | Principal, role definition and scope, including inherited assignments |
| Administrator grants consent | Entra directory roles | Is this administrator allowed to grant this permission? |
| Scheduler requests a refresh | App role on `parcel-ops` | Does the app-only caller have `Inventory.Refresh.All` and meet the API's caller policy? |
| Portal requests a refresh for an operator | Delegated scope and API policy | Is `Inventory.Refresh` in `scp`, and may this operator refresh this site? |

An ARM token identifies the principal. It does not list the principal's Azure RBAC grants.
ARM evaluates a direct assignment at request time, subject to propagation. Entra does not have to reissue the token to add Reader.
By contrast, adding an app role cannot rewrite a `roles` claim already issued.
A change to group membership can also involve a cached token, as you saw in module 08.

---

## Azure RBAC: definitions, assignments, scopes

An Azure RBAC **role definition** is a named bundle of permitted operations. Its interesting body is
four arrays:

```json
{
  "roleName": "Parcel Inventory Reader",
  "description": "Read resource groups and storage account metadata for the site inventory.",
  "assignableScopes": [ "/subscriptions/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee" ],
  "permissions": [{
    "actions":     [ "Microsoft.Storage/storageAccounts/read",
                     "Microsoft.Resources/subscriptions/resourceGroups/read" ],
    "notActions":  [ ],
    "dataActions": [ ],
    "notDataActions": [ ]
  }]
}
```

`actions` and `notActions` govern **management-plane** operations — creating, reading and deleting the
resource itself. `dataActions` and `notDataActions` govern **data-plane** operations — reading a blob,
decrypting with a key, sending to a queue. That separation exists because the two planes have wildly
different volumes and different threat models: management operations are rare, audited, and go through
ARM; data operations are high-volume and go directly to the service.

The evaluation rule is subtractive: the effective permission set is
**`actions` minus `notActions`**, and separately **`dataActions` minus `notDataActions`**. `notActions`
is *not* a deny — it is an exclusion from this definition only. If another role assignment grants the
same action, the principal has it. This trips people constantly: excluding
`Microsoft.Authorization/*/write` from a custom role does not prevent a user who is also Owner
elsewhere from writing role assignments. Real denial requires a **deny assignment**, which is a
different object managed by Azure. See [Understand Azure deny assignments](https://learn.microsoft.com/azure/role-based-access-control/deny-assignments).

A **role assignment** is the triple *(principal, role definition, scope)*. Scopes nest —
management group → subscription → resource group → resource — and assignments are **inherited
downward**. There is no "deny at a narrower scope" mechanism in RBAC; a grant at subscription scope
cannot be trimmed at resource-group scope. If you need less access somewhere, the answer is to grant
less to begin with, at the narrower scope, or to use ABAC conditions.

The limits are worth knowing before you design something that hits them:

| Limit | Value |
|---|---|
| Role assignments per subscription | 4,000 |
| Role assignments per management group | 500 |
| Custom roles per tenant | 5,000 (2,000 for Azure China 21Vianet) |
| `assignableScopes` entries per custom role | 2,000 |

The 4,000-per-subscription ceiling is real and reachable — a per-user or per-tenant assignment model on
a large subscription will hit it. The standard escape is to assign roles to **groups** rather than
individuals, which turns thousands of assignments into a handful.

One custom-role restriction catches people who copy a built-in role: a role definition containing
`dataActions` **cannot be assigned at management group scope**. Data-plane permissions stop at the
subscription.

Creating an assignment from the CLI, in the form that avoids the Graph-lookup race from module 08:

```powershell
az role assignment create `
  --assignee-object-id $principalId `
  --assignee-principal-type ServicePrincipal `
  --role "Reader" `
  --scope "/subscriptions/$sub/resourceGroups/rg-parcel-lab"
```

Passing `--assignee-object-id` with `--assignee-principal-type` tells the CLI not to look the principal
up in Graph first, which is the fix for `PrincipalNotFound` on a freshly created identity.[^rbactrouble]

---

## ABAC: conditions on a role assignment

Attribute-based access control adds a predicate to a role assignment: the role still describes *what*,
and the condition narrows *which instances*. It is expressed in a small DSL, with an explicit
`conditionVersion` of `2.0`:

```
(
  (!(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read'}))
  OR
  (@Resource[Microsoft.Storage/storageAccounts/blobServices/containers:name] StringEquals 'parcel-reports')
)
```

Read it as a logician would: *either this is not the action we are constraining, or the constraint
holds*. That double-negative shape is deliberate — it lets a condition target one action precisely
while leaving every other action in the role untouched. Get it wrong and you either constrain nothing
or constrain everything.

Attributes can come from the resource (`@Resource[...]`), the request (`@Request[...]`), or the
principal (`@Principal[...]`, populated from Entra security attributes). The prime use case is exactly
the one that used to require thousands of role assignments: "this identity may read blobs, but only in
containers tagged for it."

From the CLI, `--condition`, `--condition-version` and `--description` on `az role assignment create`
are still marked **Preview**, so scripts should pin the CLI version and expect syntax to move.
Conditions are supported for a subset of services — storage most completely — so check support before
designing around them.[^abac]

---

## Entra directory roles: a different axis entirely

Azure RBAC governs resources. **Entra directory roles** govern the directory itself — who may create
an application registration, add a credential to one, grant admin consent, read sign-in logs, or reset
a user's password. They are entirely separate from Azure RBAC, with separate assignment commands,
separate audit trails, and separate escalation paths.

The overlap that confuses everyone is **Global Administrator**, which is a directory role that can, by
elevating access, grant itself User Access Administrator at root scope in Azure RBAC. That elevation is
a deliberate, audited bridge between the two systems and it means the two are not truly independent for
threat-modelling purposes (module 13).

The optional `wids` claim in a user token can list tenant-wide directory role template IDs.
Use the [reference](15-reference.md) to interpret a value. It is not an inventory of Azure RBAC assignments.

For the consent step in module 05, look under **Microsoft Entra ID > Users > your account > Assigned roles**.
An Application Administrator or Cloud Application Administrator can grant the custom API role, but not Microsoft Graph application permissions.
Use the worked example if an authorised administrator is unavailable. Do not request a tenant-wide role for a lab.

---

## App roles: your application's own authorization

Who should decide whether somebody is an inventory operator? ARM never sees a request to `parcel-ops`.
An Azure role on the subscription would give the operator rights in the wrong system.
Instead, the API can define an **app role** and let each tenant assign it to its own operators.

In [module 05](05-permissions-scopes-and-consent.md), the operator and the scheduler both had `roles` in their tokens.
The API's app registration determines who can receive each role through `allowedMemberTypes`.[^approles]

**For people**, define `Inventory.Operator` with `allowedMemberTypes: ["User"]`.
In the consuming tenant, open **Enterprise applications > parcel-ops > Users and groups > Add user/group**.
Select the operator or an eligible group, choose `Inventory.Operator` and assign it.
The role belongs to the user. The portal still needs its own delegated scope, and the API still decides which sites that operator may refresh.

**For workloads**, define `Inventory.Refresh.All` with `allowedMemberTypes: ["Application"]`.
Assign it directly to the scheduler's service principal, as in module 05.
Adding the service principal to a group and assigning the role to the group does **not** put the role in the scheduler's token.

There is a separate decision under **Enterprise applications > parcel-ops > Properties > Assignment required?**
This sets `appRoleAssignmentRequired` on the resource service principal in that tenant.
With the setting off, a client can receive an app-only token without a role, as it did at the start of the module 05 lab.
With it on, Entra can reject an unassigned caller before the API receives a request.
An unassigned user can see `AADSTS50105`; an unassigned app-only client can see `AADSTS501051`.[^required]

Requiring assignment does not check a particular operation.
A reporting job assigned only `Inventory.Export.All` has an assignment, but it must still fail the API's check for `Inventory.Refresh.All`.

---

## Choosing: a decision table

| The thing being protected | Use |
|---|---|
| An Azure resource (storage account, key vault, VM, resource group) | **Azure RBAC** |
| An Azure resource, but only *some instances* of it | Azure RBAC **+ ABAC condition** |
| A directory operation (create apps, read audit logs, consent) | **Entra directory role** |
| Your own API, called by a daemon or another service | **App role** (`roles`) |
| Your own API, called on behalf of a signed-in user | **Delegated scope** (`scp`) + a user check |
| Data inside a resource where the service supports it (blobs, keys, secrets) | Azure RBAC **data actions** |
| Which sites an operator may refresh | Application entitlement lookup on the validated tenant, user and site |

Two anti-patterns worth naming. **Do not use Azure RBAC custom roles to model application-level
permissions**; you will end up with thousands of assignments, a 4,000-per-subscription ceiling, and an
authorization decision your service cannot make locally. And **do not model tenancy as a role**; a
multi-tenant SaaS distinguishes its customers by `tid`, not by giving each one a role.

---

## What it takes to refresh one site

At 02:00 the scheduler calls the same endpoint an operator would use. Both requests say `POST /sites/17/refresh`.
They differ in where you have to look for authority.

For the operator, the API checks the delegated `Inventory.Refresh` scope and looks up the user in the list of operators assigned to site 17.
For the scheduler, it requires an app-only token, `Inventory.Refresh.All` in `roles`, and the approved caller for Blue.
The scheduler is allowed to ask for a refresh. It does not need Reader on the subscription to do that.

The API checks group membership using `parcel-reader`. Its service principal has a Microsoft Graph app role assignment.
Use the **Application** row for the [exact Graph operation](https://learn.microsoft.com/graph/api/group-list-members#permissions), as in module 05.
The developer's own directory roles do not grant that permission to the worker. Have the administrator review how many groups the grant covers.
If you need only an application-specific entitlement, a local assignment may avoid the Graph call entirely.

Finally the worker asks ARM for the resource group. For this operation it is the Azure role assignment at the target scope that matters.
In the lab we use Reader on one scratch resource group. For a production inventory restricted to two kinds of metadata,
compare the operations you actually perform with the narrower custom role above.

Now return to the original symptom. If the operator can initiate the refresh and the scheduler cannot, and both paths use the same worker,
first ask whether the scheduler's request even reached the worker. A missing application role at the front door is not repaired by giving the worker Contributor.

---

## Things that will bite you

**Assuming `notActions` denies.** It excludes from *that* definition. Another assignment can grant the
same action back.

**Assigning by name instead of object ID.** `--assignee` does a Graph lookup that fails on new
principals and resolves ambiguously when display names collide. Prefer `--assignee-object-id` plus
`--assignee-principal-type`.

**Expecting a token to reveal Azure permissions.** It never does. Use `az role assignment list
--assignee <principalId> --all` instead.

**Confusing Owner with Global Administrator.** Owner is Azure RBAC at a resource scope; Global
Administrator is a directory role. Neither implies the other without an explicit elevation step.

**Forgetting that role assignments outlive principals.** Deleting the identity leaves the assignment
(module 08). Cleaning up a workload means cleaning up both.

**Hitting the 4,000-assignment ceiling with per-principal grants.** Assign to groups.

**Writing an API that only reads `scp`.** Daemons will never satisfy it. Branch on `idtyp`.

---

## Before you move on

Blue gives the worker Reader on a single resource group. It already has Contributor on the subscription.
Has Blue reduced its access? Explain which assignment still permits writes and who can change it.
Then explain why neither Azure assignment lets that worker start a refresh through `parcel-ops`.

In [module 10](10-calling-azure-outbound.md) you will put the selected identity into a client and perform a read.

---

### Sources

[^approles]: [Add app roles to your application](https://learn.microsoft.com/entra/identity-platform/howto-add-app-roles-in-apps)
describes allowed member types, direct assignments and the limitation on group membership for service principals.

[^required]: [Restrict access by assignment](https://learn.microsoft.com/entra/identity-platform/howto-restrict-your-app-to-a-set-of-users)
and [diagnose an unassigned user](https://learn.microsoft.com/troubleshoot/entra/entra-id/app-integration/error-code-aadsts50105-user-not-assigned-role)
explain the assignment requirement and the separate user and application errors.

[^rbactrouble]: **Troubleshoot Azure RBAC** and **Azure RBAC limits** (Microsoft Learn):
<https://learn.microsoft.com/azure/role-based-access-control/troubleshooting> and
<https://learn.microsoft.com/azure/role-based-access-control/overview> — replication delay,
`PrincipalNotFound`, the `--assignee-object-id` guidance, the 4,000 / 500 / 5,000 / 2,000 limits, and
the rule that roles containing `dataActions` cannot be assigned at management group scope.

[^abac]: **Azure ABAC condition format and syntax** (Microsoft Learn):
<https://learn.microsoft.com/azure/role-based-access-control/conditions-format> — condition version
`2.0`, the `ActionMatches` / `@Resource` / `@Request` / `@Principal` operators, and the current Preview
status of the CLI condition parameters.
