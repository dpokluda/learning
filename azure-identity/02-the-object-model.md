# 02 — The Object Model: Applications, Service Principals, Managed Identities, Users

> *Prereq: module 01. You know the directory and the issuer are separate jobs; this module populates
> the directory with the objects that both jobs revolve around.*
>
> *This is one of the two load-bearing modules in the book. Almost every confusing error message in
> Azure identity is really a sentence about one of these objects being confused for another.*

---

## Why there are two objects where you expected one

When you "create an app" in Entra ID you create an **application object**. When you then use that app
in a tenant, a second object appears: a **service principal**. Newcomers experience this as
bureaucratic duplication. It is not. It is the only sane way to model a fact that is genuinely true
about software: *the definition of an application is global, but its identity and permissions are
local to each organisation that uses it.*

Think of the application object as a **class** and the service principal as an **instance**, one per
tenant. Microsoft's own documentation uses the class/instance analogy, and it holds up under pressure.
The application object — stored in exactly one tenant, called the app's **home tenant** — declares who
the app is (`appId`), what credentials can prove it (`keyCredentials`, `passwordCredentials`,
`federatedIdentityCredentials`), which directories may sign in to it (`signInAudience`), what APIs it
wants to call (`requiredResourceAccess`), and what permissions it *exposes* to others
(`oauth2PermissionScopes`, `appRoles`). It is a blueprint. It holds no access to anything.

The service principal is the **local security principal**. It is what a role assignment points at,
what a permission grant is recorded against, what shows up in sign-in logs, and what you disable when
you want to stop an application from working in your tenant. Microsoft Graph and Office 365 have one
service principal in every tenant on Earth; there is exactly one application object for each of them,
living in Microsoft's first-party tenant.

The portal keeps them in two separate blades — **App registrations** shows applications, **Enterprise
applications** shows service principals — which is why so many people believe they are looking at "two
copies of the app". They are looking at the class and the instance.

```mermaid
flowchart LR
  subgraph Home["Home tenant (where the app is registered)"]
    APP["application object<br/>appId = 33333333…<br/>objectId = 44444444…<br/>credentials, audiences,<br/>declared permissions"]
  end
  subgraph T1["Tenant A"]
    SP1["servicePrincipal<br/>appId = 33333333…<br/>objectId = 55555555…"]
  end
  subgraph T2["Tenant B"]
    SP2["servicePrincipal<br/>appId = 33333333…<br/>objectId = (different)"]
  end
  APP -- "consent / az ad sp create" --> SP1
  APP -- "consent / az ad sp create" --> SP2
  SP1 --- RA1["role assignments,<br/>permission grants,<br/>app role assignments"]
  SP2 --- RA2["role assignments,<br/>permission grants,<br/>app role assignments"]
```

Read the diagram and the design decision makes itself: the `appId` is the same everywhere because it
identifies the *software*; the object IDs differ because they identify *accounts*. Permissions hang
off the accounts, never off the software.

---

## The four GUIDs, and never confusing them again

In a normal single-application conversation four GUIDs are in play, and using the wrong one produces
errors that look nothing like "wrong GUID."

| GUID | Graph name | What it identifies | Where you use it |
|---|---|---|---|
| **Application (client) ID** | `application.appId`, `servicePrincipal.appId` | The application, globally. Same in every tenant. | `az login --username`, `client_id` in token requests, allow-lists, `appid`/`azp` in tokens. |
| **Application object ID** | `application.id` | The blueprint's row in the home tenant's directory. | `az ad app …`, `POST /applications/{id}/federatedIdentityCredentials`, credential management. |
| **Service principal object ID** | `servicePrincipal.id` | The local account in one tenant. Also called the **principal ID**. | Azure role assignments, `appRoleAssignment`, `oauth2PermissionGrant`, `oid` in an app-only token. |
| **Tenant ID** | `organization.id` | The directory. | Authority URLs, `tid` in tokens, issuer validation. |

Two of those are object IDs and they are *different objects*, which is where nearly all the pain
lives. In the Parcel Desk inventory, `parcel-inventory` has application object ID `44444444-…`,
client ID `33333333-3333-4333-8333-333333333333`, and a service principal in Blue with object ID `55555555-…`.
If you hand the application object ID to `az role assignment create --assignee-object-id`, you have named the blueprint, not the principal.
The assignment can fail before you ever get to the resource. Even if an assignment exists, check who actually received it.
Now install that same application in Green. The client ID is still `33333333-…`, but Green must assign access to its own service principal, `66666666-…`.

