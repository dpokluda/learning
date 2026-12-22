# 14 — Diagnostics: Decoding, Tracing and Error Codes

> *Prereq: everything so far. This is the module you will come back to when something is broken at
> four in the afternoon and the error message is a GUID.*

---

## The four questions

Almost every identity investigation reduces to one of four questions, and each has a mechanical answer.
Learning the four turns "identity is a black box" into a routine.

1. **What is this GUID?** — an appId, an object ID, a tenant ID, a role definition ID; they all look
   alike and mean completely different things.
2. **What is in this token?** — who issued it, for whom, with what permissions, and when.
3. **Why did the token request fail?** — the `AADSTS` code and what it actually indicates.
4. **What happened, from the service's point of view?** — sign-in logs, audit logs, correlation IDs.

Start with the component that refused the operation. If Entra never issued a token, there is no audience claim to inspect.
If ARM returned a 403, start with the principal, operation and scope it reported. Use the questions below as needed.

---

## Question 1: what is this GUID?

Try the cheap lookups first. `az ad sp show --id <guid>` accepts either a service principal's object ID
or an application's client ID, which makes it the single most useful probe:

```powershell
$clientId = Read-Host "Lab application (client) ID"
az ad sp show --id $clientId `
  --query "{name:displayName, spObjectId:id, appId:appId, type:servicePrincipalType, owner:appOwnerOrganizationId}"
```

Read the result carefully. If `id` differs from the GUID you passed, you gave it the **client ID** and
it resolved the service principal — good to know, because RBAC wanted `id`. `servicePrincipalType`
tells you whether this is an `Application` or a `ManagedIdentity` (module 02). And
`appOwnerOrganizationId` different from your tenant means it is a foreign or first-party application
with a local service principal, which immediately explains why `az ad app show` will fail on it.

If that returns nothing, try `az ad app show --id <guid>` (an application object with no service
principal — the `AADSTS700011` situation), then `az ad user show`, then `az ad group show`. If all four
fail and the GUID appeared in a role assignment, it is probably a **role definition ID**, resolvable
with `az role definition list --query "[?name=='<guid>']"`.

The efficient version for many GUIDs at once is Graph's batch resolver.
Use directory **object** IDs, not application client IDs. In the lab, set `$appObjectId` and `$spObjectId` to the values from module 02:

```powershell
az rest --method post `
  --url "https://graph.microsoft.com/v1.0/directoryObjects/getByIds" `
  --body (@{ ids = @($appObjectId, $spObjectId); types = @("servicePrincipal","application","user","group") } | ConvertTo-Json -Compress)
```

It accepts up to 1,000 IDs, returns each with its `@odata.type`, and needs `Directory.Read.All`.[^getbyids] This
is the right tool when you are auditing a role assignment list full of unresolved principals.

Two well-known GUIDs to recognise on sight, because they appear constantly and looking them up every
time is a waste of a minute: **`00000003-0000-0000-c000-000000000000`** is Microsoft Graph, and
**`00000002-0000-0000-c000-000000000000`** is the retired Azure AD Graph. Seeing the second one in a
current design is itself a finding.

---

## Question 2: what is in this token?

First establish which service was supposed to receive the token.
If you own the API, inspect the **validated** claims in a private lab debugger or use a synthetic payload.
For a downstream API such as Graph, use the target resource, requested scope, SDK response metadata and the service's error response.
Your client cannot depend on the format of another service's token.[^jwtms]

For `parcel-ops`, start with the audience, issuer, tenant and lifetime.
If validation passed, identify the calling application (`azp` or `appid`) and subject (`oid` in that tenant).
Check whether this is the operator or scheduler path and compare the delegated scope or assigned role with the operation.
Do not infer a daemon from `roles` alone. Do not look in the token for an Azure Reader assignment.

For local practice, use the `Decode-Jwt` function from chapter 4 on a disposable test token for **your own** API.
The following assumes `$labToken` is already in memory. Decoding does not establish authenticity.

```powershell
Decode-Jwt $labToken | Select-Object aud, iss, tid, oid, azp, appid, idtyp, scp, roles, iat, exp
```

Keep bearer tokens out of logs, chat, bug reports and web decoders.
If the operation failed before Entra issued a token, skip this step entirely.

---

## Question 3: why did the token request fail?

Every Entra error response has the same structure, and knowing which fields to trust is most of the
skill:

```json
{
  "error": "invalid_client",
  "error_description": "AADSTS7000215: Invalid client secret provided. Ensure the secret being sent in the request is the client secret value, not the client secret ID... Trace ID: 3f8a... Correlation ID: 9b2c... Timestamp: 2026-08-14 09:12:33Z",
  "error_codes": [ 7000215 ],
  "timestamp": "2026-08-14 09:12:33Z",
  "trace_id": "3f8a...",
  "correlation_id": "9b2c...",
  "error_uri": "https://login.microsoftonline.com/error?code=7000215"
}
```

**Branch on the OAuth `error` field or the library's typed result.**
Use `error_codes` and `error_description` to diagnose this particular failure, not as a stable programming contract.[^errors]
For example, the application can report a client authentication failure without having to recognise every possible credential error.

**Keep `correlation_id` and `trace_id`.** These are what Microsoft support correlates against
server-side logs, and they are also how you find the corresponding row in your own sign-in logs. A
service that logs "authentication failed" without them has thrown away the only thing that makes the
failure investigable.

And `https://login.microsoftonline.com/error?code=7000215` renders the current official explanation of
any code — useful for the ones not in the catalogue below.

