# 05 — Permissions, Scopes, App Roles and Consent

> *Prereq: modules 02 and 04. You know the object model and you can read a token; this module explains
> where `scp` and `roles` come from and who has to agree before they appear.*
>
> *Scope note: this is about the **Entra** permission system — the one that governs Microsoft Graph and
> your own APIs. Azure RBAC, which governs Azure resources, is a different system entirely and gets
> module 09. Confusing the two is the most common senior-level mistake in this area.*

---

## Connecting applications, service principals and permissions

In module 02, you saw how an application object defines an application and a service principal represents it in a tenant.
In module 04, you saw how `aud` identifies the API an access token is for.
How does Entra decide which permissions to put in that token?

Consider the call the Parcel Desk scheduler makes at 02:00.
The scheduler is the **client** because it calls the API. The `parcel-ops` API is the **resource** because it receives the call.
Each has its own application object and its own service principal in Blue's tenant.

The `parcel-ops` application object defines a delegated scope, `Inventory.Refresh`, and an app role for applications, `Inventory.Refresh.All`.
**Defining a permission does not grant it to anyone, including the application that defines it.**
In Blue, an administrator assigns the `Inventory.Refresh.All` role on `parcel-ops` to the scheduler's service principal.
Entra records the assignment as a link between the scheduler's service principal and the API's service principal.

The scheduler authenticates with a secret or certificate and requests an access token for `parcel-ops` using `scope=api://{operations-api-id}/.default`.
The credential proves which application is calling. Entra includes `Inventory.Refresh.All` in the token's `roles` claim because of the assignment.
The audience (`aud`) is `parcel-ops`. There is no `scp` claim because the scheduler acts without a user.

Now consider the portal calling the same API on behalf of an operator.
If the portal requests `Inventory.Refresh` and the operator or an administrator has consented to it, that scope appears in `scp`.
The audience is still `parcel-ops`, but the scheduler's role assignment has no bearing on the portal's token.

Client and resource describe the two sides of a call, not two kinds of applications.
If `parcel-ops` calls Microsoft Graph, `parcel-ops` is now the client and Graph is the resource.
The permissions `parcel-ops` exposes to its callers give it no access to Graph.

---

## The three-step pipeline

There are two different requests here. A client asks for permission to call an API, and it asks Entra for an access token for that API.
To understand what appears in the token, follow the permission through three steps.

First, the **resource declares** the permissions it supports on its application object.
It publishes delegated scopes in `api.oauth2PermissionScopes` and app roles in `appRoles`.
App roles that allow `Application` as a member type are application permissions.

Second, the **client requests** permissions on that resource.
The client can list them in its application manifest under `requiredResourceAccess`, using each permission's GUID and type (`Scope` or `Role`).
It can also request delegated scopes at sign-in without listing them in advance.
Seeing `Directory.Read.All` under **API permissions** on the client's app registration tells you what the client requested, not whether it was granted.

Third, **consent or an assignment creates the grant** in the tenant.
For delegated access, an `oauth2PermissionGrant` records which scopes the client may use on behalf of one user or all users.
For app-only access, an `appRoleAssignment` gives the client a role on the resource.
Both records identify the client's service principal and the resource's service principal in that tenant.

```mermaid
flowchart TB
  P["Portal application object<br/>Requests Inventory.Refresh"]
  R["Resource application object<br/>Defines scopes and app roles"]
  S["Scheduler application object<br/>Requests Inventory.Refresh.All"]
  subgraph Tenant["Blue's tenant"]
    PSP["Portal service principal"]
    RSP["Resource service principal<br/>parcel-ops"]
    SSP["Scheduler service principal"]
    D["Delegated consent<br/>oauth2PermissionGrant"]
    A["Application role assignment<br/>appRoleAssignment"]
    PSP --> D
    RSP --> D
    RSP --> A
    SSP --> A
  end
  P -.-> PSP
  R -.-> RSP
  S -.-> SSP
  D -->|Delegated token request| DT["Portal's access token<br/>aud: parcel-ops<br/>scp: Inventory.Refresh"]
  A -->|Client credentials request| AT["Scheduler's access token<br/>aud: parcel-ops<br/>roles: [#quot;Inventory.Refresh.All#quot;]"]
```

The diagram uses the API's name for `aud`. In a v2.0 access token, you would see its application (client) ID.
If the scheduler works in test but gets a 403 in production, check the role assignment between the two service principals in production.
The API can expose the same roles in both tenants without the scheduler having the same grants.

---