Two habits make this a non-issue. First, **name your variables after the object, not the app**:
`$appObjectId` and `$spObjectId`, never `$objectId`. Second, learn the *shape* of the commands: the
`az ad app` family takes app identifiers (`appId`, app object ID, or identifier URI — the CLI resolves
all three), the `az ad sp` family takes SP identifiers, and everything in Azure RBAC takes the **SP
object ID**. When in doubt:

```powershell
# Use an application you created in this tenant, with a local service principal.
$clientId = Read-Host "Lab application (client) ID"
az ad app show --id $clientId --query "{appObjectId:id, appId:appId}" -o json
az ad sp  show --id $clientId --query "{spObjectId:id,  appId:appId}" -o json
```

Microsoft Graph exposes `appId` as an **alternate key**, so you can also address either object by
client ID directly — `GET /servicePrincipals(appId='33333333-…')` — which is often cleaner in scripts
than a `$filter`.[^spres]

---

## An application with no service principal

Because the two objects are independent, one can exist without the other, and both one-sided states
are real and both are confusing.

An **application with no service principal in the tenant** is what you get from `az ad app create` on
its own. The blueprint exists; there is no account. Every attempt to sign in as it, or to assign it a
role, fails — and the error is usually about the *client*, not about the missing object:
`AADSTS700011` / `UnauthorizedClientAppNotFoundInOrgIdTenant`, "Application with identifier … was not
found in the directory."[^errors] That message is telling you precisely this: the app is a blueprint
here, not an account. The fix is one command, `az ad sp create --id <appId>`. This is also exactly
what happens when a multi-tenant app first arrives in a customer tenant — admin consent creates the
service principal — which is why module 05's consent discussion and module 11's multi-tenant
provisioning discussion are really the same mechanism seen from two angles.

The reverse, **a service principal with no application object in this tenant**, is the *normal* state
for every multi-tenant and first-party application you consume. Microsoft Graph's service principal in
your tenant has no application object in your tenant; the blueprint lives in Microsoft's. You can see
this directly on the SP: `appOwnerOrganizationId` names the tenant that owns the blueprint. When
triaging an unknown principal, that property answers "is this ours or somebody else's?" faster than
anything else.

```powershell
az ad sp show --id 00000003-0000-0000-c000-000000000000 `
  --query "{name:displayName, type:servicePrincipalType, owner:appOwnerOrganizationId}" -o json
# → { "name": "Microsoft Graph", "type": "Application",
#     "owner": "f8cdef31-a31e-4b4a-93e4-5f571e91255a" }
```

`00000003-0000-0000-c000-000000000000` is Microsoft Graph's client ID. It is worth memorising: it
appears in `requiredResourceAccess` blocks, in permission grants, and in half the JSON you will write
this year.

---

## Service principal types, and the one with no blueprint at all

The `servicePrincipalType` property tells you what kind of thing you are looking at, and the values
map onto genuinely different lifecycles.

| `servicePrincipalType` | What it is | Has an application object? |
|---|---|---|
| `Application` | The normal case: an SP created from an app registration. | Yes — somewhere. Possibly another tenant. |
| `ManagedIdentity` | A managed identity. | **No.** Azure creates and owns the whole thing. |
| `Legacy` | An SP created before app registrations existed, or by legacy tooling. | No. Credentials live on the SP itself. |
| `SocialIdp` | Social identity provider integration. | No. |

The `ManagedIdentity` row is the important one, and it is the source of a genuine conceptual
simplification most people never make explicit: **a managed identity is a service principal with no
application object, whose credential Azure holds.** Everything that follows from that — you cannot add
a client secret to it, you cannot make it multi-tenant, you grant it Graph permissions directly on the
service principal, it appears in role assignments like any other principal — is a consequence of that
one sentence. Module 08 unpacks it fully; for now, fix the sentence.

You can see the distinction in the directory immediately:

```powershell
az ad sp list --filter "servicePrincipalType eq 'ManagedIdentity'" `
  --query "[].{name:displayName, spObjectId:id, clientId:appId}" -o table
```

Each row has an `appId` even though there is no application object anywhere — Azure allocates a client
ID for the identity, which is the value you pass as `client_id` when disambiguating between several
user-assigned identities on one host.

---

## `signInAudience`: the property that decides who may sign in

The application object's `signInAudience` declares which account types the app accepts. It is set at
creation and changing it later is a real migration, not a toggle, because it interacts with identifier
URI uniqueness rules and credential limits.

