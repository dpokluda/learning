# 15 — Reference

> *No prerequisite. This module is not meant to be read start to finish — it is the page you keep open
> while working. Everything here is established and explained in modules 01–14; the cross-references
> point back to the explanation.*

---

## Disambiguation table

The terms that get confused, and what each one actually is.

| Term | What it really is | Not to be confused with |
|---|---|---|
| **Application (app registration)** | The blueprint object in the home tenant: identifiers, credentials, declared permissions, `signInAudience`. One per application, globally. | The service principal, which is the local instance (module 02). |
| **Service principal** | The local identity of an application in a tenant: object ID, consent grants, role assignments, sign-in activity. | The application object. |
| **Enterprise application** | The portal's name for a service principal. | App registrations, the portal's name for application objects. |
| **Managed identity** | A service principal of type `ManagedIdentity` with no application object and an Azure-held certificate. | A service principal you created (module 08). |
| **Client ID / appId** | Identifies the *application*. Used in token requests. | The **object ID** of the service principal, which is what RBAC assignments take. |
| **Object ID (SP) / principalId** | Identifies the *service principal*. Used in role assignments and Graph permission grants. | The application object's own object ID, a third GUID. |
| **Azure RBAC role** | Permissions over Azure *resources*, evaluated by ARM at request time, invisible in the token. | Entra directory roles, which govern the directory (module 09). |
| **Entra directory role** | Permissions over the *directory* — creating apps, granting consent, reading logs. Appears as `wids`. | Azure RBAC roles. |
| **App role** | Your application's own authorization, appearing as `roles`. | Azure RBAC custom roles. |
| **Delegated permission / scope** | What an app may do *as a signed-in user*; the intersection of app grant and user rights. Appears as `scp`. | Application permissions, which have no user (module 05). |
| **Application permission** | What an app may do *as itself*; admin consent only. Appears as `roles`. | Delegated permissions. |
| **App role assignment** | A grant on an application in a directory. | An Azure role assignment on a resource scope (modules 01 and 09). |
| **v1.0 / v2.0 endpoints** | Two protocol surfaces of the same directory. The endpoint governs ID token version; `requestedAccessTokenVersion` governs access token version. | Two different directories (module 04). |
| **ADAL / MSAL** | The retired and current client libraries respectively. | Protocol differences — MSAL supports both endpoints. |
| **Access / ID / refresh token** | Presented to a resource / consumed by the client / exchanged for new tokens. | Interchangeable artifacts (module 04). |

---

## Claims cheat sheet

| Claim | In | Meaning | Use it for |
|---|---|---|---|
| `aud` | access, ID | Intended recipient. | **Must** validate; the confused-deputy defence. |
| `iss` | all | Issuing authority. | **Must** validate; substitute `{tenantid}` for multi-tenant. |
| `tid` | all | Tenant GUID. | Multi-tenant allow-listing; part of the identity key. |
| `oid` | all | Object ID of the principal *in this tenant*. | Durable identity, with `tid`. Differs per tenant for guests. |
| `sub` | all | Subject; pairwise per application for users. | Per-app pseudonymous identity, not cross-app correlation. |
| `appid` (v1) / `azp` (v2) | access | The client application that requested the token. | Caller allow-lists. |
| `appidacr` / `azpacr` | access | How the client authenticated: `0` public, `1` secret, `2` certificate. | Detecting secret-based callers. |
| `idtyp` | access | `app` when there is no user. | Branching between app-only and delegated authorization. |
| `scp` | access (delegated) | Space-separated delegated scopes. | Delegated authorization. |
| `roles` | access, ID | App roles or application permissions. | App-only and role-based authorization. |
| `wids` | ID, access (user) | Entra directory role template IDs. | Detecting directory-privileged users. |
| `acct` | ID | `0` member, `1` guest. | External-collaborator handling. |
| `idp` | ID | Issuing identity provider when it differs from `iss`. | B2B/guest detection. |
| `acrs` | access | Satisfied authentication contexts. | Step-up / claims challenges (module 12). |
| `xms_cc` | access | Client capabilities the client advertised (`cp1`). | Deciding whether to issue a claims challenge. |
| `nbf` / `exp` / `iat` | all | Not-before / expiry / issued-at. | Lifetime validation; `iat` answers "before or after the role change?" |
| `ver` | all | `1.0` or `2.0`. | Knowing which claim names to expect. |

---

## Endpoint reference

Public cloud, with `{tenant}` being a GUID, a verified domain, `organizations`, `common`, or
`consumers`.

