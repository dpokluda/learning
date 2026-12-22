# SETUP — what you need before Module 01

Most labs are **online**: real `az` CLI, Microsoft Graph calls and `Azure.Identity` code against a test tenant and subscription.
Some exercises use supplied records so that you can compare your decisions with a worked answer without changing a shared environment.

Work through this file once. It takes about twenty minutes if you already have Azure access, and rather
longer if you have to request permissions, which is exactly why you should start it on day one.

---

## The short version

You need four things:

1. **Azure CLI 2.89 or newer**, signed in.
2. **An isolated development tenant** where you have explicit permission to create and remove test applications.
3. **A subscription with a scratch resource group** where you may create role assignments and a couple
   of tiny resources.
4. **A few Microsoft Graph permissions**, mostly read-only.

Use a dedicated, empty working directory and a disposable lab subscription. Check `az account show` before each write or cleanup.
Record the exact IDs of objects you create. If a suggested name is already in use, choose another and substitute it throughout.
Never run the cleanup examples against a shared resource group or an existing application.
Use a shell without session recording, and keep generated keys, token values and local configuration out of source control.

If you only have Reader access somewhere, you can still do about half the labs; see
[Working without elevated permissions](#working-without-elevated-permissions) below.

---

## 1. Azure CLI

```powershell
az version
```

You want `azure-cli` at **2.89.0 or later**. Several commands used in the labs — notably
`az ad app federated-credential`, `az ad signed-in-user show`, and the `--assignee-object-id` form of
`az role assignment create` — behave differently or do not exist in older builds.

```powershell
# Windows
winget upgrade --id Microsoft.AzureCLI
# or
az upgrade
```

**No extensions are required.** Everything the labs need is in the core CLI, including `az rest`, which
is how the Graph calls are made. If you have the `azure-devops` extension installed for other work, it
will not interfere.

Sign in, and confirm what you actually signed in *as*:

```powershell
az login
az account show --query "{tenant:tenantId, subscription:name, user:user.name, type:user.type}"
```

That last query matters more than it looks. `type` is `user` when you signed in interactively and
`servicePrincipal` when you signed in with a credential — and module 10's most common trap is code that
works locally because it silently used *your* user identity. Get in the habit of checking.

If you have access to multiple tenants, be explicit rather than relying on the default:

```powershell
az login --tenant <tenant-id-or-domain>
az account set --subscription "<subscription name or id>"
```

---

## 2. Verify the setup works

One command proves the CLI, the login, and network access to Entra all work:

```powershell
az account get-access-token --scope "https://graph.microsoft.com/.default" `
  --query "{type:tokenType, expires:expires_on}"
```

Expected output shape:

```json
{
  "expires": "1786742400",
  "type": "Bearer"
}
```

If that works, decode the token as module 14 will teach you, because it is also a check that your
PowerShell can do base64url:

```powershell
$t = az account get-access-token --scope "https://graph.microsoft.com/.default" --query accessToken -o tsv
$p = $t.Split('.')[1].Replace('-','+').Replace('_','/')
$p = $p.PadRight([math]::Ceiling($p.Length/4)*4, '=')
[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($p)) | ConvertFrom-Json |
  Select-Object aud, iss, tid, oid, idtyp, ver
```

You should see `aud` of `00000003-0000-0000-c000-000000000000` (Microsoft Graph) and a `tid` matching
your tenant. If `idtyp` is absent and there is an `scp` claim, you are signed in as a user — correct for
the labs.

> A note on that token: Graph's own access tokens are issued in a format Graph controls, so some fields
> may look unfamiliar or the payload may not decode cleanly at all. That is expected (module 14). If you
> want a cleanly decodable token for practice, request an ARM one instead:
> `az account get-access-token --scope "https://management.azure.com//.default"` — note the double
> slash, which is correct.

---

## 3. A tenant where you can create app registrations

Roughly half the labs create a throwaway app registration, add a credential to it, and delete it
afterwards. Creating an app registration requires one of:

- **Application Developer** (Entra directory role) — can create applications and manage the ones they
  own. This is the minimum and the one to ask for.
- **Application Administrator** or **Cloud Application Administrator** can administer applications, but those roles alone
  do not authorize granting Microsoft Graph application permissions. Use the read-only path if you lack an approved administrator for that step.
- **Global Administrator** — do not ask for this to read a book.

Check what you have:

```powershell
az rest --method get --url "https://graph.microsoft.com/v1.0/me/memberOf?`$select=displayName,id" `
  --query "value[].displayName"
```

(The backtick before `$select` is required in PowerShell, which would otherwise expand it as a
variable. You will see that pattern throughout the labs.)

Then confirm you can actually create one:

```powershell
az ad app create --display-name "identity-book-smoketest" --sign-in-audience AzureADMyOrg `
  --query "{appId:appId, objectId:id}"
```

If that succeeds, delete it again — you will create a proper one in the module 02 lab:

```powershell
az ad app delete --id <appId>
```

If it fails with `Insufficient privileges to complete the operation`, you do not have the directory
role. That is the first blocker to go and ask about.

**If your tenant is corporate**, expect two additional constraints that the book discusses at length.
Application management policies may forbid creating client secrets or long-lived credentials
(module 07), and Conditional Access may require MFA for the CLI (module 12). Neither prevents you from
reading the book; both change which labs you can complete, and each lab says so.

---

## 4. A scratch resource group

Use an isolated group for the resource reads, managed identity and scoped Reader assignment.
No VM or Key Vault is required. The optional host check in module 08 uses an existing approved test VM.

```powershell
$rg = "rg-identity-book"
az group create -n $rg -l westus2 --tags purpose=learning autodelete=true
```

Creating the group requires permission at subscription scope. If one is already provided, use it instead.
Resource creation and role assignments require different permissions. For example, Contributor can create an identity,
while a scope owner can grant it Reader. Inspect the scope and inherited access before asking for changes:

```powershell
az role assignment list --assignee (az ad signed-in-user show --query id -o tsv) `
  --query "[].{role:roleDefinitionName, scope:scope}" -o table
```

---

## 5. Microsoft Graph permissions

Most labs access Microsoft Graph as the signed-in user through the CLI. Both the client's delegated permissions
and your directory privileges matter. An Azure subscription role does not confer directory access.

Module 05 uses the Azure portal, PowerShell 7.1 or newer and two disposable, single-tenant app registrations.
The scheduler needs a temporary credential and an authorised administrator to grant `Inventory.Refresh.All` on your test API.
It needs no Microsoft Graph permission. You use your own CLI sign-in to read the assignment.
Only the optional extension grants `Application.Read.All` on Microsoft Graph to a separate test client.
Obtain explicit approval for that grant in an isolated lab directory or use the worked output instead.
See [Grant tenant-wide admin consent](https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent).

For reference, the permissions the labs touch and why:

| Permission | Type | Used for | Who grants |
|---|---|---|---|
| `User.Read` | Delegated | `az ad signed-in-user show` | Already consented for the CLI |
| `Directory.Read.All` | Delegated | `getByIds`, reading service principals and grants | Usually already consented; else an admin |
| `Application.Read.All` | Application | Optional module 05 extension only, read applications in an isolated test tenant | An authorized administrator such as a Privileged Role Administrator |
| Manage a lab application you own | Delegated CLI operation | Module 07, credential management | Requires appropriate application management rights, not a new application grant to the test app |
| `AuditLog.Read.All` | Delegated | Optional sign-in log lookup in module 14 | Appropriate directory access and an Entra ID P1 or P2 licence |

Module 14's exercise uses supplied incident records and needs no access to sign-in logs.

---

## 6. Optional: .NET for the SDK labs

The runnable clients in modules 07 and 10 use the .NET SDK. Check your version:

```powershell
dotnet --version          # 8.0 or later
```

Both projects use `Azure.Identity`. Module 07 adds `Microsoft.IdentityModel.JsonWebTokens` for inspecting your lab API's claims.
Module 10 adds `Azure.ResourceManager` for the group read. The exercise includes the package commands.
Without .NET, use the worked observations for module 07 and the CLI read for module 10.

**Optional GitHub Actions exercise.** Use a disposable repository with a protected test environment, an isolated scratch group
and approval to grant a dedicated test client Reader on that group only. No Azure password or certificate belongs in the repository.

---

## Working without elevated permissions

If you have Reader on a subscription and nothing else, you can still do a useful fraction of the book.
These labs work read-only, inspecting objects that already exist rather than creating new ones:

| Module | Read-only version |
|---|---|
| 01 | Fetch discovery documents and JWKS — no auth at all. |
| 02 | Inspect existing applications and service principals; observe the four GUIDs on something real. |
| 04 | Decode your own tokens for several resources and compare claims. |
| 05 | Compare the three worked tokens and assignment. If authorised, inspect an existing lab client's `oauth2PermissionGrants` and `appRoleAssignments`. |
| 06 | Decide which of four supplied requests the API should accept. |
| 07 | Compare the worked secret and certificate runs. |
| 08 | Match the three identity IDs to the host, code and role assignment using the supplied records. |
| 09 | Inspect two built-in roles and evaluate overlapping grants. |
| 10 | Compare a group read in the CLI with the same read in the SDK. |
| 11 | Trace a customer read using the sample identifiers. |
| 12 | Decide how to respond to a claims challenge, a policy block and a site denial. |
| 13 | Reconcile the supplied access-review records. |
| 14 | Diagnose the worked responses without creating an application. |

The capstone's design and review require no writes. Its optional build creates a managed identity, an app registration and a federated trust.

---

## Cost

Almost everything in this book is **free**. App registrations, service principals, managed identities,
role assignments, federated credentials, and token requests cost nothing.

Existing compute and GitHub Actions usage can incur charges. Neither is needed for the core exercises.
The optional sign-in log API example requires appropriate licensing.

---

## Cleanup

Each lab identifies its own cleanup steps. Reconcile your list of created IDs with what is left at the end.
First check the subscription, the contents of the scratch group and the candidate application registrations:

```powershell
az account show --query "{tenant:tenantId, subscription:id}"
az resource list -g rg-identity-book --query "[].{name:name, type:type}" -o table
az ad app list --filter "startswith(displayName,'identity-book-')" --query "[].{name:displayName, appId:appId}" -o table
```

A name prefix is not proof of ownership. Delete only the applications whose IDs match your lab record, using
`az ad app delete --id <lab-app-id>` one at a time. If you created the entire group for this lab and confirmed its contents,
run `az group delete -n rg-identity-book` and review the confirmation prompt.

Two cleanup facts worth internalising because the book explains why:

**An application can remain recoverable for 30 days after deletion.** The lab does not require permanent deletion.
An application's display name is not a unique identifier, so use the recorded object ID when checking its lifecycle.

**Deleting a managed identity does not delete its role assignments** (module 08).
Compare the principal IDs and assignment IDs you recorded with the grants remaining at each lab scope.
An unresolved display name on its own is not proof that an assignment belongs to the lab.

---

## Blockers to start on day one

Ordered by how long they typically take to clear:

1. **An Entra directory role** (Application Developer at minimum). Days, if it needs approval.
2. **Owner or User Access Administrator** on a scratch resource group, for the RBAC labs. Days.
3. **A .NET SDK and package feed** for the runnable clients in modules 07 and 10. Worked examples are available without them.
4. **Admin consent** for the custom API role in module 05. Use the read-only alternative if it is unavailable. The Graph extension is optional.

Arrange access to a dedicated lab environment before starting. Do not request a tenant-wide administrator role for a study exercise.

---

## When this works, start reading

Once `az account get-access-token` returns a token and `az ad app create` succeeds, you have everything
the book needs. Open [`00-START-HERE.md`](00-START-HERE.md).