| `signInAudience` | Who can sign in | Notes |
|---|---|---|
| `AzureADMyOrg` | Only the home tenant. | The default and the right choice unless you *need* otherwise. Single-tenant. |
| `AzureADMultipleOrgs` | Any work/school tenant. | Requires a service principal in each consuming tenant. `identifierUris` must be globally unique. |
| `AzureADandPersonalMicrosoftAccount` | Any work/school tenant plus personal Microsoft accounts. | Not supported in national clouds; client secrets limited to two. |
| `PersonalMicrosoftAccount` | Personal Microsoft accounts only. | Consumer apps. |

Two constraints deserve emphasis because they surprise people mid-project.[^audience] Identifier URIs
for multi-tenant apps must be **globally unique and use a verified domain** (or the default
`api://{appId}` form), because a scope string like `https://contoso.com/Files.Read` has to mean one
thing across all of Azure. And any audience that includes personal Microsoft accounts brings extra
restrictions — including the two-secret cap — which is a small but real reason not to widen the
audience "just in case." Widen it when a requirement forces you to.

Suppose Blue starts with a private deployment and configures `parcel-inventory` as `AzureADMyOrg`.
Green's administrator cannot instantiate that application in Green, however carefully you have configured the credential.
Changing the supported account types to `AzureADMultipleOrgs` makes that installation possible. It does not install the application,
grant it access, or tell Parcel Desk that Green is an approved customer. Those are three further decisions, all in module 11.

---

## Identifier URIs, or "what is the name of my API?"

An application that *exposes* an API needs a name that clients can request scopes against. That name
is an **identifier URI** (also "Application ID URI"), and the default form is `api://{appId}`. You may
also set something human-readable like `https://contoso.com/parcel-ops`, provided the domain is
verified in the tenant.[^clidocs]

The identifier URI matters because it becomes the prefix of every scope string your API publishes
(`api://77777777-…/Inventory.Refresh`), and because in v1.0 tokens it can appear as the `aud` value. A
v2.0 access token's `aud` is *always* the resource's client-ID GUID; a v1.0 token's `aud` may be
whichever identifier URI the client requested — which is why a resource server that hardcodes one
identifier URI as the expected audience can break when a client asks for a different one. Module 06
comes back to this with the fix (accept the set you publish, or pin the audience to the GUID with the
optional-claim configuration).

One modern wrinkle worth knowing: tenants can enforce an app-management policy restriction called
`nonDefaultUriAddition` (and a related `uriAdditionWithoutUniqueTenantIdentifier`) that blocks adding
identifier URIs that are not the default `api://{appId}` form or that lack a tenant-unique
identifier.[^appmgmt] If `az ad app update --identifier-uris https://contoso.com/api` fails in a
hardened tenant, that policy — not a permission — is usually the cause.

---

## Users, groups, and where they sit in this picture

A **user** object is the human. A **group** is a collection of principals. Both can be assigned Azure
roles and both can be assigned app roles, which means from an authorization standpoint they are peers
of service principals — a role assignment simply points at a `principalId` and a `principalType`.

Two properties of user objects will affect code you write. The **object ID** (`oid` in the token) is
the stable, immutable, tenant-scoped identifier for the user; the **UPN** (`upn`,
`preferred_username`) is a mutable, human-readable name that can be reassigned when someone changes
their surname or leaves and a new hire inherits the mailbox. Every experienced identity engineer has
one story about a system that keyed authorization on email address. Store `oid` plus `tid`; display
the UPN.

Guest users add a wrinkle you will meet in module 11: a B2B guest is a user object *in your tenant*
with a mangled UPN of the form `alice_contoso.com#EXT#@yourtenant.onmicrosoft.com`, whose sign-in
actually happens against their home tenant. Their `oid` in your tenant is a local value, not their home
tenant's — so "the same human" has different object IDs in different tenants. Keying cross-tenant
correlation on `oid` alone is therefore wrong; you need `oid` + `tid` as a pair.

---

## Ownership, deletion and the properties that quietly matter

A few operational properties round out the model.

**Owners.** Both applications and service principals have owners, and an owner can add credentials.
That is a security statement, not an administrative one: giving someone ownership of an app
registration is functionally equivalent to giving them the ability to become that application. Module
13 treats this as a first-class threat; for now, note that `GET /applications/{id}/owners` is part of
any real identity review.

**Soft delete.** Deleted applications and service principals go to a recycle bin for **30 days** and
can be restored, which is a relief the first time you delete the wrong one — and a hazard, because a
"deleted" app's credentials are restorable too. `az ad app list --show-mine` will not show them; the
Graph `deletedItems` collections will.

