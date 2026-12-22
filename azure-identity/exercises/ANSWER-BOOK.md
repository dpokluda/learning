# Answer Book — Azure Identity

Worked answers for every questionnaire and every lab in
[`EXERCISE-COMPANION.md`](EXERCISE-COMPANION.md). Do the work first; comparing your answer against
these is where the learning happens, and reading them cold is where it doesn't.

Compare your reasoning with the worked example. For a different design, explain which assumption changed and how you would verify it.

---

# Chapter 1 — Entra as a directory and as a token issuer

## Part A

**1.** Entra is a **directory** — a store of users, groups, applications and service principals, queried
and mutated through Microsoft Graph — and it is a **security token service**, an OAuth 2.0 / OpenID
Connect issuer that authenticates principals and mints tokens. Creating a user is a directory
operation; requesting a token at `/oauth2/v2.0/token` is an issuer operation. The two share a tenant and
almost nothing else, which is why Graph permissions and token audiences are separate concepts. *(01)*

**2.** The tenant segment selects **the directory that will issue the token and whose objects will be
consulted** for authentication and consent. It says nothing about where the application is registered:
a multi-tenant app registered in tenant A is perfectly happy being authenticated by tenant B's
authority, using B's service principal for A's application. Authority ≠ home tenant. *(01)*

**3.** A **tenant GUID or verified domain** targets exactly that directory. **`organizations`** means
"any work or school tenant, discovered from the user's sign-in." **`common`** means organizations *and*
personal Microsoft accounts. **`consumers`** means personal accounts only. Using `common` is a mistake
whenever you need a deterministic issuer — most importantly for a resource server, because `common`
tokens can come from any tenant and you must then validate `tid` yourself. Using `common` for a
single-tenant app also produces confusing `AADSTS50020` failures. *(01)*

**4.** Genuinely different: the **claim set and default claim names** (v2.0 uses `azp`/`azpacr`, v1.0
uses `appid`/`appidacr`; v2.0 emits `preferred_username` rather than `unique_name`), and the **scope
parameter format** (v2.0 uses full URI scopes such as `https://graph.microsoft.com/.default`, v1.0 uses
a `resource` parameter). What people believe differs but does not: the **version of access token you
receive**. That is governed by the resource's `requestedAccessTokenVersion`, not by the endpoint you
called. *(01, 04)*

