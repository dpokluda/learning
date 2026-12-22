# Exercise Companion — Azure Identity

One chapter per teaching module. **Part A** asks you to explain a decision in your own words.
**Part B** is a lab with verification and cleanup, or a short review of supplied evidence. Optional extensions are separate.

Read [`00-HOW-TO-USE.md`](00-HOW-TO-USE.md) first. Full worked answers are in
[`ANSWER-BOOK.md`](ANSWER-BOOK.md) — do the work before you open it.

Markers: 🟢 read-only · 🟡 directory writes · 🔴 Azure resource or role changes.
Check [setup](../SETUP.md) for the required permissions. Only the optional extension in chapter 5 grants a test client access to Microsoft Graph.

Commands are PowerShell unless marked otherwise. Escape Graph OData parameters with a backtick: `` `$filter ``.

---

# Chapter 1 — Entra as a directory and as a token issuer

*Module: [`01-entra-as-directory-and-issuer.md`](../01-entra-as-directory-and-issuer.md)*

## Part A — Questionnaire

1. Entra ID does two jobs that are often confused. Name them, and give one operation that belongs to
   each.
2. What does the tenant segment of an authority URL actually select — and what does it *not* tell you
   about the application whose token you are requesting?
3. `common`, `organizations`, `consumers` and a tenant GUID are all valid authority segments. Explain
   what each one means and when using `common` would be a mistake.
4. Name two things that differ between the v1.0 and v2.0 endpoints, and one thing people believe differs
   that does not.
5. You are writing a service that must run in the public cloud and in US Gov. Which values must not be
   hard-coded, and where do you get them at runtime?
6. Both Microsoft Graph and ARM have objects called role assignments. Which would you inspect if the scheduler
   could not start a refresh, and which if the worker could not read a resource group?

## Part B — Read a tenant's public identity metadata 🟢

**The invariant:** an Entra tenant publishes everything a resource server needs to validate its tokens
— issuer, endpoints, and signing keys — at well-known, unauthenticated URLs. A resource server does not
need a credential to validate a token, and this lab proves it by fetching the whole trust chain with no
authentication at all.

**Steps.**

1. Fetch the v2.0 discovery document for your tenant and read out `issuer`, `token_endpoint`,
   `jwks_uri`, and `id_token_signing_alg_values_supported`:

   ```powershell
   $tenant = az account show --query tenantId -o tsv
   $disco  = Invoke-RestMethod "https://login.microsoftonline.com/$tenant/v2.0/.well-known/openid-configuration"
   $disco | Select-Object issuer, token_endpoint, jwks_uri, authorization_endpoint, id_token_signing_alg_values_supported
   ```

2. Fetch the **v1.0** discovery document for the same tenant
   (`https://login.microsoftonline.com/$tenant/.well-known/openid-configuration`) and diff the `issuer`
   and `token_endpoint` values against the v2.0 ones. Write down what changed.

3. Fetch the discovery document for the `common` authority and look at its `issuer`. It contains a
   placeholder rather than a GUID. Note the exact string.

4. Fetch the signing keys and count them:

   ```powershell
   (Invoke-RestMethod $disco.jwks_uri).keys | Select-Object kid, kty, use, x5t | Format-Table
   ```

5. Compare your result with the published discovery metadata for `microsoft.com`:

   ```powershell
   (Invoke-RestMethod "https://login.microsoftonline.com/microsoft.com/v2.0/.well-known/openid-configuration").issuer
   ```

**Verification.** You should have: two different `issuer` values for v1 and v2 of *your own tenant*
(one `sts.windows.net`, one `login.microsoftonline.com/.../v2.0`); a `common` issuer containing
`{tenantid}`; several signing keys, each with a distinct `kid`; and a tenant GUID from public metadata.

That last result is the one to sit with. Tenant IDs are public. Discovery is unauthenticated. Both are
by design, and module 06 depends on it.

**Cleanup.** None — you created nothing.

---

# Chapter 2 — The object model

*Module: [`02-the-object-model.md`](../02-the-object-model.md)*

## Part A — Questionnaire

1. State the relationship between an application object and a service principal in one sentence, using
   an analogy from programming.
2. Name the four GUIDs associated with a single application in a single tenant, and say what each is
   used for. Which one goes in a role assignment?
3. An application object exists but no service principal does. What error does a sign-in produce, and
   what is the fix?
4. A service principal exists in your tenant but `az ad app show` on its `appId` fails. What does that
   tell you, and which property confirms it?
5. What is `servicePrincipalType` for a managed identity, and what does its value imply about what you
   can configure?
6. What does changing `signInAudience` from `AzureADMyOrg` to `AzureADMultipleOrgs` commit you to that
   you did not have to think about before?

## Part B — Build the object model by hand 🟡

**The invariant:** an application and its service principal are separate objects with separate object
IDs, created by separate operations, and confusing them is the most common mistake in Azure identity.
This lab makes you create each one deliberately and then map every GUID to its role.

**Steps.**

1. Create the application object only — not the service principal:

   ```powershell
   $app = az ad app create --display-name "identity-book-ch02" --sign-in-audience AzureADMyOrg | ConvertFrom-Json
   $app | Select-Object appId, id, displayName, signInAudience
   ```

   Record `appId` (the client ID) and `id` (the application object ID). They are different GUIDs.

2. Confirm no service principal exists yet:

   ```powershell
   az ad sp show --id $app.appId
   ```

   Expect a failure. Read the error text.

3. Now create the service principal and note its object ID:

   ```powershell
   $sp = az ad sp create --id $app.appId | ConvertFrom-Json
   $sp | Select-Object id, appId, servicePrincipalType, appOwnerOrganizationId
   ```

4. Build the four-GUID map. Fill this in from your own output:

   | GUID | Value | What it identifies | Used by |
   |---|---|---|---|
   | Tenant ID | | | |
   | Client ID (`appId`) | | | |
   | Application object ID | | | |
   | Service principal object ID | | | |