**Disabled service principals.** `accountEnabled: false` on a service principal stops token issuance
for it *in that tenant* without touching the blueprint. This is the correct emergency lever for "stop
this application from working here right now," and it produces the distinctive
`AADSTS500014` / `InvalidResourceServicePrincipalDisabled` when something tries to use it as a
resource.[^errors]

**`servicePrincipalNames`.** An SP carries the set of names it can be addressed by — its `appId` plus
any identifier URIs. `az ad sp show --id api://myapp` works because of this list.

---

## Things that will bite you

**Passing an `appId` where an object ID is expected — or the reverse.** `az role assignment create
--assignee` is deliberately forgiving: it accepts an object ID, a UPN, or a service principal name,
and resolves it through Graph. That forgiveness is why the failure mode is subtle when it goes wrong.
`--assignee-object-id` is not forgiving at all: it takes the value literally, which is exactly why the
docs recommend pairing it with `--assignee-principal-type ServicePrincipal` in automation — it skips
the Graph lookup that can fail on a freshly created principal.[^rbactrouble] Use the explicit pair in
scripts; use `--assignee` interactively.

**Assuming the app registration is where permissions live.** `requiredResourceAccess` on the
application is a *request*, a manifest of what the app would like. The actual grant is an
`oauth2PermissionGrant` or an `appRoleAssignment` attached to the **service principal**. An app whose
manifest lists `Directory.Read.All` with nobody having consented has exactly zero access. Module 05 is
built on this distinction.

**Deleting and recreating an app registration with the same display name.** The new app gets a new
`appId` and a new SP object ID; every role assignment, permission grant, allow-list entry and
configuration file referencing the old GUIDs is now silently pointing at nothing. Orphaned role
assignments are shown by `az role assignment list --all` as entries with an unresolvable principal.

**Believing the portal's "Object ID" label.** Both blades show a field called Object ID and they are
different objects. Check which blade you are on before copying.

---

## Before you move on

Entra's object model separates the *definition* of an application from its *account* in each tenant,
because those two things genuinely have different lifetimes and different scopes: the application
object lives once, in its home tenant, and carries the `appId`, the credentials, the audience, and the
declared permissions; the service principal is created per tenant and is the principal that role
assignments, permission grants and sign-in logs actually reference. From that split everything else
follows — why an app can exist with no ability to sign in and hand you `AADSTS700011`, why Microsoft
Graph has a service principal in your tenant but no application object, why a managed identity is
simply a service principal whose blueprint and credential Azure owns, and why `signInAudience` is the
property that decides whether a second tenant can ever get an account for your app at all. Four GUIDs
circulate in every conversation — client ID, application object ID, service principal object ID, and
tenant ID — and the two object IDs are for different objects; naming your variables precisely is
cheaper than debugging the confusion later.

If you can explain why an app registration alone cannot be assigned an Azure role, what
`appOwnerOrganizationId` tells you about an unfamiliar service principal, and why widening
`signInAudience` is a design decision rather than a checkbox, you are ready for the protocol layer in
[Module 03](03-oauth-and-oidc-flows.md).

---

### Sources

[^spres]: **`servicePrincipal` resource type** (Microsoft Graph v1.0):
<https://learn.microsoft.com/graph/api/resources/serviceprincipal> — properties including
`servicePrincipalType`, `appOwnerOrganizationId`, `servicePrincipalNames`, and `appId` as an alternate
key. Companion page: **`application` resource type**,
<https://learn.microsoft.com/graph/api/resources/application>.

[^audience]: **Validation differences by supported account types (`signInAudience`)** (Microsoft
Learn): <https://learn.microsoft.com/entra/identity-platform/supported-accounts-validation> — the four
values and the per-audience restrictions on identifier URIs and credentials.

[^clidocs]: **`az ad app` command reference** (Microsoft Learn):
<https://learn.microsoft.com/cli/azure/ad/app> — `--identifier-uris` semantics, and the rule that
`--id` accepts an identifier URI, an application ID, or an object ID.

[^appmgmt]: **Microsoft Entra application management policies** (Microsoft Learn):
<https://learn.microsoft.com/graph/api/resources/applicationauthenticationmethodpolicy> — restriction
names including `nonDefaultUriAddition` and `uriAdditionWithoutUniqueTenantIdentifier`.

[^errors]: **Microsoft Entra authentication and authorization error codes** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/reference-error-codes> — `AADSTS700011`
(app not found in the org's directory) and `AADSTS500014` (resource service principal disabled).

[^rbactrouble]: **Troubleshoot Azure RBAC** (Microsoft Learn):
<https://learn.microsoft.com/azure/role-based-access-control/troubleshooting> — replication delay and
the `--assignee-object-id` / `--assignee-principal-type` guidance.