**5.** The **login host**, the **Graph host** and the **ARM host** all change together. Do not hard-code
any of them. At runtime, read them from `az cloud show --query endpoints`, from the SDK's cloud
configuration (`AzureAuthorityHosts` and the client options' `Audience`/`Environment`), or from the
tenant's discovery document. Also do not hard-code the ARM scope string — derive it. *(01, 15)*

**6.** Start with the recipient. The scheduler asks `parcel-ops` to start a refresh.
The application role is defined on that API and assigned to the scheduler's service principal in the directory.
Inspect the app role assignment in Graph and the API's own caller checks.
The worker, on the other hand, asks ARM to read a resource group. Inspect the Azure role assignment for its principal at that scope.
Both assignments connect a principal to a permission, but only the second has an Azure resource scope. *(01, 09)*

## Part B — worked

```powershell
$tenant = az account show --query tenantId -o tsv
$v2 = Invoke-RestMethod "https://login.microsoftonline.com/$tenant/v2.0/.well-known/openid-configuration"
$v1 = Invoke-RestMethod "https://login.microsoftonline.com/$tenant/.well-known/openid-configuration"
[pscustomobject]@{ v1_issuer=$v1.issuer; v2_issuer=$v2.issuer }
```

The two issuers differ, and this is the single most important output of the lab:

```
v1_issuer : https://sts.windows.net/72f988bf-86f1-41af-91ab-2d7cd011db47/
v2_issuer : https://login.microsoftonline.com/72f988bf-86f1-41af-91ab-2d7cd011db47/v2.0
```

A resource server that hard-codes one of these and receives the other rejects every token. Note the
trailing slash on the v1 form — it is part of the string and its absence is a real bug.

The `common` issuer is the template:

```
https://login.microsoftonline.com/{tenantid}/v2.0
```

Literally containing `{tenantid}`. This is what module 11 tells you to substitute `tid` into. A resource
that string-compares against this value directly will never match anything.

The JWKS returns several keys — typically five or six — each with a distinct `kid`, `kty: RSA`, and an
`x5t` thumbprint. Multiple keys exist simultaneously because Entra rolls signing keys continuously; a
resource that caches one key and never refreshes will break at the next rollover.

`microsoft.com` resolves to `72f988bf-86f1-41af-91ab-2d7cd011db47` with no credentials at all. Tenant
IDs are public information by design — discovery must work before authentication, so it cannot require
authentication. This is also how module 14's "find a tenant from a domain" trick works, and it is
occasionally a surprise to people who assumed a tenant ID was a secret. It is not; treat it as public.

---

# Chapter 2 — The object model

## Part A

**1.** The application object is the **class** and the service principal is the **instance**: one
blueprint in the home tenant, one local object per tenant that uses it, each with its own identity,
grants and role assignments. *(02)*

**2.** Four GUIDs: the **tenant ID** (which directory), the **client ID / `appId`** (identifies the
application globally, used in token requests and in `appid`/`azp` claims), the **application object
ID** (the Graph handle for the blueprint — `/applications/{id}`), and the **service principal object
ID** (the Graph handle for the local instance — `/servicePrincipals/{id}`). **The service principal
object ID goes in a role assignment.** *(02)*

**3.** `AADSTS700011` — "application not found in the directory" in the service-principal sense; the
blueprint exists but nothing instantiates it locally. The fix is `az ad sp create --id <appId>`. *(02,
14)*

**4.** It tells you the application object lives in **another tenant** — either a third party's or
Microsoft's own first-party tenant — and only its service principal is local to you. The confirming
property is `appOwnerOrganizationId` on the service principal: if it is not your tenant ID, you will
never be able to read the application object. *(02)*

**5.** `ManagedIdentity`. It implies there is **no application object at all**, so there is nothing to
configure: no credentials to add, no `signInAudience` to change, no `requiredResourceAccess` to declare,
no consent screen. Graph permissions must be assigned directly to the service principal as app role
assignments. *(02, 08)*

**6.** It commits you to being a **public API surface**: any tenant in the world can provision a service
principal for your app and start requesting tokens. Concretely you now own multi-tenant issuer
validation, a tenant allow-list, a consent story that a stranger's administrator will review, an
identifier URI that must be globally unique and verified, and the operational reality that your single
credential rotation affects every customer at once. *(02, 11)*

## Part B — worked

Step 1 gives two distinct GUIDs:

```
appId : 33333333-...   ← client ID
id    : 44444444-...   ← application OBJECT id
```

Step 2 fails:

```
Resource '33333333-...' does not exist or one of its queried reference-property objects are not present.
```

That is the Graph-level version of `AADSTS700011`. Nothing is wrong; you simply have not created the
instance.

Step 3 succeeds and yields a **third** GUID — the service principal's `id` — plus
`servicePrincipalType: Application` and `appOwnerOrganizationId` equal to your tenant.

The completed table:

| GUID | What it identifies | Used by |
|---|---|---|
| Tenant ID | The directory | Authority URLs, `tid` claim |
| Client ID (`appId`) | The application, globally | Token requests, `appid`/`azp` claims, `az ad app/sp show --id` |
| Application object ID | The blueprint in Graph | `/applications/{id}` — credentials, permissions, audience |
| Service principal object ID | The local instance in Graph | **Role assignments**, `/servicePrincipals/{id}` — grants, `oid` claim |

Step 5: the assignment using `$app.appId` **fails**, typically with

```
Cannot find principal in the directory with id 33333333-...
```

because `--assignee-object-id` means exactly that — an object ID — and the client ID is not one. The
assignment using `$sp.id` succeeds. This is the most common single mistake in Azure identity and you
have now made it deliberately, which is the point.

Step 6: `az ad sp show` on Microsoft Graph's well-known ID returns a service principal named "Microsoft
Graph" with `appOwnerOrganizationId` of `f8cdef31-a31e-4b4a-93e4-5f571e91255a` — the Microsoft
first-party services tenant. `az ad app show` on the same GUID fails, because that application object
lives in Microsoft's tenant, not yours. Recognising that pattern — SP present, app absent, foreign
owner org — instantly identifies a first-party or third-party application.

---

# Chapter 3 — OAuth 2.0 and OpenID Connect

## Part A

**1.** *Is there a user, and is this call on their behalf?* No user → **client credentials**. User
present, and this is the app the user signed into → **authorization code + PKCE**. User present, but
you are a middle tier that already holds their token and must call further → **on-behalf-of**. *(03)*

**2.** PKCE stops **authorization code interception**: an attacker who steals the code from a redirect
cannot redeem it without the `code_verifier` that only the original client holds. It is recommended
even for confidential clients because defence in depth is cheap here and because it protects against
code injection in the redirect, which a client secret does not. *(03)*

**3.** Client credentials has no user, so there is nobody to consent to an incremental scope; the only
sensible request is "everything already statically configured for this resource," which is what
`.default` means. Sending a specific scope such as `https://graph.microsoft.com/User.Read` fails —
typically `AADSTS1002012` / an `invalid_scope`-family error telling you that only `.default` is
supported for this grant. *(03, 05)*

**4.** A refresh token exists to obtain new access tokens *without re-involving the user*. Client
credentials has no user to re-involve — the client can simply present its credential again at any time
and get a fresh token. A refresh token would be a strictly weaker duplicate of the credential it already
holds, and a second thing to steal. *(03, 04)*

**5.** The incoming user token must have the **middle tier as its audience** (you cannot do OBO with a
token issued for someone else), and the **user must have consented** — or an admin consented on their
behalf — to the middle tier calling the downstream resource. Additionally the middle tier must be a
confidential client with a credential, and the incoming token must not itself be an app-only token.
*(03)*

**6.** The user authenticates in a **different context** from the device that will receive the token,
so a phisher can display a legitimate device code and have a victim authorize the *attacker's* session.
Mitigations: restrict device code flow via Conditional Access to where it is genuinely needed, keep the
code lifetime short (Entra does), and educate users that a code they did not generate should never be
entered. *(03, 12)*

## Part B — worked

**Client credentials.** The successful response has exactly:

```
token_type      Bearer
expires_in      3599
ext_expires_in  3599
access_token    eyJ0eXAiOiJKV1Qi...
```

`refresh_token` is **absent**, and `id_token` is absent too — there is no user to describe. That is the
observation to keep.

Breaking it with a specific scope produces:

```json
{"error":"invalid_scope","error_description":"AADSTS1002012: The provided value for scope https://graph.microsoft.com/User.Read is not valid. Client credential flows must have a scope value with /.default suffixed to the resource identifier...","error_codes":[1002012]}
```

Note how explicit that message is — it names the rule. Corrupting the secret produces:

```json
{"error":"invalid_client","error_description":"AADSTS7000215: Invalid client secret provided...",
 "error_codes":[7000215]}
```

`AADSTS7000215` is the code from module 07. If instead you had used the secret's **ID** rather than its
value — a genuinely common mistake because the portal shows both — you would get the same code, which
is why the error text explicitly mentions it.

**Device code.** The device code response contains `user_code`, `device_code`, `verification_uri`,
`expires_in` (typically 900), `interval` (5), and a human `message`. Polling before completing the
browser step returns:

```json
{"error":"authorization_pending","error_description":"AADSTS70016: OAuth 2.0 device flow error. Authorization is pending...","error_codes":[70016]}
```

That is not a failure — it is the protocol telling you to keep polling at `interval` seconds. After
completing sign-in the response includes `access_token`, **`refresh_token`**, **`id_token`**, `scope`
and `expires_in`.

Side by side, the difference is the entire flow taxonomy: client credentials returns one artifact and
no user; device code returns three artifacts because there is a user whose session must be describable
(`id_token`) and renewable (`refresh_token`).

---

# Chapter 4 — Tokens and claims

## Part A

**1.** The **access token** is consumed by the *resource*; the client must treat it as opaque and must
never authorize on it locally. The **ID token** is consumed by the *client* to learn who signed in; it
must never be sent to an API as a bearer token. The **refresh token** is consumed by the *token
endpoint* only; it must never be sent to a resource and never be logged. *(04)*

**2.** `idtyp` with value `app`. The server must not look for `scp` (there will be none), must
authorize on `roles` instead, and must not assume any user context — no "current user," no per-user
data scoping. *(04, 06)*

**3.** The **access token's** version is determined by the *resource application's*
`api.requestedAccessTokenVersion` — the resource decides what shape of token it wants to receive. The
**ID token's** version is determined by the endpoint the *client* called: v1.0 endpoint → v1.0 ID token,
v2.0 endpoint → v2.0 ID token. This is why calling the v2.0 endpoint can still hand you a v1.0 access
token, which surprises nearly everyone once. *(04)*

**4.** `sub` is **pairwise** — the same user gets a different `sub` for each application, precisely so
that two applications cannot correlate their users. `oid` is the same object ID everywhere within a
tenant. Store **`oid` together with `tid`** if you need to identify the account; store `sub` if you
deliberately want per-application pseudonymity and no cross-app correlation. Note that for a guest,
`oid` differs per tenant, which is exactly why the pair is the key. *(04, 11)*

**5.** In order: **`aud`** (is this token even for me?), **`iss`/`tid`** (right directory?), then
**`scp`/`roles`** (does it carry the permission the operation requires?). Checking in that order fails
fast on the most common cause. *(04, 14)*

**6.** `kid` identifies **which signing key** in the issuer's JWKS signed this token. On an unrecognised
`kid` the resource must **refetch the JWKS** (subject to rate limiting) rather than rejecting outright,
because key rollover is continuous and a stale cache is the ordinary cause. Reject only if the key is
still absent after a refresh. *(04, 06)*

## Part B — worked

A representative comparison:

```
Resource : ARM
aud      : https://management.azure.com
iss      : https://sts.windows.net/72f988bf-.../
ver      : 1.0
appid    : 04b07795-8ddb-461a-bbee-02f9e1bf7b46      ← the Azure CLI
scp      : user_impersonation

Resource : KeyVault
aud      : https://vault.azure.net
ver      : 1.0
scp      : user_impersonation

Resource : Storage
aud      : https://storage.azure.com
ver      : 1.0
scp      : user_impersonation
```

Three observations worth extracting.

**All three are `ver: 1.0`** even though you asked with a v2.0-style `.default` scope. That is the
version rule in action: ARM, Key Vault and Storage all set `requestedAccessTokenVersion` to 1, so they
receive v1.0 tokens regardless of which endpoint the client used. If you concluded "the CLI must be
using the v1 endpoint," you have just learned why the rule matters.

**`appid` is identical across all of them** — `04b07795-8ddb-461a-bbee-02f9e1bf7b46`, the Azure CLI's
first-party client. The *resource* changes; the *client* does not. That is the distinction between
`aud` and `appid` made visible.

**The Graph token may not decode cleanly.** Microsoft Graph issues access tokens in a proprietary format
that only Graph parses. If your decode produced garbage or an error, that is correct behaviour, not a
bug — and it is the reason you should never build logic on parsing a Graph token in your client.

Step 4's header:

```json
{ "typ": "JWT", "alg": "RS256", "x5t": "kWbkaa6qs...", "kid": "kWbkaa6qs..." }
```

`kid` matches one of the keys you listed in chapter 1. If it does not, your JWKS is cached from a
different tenant or is stale.

Step 5's lifetime is typically between 60 and 90 minutes and is *not* a round number — Entra randomises
it to avoid synchronised refresh storms. Any code that assumes exactly 3600 seconds is wrong.

---

# Chapter 5 — Permissions, scopes and consent

## Part A

**1.** A delegated call needs both permission for the client to act on the user's behalf and permission for that user to perform the operation.
The portal's scope cannot give the operator access to another site. The operator's site assignment cannot give the portal a missing scope.
The scheduler acts as itself, so there is no user whose rights limit the call. The API still applies its own rules. *(05)*

**2.** A delegated grant in `oauth2PermissionGrants` identifies the client and resource service principals and covers one user or all users.
For an application permission, read `appRoleAssignments` on the **client** service principal.
The same assignment appears under `appRoleAssignedTo` on the **resource** service principal. *(05)*

**3.** No. In the same tenant both credentials authenticate the same client.
With client credentials, `{resource}/.default` returns all its assigned roles for that resource.
Give each job its own identity and access only to that identity.
Assign `Inventory.Refresh.All` to the scheduler and `Inventory.Export.All` to the reporting job. *(05)*

**4.** `Inventory.Refresh` lets the portal request a refresh on behalf of the signed-in user.
`Inventory.Operator` is the user's role in `parcel-ops`, not an application permission granted to the portal.
Neither identifies a site. Parcel Desk must check the user's assignment to site 17 in the correct tenant. *(05)*

**5.** Rotation leaves the assignment in place. To withdraw the permission, remove the scheduler's app role assignment on `parcel-ops`.
After the change propagates, new tokens will no longer carry that role.
Existing tokens are not rewritten and may remain usable until they expire. *(05, 13)*

**6.** Declare **both** delegated scopes (for the user-facing app) and **app roles** (for the daemon) on
your API. Your authorization code must establish the caller type, require positive evidence for app-only access, and check
`roles` for app-only callers and `scp` plus the user's own rights for delegated callers. Code that only
checks `scp` silently denies every daemon. *(05, 06, 09)*

## Part B — Watch a Parcel Desk permission become a claim

These are illustrative results, not live tenant data. Suppose you recorded the following values:

| Object | Identifier |
|---|---|
| `parcel-ops` application (client) ID | `77777777-7777-4777-8777-777777777777` |
| `parcel-ops` service principal object ID | `aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa` |
| `parcel-scheduler` service principal object ID | `bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb` |
| `Inventory.Refresh.All` role ID on `parcel-ops` | `cccccccc-cccc-4ccc-8ccc-cccccccccccc` |

### Three requests, one credential

Here are the relevant claims, with the GUIDs shortened for readability.
This example uses a v1.0 access token with the API's identifier URI as its audience.
A v2.0 token would use the API's application ID, `77777777-…`, instead. Neither uses the API's service principal object ID.

| When Entra issued the token | `aud` | `oid` | `roles` | `scp` |
|---|---|---|---|---|
| Step 3: API role defined | `api://77777777-…` | `bbbbbbbb-…` | Absent | Absent |
| Step 4: client permission requested | `api://77777777-…` | `bbbbbbbb-…` | Absent | Absent |
| Step 6: administrator granted consent | `api://77777777-…` | `bbbbbbbb-…` | `["Inventory.Refresh.All"]` | Absent |

**Step 3.** The API's `appRoles` contains the definition. The scheduler has no assignment.
With assignment not required, Entra can issue a token without a role. An API that requires `Inventory.Refresh.All` would still deny the refresh.

**Step 4.** **Add permissions** changed the scheduler's `requiredResourceAccess`.
The portal can now show the requested role, but Entra still has no assignment to include in the token.
The two tokens need not be identical. Their issue times may differ, for example.

**Steps 5 and 6.** **Grant admin consent** created the assignment in the lab tenant.
When Entra issued the third token, it included the role's **value**, not its GUID or display name.
The secret authenticated the same scheduler all three times. No user was involved, so none of the tokens contains `scp`.
Consent does not rewrite a signed token. Presenting the second token again would still leave the API without evidence of the role.

### Step 7: Read the assignment

The scheduler's `appRoleAssignments` query returns one row for the test API:

```json
[
  {
    "principalId": "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
    "resourceId": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
    "appRoleId": "cccccccc-cccc-4ccc-8ccc-cccccccccccc"
  }
]
```

Read this as a sentence: **the scheduler** (`principalId`, also the app-only token's `oid`) **has a role on the API** (`resourceId`).
Look up `appRoleId` in the API's `appRoles` to find which role. Its `value` is `Inventory.Refresh.All`.
`resourceId` identifies the API's local account in this directory. `aud` identifies the intended API to the recipient of the token.

For the read-only alternative, compare that row with an `oauth2PermissionGrant`.
In the delegated grant, `clientId` identifies the client service principal, `resourceId` identifies the API service principal and `scope` lists delegated scopes.
Here `principalId`, when present, identifies the **user**, not the scheduler.

### Optional extension: Microsoft Graph

Graph defined `Application.Read.All` before you began. You controlled only the client and its request for that existing role.
The first two calls to `GET /applications` should produce a response like this:

```text
Status  ErrorCode
------  ---------
   403  Authorization_RequestDenied
```

Entra issued an access token. **Graph**, not the token endpoint, refused the operation.
`az ad app permission add` alone does not change that outcome.
After admin consent has propagated, the same request with a fresh token should return HTTP 200.
The assignment should identify Microsoft Graph and the ID of its `Application.Read.All` role:

```json
[
  { "resource": "Microsoft Graph", "roleId": "<the value of $graphRoleId>" }
]
```

The Parcel Desk assignment cannot authorise this call. The Graph client, resource and role are all different.

---

# Chapter 6 — Validating a token

## Part A

**1.** Configure the validator to check the signature using trusted keys, the issuer, the intended audience and the lifetime.
The application defines who may call each endpoint, which tenants it serves and which sites each operator may refresh.
Middleware can enforce these rules once you supply them. It cannot infer the rules from a signature.

**2.** Entra signs the access token. Its public keys let the API verify the signature.
The scheduler uses its credential at the token endpoint, not at the API.

**3.** Change the approved caller and grant the replacement its role. The audience still identifies `parcel-ops`.
Retire the old assignment when the migration is complete.

## Part B — One endpoint, four requests

| Request | Decision | Reason |
|---|---|---|
| A | 401 | The token is for Graph. The operator's site assignment cannot fix the audience. |
| B | 403 | The scope permits the portal to ask, but the operator lacks site 17. |
| C | Start the refresh | The API accepts the token, the scope covers the operation and the operator has site access. |
| D | Start the refresh | The approved app-only caller has the required application role. No user is involved. |

Without the role, D receives 403 under the stated assumptions. Recognising the approved scheduler does not grant it a missing permission.
If Entra refused to issue a token in the first place, there would be no authenticated request for the API to reject.

---

# Chapter 7 — Credentials and secretless

## Part A

**1.** The tenant, client ID, resource and grant type stay the same.
The secret travels in `client_secret`. With a certificate the library sends a signed JWT in `client_assertion` and specifies its type.
The assignment still names the same service principal.

**2.** The replica may be using an existing access token.
Prove that each active deployment can obtain a fresh token using the intended replacement key, with no fallback to the previous key.
Then retire the old key once rollback no longer requires it.

**3.** GitHub signs the job's OIDC token for exchange. Entra signs the access token for ARM.
The trust rule determines whether the job may authenticate as the application. Azure RBAC determines what that application can read.

## Part B — Same application, different credentials

These are illustrative observations for a newly registered API issuing v1.0 tokens. Match the identifiers to your own lab, not to these shortened examples.

| Run | `aud` | `appid` | `oid` | `appidacr` |
|---|---|---|---|---|
| Secret | `api://77777777-…` | `99999999-…` | `bbbbbbbb-…` | `1` |
| Certificate, both credentials registered | `api://77777777-…` | `99999999-…` | `bbbbbbbb-…` | `2` |
| Certificate, password removed | `api://77777777-…` | `99999999-…` | `bbbbbbbb-…` | `2` |

For a v2.0 access token, expect the API's client ID as `aud` and look for `azp` and `azpacr` instead of `appid` and `appidacr`.
If a method claim is absent, use the explicitly selected credential and the fresh acquisition as your evidence.
Do not compare the raw tokens. Issue times and other fields can differ.

`oid` matches the object ID printed by `az ad sp create` for the scheduler.
That is the identity an administrator would grant an app role to. This lab granted none, so the absence of `roles` is expected.
The password count should be zero before the last run. Each `dotnet run` starts a new process and the certificate path never selects the secret.
Success proves authentication with the certificate. It does not prove the API would permit a refresh.

**Optional GitHub run.** The job's `id-token: write` permission lets it request a GitHub OIDC token; it does not grant Azure access.
The `Lab` environment and repository must match the configured subject. The Azure login action exchanges the assertion for the application.
The group command should print the location, for example `westus2`, because the application's local service principal has Reader there.
For a trust mismatch check issuer, subject and audience. For a group read refusal check the subscription, principal and assignment scope.

---

# Chapter 8 — Managed identities

## Part A

**1.** A user-assigned identity can exist before either host. Blue can grant it access once and attach it to replacement compute.
Only attach it to hosts that should have the same rights.

**2.** The resource ID identifies the Azure identity resource to attach, the client ID selects the identity in the SDK and the principal ID receives Reader.

**3.** A token for ARM does not contain the Reader assignment. Check the principal, target scope and inheritance.
Allow for propagation of new assignments. Group membership can also be cached separately.

## Part B — Attach, grant, use

Example records, shortened:

```text
Identity resource: /subscriptions/S/resourceGroups/rg-identity-book/providers/Microsoft.ManagedIdentity/userAssignedIdentities/identity-book-reader-12345678
Client ID:         aaaaaaaa-…
Principal ID:      dddddddd-…
Assignment:        Reader, principal dddddddd-…, scope /subscriptions/S/resourceGroups/rg-identity-book
```

The required steps created an identity and granted it Reader. They did not attach it to a host.
A laptop cannot select the identity simply by knowing its client ID.
In the optional VM check, `az login --identity` selects the attached identity and `az group show` performs the read.
The latter prints the location only if the read succeeds. Remove the role assignment before deleting the identity to avoid leaving an unresolved assignment.

---

# Chapter 9 — Authorization models

## Part A

**1.** No. Azure Owner permits Azure role assignments at that scope, not Entra admin consent.
An appropriately authorised Entra administrator grants the scheduler an application permission on `parcel-ops`.

**2.** No. Azure Reader covers management operations. Reading blob contents requires a data action or another authorised access mechanism.

**3.** ARM evaluates the principal's Azure assignments at request time, subject to propagation.
The `roles` claim was issued earlier and cannot be edited in place.

## Part B — Which grant permits the read?

Reader's management actions include `*/read`. Its `dataActions` do not grant blob reads.
Storage Blob Data Reader includes a data action for reading blob contents.

The worker can read tags because subscription Reader applies to the group.
`notActions` removes a permission from the custom role only. Once subscription Reader is removed and the change takes effect,
the custom role still permits the resource-group read but no assignment grants the tag read.
Neither original role grants a blob data read. For one container, assign Storage Blob Data Reader at that container.
That role says nothing about `Inventory.Refresh.All` on the custom API.

---

# Chapter 10 — Calling Azure (outbound)

## Part A

**1.** Your CLI login and a deployed identity are separate principals. Their grants can differ even when the code and target are identical.

**2.** No. The chain was asked for a token and succeeded. It does not receive ARM's authorisation decision as a reason to try another account.

**3.** Reuse the credential and SDK client for a given identity and target configuration.
Let the SDK request tokens and manage renewal rather than retaining a bearer string in application code.

## Part B — Read one group as a known caller

With one argument the program uses `AzureCliCredential`. Its location should match `az group show`, for example `westus2`.
Both calls used the CLI identity. They establish nothing about a deployed identity.

With a second argument the program requests the specified user-assigned identity.
`GetResourceGroupResource` builds a reference; `GetAsync` makes the read.
If the identity is unavailable on the host, token acquisition fails. If it authenticates but lacks the read at that scope, expect an ARM 403.
Check the identity attachment for the first failure and the principal's effective assignments for the second.

---

# Chapter 11 — Cross-tenant and multi-tenant

## Part A

**1.** The application object stays in Blue and the client ID stays the same. Green's service principal has its own object ID.

**2.** Issuer validation establishes who issued the token. It does not establish that the tenant is an enabled customer.
Check that separately and include the tenant in resource lookups.

**3.** Blue manages the worker and the trust on the home registration. Green controls the local role assignment and service principal.

## Part B — Trace a customer read

**1.** `55555555-…` is Blue's service principal. Green's Reader assignment should name `66666666-…`, Green's service principal for the same client ID.

**2.** Blue issues a token for the local managed identity, addressed to `api://AzureADTokenExchange`.
The callback supplies it as an assertion. Green issues the second token for ARM, representing Green's instance of `parcel-inventory`.
The ARM request carries only the second token.

**3.** Check the Reader assignment for `66666666-…` and compare its scope with the full resource ID in Green.
Changing the federated subject in Blue is not a remedy for a missing grant in Green.

**Optional check.** Microsoft Graph's `appId` identifies the application globally.
Its `id` identifies the local service principal. `appOwnerOrganizationId` identifies the directory that owns the registration.
An unsuccessful lookup alone would not prove where a registration lives.

---

# Chapter 12 — Conditional Access and CAE

## Part A

**1.** Expiry is an upper bound, not a guarantee of acceptance.
A CAE-aware resource may react to an account event, or a particular operation may require stronger authentication.

**2.** The interactive client can involve the user. A middle tier should pass the challenge back through the supported authentication flow.

**3.** Changing to the scheduler would replace the user's authority with the application's. A refused user operation must stay refused.

## Part B — Choose the next action

**A.** Use the authentication library to process the trusted challenge and request a token with the required claims.
For OBO, the middle tier returns the challenge to the portal. The portal obtains a new token for the middle tier, which repeats the downstream exchange.
Retry only if safe. Stop if the same challenge persists. Do not send the downstream token to the portal.

**B.** Stop. Explain the policy restriction and retain the correlation ID for support. Repeating the same request cannot change the location policy.

**C.** Respect the refusal. Verify the site assignment with the application owner rather than prompting for MFA or retrying with a different identity.

---

# Chapter 13 — The identity threat model

## Part A

**1.** Contributor when Reader suffices is excessive. Reader left behind for a retired worker serves no remaining purpose.
Verify the principal and current operation before recommending either removal.

**2.** Owners can change the application's credentials or trust. Review who can make a new workload act as the application as well as who uses it today.

**3.** Directory audit logs record credential changes. Service principal or managed identity sign-in logs record workload authentication.
The Azure Activity Log records Azure role assignment changes.

## Part B — worked

A good review names both the excess authority and what must continue working once you reduce it.

**A: unresolved principal.** Check subscription, exact scope and principal ID against the retirement record.
Limited directory read rights and delayed replication can also prevent name resolution.
Once retirement is confirmed, the scope owner can remove the stale assignment and verify the replacement's access separately.

**B and F: broad standing grants.** One service principal and three humans have subscription-wide Contributor.
The Reader grant at group scope does not subtract from Contributor. The workload owner should verify that the inventory operations
work under the narrow group grant alone. The subscription owner should review each human assignment independently.
A deployment responsibility may justify a write operation, but it does not yet establish a need for every resource in the subscription.

**C: credential lifetime.** Nineteen days remain. Before scheduling an emergency renewal, verify which credential the active replicas
actually use for fresh acquisitions. Check for an older deployment or a scheduled recovery job that still depends on the certificate.
Retire an unused credential under change control. If it is still in use, name a rotation owner and test a rollover before expiry.

**D: wrong resource.** The scheduler needs `Inventory.Refresh.All` on `parcel-ops`, not application management rights in Graph.
This would be my first review item because the grant allows changes well beyond the scheduler's task.
The application owner and consent administrator should confirm the dependency, remove the unrelated grant under an approved change,
and verify a scheduled refresh. The worker's separate need to read group membership is not a reason to preserve D.

**E: owners.** Owners can change sensitive application settings, including credentials.
Ask the current service owner to attest to each assignment and remove obsolete ownership through the approved process.
Check that the remaining team can still perform a planned rollover. A team change triggers a review; it is not by itself evidence of misuse.

I would investigate D and B first, confirm C in parallel because of its deadline, and assign owners for the other reviews.
If C is still the only credential on a critical service, move it up. The uncertainty and the test that resolves it belong in the finding.

---

# Chapter 14 — Diagnostics

## Part A

**1.** Identify the endpoint and the operation that failed. A failed token request and an API rejecting an issued token need different evidence.

**2.** Use the OAuth `error` or the authentication library's typed result for control flow.
Keep the timestamp, correlation ID, trace or request ID and diagnostic error codes. Do not branch on a numeric AADSTS code or message text.

**3.** Your CLI account may have different rights. Compare the actual workload principal, resource and scope.

## Part B — Find the first failing operation

**A.** Entra rejected client authentication before issuing a token.
The secret ID identifies a credential record, not the secret value.
Correct the approved credential reference or replace an unavailable value through the normal rotation process.
Verify a fresh acquisition by the scheduler without printing the credential or token.

**B.** The API rejected authentication. The client asked for Graph, not `parcel-ops`.
Correct the requested resource and confirm that the API accepts the resulting audience.
A subsequent 403 would be a separate authorisation question.

**C.** ARM refused the worker's read. The assignment names Blue's `parcel-inventory` service principal rather than the local `parcel-reader` identity.
Confirm the intended caller and exact resource ID first.
If `parcel-reader` is correct, have the scope owner review Reader for `dddddddd-…` on the intended group.
If the wrong worker ran, correct the deployment instead. Do not add a grant to both principals by default.
Confirm the group read under the intended identity.

---

# Capstone — worked design

There is no single correct architecture, but a good answer converges on the following. Compare yours
against it, and where you differ, be able to say why.

## Part 1 — the design

**1. Identities.** Separate what receives tokens from what acquires them. The API registration `parcel-ops` defines the audience,
delegated scope and application role. `parcel-portal` and `parcel-scheduler` are distinct clients.
The worker uses the user-assigned identity `parcel-reader` for local Graph and ARM calls.
Provisioning the identity first lets Blue establish access before replacing the compute.

For the second tenant, add a multi-tenant outbound app, `parcel-inventory`, and a separate user-assigned identity,
`parcel-exchange`, trusted through federation. Run that worker separately if not every host should have cross-tenant authority.
Neither identity needs a stored application password. The optional build configures only the outbound trust in Blue.

**2. Outbound to Graph and ARM.** `ManagedIdentityCredential` pinned to the identity's client ID —
explicitly, not via `DefaultAzureCredential`. Scopes: `https://graph.microsoft.com/.default` and
`https://management.azure.com//.default`, the second with two slashes. Note the SDK does this for you if
you use `ArmClient` and `GraphServiceClient`; the strings matter when you call by hand.

**3. Outbound to a customer tenant.** `ClientAssertionCredential(customerTenantId, appRegistrationClientId, assertionCallback)`
where the callback returns a managed-identity token for `api://AzureADTokenExchange`. The objects: the
**user-assigned managed identity** (proves local identity), the **multi-tenant app registration** (has
the cross-tenant capability), and the **federated identity credential** on that app whose `issuer` is
`https://login.microsoftonline.com/<home-tenant>/v2.0`, whose `subject` is the identity's **principalId**,
and whose `audiences` is `["api://AzureADTokenExchange"]`. Blue controls who can run the worker and which identity the application trusts.
Green controls the local service principal and grants it Reader on the specific resource group.
The worker requests the ARM token from Green's authority. The resulting token identifies Green's instance of `parcel-inventory`.

**4. Inbound authorization.** Both callers present a v2 access token for the API's client ID, `77777777-…`.
Configure `idtyp` on the API. Require `idtyp: app`, the application role `Inventory.Refresh.All` and the approved scheduler client ID
in the expected tenant on the unattended path. The interactive path requires `Inventory.Refresh` in `scp` and a user authorized
for the site, identified by the validated pair `(tid, oid)`. Reject missing or ambiguous permissions.
In both cases verify the tenant is enabled. A customer granting the outbound inventory app an Azure role does not authorize its users
to operate the publisher's API.

**5. Permissions.** For a direct membership read, check the **Application** row for [List group members](https://learn.microsoft.com/graph/api/group-list-members#permissions).
If IDs are sufficient, start with the least privileged option and verify the response.
An authorised administrator assigns the selected Graph role directly to `parcel-reader`'s service principal.
Blue grants Reader on its inventory group to `parcel-reader`. Green grants Reader on its group to Green's local `parcel-inventory` principal.
Neither assignment requires giving the scheduler Graph access.

**6. Compromise day.** There is no stored application password to rotate. There is still access to contain.
Isolate the affected compute, stop new jobs, remove the affected identity attachment and review the Graph and Azure assignments separately.
For the outbound worker, disable the affected installation, remove the federated trust if appropriate and coordinate with Green to restrict the local principal.
Allow for propagation and outstanding access tokens. Do not claim that deleting a trust invalidates every token issued earlier.
Record the time of each action, verify the refusal at the relevant resource and restore service under a reviewed identity.
The absence of a password changes the response. It does not eliminate the response.

## Part 2 — Trace and verify

For Blue's local read, `ManagedIdentityCredential` selects `parcel-reader`.
For Green, the `ClientAssertionCredential` callback uses `parcel-exchange` to authenticate `parcel-inventory` at Green's authority.
The resource-group read stays the same apart from the target ID and credential.
Only the portal can take a delegated challenge back to an interactive user. The scheduler reports a failed application request instead.

In the optional build the application should show:

```json
{ "secrets": 0, "certs": 0 }
```

Verify that the single trust names Blue's issuer, the managed identity's **principal ID** and `api://AzureADTokenExchange`.
These records do not demonstrate token issuance or access. The worker still needs its identity attached.
Green must provision the application's local service principal and grant it Reader at the intended scope.
The exchange identity in Blue needs no Reader assignment to perform the exchange.

## Part 3 — findings you should have found

Honest reviews of this design usually surface at least these:

**The app registration is multi-tenant and has no callers yet.** A multi-tenant app that nobody has
onboarded is still provisionable by any tenant in the world. If cross-tenant work is not imminent,
`AzureADMyOrg` today and `AzureADMultipleOrgs` when it is needed is the smaller attack surface.

**One identity doing two jobs.** If the same managed identity reads Graph *and* is the FIC subject, then
any compromise of the compute yields both capabilities. Separate the hosts as well as the identities if the boundary must hold.

**The allow-list is configuration, not policy.** A client ID (`azp` or `appid`) allow-list in app settings is easy to edit
and easy to get wrong. It should be reviewed like a role assignment.

**Tenant onboarding and offboarding.** Test the allow-list with a disabled installation and check queued jobs and cached results too.
The fact that the provider has stopped collecting new data does not make its earlier snapshots disappear.

**Time-to-revoke for the Graph permission is up to a token lifetime**, not instant — because
`appRoleAssignments` bake into tokens. That is inherent, and worth stating so nobody assumes otherwise
during an incident.

If your review found none of these, or found only generalities, run it again against the specific
objects you created rather than against the design in the abstract. That difference — specific principal,
specific permission, specific fix, specific owner — is what separates a review from a checklist.