## How this looks in the Azure portal

Suppose you want to let the scheduler refresh inventory.
In the [Azure portal](https://portal.azure.com), switch to Blue's directory and open **Microsoft Entra ID > App registrations > All applications**.
You will visit two registrations. Notice which one you are editing at each step.[^portal]

1. **Declare the role on `parcel-ops`.** Open **App roles > Create app role**.
   Enter `Refresh inventory` as the display name, choose **Applications** under **Allowed member types**, and set **Value** to `Inventory.Refresh.All`.
   Describe what the role allows, leave it enabled and select **Apply**.
   This adds a definition to the API's `appRoles`. The value, not the display name, is what the API will see in a token.
2. **Request the role on `parcel-scheduler`.** Open **API permissions > Add a permission > My APIs > parcel-ops**.
   Choose **Application permissions**, select `Inventory.Refresh.All` and choose **Add permissions**.
   This updates the scheduler's `requiredResourceAccess`. The permission is now listed, but its status is **Not granted for Blue**.
3. **Grant the role in Blue.** On the scheduler's **API permissions** page, an authorised administrator reviews the entire list of requested permissions.
   **Grant admin consent for Blue** applies to the configured permissions, not just the row you added.
   Once the administrator confirms, the status changes to **Granted for Blue**.
   Entra creates an `appRoleAssignment` linking the scheduler's service principal (`principalId`) to the API's service principal (`resourceId`)
   for that role (`appRoleId`).

The last two actions happen on the same page. **Add permissions** changes what the client asks for. **Grant admin consent** changes what it can do.
The scheduler makes the same token request as before. The role appears in a newly issued token, not in one it already holds.
In [chapter 5 of the exercise companion](exercises/EXERCISE-COMPANION.md#chapter-5--permissions-scopes-and-consent), you can observe both changes without deploying an API.

---

## Delegated versus application permissions

Suppose an operator can refresh inventory at site 17 but not site 18.
If the portal has consent for `Inventory.Refresh`, can the operator use it to refresh site 18?

No. **Delegated access is the intersection of what the client may do on the user's behalf and what the user may do.**
The reverse matters just as much. Even at site 17, the operator's own access does not let a portal with only a read scope request a refresh.
The API needs to check both sides.[^consent]

The scheduler acts on its own behalf. There is no user's access to intersect with its application permission.
The API decides what `Inventory.Refresh.All` authorises and whether it imposes any further restrictions on the caller.
Switching the portal to client credentials would change whose authority it uses, even if it sent exactly the same HTTP request.

| | Delegated | Application |
|---|---|---|
| Declared as | `oauth2PermissionScopes` on the resource | `appRoles` on the resource (with `allowedMemberTypes` including `Application`) |
| Granted via | `oauth2PermissionGrant` | `appRoleAssignment` |
| Appears in token as | `scp` (space-separated string) | `roles` (array) |
| Requires a user | Yes | No |
| Effective access | Scope and user's own rights, subject to API policy | Assigned permission, subject to API policy |
| Who grants it | User if permitted, otherwise an administrator | An authorised administrator |
| Flows | auth code, OBO, device code | client credentials |

---

## Consent, mechanically

Two operators use the same portal. One has already consented to `Inventory.Refresh`.
Does the second operator have to consent as well? Look at the grant in Blue's directory.

**User consent** covers one user. If the scope and tenant policy permit it, the operator can consent during sign-in.
Entra records an `oauth2PermissionGrant` with `consentType: "Principal"` and a `principalId` identifying that user.
That grant does not cover the second operator.

**Admin consent** for delegated permissions can cover all users in a tenant (`consentType: "AllPrincipals"` with a null `principalId`).
For application permissions, the grant is to the client itself, not to the tenant's users.
A Cloud Application Administrator or Application Administrator can grant the custom API role in this example, but not Microsoft Graph application permissions.
Those require a role such as Privileged Role Administrator.[^admin]

Here is how you would inspect the grant for `parcel-portal` in Blue.
The lab creates only the API and scheduler, so use the sample output below if you do not have a delegated client to inspect.

```powershell
$portalAppId = Read-Host "Portal application (client) ID"
$portalSpId = az ad sp show --id $portalAppId --query id -o tsv
az rest --method get --url "https://graph.microsoft.com/v1.0/oauth2PermissionGrants?`$filter=clientId eq '$portalSpId'" `
  --query "value[].{resourceId:resourceId, consentType:consentType, principalId:principalId, scope:scope}" -o json
```

```json
[
  { "resourceId": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", "consentType": "AllPrincipals", "principalId": null, "scope": "Inventory.Refresh" }
]
```

In this example, `aaaaaaaa-…` is the object ID of the `parcel-ops` service principal.
Both `clientId` and `resourceId` refer to **service principal object IDs**, despite the name `clientId`.[^grant]
`AllPrincipals` means neither operator needs to consent to that scope individually. It tells you nothing about their site assignments.

For the scheduler, ask a different question: which app roles has it been assigned?

```powershell
$schedulerAppId = Read-Host "Scheduler application (client) ID"
$schedulerSpId = az ad sp show --id $schedulerAppId --query id -o tsv
az rest --method get --url "https://graph.microsoft.com/v1.0/servicePrincipals/$schedulerSpId/appRoleAssignments" `
  --query "value[].{principalId:principalId, resourceId:resourceId, appRoleId:appRoleId}" -o json
```

Here `principalId` identifies the scheduler's service principal, not a user.
Find `appRoleId` in the resource service principal's `appRoles` collection.
The matching role's `value` is the string you expect in the token: `Inventory.Refresh.All`.[^assignment]

---

## `.default`, and why it exists

The scheduler needs `Inventory.Refresh.All`. Why does its token request say `scope=api://{operations-api-id}/.default` instead?

The v2.0 token endpoint uses `scope` to identify the resource as well as the permissions being requested.
With client credentials, an administrator has already decided which roles the application may use.
There is no user in the flow to consent to a new permission.
The required `scope={resource}/.default` parameter lets the client name the API without naming individual permissions.[^scopes]

**In the client credentials flow, the client chooses the resource, not a subset of its assigned roles.**
Suppose Blue also assigns the scheduler `Inventory.Export.All` on `parcel-ops`.
The same request now returns both roles. Asking for `api://{operations-api-id}/Inventory.Refresh.All` instead is not supported.
Neither role appears in a token for Microsoft Graph. That is a different resource.

With a signed-in user, the portal can request `Inventory.Refresh` explicitly.
If it uses `.default` instead, the token can include all delegated scopes already granted to this client for this resource and user.
If interactive consent is needed, Entra uses the permissions configured on the client registration to build the prompt.
Adding another permission to that list does not by itself extend an existing grant.
Do not mix `.default` with individually named API scopes in the same request.

For ARM, the resource identifier already ends in `/`, so the resulting scope is `https://management.azure.com//.default`.
[Module 10](10-calling-azure-outbound.md) uses it in an outbound request.

---

## App roles for users and applications

Suppose Blue wants to distinguish operators from people who can only view inventory.
The API could define an app role called `Inventory.Operator` and Blue could assign it to a user.
The portal would still need consent for the delegated scope `Inventory.Refresh`.
These are two separate decisions about two different principals.[^portal]

Here are the relevant claims from a token the portal presents on behalf of that operator:

```json
{
  "scp": "Inventory.Refresh",
  "roles": ["Inventory.Operator"]
}
```

`scp` describes what the **portal** may do on the user's behalf. `roles` describes the **user's** role in `parcel-ops`.
Assigning the user `Inventory.Operator` does not give the portal permission to call the API, and granting the scope does not make the user an operator.

Here is the corresponding excerpt from the scheduler's app-only token:

```json
{
  "roles": ["Inventory.Refresh.All"]
}
```

Here `roles` describes permissions assigned to the **scheduler**. There is no user and no `scp`.
**The presence of `roles` alone does not tell you which kind of caller you have.**
[Module 06](06-validating-tokens-inbound-auth.md) shows how the API distinguishes the two.
[Module 09](09-authorization-models.md) explains how to configure assignments for users, groups and applications.

---

## Where consent stops in Parcel Desk

The scheduler and the operator both call `POST /sites/17/refresh`.
Which claim in the operator's token says **site 17**?

Neither the scope nor the user role names a site.
In Parcel Desk the API checks `Inventory.Refresh` and looks up the operator's site assignments using the validated tenant and user IDs.
Even if Blue adds `Inventory.Operator` as a requirement, the API still needs the site lookup.
The same token can legitimately lead to a successful refresh at site 17 and a 403 at site 18.

For the scheduler, there is no operator to look up.
The API checks for `Inventory.Refresh.All` in an app-only token.
Blue allows only one scheduler, so the API also checks the caller's client ID and tenant against its **allow-list**.
Assigning the role to a second application would not add that application to the allow-list.

Suppose the API accepts the refresh but the worker then fails to read group membership from Graph.
The scheduler has already done its job. Giving it more permissions on `parcel-ops` cannot fix the worker's call to Graph.

---

## Designing for least privilege

Start with the operation that failed. **Which identity calls which API, and what does it need from the response?**

Suppose the worker uses its managed identity to list a group's direct members and compare their IDs.
Open the [Microsoft Graph documentation for `GET /groups/{id}/members`](https://learn.microsoft.com/graph/api/group-list-members#permissions).
Read the **Application** row because the worker acts without a user.
Start with the least privileged permission listed there and check whether the result contains the fields the worker needs.
Graph can return member IDs while leaving other properties empty. If the worker needs only IDs, those empty fields are no reason to request `Directory.Read.All`.

Now consider the extra `Inventory.Export.All` role from the `.default` example.
Suppose a reporting job needs to export inventory but must not start a refresh, and the scheduler must not export data.
If both jobs use the same service principal, both can obtain tokens containing both roles.
Giving the jobs different secrets on the same registration changes nothing about their permissions.

Give each job its own identity, make only that identity available to the job and assign it only the role it needs.
The scheduler can request a refresh, the reporting job can export data and neither needs the worker's Graph grant.
That gives an administrator a concrete reason for each permission and a way to tell when it is no longer needed.

---

## The security implications of consent

Blue replaces the scheduler's certificate. Should the administrator grant `Inventory.Refresh.All` again?
No. The new credential authenticates the same service principal. **The grant has a lifecycle independent of the credential.**

The same distinction matters after an illicit consent grant. A user may have authorised an unfamiliar application without disclosing a password.
Changing the password does not remove the delegated grant. Review and revoke the grant itself.
For the scheduler, the equivalent action is to remove the app role assignment.
Neither action rewrites access tokens already issued. [Module 13](13-identity-threat-model.md) covers consent phishing and the controls that limit it.

---

## Things that will bite you

**Believing `requiredResourceAccess` is a grant.** It is a request. Check the service principal for
`oauth2PermissionGrants` and `appRoleAssignments` before concluding an app has anything.

**Requesting an individual app role at the token endpoint.** Ask for `{resource}/.default` with client credentials.
If the token includes more roles than the job needs, review the assignments on its identity.

**Assuming consent in one tenant applies elsewhere.** It never does. Every tenant consents separately,
which is exactly what makes multi-tenant onboarding a real workflow rather than a config change.

**Inferring the caller type from `roles` alone.** A delegated token can contain both `scp` and `roles`.
The roles then belong to the user, not the client. Module 06 shows how to distinguish the two cases before checking permissions.

**Testing a new grant with a cached token.** After the assignment has propagated, obtain a fresh token for the intended resource.
An existing token still describes the permissions at the time Entra issued it.

---

## Before you move on

Return to the opening problem. The operator can refresh site 17. The scheduler gets a 403 from `parcel-ops`.
What does the operator's success prove about the scheduler's permissions? Nothing. The two callers rely on different grants.

Trace `Inventory.Refresh.All` from the API's role definition to the assignment between the two service principals in Blue.
Explain why the scheduler requests `.default`, why a fresh token can contain that role and why the API still checks the caller.
Then explain why a token containing both `Inventory.Refresh` in `scp` and `Inventory.Operator` in `roles` needs a different set of checks.

In [module 06](06-validating-tokens-inbound-auth.md), you will implement those checks on the receiving side of the call.

---

### Sources

[^portal]: [Assign app roles to applications](https://learn.microsoft.com/entra/identity-platform/howto-add-app-roles-in-apps#assign-app-roles-to-applications)
describes the portal steps for requesting an application permission and granting consent.

[^admin]: [Grant tenant-wide admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent)
lists the administrator roles and the exception for Microsoft Graph application permissions.

[^consent]: [Permissions and consent in the Microsoft identity platform](https://learn.microsoft.com/entra/identity-platform/permissions-consent-overview)
explains the limits of delegated access and how application permissions differ.

[^grant]: The [delegated permission grant reference](https://learn.microsoft.com/graph/api/resources/oauth2permissiongrant)
identifies the client, resource and user represented by each field.

[^assignment]: The [app role assignment reference](https://learn.microsoft.com/graph/api/resources/approleassignment)
describes the principal, resource and role IDs in the assignment.

[^scopes]: [Scopes and permissions](https://learn.microsoft.com/entra/identity-platform/scopes-oidc)
explains `.default` in client credentials and delegated flows, including the behaviour of the consent prompt.