### The catalogue

Look up the code from your diagnostic record. Use it to choose the next check, not to infer a single cause.

**Wrong credential or client configuration**

| Code | Meaning |
|---|---|
| `AADSTS7000215` | Invalid client secret — frequently the secret **ID** was sent instead of the **value**. |
| `AADSTS7000222` | The client secret has **expired**. |
| `AADSTS700027` | Client assertion signature validation failed. Check the selected signing key, target application and registered public certificate (module 07). |
| `AADSTS700016` / `AADSTS700011` | Check the client ID, authority and whether the app is provisioned in that directory (modules 02 and 11). |
| `AADSTS500011` | Resource principal not found in the tenant — usually a wrong or misspelled scope, or ARM's missing second slash. |
| `AADSTS500014` | The resource is disabled or does not exist in this tenant version. |
| `AADSTS90002` | Tenant not found — the authority GUID or domain is wrong. |
| `AADSTS500021` | Access to the tenant denied by cross-tenant access settings. |

**Consent and permission**

| Code | Meaning |
|---|---|
| `AADSTS65001` | The user or administrator has not consented (module 05). |
| `AADSTS65004` | The user explicitly declined consent. |
| `AADSTS50105` | The application requires assignment and the signed-in user has no qualifying assignment (module 09). |
| `AADSTS501051` | The API requires assignment and the calling application has no app role assignment on it (module 09). |
| `AADSTS9002326` | Cross-origin token redemption by a confidential client — a SPA client type using a flow it may not. |

**User and sign-in**

| Code | Meaning |
|---|---|
| `AADSTS50011` | Redirect URI mismatch — it must match exactly, including trailing slash and case. |
| `AADSTS50020` | User from another identity provider does not exist in this tenant — you asked the **wrong directory** (module 11). |
| `AADSTS50034` | The user account does not exist in the directory. |
| `AADSTS50053` | Account locked, or sign-in blocked by risk. |
| `AADSTS50055` | Password expired. |
| `AADSTS50057` | User account disabled. |
| `AADSTS50058` | Silent sign-in failed — no session; fall back to interactive. |
| `AADSTS50126` | Invalid username or password. |

**Conditional Access** — `AADSTS50076`, `50079`, `50158`, `53000`, `53003`, covered in module 12.

If an identifier is missing, establish which directory you searched before creating anything.
A correct client ID sent to the wrong authority can look like an application that was never installed.

---

## Question 4: what happened server-side?

When the client-side story is ambiguous, the tenant's logs are authoritative.

**Sign-in logs** record every authentication, including the ones with no human involved. The API is
worth knowing because the portal filters are limited:

```powershell
az rest --method get `
  --url "https://graph.microsoft.com/v1.0/auditLogs/signIns?`$filter=appId eq '$clientId'&`$top=10" `
  --query "value[].{when:createdDateTime, app:appDisplayName, resource:resourceDisplayName, status:status.errorCode, ip:ipAddress, corr:correlationId}"
```

Note the backtick-escaped `$filter` and `$top` — PowerShell would otherwise treat them as variables.
Results page at 1,000 objects, `status.errorCode` of `0` means success, and any other value is the same
`AADSTS` number you would have seen client-side. Reading the API **requires an Entra ID P1 or P2
licence**, and only a documented subset of fields is filterable — `createdDateTime`, `appId`,
`userId`, `userPrincipalName`, `status/errorCode`, `ipAddress` among them — so build filters from those
and post-process the rest.[^signinlogs]