```
Authority           https://login.microsoftonline.com/{tenant}
Authorize (v2)      https://login.microsoftonline.com/{tenant}/oauth2/v2.0/authorize
Token (v2)          https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token
Token (v1)          https://login.microsoftonline.com/{tenant}/oauth2/token
Discovery (v2)      https://login.microsoftonline.com/{tenant}/v2.0/.well-known/openid-configuration
Discovery (v1)      https://login.microsoftonline.com/{tenant}/.well-known/openid-configuration
JWKS                https://login.microsoftonline.com/{tenant}/discovery/v2.0/keys
Device code         https://login.microsoftonline.com/{tenant}/oauth2/v2.0/devicecode
Logout              https://login.microsoftonline.com/{tenant}/oauth2/v2.0/logout
Admin consent       https://login.microsoftonline.com/{tenant}/adminconsent?client_id={appId}
Error lookup        https://login.microsoftonline.com/error?code={n}
```

Sovereign clouds change the login host, the Graph host, and the ARM host together:

| Cloud | Login | Graph | ARM |
|---|---|---|---|
| Public | `login.microsoftonline.com` | `graph.microsoft.com` | `management.azure.com` |
| US Gov | `login.microsoftonline.us` | `graph.microsoft.us` | `management.usgovcloudapi.net` |
| China (21Vianet) | `login.chinacloudapi.cn` | `microsoftgraph.chinacloudapi.cn` | `management.chinacloudapi.cn` |

Never hard-code these. Read them from `az cloud show --query endpoints` or from the SDK's cloud
configuration.

**Scopes and exchange audiences**

```
https://graph.microsoft.com/.default
https://management.azure.com//.default     ← the double slash is correct
https://vault.azure.net/.default
api://AzureADTokenExchange                 ← audience on the assertion, not the final API token
api://AzureADTokenExchange/.default        ← SDK scope to obtain the managed identity assertion
```

**Well-known GUIDs**

```
00000003-0000-0000-c000-000000000000   Microsoft Graph
00000002-0000-0000-c000-000000000000   Azure AD Graph (retired)
797f4846-ba00-4fd7-ba43-dac1f8f63013   Azure Resource Manager (first-party client)
62e90394-69f5-4237-9190-012177145e10   Global Administrator role template
```

---

## AADSTS quick catalogue

Use the OAuth `error` or the SDK's typed exception for application behaviour. Numeric codes and descriptions are diagnostic evidence.

**Something does not exist where you looked**

| Code | Missing |
|---|---|
| `AADSTS700011` / `AADSTS700016` | Client not found in the requested directory. Verify the client ID, tenant and local provisioning. |
| `AADSTS500011` | The **resource** — bad scope, or ARM's second slash omitted. |
| `AADSTS500014` | The resource is disabled or unavailable in this tenant. |
| `AADSTS90002` | The **tenant** — wrong authority. |
| `AADSTS50020` | The **user in this directory** — you asked the wrong tenant, not "no such user". |
| `AADSTS50034` | The user, genuinely. |

**Credential problems**

| Code | Cause |
|---|---|
| `AADSTS7000215` | Invalid client secret — often the secret ID instead of the value. |
| `AADSTS7000222` | Client secret expired. |
| `AADSTS700027` | Client assertion signature invalid — certificate not registered on the app. |

**Consent and assignment**

| Code | Cause |
|---|---|
| `AADSTS65001` | No consent recorded. |
| `AADSTS65004` | User declined consent. |
| `AADSTS50105` | Assignment required, but the signed-in user has no qualifying assignment. |
| `AADSTS501051` | Assignment required, but the app-only client has no role assignment on the API. |
| `AADSTS9002326` | Cross-origin redemption by a confidential client. |

**Sign-in and Conditional Access**

| Code | Cause |
|---|---|
| `AADSTS50011` | Redirect URI mismatch (exact match, including case and trailing slash). |
| `AADSTS50053` / `50055` / `50057` / `50126` | Locked / password expired / disabled / bad credentials. |
| `AADSTS50058` | Silent sign-in failed — go interactive. |
| `AADSTS50076` | MFA required — retry interactively. |
| `AADSTS50079` | MFA required, no method registered — enrol first. |
| `AADSTS50158` | External security challenge not satisfied. |
| `AADSTS53000` / `53003` | Device not compliant / blocked by Conditional Access. |

---

## Command cheat sheet

**Identity of the current session**

```powershell
az account show --query "{tenant:tenantId, sub:name, user:user.name, type:user.type}"
az ad signed-in-user show --query "{upn:userPrincipalName, oid:id}"
```

**Tokens**

```powershell
az account get-access-token --scope "https://graph.microsoft.com/.default" --query tokenType -o tsv
az account get-access-token --resource-type ms-graph --query expires_on -o tsv   # POSIX UTC; prefer over expiresOn
```

**Resolve a GUID**

```powershell
az ad sp show   --id <guid> --query "{name:displayName, spId:id, appId:appId, type:servicePrincipalType}"
az ad app show  --id <guid> --query "{name:displayName, appObjectId:id, appId:appId, audience:signInAudience}"
az role definition list --query "[?name=='<guid>'].roleName"
```

