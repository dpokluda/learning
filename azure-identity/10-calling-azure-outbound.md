# 10 — Calling Azure: Outbound Auth in Code

> *Prereq: modules 03, 07 and 08. You know which flow you need and what credential you hold; this
> module is about writing the code that turns those into an `Authorization` header, correctly, at
> production scale.*

---

## One operation, two possible callers

You need the location of one resource group. On your laptop, Azure CLI has already signed you in.
On the deployed worker, Azure has attached `parcel-reader`. Which part of the program has to change?

The caller changes, not the operation. An Azure SDK client that supports Entra authentication accepts a `TokenCredential`.
The client knows the target service and requests an access token for it. The credential knows how to obtain one.
Neither decides whether the caller may read that group. ARM decides that when it receives the request.

Here is the entire read. `resourceGroupId` is the full Azure resource ID, including the subscription and group.

```csharp
using Azure.Core;
using Azure.Identity;
using Azure.ResourceManager;

static async Task PrintLocationAsync(ArmClient arm, string resourceGroupId)
{
    var group = arm.GetResourceGroupResource(new ResourceIdentifier(resourceGroupId));
    var response = await group.GetAsync();
    Console.WriteLine(response.Value.Data.Location);
}
```

For a local test, construct the client with `new ArmClient(new AzureCliCredential())`.
For the worker, use the identity's **client ID**, not the principal ID used in the Reader assignment:

```csharp
var identity = ManagedIdentityId.FromUserAssignedClientId(managedIdentityClientId);
var arm = new ArmClient(new ManagedIdentityCredential(identity));
await PrintLocationAsync(arm, resourceGroupId);
```

In a long-running service, construct the credential and SDK client once for that identity, then reuse them across requests.[^bestpractice]
Two workers with different permissions should not share a credential just to share a cache.

---

## What `DefaultAzureCredential` chooses

`DefaultAzureCredential` tries a chain of credential sources. You do not need to memorise the order.
You need to know why the same code can run as a different principal when its environment changes.[^defaultcred]

For example, the chain can find a configured application credential in environment variables, a projected workload identity token,
a managed identity on the host or a developer login from an IDE or the CLI.
An unavailable source can give way to another. A configured deployed credential that tries to authenticate and fails can stop the chain.
Do not rely on a fallback to correct a broken deployment.

More importantly, **a 403 from ARM does not send the chain looking for a more privileged identity**.
The credential has already succeeded in getting a token. Now the resource has refused the operation.

For local exploration the chain is convenient. For a repeatable test, select `AzureCliCredential` explicitly.
In production select the specific deployed credential you expect. Pinning `ManagedIdentityClientId` on a chain selects which managed identity
to use *if the chain reaches it*. It does not rule out a different credential earlier in the chain.

---

## When the laptop succeeds and the worker gets a 403

Start by confirming that both runs read the same resource ID. Then compare principals.
An explicit `AzureCliCredential` uses your CLI session. Check `az account show` and, for a signed-in user, `az ad signed-in-user show --query id`.
On the host, check which identity is attached and which client ID your application selected.
Resolve that identity's principal ID and inspect its assignments at the target group, including inherited assignments.

If your account has Reader but the worker does not, a successful local run is exactly what you should expect.
Do not copy a developer login to the host. Identify the required operation and grant the workload only that access through the approved process.

---

## Credential types you will actually reach for

**`ManagedIdentityCredential`** uses an identity available on the Azure host. The application stores no long-lived key.

**`WorkloadIdentityCredential`** — AKS, and any Kubernetes with the federation webhook. Reads
`AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, and `AZURE_FEDERATED_TOKEN_FILE`.

**`ClientCertificateCredential`** authenticates an application using a certificate with a usable private key.
The application registration holds the corresponding public certificate. Those two statements make a useful deployment check:

```csharp
if (!cert.HasPrivateKey)
{
    throw new InvalidOperationException("The inventory worker needs a certificate with a private key.");
}