In the portal choose **Service principal sign-ins** for the scheduler or **Managed identity sign-ins** for the Azure worker.
The default interactive user view will not answer either question.
Match the timestamp, application, resource and correlation ID. A successful sign-in does not establish that the API allowed the operation.

**Audit logs** answer the change questions — who added that credential, who granted that application
permission, when did the app's `signInAudience` change. Alerting on a small number of these was module
13's recommendation.

One useful piece of metadata sits in the beta API rather than v1.0: `servicePrincipalSignInActivities`
gives last-sign-in timestamps per service principal, which is the fastest way to find the phantom
principals from module 13. Being beta-only, it should not appear in production automation.

---

## Two more tricks worth having

**Find a tenant ID from a domain name**, without credentials, by reading the public discovery document:

```powershell
(Invoke-RestMethod "https://login.microsoftonline.com/contoso.com/v2.0/.well-known/openid-configuration").issuer
```

The issuer contains the tenant GUID. This works for any tenant, which is occasionally a privacy
surprise and routinely useful when someone gives you a domain and you need a GUID.

**See what your CLI session actually is.** Half of "it works for me" is a different account than you
think:

```powershell
az account show --query "{tenant:tenantId, sub:name, user:user.name, type:user.type}"
az ad signed-in-user show --query "{upn:userPrincipalName, oid:id}"
```

`user.type` distinguishes `user` from `servicePrincipal`, which answers module 10's local-versus-
production trap directly.

---

## Trace one failed refresh

At 02:00 the scheduler reports a 403. At 02:05 the operator refreshes site 17 successfully.
The operator's success tells you that one path worked. It does not identify the failing call.

Start with the failed job's operation ID. Parcel Desk logged that `parcel-ops` accepted the scheduler and queued the refresh.
The worker then received `AuthorizationFailed` from ARM for a resource group read. Which role should you examine?

The scheduler passed the inbound checks. Follow the worker's call instead.
Compare the principal ID reported by ARM with the worker's configured identity and compare the **full** failing scope with the Reader assignment.
Suppose the assignment names `rg-site-17` in the test subscription but the request targets a group with the same name in production.
Waiting for propagation, rotating a certificate and granting the scheduler a second app role would all leave that mismatch intact.

Check the intended subscription against the deployment record before changing access.
If the job targeted the wrong group, correct the target. If the target is correct, have the scope owner review the missing grant.
Verify the same operation under the same workload identity, not under your account.

---

## Things that will bite you

**Parsing `error_description`.** It is prose and it changes.

**Discarding the correlation ID.** It is the only thing that makes a failure traceable.

**Assuming a Graph token is decodable.** Its format is Graph's business.

**Base64 decoding without re-padding.** You will conclude the token is malformed when it is fine.

**Pasting production tokens into web decoders.** Decode locally.

**Looking only at interactive user sign-ins.** Your service principals sign in too, and that is
probably where the failure is.

**Using the beta Graph endpoint in automation.** `servicePrincipalSignInActivities` is useful and not
stable.

**Forgetting the P1/P2 licence requirement** before designing a diagnostic tool around the sign-in log
API.

---

## Before you move on

Write a diagnosis that another engineer can verify: the component that refused the call, the principal, the resource and the evidence.
Name the smallest change that addresses that evidence and how you would confirm it.
If you cannot distinguish two explanations, identify the next observation that would separate them.

Keep [module 15](15-reference.md) open for identifiers, commands and error codes. They are lookup material, not a memory test.

---

### Sources

[^errors]: **Microsoft Entra authentication and authorization error codes** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/reference-error-codes> — the error response shape
(`error`, `error_description`, `error_codes`, `trace_id`, `correlation_id`, `error_uri`), the explicit
guidance not to parse `error_description`, the `login.microsoftonline.com/error?code=` lookup, and the
individual `AADSTS` codes catalogued above.

[^signinlogs]: **Sign-in logs and the Microsoft Graph reporting API** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity/monitoring-health/concept-sign-ins> and
<https://learn.microsoft.com/graph/api/signin-list> — the sign-in categories, the P1/P2 licensing
requirement, the 1,000-object page size, and the list of filterable properties.

[^getbyids]: **`directoryObjects: getByIds`** (Microsoft Graph reference):
<https://learn.microsoft.com/graph/api/directoryobject-getbyids> — batch resolution of up to 1,000
object IDs with an optional `types` filter, and the `Directory.Read.All` permission requirement.

[^jwtms]: **Security tokens** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/security-tokens> — access tokens are intended for the receiving resource.
Do not make a client depend on the token format of a downstream service.