**Applications and credentials**

```powershell
az ad app create --display-name "my-app" --sign-in-audience AzureADMyOrg
az ad sp create --id <appId>
az ad app credential list --id <appId> --query "[].{id:keyId,expires:endDateTime}"
az ad app federated-credential create --id <appId> --parameters "@fic.json"
az ad app show --id <appId> --query "api.requestedAccessTokenVersion"
```

**Permissions**

```powershell
# Delegated grants for a service principal
az rest --method get --url "https://graph.microsoft.com/v1.0/servicePrincipals/<spId>/oauth2PermissionGrants"
# Application permissions (app role assignments) held by a service principal
az rest --method get --url "https://graph.microsoft.com/v1.0/servicePrincipals/<spId>/appRoleAssignments"
```

**RBAC**

```powershell
az role assignment list --assignee <principalId> --all -o table
az role assignment create --assignee-object-id <principalId> --assignee-principal-type ServicePrincipal `
  --role Reader --scope /subscriptions/<sub>/resourceGroups/<rg>
```

**Managed identities**

```powershell
az identity create -g <rg> -n <name>
az identity show   -g <rg> -n <name> --query "{clientId:clientId, principalId:principalId, id:id}"
# In an isolated Azure CLI session on a host with this identity attached:
az login --identity --client-id <clientId> --output none
az group show --name <rg> --query location -o tsv
```

**Diagnostics**

```powershell
az rest --method get --url "https://graph.microsoft.com/v1.0/auditLogs/signIns?`$filter=appId eq '<appId>'&`$top=10"
(Invoke-RestMethod "https://login.microsoftonline.com/contoso.com/v2.0/.well-known/openid-configuration").issuer
```

---

## Flow selection, in one table

| Situation | Flow | Module |
|---|---|---|
| Web app, SPA, mobile, desktop with a user present | Authorization code + PKCE | 03 |
| Daemon, service, CI job — no user | Client credentials | 03 |
| API calling a downstream API as the user | On-behalf-of | 03 |
| Device with no browser or keyboard; CLI sign-in | Device code | 03 |
| Anything else | Reconsider — ROPC and implicit are not options | 03 |

| Credential situation | Use | Module |
|---|---|---|
| Code runs on Azure compute | Managed identity | 08 |
| Code runs elsewhere (GitHub Actions, AKS, another cloud) | Workload identity federation | 07 |
| Azure worker must act as a multi-tenant app without a stored key | Managed identity as a federated credential on the app | 11 |
| Existing application with a certificate and no federation support | Overlapping public keys and verified rollover | 07, 10 |
| Everything else | Certificate, then secret as a last resort | 07 |

---

## Validation checklist for a resource server

The eight steps from module 06, condensed to a form you can check a code review against.

1. Parse the expected token format and enforce the permitted algorithms.
2. Resolve the key from trusted metadata and verify the signature, handling rollover.
3. Validate `iss` against the expected issuer, including the tenant binding in a multi-tenant API.
4. Validate `aud` against the API's own audience.
5. Validate `nbf` and `exp` with a small clock skew.
6. Establish the caller type using the API's declared claim contract.
7. Require the exact role or delegated scope and apply the application's entitlement rules.
8. Check that the tenant is enabled for the requested operation.

Configure the library for steps 1–5. Define the rules for steps 6–8 and enforce all of them before touching customer data.

---

## Glossary

**ABAC** — attribute-based access control; a condition attached to an Azure role assignment (module 09).
**Admin consent** — an administrator approving delegated access for users or application permissions for the client itself (module 05).
**Application object** — the blueprint; one per application, in its home tenant (module 02).
**Audience (`aud`)** — the resource a token is for; validating it is the confused-deputy defence.
**Authority** — the `https://login.microsoftonline.com/{tenant}` prefix naming the issuing directory.
**CAE** — continuous access evaluation; near-real-time revocation with long-lived sessions (module 12).
**Claims challenge** — a 401 telling a client which extra claims to obtain (module 12).
**Client assertion** — a signed JWT used instead of a secret; the wire form of certificate and
federated credentials (module 07).
**Confidential client** — a client that can keep a secret; may use client credentials (module 03).
**Confused deputy** — a privileged service tricked into acting for an attacker (module 13).
**Deny assignment** — an explicit denial in Azure RBAC, created by the platform, not by customers.
**FIC** — federated identity credential; trust in an external issuer's token instead of a secret
(module 07).
**IMDS** — the link-local Instance Metadata Service that issues managed-identity tokens (module 08).
**Microsoft.Identity.Web** — .NET integration for authentication and authorization in web apps and APIs (module 06).
**OBO** — on-behalf-of, obtaining a new downstream token in a user's delegated context (module 03).
**PKCE** — proof key for code exchange; binds an authorization code to the client that requested it.
**Public client** — a client that cannot keep a secret (SPA, mobile, desktop, CLI).
**Refresh token** — a long-lived artifact exchanged for new access tokens; never sent to a resource.
**Rollover** — moving signers to a new key while temporarily accepting both old and new public credentials (module 07).
**Service principal** — the local instance of an application in a tenant (module 02).
**`.default`** — identifies the API without naming individual permissions. With client credentials the token includes the client's assigned roles on that API (module 05).
**Workload identity federation** — using a trusted workload assertion instead of a stored application secret or signing key (modules 07 and 11).