5. Now prove which one RBAC wants. Try assigning a role using the **client ID**, then using the
   **service principal object ID**, at your scratch resource group scope:

   ```powershell
   $rgScope = "/subscriptions/$(az account show --query id -o tsv)/resourceGroups/rg-identity-book"
   az role assignment create --assignee-object-id $app.appId --assignee-principal-type ServicePrincipal `
     --role Reader --scope $rgScope
   az role assignment create --assignee-object-id $sp.id --assignee-principal-type ServicePrincipal `
     --role Reader --scope $rgScope
   ```

   (If you lack rights to create role assignments, skip to step 6 and read the answer book for what
   happens.)

6. Finally, look at a **managed identity** service principal and at a **first-party** one, and compare:

   ```powershell
   az ad sp show --id 00000003-0000-0000-c000-000000000000 `
     --query "{name:displayName, type:servicePrincipalType, owner:appOwnerOrganizationId}"
   az ad app show --id 00000003-0000-0000-c000-000000000000
   ```

**Verification.** Step 2 failed and step 3 succeeded, from the same `appId`. The two object IDs in your
table are different GUIDs. Exactly one of the two role assignments in step 5 succeeded. And step 6
showed you a service principal whose application object you cannot see, with an
`appOwnerOrganizationId` that is not your tenant.

**Cleanup.**

```powershell
az role assignment delete --assignee $sp.id --scope $rgScope
az ad app delete --id $app.appId    # deletes the SP too
```

**Read-only alternative.** Skip creation. Pick any three service principals in your tenant
(`az ad sp list --top 20 --query "[].{name:displayName, appId:appId, id:id, type:servicePrincipalType}" -o table`),
and for each, determine whether an application object exists in your tenant, whether it is first-party
or third-party, and what type it is. Explain each answer from a property value.

---

# Chapter 3 — OAuth 2.0 and OpenID Connect

*Module: [`03-oauth-and-oidc-flows.md`](../03-oauth-and-oidc-flows.md)*

## Part A — Questionnaire

1. Give the one-sentence rule that selects between authorization code, client credentials, and
   on-behalf-of.
2. What problem does PKCE solve, and why is it now recommended even for confidential clients?
3. Why is `.default` mandatory for client credentials, and what happens if you send a specific scope
   instead?
4. Client credentials never returns a refresh token. Why is that correct rather than an omission?
5. Describe the two things that must be true for on-behalf-of to succeed, beyond the middle tier having
   a valid credential.
6. Device code flow exists for devices with no browser. Name the security property that makes it risky
   and the control that mitigates it.

## Part B — Run two flows by hand 🟡

**The invariant:** OAuth flows are HTTP. Libraries hide that, and the hiding is what makes flows feel
mysterious. This lab runs client credentials and device code with nothing but `curl`, so you see every
parameter and every response.

**Setup.** Create an app with a secret, purely for this chapter:

```powershell
$app = az ad app create --display-name "identity-book-ch03" --sign-in-audience AzureADMyOrg | ConvertFrom-Json
az ad sp create --id $app.appId | Out-Null
$cred = az ad app credential reset --id $app.appId --append --years 1 --display-name ch03 | ConvertFrom-Json
$secret = $cred.password
$tenant = az account show --query tenantId -o tsv
```

> Note `--append`. Without it, `credential reset` **deletes every existing credential** on the app.
> Harmless here because there are none — dangerous everywhere else. If your tenant's application
> management policy forbids secrets, this step fails with a policy error; that failure is module 07's
> subject, and the read-only alternative below applies.

**Flow 1 — client credentials.**

```powershell
$body = @{
  client_id     = $app.appId
  client_secret = $secret
  scope         = "https://graph.microsoft.com/.default"
  grant_type    = "client_credentials"
}
$resp = Invoke-RestMethod -Method Post -Body $body `
  -Uri "https://login.microsoftonline.com/$tenant/oauth2/v2.0/token"
$resp | Select-Object token_type, expires_in, ext_expires_in
$resp.PSObject.Properties.Name
```

1. Note which properties are present — and which is *absent*.
2. Now deliberately break it: change `scope` to `https://graph.microsoft.com/User.Read` and re-run.
   Record the error code.
3. Break it a second way: corrupt one character of `client_secret`. Record that error code too.

**Flow 2 — device code.**

```powershell
$dc = Invoke-RestMethod -Method Post `
  -Uri "https://login.microsoftonline.com/$tenant/oauth2/v2.0/devicecode" `
  -Body @{ client_id = "04b07795-8ddb-461a-bbee-02f9e1bf7b46"; scope = "https://graph.microsoft.com/User.Read" }
$dc.message
```

(That client ID is the Azure CLI's own public client — it is a public client, so no secret is needed,
which is itself the point.)

Follow the instructions in `$dc.message`, then poll:

```powershell
$tok = Invoke-RestMethod -Method Post `
  -Uri "https://login.microsoftonline.com/$tenant/oauth2/v2.0/token" `
  -Body @{ grant_type = "urn:ietf:params:oauth:grant-type:device_code"; client_id = "04b07795-8ddb-461a-bbee-02f9e1bf7b46"; device_code = $dc.device_code }
$tok.PSObject.Properties.Name
```

Poll once *before* completing the browser step and record the error you get.

**Verification.** The client credentials response has `access_token`, `token_type`, `expires_in` and
**no `refresh_token`**. The specific-scope attempt failed with a code you can name. The device code
response, once completed, **does** include a `refresh_token` and an `id_token` — and polling too early
returned `authorization_pending`. Compare the two responses side by side; the difference is the whole
lesson.

**Cleanup.**

```powershell
az ad app delete --id $app.appId
$secret = $null
```

