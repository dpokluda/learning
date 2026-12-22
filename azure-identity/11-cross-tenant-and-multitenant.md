# 11 — Cross-Tenant and Multi-Tenant Patterns

> *Prereq: modules 02, 07, 08 and 10. You know `signInAudience`, federated credentials, and that managed
> identities never leave their tenant. This module is about what to do when your code must act
> somewhere other than home.*
>
> *Scope note: [Azure Lighthouse](https://learn.microsoft.com/azure/lighthouse/concepts/architecture) describes delegated resource management.
> A delegated Azure operation is different from a Graph call in the customer's directory.
> Here we are asking the identity question: which principal, in which directory, holding what.*

---

## The rule that makes multi-tenancy comprehensible

Module 01 established that a tenant is a security boundary and that the authority in a token request
names the *issuing directory*. Multi-tenancy is what you get when you take that seriously:

> A multi-tenant application is **one application object in your home tenant** and **one service
> principal in every tenant that uses it**.

The application object is the blueprint — the code, the redirect URIs, the declared permissions, the
credentials. It exists once, in your directory, and only you can change it. The service principals are
the local instances: one per customer tenant, each with its own object ID, its own consent grants, its
own role assignments, and its own local administrator who can disable it without your involvement.

Everything about multi-tenant operation follows. A customer revoking access means deleting or disabling
*their* service principal, not yours. Your rotating a certificate rotates it for everyone at once,
because there is only one application object. A customer's Conditional Access policy applies to their
service principal, in their tenant, and you will not see the policy — only the failure. And the token
your app receives when acting in a customer tenant is issued by *their* directory, carries *their*
`tid`, and has an `oid` that is the local service principal's object ID, not your home one.

For work or school accounts across organisations, Blue sets `signInAudience` to `AzureADMultipleOrgs`.[^multitenant]
That makes the application eligible for installation in Green. It does not install it or grant access.
For a customer **app-only** call, use Green's tenant ID in the authority.
An interactive user can start at `organizations`. A background worker has no signed-in user from whom to discover the tenant.

---

## Provisioning: how a service principal gets there

Three routes create the customer-side service principal, and knowing which one is in play tells you who
had to approve what.

**Admin consent, interactively.** A tenant administrator visits the admin consent endpoint —
`https://login.microsoftonline.com/{customerTenant}/adminconsent?client_id={yourAppId}` — reviews the
permissions your application declares, and approves. Entra creates the service principal and the
consent grants in one step. This is the normal onboarding for SaaS.

**Consent as a side effect of first sign-in.** A user signs in, consents to delegated permissions that
do not require admin approval, and the service principal appears. Fine for user-facing apps; useless
for daemons, which have no user.

**Explicit creation via Graph**, by someone with rights in the customer tenant:

```powershell
$clientId = Read-Host "Approved multi-tenant application (client) ID"
az ad sp create --id $clientId
```

Note that this is `create`, not `create-for-rbac`, and note what it takes: your application's **client
ID**, run while signed in to the *customer's* tenant. It instantiates your blueprint locally. It does
not grant anything — permissions still need consent or role assignments.

The operational lesson from all three: **a multi-tenant app that "doesn't work in a customer tenant"
is usually missing its service principal there**, which shows up as `AADSTS700016` (application not
found in the directory) rather than as a permission error. Distinguishing "the app was never
provisioned here" from "the app is here but not authorized" is the first branch of any multi-tenant
triage.

---

## Validating tokens from many tenants

There are two decisions here. What proves which tenant issued the token, and do you serve that tenant?

Issuer validation with a fixed expected issuer no longer works, because each tenant issues under its
own. The v2.0 metadata document for the `organizations` or `common` authority declares its issuer as a
template containing `{tenantid}`, and the correct procedure is to substitute the `tid` claim into it
and require an exact match. What you must **not** do is skip issuer validation — a check that
"accepts any issuer" accepts tokens minted for entirely unrelated tenants.

The second half is authorization, and libraries will not do it for you: **validating that a token came
from some Entra tenant is not the same as deciding that tenant may use your service.** A multi-tenant
API must keep an allow-list — usually a tenants table populated during onboarding — and reject `tid`
values that are not in it. Without it, any Entra tenant in the world can provision your app and start
calling. This is the single most common serious flaw in multi-tenant APIs, and it is entirely invisible
in testing, because your test tenant is always on the list.

Two related claim details matter when users are involved. A guest user's `oid` is **different in each
tenant** — the same human has one object ID in their home directory and another in the tenant they were
invited to — so `oid` alone is not a stable cross-tenant person identifier. The pair `(tid, oid)` is
the correct key for "an account in a directory," which is what your data model almost always wants
anyway.

---

## Guests, B2B and the `#EXT#` shape

When a user from another organization is invited into your tenant, Entra creates a **guest user object**
in *your* directory that points at their home account. Its `userPrincipalName` has the recognisable
mangled form `alice_contoso.com#EXT#@fabrikam.onmicrosoft.com`, its `userType` is `Guest`, and
authentication is redirected to the home tenant — the guest signs in with their own credentials,
subject to their own organization's MFA and Conditional Access, and your tenant receives the result.

In tokens, guests are distinguishable. The `idp` claim names the issuing identity provider when it
differs from `iss`, and `acct` is `0` for a member and `1` for a guest.[^b2b] If your application's
authorization logic should treat external collaborators differently — and for anything governance-
related it usually should — those are the claims to branch on rather than string-matching `#EXT#` in a
UPN, which breaks the moment a user's home domain changes.

The governance point worth internalising: a guest is a principal in your directory, so a guest can hold
Azure RBAC role assignments, be added to groups, and be assigned app roles. Guest accounts with
standing access that nobody reviews are a recurring audit finding, and they are the reason access
reviews exist.

---

## What changes when Green signs up

Green agrees to let Blue's inventory job read one resource group.
The job runs on Azure in Blue. Neither company wants to exchange a password or distribute a private key.
Which principal should Green put on the Reader assignment?

Blue's managed identity `parcel-exchange` exists only in Blue.
The multi-tenant application `parcel-inventory` has one client ID, `33333333-…`, but a different service principal in each tenant.
Green provisions its local instance and assigns Reader to **Green's service principal**, `66666666-…`, at the agreed resource group.
Blue's service principal `55555555-…` is not the assignee. See the [sample inventory](15-reference.md#the-running-scenarios-identifiers).

Provisioning the principal, granting it access and authenticating the application are separate operations.
Green controls the first two in its tenant. Blue controls how its worker proves it can act as `parcel-inventory`.

---

## Using a managed identity as the application's credential

Recall the GitHub job in module 07. An issuer identified the job and Entra accepted that proof instead of a secret.
Here an Azure host in Blue can obtain the proof using an attached **user-assigned managed identity**.
The identity and the app registration must belong to the same home tenant. The exchange stays within one cloud.[^mific]

On the `parcel-inventory` registration in **Blue**, the federated credential has this shape in the public cloud:

```json
{
  "name": "parcel-exchange",
  "issuer": "https://login.microsoftonline.com/11111111-1111-4111-8111-111111111111/v2.0",
  "subject": "<principal ID of parcel-exchange in Blue>",
  "audiences": ["api://AzureADTokenExchange"]
}
```

The `subject` is the managed identity's **principal ID**. The client ID selects the identity on the host.
Neither is the application client ID used to ask Green for the final token.

1. The host in Blue obtains a managed identity token addressed to `api://AzureADTokenExchange`.
2. The worker presents it as the client assertion for `parcel-inventory` at **Green's** token endpoint.
   Entra checks it against the trust configured on the home registration.
3. Green issues an ARM access token for its local instance of `parcel-inventory`.
   Its `tid` identifies Green and its `oid` is `66666666-…`. ARM checks Reader on the requested group.

Here is how to supply that proof to the client from module 10.
Use the approved customer tenant and resource ID from the installation record, not a tenant chosen by an incoming request.

```csharp
var identity = ManagedIdentityId.FromUserAssignedClientId(exchangeIdentityClientId);
var local = new ManagedIdentityCredential(identity);
var exchange = new TokenRequestContext(new[] { "api://AzureADTokenExchange/.default" });
var application = new ClientAssertionCredential(
    greenTenantId, inventoryAppClientId,
    async cancellationToken => (await local.GetTokenAsync(exchange, cancellationToken)).Token);

var arm = new ArmClient(application);
await PrintLocationAsync(arm, greenResourceGroupId);
```

The callback supplies the first token. `ArmClient` uses the second.
The managed identity does not need Reader on Green's group. It needs to be available only to the worker that may act as `parcel-inventory`.
If the exchange fails, compare the issuer, subject and audience with Blue's trust and confirm the application exists in Green.
If ARM returns 403, check Green's local principal and the scope of the assignment.

---

## When a different arrangement fits better

Federation is a way to authenticate a multi-tenant application, not another way to grant access.
If the publisher cannot use a managed identity, the same application can use another appropriate credential from module 07.
Green still authorises the same local principal.

**Azure Lighthouse** lets Green delegate supported Azure management operations to principals in Blue.
It does not grant Microsoft Graph access in Green. Check the supported roles and operations before choosing it.[^lighthouse]
Some ARM operations involving resources in multiple tenants require auxiliary authorisation headers.
That is a separate protocol, not part of the single-group read above.[^aux]

**A customer-hosted worker** is an alternative when Green will not grant a publisher-operated application direct access.
Green runs the worker under its own managed identity and sends approved results to Blue.
Now the design must address who maintains that worker and how Blue authenticates the source of a result.

With any of these designs, both companies can have a site 17.
Key the inventory by the validated tenant and site, and check that the installation is enabled before starting a queued job.
Revoking Reader in Green prevents future reads once enforced. It does not delete earlier snapshots in Blue.

---

## Things that will bite you

**Requesting a token from your own tenant's authority for a customer's user.** `AADSTS50020`, and it
means "wrong directory," not "no such user."

**Skipping issuer validation because "multi-tenant."** Substitute `{tenantid}` and match exactly.

**Validating the issuer but not the tenant.** Any tenant on earth can provision your app. Keep an
allow-list.

**Using `oid` as a person identifier across tenants.** It differs per directory. Use `(tid, oid)`.

**Assuming your customer's admin can fix a token problem in your tenant.** They administer their
service principal; you administer the application object. Rotating a credential, changing declared
permissions, and adding a redirect URI are all yours; disabling, consenting and role-assigning are
theirs.

**Promising a Lighthouse capability that Lighthouse forbids.** No Owner, no custom roles, no
`DataActions`, no cross-cloud.

**Assuming a new permission is granted everywhere.** Changing the home manifest does not extend existing grants in Green.
An interactive client might see a consent prompt. A daemon can receive a token without the new role and encounter a 403 at the API.

---

## Before you move on

Draw two directories. Put the app registration, managed identity and trust in Blue.
Put the customer service principal and Reader assignment in Green.
Trace the two tokens, naming the issuer, the audience and the principal represented by each.
Then explain which side can retire the worker's credential and which side can withdraw customer access.

Even a correctly provisioned application can encounter an access policy it cannot satisfy.
[Module 12](12-conditional-access-and-cae.md) explains what your code should do next.

---

### Sources

[^mific]: [Configure an application to trust a managed identity](https://learn.microsoft.com/entra/workload-id/workload-identity-federation-config-app-trust-managed-identity)
describes the user-assigned identity, home tenant, exchange audience and customer provisioning requirements.

[^multitenant]: **Multi-tenant applications and tenancy in Entra ID** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/single-and-multi-tenant-apps> and
<https://learn.microsoft.com/entra/identity-platform/howto-convert-app-to-be-multi-tenant> —
`signInAudience` values, the one-application-object / many-service-principals model, the
`organizations` and `common` authorities, admin consent provisioning, and issuer validation with the
`{tenantid}` template.

[^b2b]: **B2B collaboration overview and guest user properties** (Microsoft Learn):
<https://learn.microsoft.com/entra/external-id/what-is-b2b> — the guest user object in the inviting
tenant, the `#EXT#` UPN form, `userType`, home-tenant authentication, and the fact that guests are
principals capable of holding role assignments.

[^lighthouse]: **Azure Lighthouse — cross-tenant management and current limitations** (Microsoft Learn):
<https://learn.microsoft.com/azure/lighthouse/concepts/cross-tenant-management-experience> and
<https://learn.microsoft.com/azure/lighthouse/concepts/enterprise> — registration definitions and
assignments, and the restrictions on Owner, custom roles, `DataActions`, `Microsoft.Authorization/*/write`,
and cross-cloud delegation.

[^aux]: **Authenticate cross-tenant requests to Azure Resource Manager** (Microsoft Learn):
<https://learn.microsoft.com/azure/azure-resource-manager/management/authenticate-multi-tenant> — the
`x-ms-authorization-auxiliary` header and its limit of three auxiliary tokens.