---

## The running scenario's identifiers

Here is the Parcel Desk inventory after Green signs up. These are synthetic values, not lab configuration.
Substitute the IDs of resources you created when running commands. The well-known identifiers earlier in this chapter are separate.

| Object or property | Illustrative value |
|---|---|
| Blue, the publisher tenant | `11111111-1111-4111-8111-111111111111` |
| Green, the customer tenant | `22222222-2222-4222-8222-222222222222` |
| `parcel-inventory`, outbound application's client ID | `33333333-3333-4333-8333-333333333333` |
| `parcel-inventory`, application object in Blue | `44444444-4444-4444-8444-444444444444` |
| `parcel-inventory`, service principal in Blue | `55555555-5555-4555-8555-555555555555` |
| `parcel-inventory`, service principal in Green | `66666666-6666-4666-8666-666666666666` |
| `parcel-ops`, API client ID and expected v2 audience | `77777777-7777-4777-8777-777777777777` |
| `parcel-portal`, interactive client ID | `88888888-8888-4888-8888-888888888888` |
| `parcel-scheduler`, unattended client ID | `99999999-9999-4999-8999-999999999999` |
| `parcel-reader`, local managed identity | Client `aaaaaaaa-…`, principal `dddddddd-…` |
| `parcel-exchange`, dedicated federation identity | Its principal ID is the subject of the outbound application's federated credential. |

Four GUIDs, one application (module 02): the client ID identifies the application to Entra, the
application object ID addresses the blueprint in Graph, the service principal object ID is what RBAC
and Graph permission grants take, and the tenant ID names the directory. Confusing the first two with
the third is the most common single mistake in this entire book.

---

## Authoritative links worth bookmarking

**Protocol and platform**
- Microsoft identity platform documentation — <https://learn.microsoft.com/entra/identity-platform/>
- Access token claims reference — <https://learn.microsoft.com/entra/identity-platform/access-token-claims-reference>
- ID token claims reference — <https://learn.microsoft.com/entra/identity-platform/id-token-claims-reference>
- Authentication flows — <https://learn.microsoft.com/entra/identity-platform/authentication-flows-app-scenarios>
- Error codes — <https://learn.microsoft.com/entra/identity-platform/reference-error-codes>

**Credentials and identities**
- Workload identity federation — <https://learn.microsoft.com/entra/workload-id/workload-identity-federation>
- Managed identities overview — <https://learn.microsoft.com/entra/identity/managed-identities-azure-resources/overview>
- Managed identities FAQ — <https://learn.microsoft.com/entra/identity/managed-identities-azure-resources/managed-identities-faq>
- Application management policies — <https://learn.microsoft.com/graph/api/resources/applicationauthenticationmethodpolicy>

**Authorization**
- Azure RBAC — <https://learn.microsoft.com/azure/role-based-access-control/overview>
- ABAC conditions — <https://learn.microsoft.com/azure/role-based-access-control/conditions-format>
- Permissions and consent — <https://learn.microsoft.com/entra/identity-platform/permissions-consent-overview>

**Code**
- Azure Identity for .NET — <https://learn.microsoft.com/dotnet/api/overview/azure/identity-readme>
- Azure Identity best practices — <https://learn.microsoft.com/dotnet/azure/sdk/authentication/best-practices>
- MSAL.NET — <https://learn.microsoft.com/entra/msal/dotnet/>

**Operations and security**
- Conditional Access — <https://learn.microsoft.com/entra/identity/conditional-access/overview>
- Continuous access evaluation — <https://learn.microsoft.com/entra/identity/conditional-access/concept-continuous-access-evaluation>
- Sign-in logs — <https://learn.microsoft.com/entra/identity/monitoring-health/concept-sign-ins>
- Claims challenges — <https://learn.microsoft.com/entra/identity-platform/claims-challenge>

**Worked examples and related reading**

- [Parcel Desk capstone](exercises/EXERCISE-COMPANION.md#capstone--design-build-and-review-a-secretless-service-identity-)
- [Worked design](exercises/ANSWER-BOOK.md#capstone--worked-design)
- [Azure Architecture Essentials: Entra ID, managed identities and Key Vault](https://github.com/dpokluda/learning/blob/main/azure-essentials/04-entra-id-managed-identities-and-key-vault.md)