**Read-only alternative.** Run only the device code half, which needs no app registration at all
(the CLI's public client is already in every tenant). For client credentials, decode a token the CLI
already holds and compare its claims to the device-code one.

---

# Chapter 4 — Tokens and claims

*Module: [`04-tokens-and-claims.md`](../04-tokens-and-claims.md)*

## Part A — Questionnaire

1. Access token, ID token, refresh token: for each, say who consumes it and what it must never be used
   for.
2. Which claim tells a resource server that no user is present? What must the server do differently
   when it sees it?
3. Explain the version rule: what determines the version of an *access* token, and what determines the
   version of an *ID* token?
4. `oid` and `sub` both identify a user. When would they differ across two applications, and which one
   should you store?
5. A token validates perfectly but your resource rejects it. Name the three claims most likely to be
   the reason, in the order you would check them.
6. What is `kid` for, and what must a resource server do when it sees one it does not recognise?

## Part B — Four tokens, one diff 🟢

**The invariant:** the same identity, asking for tokens for different resources, gets structurally
different tokens. Reading four of them side by side turns the claims table in module 04 from
memorisation into recognition.

**Steps.**

1. Save this decoder as a function you will reuse for the rest of the book:

   ```powershell
   function Decode-Jwt($t) {
     $p = $t.Split('.')[1].Replace('-','+').Replace('_','/')
     $p = $p.PadRight([math]::Ceiling($p.Length/4)*4, '=')
     [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($p)) | ConvertFrom-Json
   }
   ```

2. Get four tokens and decode each:

   ```powershell
   $arm   = az account get-access-token --scope "https://management.azure.com//.default" --query accessToken -o tsv
   $graph = az account get-access-token --scope "https://graph.microsoft.com/.default"   --query accessToken -o tsv
   $kv    = az account get-access-token --scope "https://vault.azure.net/.default"        --query accessToken -o tsv
   $store = az account get-access-token --scope "https://storage.azure.com/.default"      --query accessToken -o tsv
   ```

3. Build a comparison table:

   ```powershell
   @{ARM=$arm; Graph=$graph; KeyVault=$kv; Storage=$store}.GetEnumerator() | ForEach-Object {
     $c = Decode-Jwt $_.Value
     [pscustomobject]@{ Resource=$_.Key; aud=$c.aud; iss=$c.iss; ver=$c.ver; appid=$c.appid; scp=$c.scp }
   } | Format-List
   ```

4. Decode the **header** of one of them and find `kid`; then confirm that `kid` appears in your tenant's
   JWKS from chapter 1.

   ```powershell
   $h = $arm.Split('.')[0].Replace('-','+').Replace('_','/')
   $h = $h.PadRight([math]::Ceiling($h.Length/4)*4,'=')
   [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($h)) | ConvertFrom-Json
   ```

5. Compute the actual lifetime of each token and compare:

   ```powershell
   $c = Decode-Jwt $graph
   [DateTimeOffset]::FromUnixTimeSeconds($c.exp) - [DateTimeOffset]::FromUnixTimeSeconds($c.iat)
   ```

**Verification.** The four `aud` values differ and each matches the resource you asked for. `iss` is the
same for all four. The `scp` values differ, reflecting what the CLI's client is consented for on each
resource. The `kid` from step 4 is present in the JWKS. And at least one token has a lifetime that is
*not* exactly 60 minutes — module 04's randomised lifetimes, visible.

If the Graph token failed to decode or looked strange: that is expected and is itself the answer to a
question in the answer book.

**Cleanup.** None. Clear the variables when done: `$arm = $graph = $kv = $store = $null`.

---

# Chapter 5 — Permissions, scopes and consent

*Module: [`05-permissions-scopes-and-consent.md`](../05-permissions-scopes-and-consent.md)*

## Part A — Questionnaire

1. Explain why a delegated permission is an *intersection* and an application permission is not.
2. Where in the directory does a delegated grant live, and where does an application permission grant
   live? Name both Graph collections.
3. The scheduler and a reporting job share one app registration but use different secrets.
   Can each request only its own role on `parcel-ops` with `.default`? How would you keep their permissions separate?
4. A token contains `scp: "Inventory.Refresh"` and `roles: ["Inventory.Operator"]`.
   Whose authority does each claim describe? Does either tell you whether the caller can refresh site 17?
5. Blue rotates the scheduler's certificate. What happens to its role assignment?
   If Blue retires the scheduler, what should it remove and what happens to tokens already issued?
6. Your API needs to be callable by both a user-facing app and a daemon. What must you declare, and what
   must your authorization code check?

## Part B — Watch a Parcel Desk permission become a claim 🟡

**The question:** the scheduler makes the same token request three times with the same credential.
What changes when the API defines a role, when the scheduler requests it and when an administrator grants it?

Use a disposable tenant with approval for this exercise. You need two test registrations, not a running API or a subscription role.
Use PowerShell 7.1 or newer, the `Decode-Jwt` function from chapter 4 and an Azure CLI sign-in to the same tenant.
If you cannot create a temporary credential or obtain consent for this test role, use the read-only alternative below.

### 1. Register the API and the scheduler

In the [Azure portal](https://portal.azure.com), check the directory under **Microsoft Entra ID**.
Under **App registrations > New registration**, create `identity-book-ch05-parcel-ops` and `identity-book-ch05-parcel-scheduler`.
Use unique suffixes if necessary. Choose **Accounts in this organizational directory only** for both and leave the redirect URI blank.
Record the **Directory (tenant) ID** and keep both registrations open. Step 3 looks up their application IDs by name.
The portal also creates a service principal for each registration.

On **parcel-ops**, open **Expose an API > Add** next to **Application ID URI** and save the default `api://<API application ID>`.
In **Enterprise applications**, check that **Assignment required?** is **No** under this test API's **Properties**.
That default lets the scheduler obtain a token before it has a role. If your lab requires assignment, use the worked example rather than changing the policy.

On **parcel-scheduler**, remove any default Microsoft Graph `User.Read` entry under **API permissions** on this new registration only.
Under **Certificates & secrets > Client secrets**, create a short-lived lab secret. Use its **Value**, not its Secret ID, at the masked prompt below.
Do not create a credential on the API. It is the recipient of the token, not the caller.

### 2. Define the role on the API

On **parcel-ops**, select **App roles > Create app role**.
Choose **Applications**, use the display name `Refresh inventory` and the value `Inventory.Refresh.All`, add a description and enable the role.
Select **Apply**. Before continuing, predict whether this alone will put the role in a token.

### 3. Request the first token

Compare the CLI tenant with the directory ID you recorded. Stop if they differ.
Run the following in a private shell without transcription. Keep the same `$request` for all three observations.

```powershell
$tenant = az account show --query tenantId -o tsv
$tenant
```

Use the exact names from step 1, including any suffixes. This example assumes each name matches one registration.

```powershell
$apiId = az ad app list --filter "displayName eq 'identity-book-ch05-parcel-ops'" --query "[0].appId" -o tsv
$schedulerId = az ad app list --filter "displayName eq 'identity-book-ch05-parcel-scheduler'" --query "[0].appId" -o tsv
[pscustomobject]@{ API = $apiId; Scheduler = $schedulerId }
```

Compare the results with **Application (client) ID** on each registration, not **Object ID**. Record the verified IDs for cleanup.

```powershell
$request = @{
  client_id     = $schedulerId
  client_secret = Read-Host "Temporary scheduler secret value" -MaskInput
  scope         = "api://$apiId/.default"
  grant_type    = "client_credentials"
}

function Get-AppToken($tenantId, $body) {
  $uri = "https://login.microsoftonline.com/$tenantId/oauth2/v2.0/token"
  (Invoke-RestMethod -Method Post -Uri $uri -Body $body).access_token
}

$before = Decode-Jwt (Get-AppToken $tenant $request)
$before | Select-Object aud, oid, roles, scp
```

Which application does `aud` identify? Whose service principal does `oid` identify?
You are inspecting your own test API's claims locally, not validating a token or writing client logic that depends on its format.

### 4. Request the permission on the scheduler

On **parcel-scheduler**, select **API permissions > Add a permission > My APIs > parcel-ops** using the test API's full name.
If it is missing, search **APIs my organization uses** by the API's application ID and check that both registrations have owners.
Choose **Application permissions > Inventory.Refresh.All > Add permissions**. Stop before granting consent.
Check the status in the portal and request a second token.

```powershell
$requested = Decode-Jwt (Get-AppToken $tenant $request)
$requested | Select-Object aud, oid, roles, scp
```

What changed on the scheduler's registration? What evidence of that change, if any, can you find in the second token?

### 5. Grant the role in the lab tenant

Have an authorised administrator verify the tenant, the scheduler's application ID and the entire **API permissions** list.
Only the test API's `Inventory.Refresh.All` application permission should be listed.
Select **Grant admin consent for \<lab tenant\>** and confirm. Wait for **Granted for \<lab tenant\>**.

### 6. Make the same request again

```powershell
$granted = Decode-Jwt (Get-AppToken $tenant $request)
$before, $requested, $granted | Select-Object aud, oid, roles, scp
```

**Verification.** Only the third result should include `Inventory.Refresh.All` in `roles`. None should contain `scp`.
If the grant has not propagated, wait briefly and repeat step 6. Do not change the secret, request a named scope or repeat the consent operation.
Why would reusing the second token give a different result from requesting a third?

### 7. Find the assignment

Use your **own CLI sign-in**, not the scheduler's token, to read the two service principals and the API's role definition.
The scheduler needs no Microsoft Graph access for this exercise.

```powershell
$schedulerSpId = az ad sp show --id $schedulerId --query id -o tsv
$apiSpId = az ad sp show --id $apiId --query id -o tsv
$roleId = az ad sp show --id $apiId --query "appRoles[?value=='Inventory.Refresh.All'].id | [0]" -o tsv
[pscustomobject]@{ Scheduler = $schedulerSpId; API = $apiSpId; Role = $roleId }

az rest --method get --url "https://graph.microsoft.com/v1.0/servicePrincipals/$schedulerSpId/appRoleAssignments" `
  --query "value[].{principalId:principalId, resourceId:resourceId, appRoleId:appRoleId}" -o json
```

Match each GUID in the assignment to one of the three values above. Which matches `oid`? Why is `resourceId` different from `aud`?

**Cleanup.** Clear `$request = $before = $requested = $granted = $null` and clear the clipboard if you copied the temporary secret.
In **App registrations**, verify the tenant and both recorded application IDs, then delete the test scheduler and the test API, in that order.
Do this even if you stopped before consent.

### Read-only alternative 🟢

Use the three snapshots and assignment in the [answer book](ANSWER-BOOK.md#chapter-5--permissions-scopes-and-consent).
Explain which portal action changed the token and match the three assignment IDs to their objects.
If authorised, inspect both grant collections for an existing lab client:

```powershell
$labClientId = [guid](Read-Host "Existing lab client's application (client) ID")
$spId = az ad sp show --id $labClientId --query id -o tsv
az rest --method get --url "https://graph.microsoft.com/v1.0/servicePrincipals/$spId/appRoleAssignments"
az rest --method get --url "https://graph.microsoft.com/v1.0/servicePrincipals/$spId/oauth2PermissionGrants"
```

For each entry, identify the resource, the kind of permission and the claim you would expect in a new token for that resource.

### Optional extension — Repeat with Microsoft Graph 🟡

Use a **separate** disposable client and only proceed with explicit approval for Microsoft Graph `Application.Read.All` in an isolated tenant.
This permission lets the application read registrations across that tenant. Limiting the response to one record does not limit the grant.
If approval is unavailable, use the worked response instead. Do not grant Graph access to the scheduler.

Reuse `Get-AppToken` from step 3. Confirm the CLI tenant before creating the temporary client.
Record the printed application ID immediately. If any step fails, stop and use the cleanup instructions below.

```powershell
$tenant = az account show --query tenantId -o tsv
$tenant
```

```powershell
$name = "identity-book-ch05-graph-$([guid]::NewGuid().ToString('N').Substring(0,8))"
$app = az ad app create --display-name $name --sign-in-audience AzureADMyOrg -o json | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or !$app.appId) { throw "Check whether the test registration was created before continuing." }
$app.appId
$sp = az ad sp create --id $app.appId -o json | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or !$sp.id) { throw "Could not create the test service principal." }
$expiry = [DateTime]::UtcNow.AddHours(2).ToString("yyyy-MM-ddTHH:mm:ssZ")
$cred = az ad app credential reset --id $app.appId --append --end-date $expiry -o json | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or !$cred.password) { throw "Could not create the temporary credential. Use the worked output." }
$graphRequest = @{
  client_id     = $app.appId
  client_secret = $cred.password
  scope         = "https://graph.microsoft.com/.default"
  grant_type    = "client_credentials"
}