var credential = new ClientCertificateCredential(tenantId, clientId, cert);
```

`HasPrivateKey` is a necessary check here, not proof of a working deployment.
The service account must be able to use the key and the correct application registration must accept it.
During the overlap in module 07, create the new credential with the intended certificate, confirm a fresh acquisition,
and then reuse that credential. A healthy request made with the old credential's cache proves nothing about the new key.

**`ClientSecretCredential`** — works, and is the thing module 07 argued you should be migrating off.

**`ClientAssertionCredential`** obtains a signed assertion from a callback when the library needs to authenticate the application.
The callback supplies the proof from module 07, not the final API token.
Module 11 uses it when an Azure worker must act as an application that a customer has authorised in a different tenant.

**`OnBehalfOfCredential`** — the OBO flow from module 03, when your API must call downstream as the
user. Takes the incoming user assertion; still requires a client credential of its own.

---

## Token caching, lifetime and refresh

Ask the SDK client to perform the operation each time. The authentication pipeline and credential can reuse a suitable token while it is valid.
The precise cache depends on the credential. A developer credential may delegate caching to its tool.
Do not build a second cache of bearer strings or assume every request makes a network call to Entra.

The same credential can serve both ARM and Graph. It must obtain different access tokens because the recipients are different.
When you make HTTP calls yourself, ask the credential for the appropriate scope before sending the request.
An authentication library can renew an expiring token for the next request. It cannot make an arbitrary interrupted write safe to repeat.

---

## Retry, throttling and failure

Entra throttles token requests, and the SDKs implement retry with exponential backoff plus jitter for
transient failures. Your part is not to fight it:

- **Do not replay a rejected request unchanged.** Check the credential for `invalid_client`.
  A user flow may need a new sign-in instead of another attempt with the same invalid grant.
- **Do retry** genuine transient failures — HTTP 429 with `Retry-After`, 5xx, and network timeouts —
  which the credential already does.
- **Distinguish `CredentialUnavailableException` from `AuthenticationFailedException`.** The first
  means "this credential does not apply here" (no managed identity on this host); the second means "it
  applied but authentication failed." Either matters if this is the only identity your deployment should use.
- **Log the correlation ID.** Entra's error responses carry `correlation_id` and `trace_id`; the SDK
  surfaces them in the exception message. Module 14 shows what to do with them.

A useful production pattern is to acquire one token at startup, before serving traffic, purely as a
readiness check. If the identity is misconfigured you fail to start with a clear error rather than
failing every request with a confusing one.

---

## Calling ARM and Graph by hand

When making an HTTP request without a typed client, look up the scope for the intended recipient:

```
https://management.azure.com//.default      ← note the double slash. Correct.
https://graph.microsoft.com/.default
```

The ARM double slash is not a typo, as module 05 explained: ARM's identifier URI ends in a slash and
`.default` is appended to it. The SDK does this for you; hand-written code frequently does not, and the
resulting `AADSTS500011` ("resource principal not found") sends people hunting for a missing service
principal that exists perfectly well.

From the shell, the equivalent one-liners for a quick check:

```powershell
az account get-access-token --scope "https://management.azure.com//.default" --query expires_on -o tsv
az account get-access-token --resource-type ms-graph --query expires_on -o tsv
```

Use `expires_on` (POSIX seconds, UTC) rather than `expiresOn` (a local-time string) in any script that
does arithmetic; the local-time form has caused real outages at daylight-saving boundaries.

---

## Things that will bite you

**Changing identity to fix a missing grant.** Verify which principal made the failed request before editing the role assignment.

**Testing only token acquisition.** A token request cannot prove the workload has permission to read the intended resource.
Test a representative, non-destructive operation at the intended scope.

**Expecting a certificate to work because it loaded.** The process needs signing access, and Entra must recognise the public key.

---

## Before you move on

Explain how to run the same resource-group read under your own account and then a managed identity.
Which configuration changes, which code stays the same and what would a 403 tell you?

Now Green wants Blue to read a resource group in Green's directory.
[Module 11](11-cross-tenant-and-multitenant.md) shows how to change the identity used for that read without changing the read itself.

---

### Sources

[^defaultcred]: **`DefaultAzureCredential` — Azure Identity client library for .NET** (Microsoft Learn):
<https://learn.microsoft.com/dotnet/api/overview/azure/identity-readme> — the credential chain and its
order, `ExcludeInteractiveBrowserCredential`, `ManagedIdentityClientId`, the removal of
`SharedTokenCacheCredential`, and the 1.10.1 behaviour change distinguishing developer-tool from
deployed-service credential failures.

[^bestpractice]: **Azure Identity best practices** (Microsoft Learn):
<https://learn.microsoft.com/dotnet/azure/sdk/authentication/best-practices> — reuse a single
credential instance, do not cache tokens yourself, and use a specific credential rather than
`DefaultAzureCredential` in deployed services.