function Test-GraphRead($tenantId, $body) {
  $token = Get-AppToken $tenantId $body
  $result = Invoke-RestMethod -Uri 'https://graph.microsoft.com/v1.0/applications?$top=1&$select=id' `
    -Headers @{ Authorization = "Bearer $token" } -SkipHttpErrorCheck -StatusCodeVariable status
  [pscustomobject]@{ Status = $status; ErrorCode = $result.error.code }
}

Test-GraphRead $tenant $graphRequest
```

Graph already defines the role. Look it up and add it to the client's requested permissions:

```powershell
$graphId = '00000003-0000-0000-c000-000000000000'
$graphRoleId = az ad sp show --id $graphId --query "appRoles[?value=='Application.Read.All'].id | [0]" -o tsv
if ($LASTEXITCODE -ne 0 -or !$graphRoleId) { throw "Could not find Application.Read.All on Microsoft Graph." }
az ad app permission add --id $app.appId --api $graphId --api-permissions "$graphRoleId=Role"
if ($LASTEXITCODE -ne 0) { throw "The permission request failed. Do not proceed to consent." }
Test-GraphRead $tenant $graphRequest
```

Have an administrator authorised for **Microsoft Graph application permissions** review the new client's ID and sole requested permission.
On that client's **API permissions** page, grant admin consent for the isolated tenant. After propagation, run:

```powershell
Test-GraphRead $tenant $graphRequest
az rest --method get --url "https://graph.microsoft.com/v1.0/servicePrincipals/$($sp.id)/appRoleAssignments" `
  --query "value[].{resource:resourceDisplayName, roleId:appRoleId}" -o json
```

**Verification.** Expect HTTP 403 before and after adding the request, then 200 after consent. Match the assignment's `roleId` to `$graphRoleId`.
Graph controls its token format. The API response and the assignment are the evidence here, even if the access token is opaque.

**Cleanup.** Verify the tenant and recorded client ID before deleting only the optional test client.

```powershell
$graphRequest = $cred = $null
az ad app delete --id $app.appId
```

---

# Chapter 6 — Validating a token

*Module: [Being called](../06-validating-tokens-inbound-auth.md)*

## Part A — Explain the decision

1. Which checks can a correctly configured token validator perform? Which decision requires Parcel Desk's own data?
2. Why does the API need Entra's public signing keys but not the scheduler's secret?
3. Blue replaces the scheduler. Should the API change its expected audience, its approved caller or both?

## Part B — One endpoint, four requests 🟢

Use the [checklist](../15-reference.md#validation-checklist-for-a-resource-server) rather than reciting it.
These are synthetic observations, not tokens. All four requests target `POST /sites/17/refresh`.
Assume the signature, issuer, lifetime and tenant checks pass. The API requires `idtyp: app` for its scheduler.

| Request | Audience | Caller and permissions |
|---|---|---|
| A | Graph | Operator assigned to site 17 |
| B | `parcel-ops` | Portal, `scp: Inventory.Refresh`, operator assigned only to site 18 |
| C | `parcel-ops` | Portal, same scope, operator assigned to site 17 |
| D | `parcel-ops` | Approved scheduler, `idtyp: app`, `roles: ["Inventory.Refresh.All"]` |

For each, decide whether to return 401, return 403 or start the refresh. Name the decisive check.
Then remove the role from D and predict the result.

**Verification.** Explain why B and C differ even though their scopes match and why D does not need a delegated scope.
No tenant changes or cleanup.

---

# Chapter 7 — Credentials and secretless

*Module: [Credentials and the road to secretless](../07-credentials-and-secretless.md)*

## Part A — Explain the decision

1. When the scheduler changes from a secret to a certificate, what changes in the token request? Does the role assignment change?
2. A replica still serves traffic after a rollover. What would prove it can use the new key?
3. In GitHub federation, who signs the first token and who signs the token ARM receives?

## Part B — Same application, different credentials 🟡

**Goal:** obtain three fresh tokens for your own disposable API. Change only how the client authenticates.
No running API, admin consent or Azure role assignment is needed.
Use a fresh private PowerShell session in a new scratch directory outside source control, with Azure CLI and .NET 8 or later.
If your tenant prohibits secrets or self-signed certificates, use the [worked observations](ANSWER-BOOK.md#chapter-7--credentials-and-secretless) instead.

### 1. Prepare the local client

```powershell
dotnet new console -o identity-book-ch07
Set-Location .\identity-book-ch07
dotnet add package Azure.Identity
dotnet add package Microsoft.IdentityModel.JsonWebTokens
```

Replace `Program.cs` with the following. The token reader is for this lab's own API only.
It displays selected claims, not the bearer token, and does not validate the signature.

```csharp
using Azure.Core;
using Azure.Identity;
using Microsoft.IdentityModel.JsonWebTokens;

var tenant = args[0];
var client = args[1];
var scope = $"api://{args[2]}/.default";
TokenCredential credential = args.Length == 4
    ? new ClientCertificateCredential(tenant, client, args[3])
    : new ClientSecretCredential(tenant, client,
        Environment.GetEnvironmentVariable("LAB_SECRET") ?? throw new InvalidOperationException("Set LAB_SECRET."));

var access = await credential.GetTokenAsync(new TokenRequestContext(new[] { scope }), default);
var jwt = new JsonWebToken(access.Token);
foreach (var claim in jwt.Claims.Where(c => c.Type is "aud" or "oid" or "appid" or "azp" or "appidacr" or "azpacr" or "roles"))
{
    Console.WriteLine($"{claim.Type}: {claim.Value}");
}
```

Run `dotnet build` first. With three arguments the program uses the temporary secret. A fourth argument selects the certificate file.
Each `dotnet run` starts a new process, so it cannot reuse an access token from the previous run's in-memory cache.
Check `az account show` and confirm the lab tenant before continuing.
Stop on any failed command and clean up only the objects you created.

### 2. Get a token with a temporary secret

Use two new registrations. The API identifies the audience; only the scheduler needs a credential.
Keep the API's default **Assignment required? No** setting. Record both application IDs as soon as they are created.

```powershell
$tenant = az account show --query tenantId -o tsv
$api = az ad app create --display-name identity-book-ch07-api --sign-in-audience AzureADMyOrg --query appId -o tsv
$api
az ad app update --id $api --identifier-uris "api://$api"
az ad sp create --id $api --output none
$client = az ad app create --display-name identity-book-ch07-scheduler --sign-in-audience AzureADMyOrg --query appId -o tsv
$client
az ad sp create --id $client --query id -o tsv
```

The last command prints the scheduler's **service principal object ID**. Predict which claim will match it.

```powershell
$expiry = [DateTime]::UtcNow.AddHours(2).ToString("yyyy-MM-ddTHH:mm:ssZ")
$env:LAB_SECRET = az ad app credential reset --id $client --append --display-name ch07-secret `
  --end-date $expiry --query password -o tsv
try { dotnet run --no-build -- $tenant $client $api }
finally { Remove-Item Env:LAB_SECRET -ErrorAction SilentlyContinue }
```

### 3. Use a certificate, then retire the secret

`--append` preserves the existing credential. The CLI writes the certificate **and private key** to a local PEM file.
Keep that file private and note its exact path for cleanup.

```powershell
$pem = az ad app credential reset --id $client --append --create-cert --end-date $expiry `
  --query fileWithCertAndPrivateKey -o tsv
if (!$pem -or !(Test-Path -LiteralPath $pem)) { throw "No lab certificate file. Stop here." }
dotnet run --no-build -- $tenant $client $api $pem
```

Compare the claims. Only after the certificate run succeeds, verify `$client` against the recorded scheduler ID.
Remove just the test password by its key ID and run the certificate path again in a fresh process:

```powershell
$keyId = az ad app credential list --id $client --query "[?displayName=='ch07-secret'].keyId | [0]" -o tsv
if (!$keyId) { throw "Test password not found. Check the client ID." }
az ad app credential delete --id $client --key-id $keyId
az ad app credential list --id $client --query "length(@)" -o tsv
dotnet run --no-build -- $tenant $client $api $pem
```

**Verification.** Compare audience, client ID, principal ID and authentication method across the three runs.
The password count should be zero on the last run. Why is there no `roles` claim in this lab, unlike the end of chapter 5?

**Cleanup.** Check the directory and recorded IDs. Run only the lines for objects created in this session.
Delete the generated PEM even if the last token request failed.

```powershell
az ad app delete --id $client
az ad app delete --id $api
Remove-Item -LiteralPath $pem
Set-Location ..
```

### Optional — Let GitHub Actions read one resource group 🔴

Use an approved disposable GitHub repository and lab tenant only. This is independent of the certificate exercise.
If you cannot protect the environment or grant Reader on an isolated group, follow the worked example instead.

1. In your test repository create a `Lab` environment. Restrict deployments to the protected default branch and require approval where available.
2. Register a **new** single-tenant client in the Azure portal. Do not add a password or certificate.
   Under **Certificates & secrets > Federated credentials > Add credential**, choose **GitHub Actions deploying Azure resources**.
   Enter your own owner and repository, select **Environment**, enter `Lab`, and name the rule `parcel-lab`.
   Verify the issuer, exact subject and audience against [your repository's OIDC format](https://docs.github.com/actions/reference/security/oidc).
   Do not broaden a mismatch to trust the entire repository.
3. Have the lab scope owner assign this client's service principal **Reader** on `rg-identity-book` only, using **Access control (IAM)** on the group.
   Record the assignment and registration IDs. Set repository variables `AZURE_CLIENT_ID`, `AZURE_TENANT_ID` and `AZURE_SUBSCRIPTION_ID` to the lab IDs.
4. In that repository, put this workflow in `.github/workflows/parcel-lab.yml` on the approved default branch.
   Use **Actions > Parcel lab > Run workflow** on that branch.

```yaml
name: Parcel lab
on: workflow_dispatch
permissions:
  id-token: write
jobs:
  read:
    environment: Lab
    runs-on: ubuntu-latest
    steps:
      - uses: azure/login@v2
        with:
          client-id: ${{ vars.AZURE_CLIENT_ID }}
          tenant-id: ${{ vars.AZURE_TENANT_ID }}
          subscription-id: ${{ vars.AZURE_SUBSCRIPTION_ID }}
      - run: az group show --name rg-identity-book --query location -o tsv
```

**Verification.** The login step authenticates the application. The second step should print the group's location.
Explain which step relies on the federated credential and which relies on Reader.

**Cleanup.** Disable the test workflow, remove the exact Reader assignment and delete the disposable app registration and its trust.
Remove only the workflow, variables and environment you created for this exercise.

---

# Chapter 8 — Managed identities

*Module: [Managed identities](../08-managed-identities.md)*

## Part A — Explain the decision

1. Blue replaces its workers during deployment. Why might it keep a user-assigned identity?
2. Which ID attaches the identity, which selects it in code and which receives Reader?
3. Why might a worker obtain an ARM token but still get a 403?

## Part B — Attach, grant, use 🔴

Use an approved scratch group and a **new** lab identity. No VM is needed to create the identity and grant it access.
If you cannot create assignments, use the sample records in the answer book.
Check the active subscription and stop on any failed command. Record the returned resource and role assignment IDs for cleanup.

```powershell
$scope = az group show -n rg-identity-book --query id -o tsv
$name = "identity-book-reader-$([guid]::NewGuid().ToString('N').Substring(0,8))"
$mi = az identity create -g rg-identity-book -n $name -o json | ConvertFrom-Json
$mi | Select-Object id, clientId, principalId
```

Check the subscription, scope and returned identifiers before granting Reader.

```powershell
$assignment = az role assignment create --assignee-object-id $mi.principalId --assignee-principal-type ServicePrincipal `
  --role Reader --scope $scope -o json | ConvertFrom-Json
$assignment | Select-Object id, principalId, scope
```

**Verification.** Match the assignment's principal to the identity. What have you created and what is still missing on the host?
Could a program on your laptop now use `ManagedIdentityCredential` for this identity?

**Optional host check.** Only on an approved disposable Azure VM, attach this identity under **Identity > User assigned**.
In a separate CLI session on that VM with no developer login, substitute its client ID and the lab subscription ID:

```powershell
$clientId = Read-Host "Attached identity's client ID"
$subscription = Read-Host "Lab subscription ID"
az login --identity --client-id $clientId --output none
az group show --subscription $subscription --name rg-identity-book --query location -o tsv
```

The location proves the read. An attachment or a successful sign-in alone does not.
If you have no test host, use the answer book's example and do not provision a VM just for this lab.

**Cleanup.** If used, sign out of the VM's isolated CLI session and detach only the test identity.
Back in your original shell, verify the recorded IDs and remove the assignment before the identity.

```powershell
az role assignment delete --ids $assignment.id
az identity delete --ids $mi.id
```

---

# Chapter 9 — Authorization models

*Module: [Authorization models](../09-authorization-models.md)*

## Part A — Explain the decision

1. Does owning a subscription let you grant an Entra app role to the scheduler? Why?
2. Does Reader on a storage account let the worker read blob contents through Azure RBAC?
3. Why can a new direct Reader assignment work without a new token, while a new app role needs a fresh token?

## Part B — Which grant permits the read? 🟢

Inspect the built-in roles without assigning them:

```powershell
foreach ($role in 'Reader', 'Storage Blob Data Reader') {
  $role
  az role definition list --name $role --query "[0].permissions[0].{management:actions,data:dataActions}" -o json
}
```

Now use these fictional assignments. Assume no other grants, conditions or deny assignments.

- At subscription scope the worker has **Reader**.
- At site 17's resource group a custom role permits resource-group and tag reads, but excludes tag reads through `notActions`.

Can the worker read tags at site 17? Can it read blob contents? What changes if the subscription assignment is removed?
Choose a grant for reading blobs in just one container. Would that grant let the worker start an inventory refresh through `parcel-ops`?

**Verification.** Name the operation, granting role and scope for each allowed read. No cleanup.

---

# Chapter 10 — Calling Azure (outbound)

*Module: [Outbound clients](../10-calling-azure-outbound.md)*

## Part A — Explain the decision

1. Why can a successful local run tell you little about the deployed worker's permissions?
2. Does a 403 make `DefaultAzureCredential` try the next identity?
3. What should a service reuse across requests, and what should it leave to the SDK?

## Part B — Read one group as a known caller 🟢

Use a signed-in lab account with read access. Check `az account show` first.

```powershell
$groupId = az group show -n rg-identity-book --query id -o tsv
az group show -n rg-identity-book --query location -o tsv
dotnet new console -o identity-book-ch10
Set-Location .\identity-book-ch10
dotnet add package Azure.Identity
dotnet add package Azure.ResourceManager
```

Replace `Program.cs` with this code:

```csharp
using Azure.Core;
using Azure.Identity;
using Azure.ResourceManager;

TokenCredential credential = args.Length == 1
    ? new AzureCliCredential()
    : new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(args[1]));
var arm = new ArmClient(credential);
var group = arm.GetResourceGroupResource(new ResourceIdentifier(args[0]));
var response = await group.GetAsync();
Console.WriteLine(response.Value.Data.Location);
```

Run `dotnet run -- $groupId` locally. Compare the location with the CLI result.
On a supported Azure host with an attached test identity, the second argument would be that identity's client ID.
You can explain the deployed path without a host: predict the result if the identity is missing, then if it is attached but lacks Reader.

**Verification.** Identify which line actually reads the group and which configuration selects the caller.
Without .NET, do the two CLI reads and trace the SDK calls on paper.
**Cleanup.** Return to the parent folder with `Set-Location ..`. No Azure objects were created.

---

# Chapter 11 — Cross-tenant and multi-tenant

*Module: [Cross-tenant patterns](../11-cross-tenant-and-multitenant.md)*

## Part A — Explain the decision

1. What stays the same when Green provisions Blue's application? What gets a new object ID?
2. Why can a valid issuer still represent a customer you must refuse?
3. Which company can replace the worker's credential? Which can withdraw Reader in Green?

## Part B — Trace a customer read 🟢

Use the [sample identifiers](../15-reference.md#the-running-scenarios-identifiers). No second tenant is required.
Blue's `parcel-exchange` managed identity authenticates `parcel-inventory`. Green grants Reader on one group.

1. Find the error in this proposed Green assignment: `principalId = 55555555-…`, `role = Reader`, `scope = Green's inventory group`.
2. Follow the callback in module 11. Name the principal, issuing tenant and audience of each of the two tokens.
3. The exchange succeeds but the group read returns 403. Which record would you check first?

**Optional local check.** If you have directory read access, compare the home tenant of Microsoft Graph with the local directory.

```powershell
az account show --query tenantId -o tsv
az ad sp show --id 00000003-0000-0000-c000-000000000000 `
  --query "{application:appId, localObject:id, homeTenant:appOwnerOrganizationId}" -o json
```

**Verification.** Explain why a foreign application can have a local service principal without a local app registration.
No cleanup.

---

# Chapter 12 — Conditional Access and CAE

*Module: [Conditional Access and CAE](../12-conditional-access-and-cae.md)*

## Part A — Explain the decision

1. Why can an unexpired access token be refused?
2. Who can satisfy an interactive challenge when a middle tier calls Graph on behalf of an operator?
3. Why must the portal not switch to the scheduler's identity after a refusal?

## Part B — Choose the next action 🟢

Use these abbreviated observations. No policy changes, login attempts or live tokens are needed.

| Case | Observation |
|---|---|
| A | A trusted API returns `401` and a Bearer challenge with `error="insufficient_claims"` and a `claims` value. |
| B | Entra blocks the request under a location policy. The diagnostic record includes `AADSTS53003`. |
| C | `parcel-ops` authenticates the operator but returns `403` because the operator is not assigned to site 17. |

For each, write the next action and one thing the client must not do.
For A, trace the return path if the challenge originated downstream during an on-behalf-of call.

**Verification.** Only one case calls for a claims-aware token request. Explain when to stop retrying. No cleanup.

---

# Chapter 13 — The identity threat model

*Module: [`13-identity-threat-model.md`](../13-identity-threat-model.md)*

## Part A — Explain the decision

1. What is the difference between an excessive permission and a permission that no longer has a purpose?
2. Why review registration owners even when all applications use federation?
3. Which logs would you consult for a new credential, a workload sign-in and an Azure role assignment?

## Part B — Reconcile an access review 🟢

**The invariant:** a grant should have an owner and a current operation that needs it.
An unfamiliar display name is not evidence of an orphan, and a familiar name is not evidence of a justified grant.

Use this fictional export from Blue's lab. The review date is 1 June. The application owner has confirmed that the inventory
worker reads group membership and one resource group. The scheduler calls the API and never reads the directory.

| Record | Principal | Evidence |
|---|---|---|
| A | Retired worker | Reader on the test group. Display name unresolved. The retirement record names the same principal ID. |
| B | Inventory worker | Contributor at subscription scope and Reader on the inventory group. |
| C | Inventory worker | Certificate expiring on 20 June. The runbook says migration to a managed identity finished in May. |
| D | Scheduler | Microsoft Graph `Application.ReadWrite.All`. Its only scheduled task starts an inventory refresh. |
| E | Inventory application | Six owners. Two moved to a different product last quarter. |
| F | Operations team | Three human users with Contributor at subscription scope. One has a documented deployment responsibility. |

**Steps.**

1. Choose the two records you would investigate first. Explain the consequence of leaving each unchanged.
2. For one record, identify missing evidence that might change your recommendation.
3. Write one finding: principal, evidence, proposed change, responsible owner and a required operation to verify afterwards.

**Verification.** A second engineer should be able to check your reasoning without changing a grant.
Use the worked answers to compare the other records. No cleanup.

---

# Chapter 14 — Diagnostics

*Module: [Diagnostics](../14-diagnostics-and-error-codes.md)*

## Part A — Explain the decision

1. How do you tell whether Entra or the resource refused a request?
2. Which error field should application code use, and which fields should you retain for diagnosis?
3. Why does a successful test using your own CLI session not settle a worker's 403?

## Part B — Find the first failing operation 🟢

These are separate incidents. Use the [reference](../15-reference.md) if needed.

| Case | Evidence |
|---|---|
| A | Token endpoint: `error=invalid_client`, `error_codes=[7000215]`. The scheduler's configuration points to a secret ID. |
| B | `parcel-ops` returns 401. The request was for `https://graph.microsoft.com/.default`. |
| C | `parcel-ops` accepts the job. ARM returns 403 for the inventory group. The worker reports principal `dddddddd-…`; Reader at that scope names `55555555-…`. |

For each, name the component that refused the request, the next check and the smallest justified correction.
For C, use the [identity inventory](../15-reference.md#the-running-scenarios-identifiers) before deciding whether to change code or access.

**Verification.** Describe one successful operation that would confirm each fix under the intended identity.
Do not create broken credentials, change permissions or copy real tokens. No cleanup.

---

# Capstone — Design, build and review a secretless service identity 🟢

*Modules 02–14. Budget two to three hours.*

Design the identities, trace a request and challenge one assumption. The Azure build in part 2 is optional.

## The brief

You are building **`parcel-ops`**, the Parcel Desk inventory service from module 01. It:

- runs on Azure compute in your tenant;
- exposes an HTTP API called by **one** scheduler application and by an operations team through a portal;
- calls **Microsoft Graph** to read group membership;
- calls **ARM** to read metadata about one site resource group in Blue's subscription;
- must eventually inventory a customer resource group in Green's tenant;
- must use **no stored application passwords or certificate keys**. Approved workload identity federation is available.

## Part 1 — Design (write it down, ~40 minutes)

Answer each in a short paragraph, naming the mechanism and the module it comes from.

1. **How many identities does this service have, and what kind is each?** Justify system-assigned versus
   user-assigned.
2. **How does it authenticate outbound to Graph and to ARM?** Give the credential type and the exact
   scope strings.
3. **How does it authenticate outbound to a customer tenant**, given the credential ban? Name every
   object involved and the trust relationship between them.
4. **How does it authorize inbound callers?** Give separate answers for the scheduler and for
   the humans, and name the claim each is distinguished by.
5. **What permissions does each identity need**, at what scope, granted by whom — and what is the
   narrowest form of each?
6. **What happens on the day a credential is believed compromised?** Walk through it. If the answer is
   "nothing, there is no credential," say which components make that true.

## Part 2 — Trace the implementation

Reuse the validation branch in module 06 and the resource-group read in module 10.
Explain which credential supplies the read in Blue and what changes for Green in module 11.
Show where the portal handles a claims challenge. A daemon must not open a sign-in prompt.

**Optional build in a disposable tenant 🔴.** You can verify the home-tenant trust without a customer tenant or a role grant.
Confirm `az account show` points to the lab. Use a new empty scratch folder and record both returned IDs.
Stop on a failed command and remove only resources you created.

```powershell
$tenant = az account show --query tenantId -o tsv
$suffix = [guid]::NewGuid().ToString('N').Substring(0,8)
$mi = az identity create -g rg-identity-book -n "identity-book-exchange-$suffix" -o json | ConvertFrom-Json
$mi.id
$labAppId = az ad app create --display-name "identity-book-inventory-$suffix" `
  --sign-in-audience AzureADMultipleOrgs --query appId -o tsv
$labAppId
```

Create the trust on the **application**. Compare its subject with the managed identity's principal ID.

```powershell
@{
  name      = 'parcel-exchange'
  issuer    = "https://login.microsoftonline.com/$tenant/v2.0"
  subject   = $mi.principalId
  audiences = @('api://AzureADTokenExchange')
} | ConvertTo-Json | Set-Content -LiteralPath .\parcel-exchange.json -Encoding utf8
az ad app federated-credential create --id $labAppId --parameters '@parcel-exchange.json' --output none
az ad app federated-credential list --id $labAppId --query "[].{issuer:issuer,subject:subject,audiences:audiences}"
az ad app show --id $labAppId --query "{secrets:length(passwordCredentials),certs:length(keyCredentials)}"
```

**Verification.** Expect one matching trust and zero passwords and certificates.
This proves configuration only. What host attachment, customer-side principal and grant would a real read still need?

**Cleanup for the optional build.** Check the tenant and both IDs against your record, then delete just the temporary objects and file you created.

```powershell
az ad app delete --id $labAppId
az identity delete --ids $mi.id
Remove-Item -LiteralPath .\parcel-exchange.json
```

## Part 3 — Review the design

Use module 13's checklist. Pick one unnecessary grant or unverified assumption.
Name the responsible owner and a test that would confirm your proposed correction.
Finish by explaining how you would distinguish a failed token exchange from an ARM refusal, using module 14.
Reconcile any earlier lab resources with the [cleanup checklist](../SETUP.md#cleanup).
