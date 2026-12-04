# 03: Entra ID, Managed Identities, and Zero-Secret Auth

At Microsoft, storing a client secret, connection string, or storage account key in configuration or environment variables is an architectural defect.
Every service-to-service call, database connection, Key Vault unwrap, and cross-tenant customer resource projection on Azure authenticates through **Microsoft Entra ID** (formerly Azure Active Directory) using short-lived cryptographic tokens.
Yet many production outages on Azure are self-inflicted identity outages: a developer registers `DefaultAzureCredential` carelessly in production and hits `0-retry` fail-fast timeouts during a transient host blip, instantiates `ManagedIdentityCredential` per HTTP request and triggers `HTTP 429` throttling on the local Instance Metadata Service (`IMDS`) or Entra ID, confuses an **Application Object** with a **Service Principal**, or fails to scope cross-tenant delegation cleanly when operating inside a customer's subscription.
This module breaks down Entra ID's object model, the exact mechanics of `IMDS` and Workload Identity Federation, production `Azure.Identity` C# patterns, On-Behalf-Of (`OBO`) delegation, and Managed Resource Group (`MRG`) cross-tenant security.

> **Prerequisite:** [Module 01: Azure Fabric Hierarchy and ARM Architecture](./01-azure-fabric-hierarchy-and-arm-architecture.md) (and [`../principal-software-engineer/Module 12`](../principal-software-engineer/12-distributed-identity-authorization-and-cryptography.md) for general OIDC/JWT fundamentals).

---

## 1. Entra ID's two-tier identity model: Application Objects vs Service Principals

When engineers talk loosely about "an Entra app," they often conflate two distinct directory objects whose separation is the entire key to multi-tenant SaaS architecture on Azure[^entra-mi]:

```
HOME TENANT (SaaS Provider Tenant: Meridian Corp)          CUSTOMER TENANT B (Contoso Financial)
+--------------------------------------------------+       +--------------------------------------------------+
|  1. Application Object (Global Blueprint)        |       |  (No Application Object here!)                   |
|     * appId (Client ID): 11111111-aaaa-...       |       |                                                  |
|     * Defines Redirect URIs, App Roles, Scopes   |       |                                                  |
|                      |                           |       |                                                  |
|                      v (Instantiates locally)    |       |  (Instantiates upon Admin Consent / Onboarding)  |
|  2. Service Principal (Local ObjectId: AAAA-...) |------>|  3. Enterprise Service Principal (ObjectId: BBBB)|
|     * Holds RBAC assignments in Meridian Tenant  |       |     * Same global appId: 11111111-aaaa-...       |
+--------------------------------------------------+       |     * Different local ObjectId (PrincipalId)!    |
                                                           |     * Customer grants RBAC to ObjectId BBBB      |
                                                           +--------------------------------------------------+
```

Read the two sides of that diagram carefully:
- **Application Object (`appId` / Client ID)**: Lives in **exactly one** home Entra tenant (where the application was registered). It acts as the global class definition or manifest: declaring the app's globally unique `appId`, published OAuth2 scopes, App Roles, and federated credentials. You never grant Azure RBAC permissions directly to an Application Object!
- **Service Principal (`id` / Object ID / `principalId`)**: The concrete *instance* of that Application Object projected inside a specific Entra tenant. Every single-tenant app has one Service Principal in its home tenant; a multi-tenant SaaS application has **one Application Object** in the provider's home tenant and **thousands of Service Principals** (one inside every customer Entra tenant that consents to or onboards the service), all sharing the same global `appId` while each carrying a **distinct tenant-local `ObjectId`**!
  Whenever you create an Azure `RoleAssignment` over ARM (`Microsoft.Authorization/roleAssignments`), the `principalId` property in the ARM payload is **always the tenant-local Service Principal `ObjectId`**, never the `appId`.

Equally important is separating **three distinct authorization planes** on Azure that beginners constantly mix up:
1. **Entra Directory Roles** (e.g., `Global Reader`, `Application Administrator`): Govern mutations to Entra directory objects (`Users`, `Groups`, `App Registrations`) via Microsoft Graph.
2. **Azure RBAC `actions` (Control Plane)**: Govern ARM management operations (`Microsoft.Storage/storageAccounts/write`, `Microsoft.KeyVault/vaults/read`) enforced at the ARM front door (Module 01).
3. **Azure RBAC `dataActions` (Data Plane)**: Govern runtime operations inside the resource itself (`Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read`, `Microsoft.KeyVault/vaults/keys/wrap/action`), enforced by the target service's Data Plane using the caller's Entra JWT! Having `Contributor` (`actions: ["*"]`, `dataActions: []`) on a Key Vault or Cosmos DB account in modern RBAC mode lets you *delete the vault in ARM*, yet gives you **zero permission to read a single secret or document on the Data Plane**!

---

## 2. Managed Identities (`IMDS` vs Workload Identity Federation) and `Azure.Identity` in C#

How does an Azure VM, App Service worker, or AKS pod obtain an Entra access token without any secret on disk?
Azure provides two Managed Identity lifecycles and two underlying attestation transports[^entra-mi][^az-id-bp]:

| Lifecycle Variant | Identity Lifetime & Sharing | Best Principal Use Case |
| --- | --- | --- |
| **System-Assigned Managed Identity** | `1:1` tied to one Azure resource (VM, AKS cluster); created with the resource and **automatically deleted from Entra when the resource is deleted**. | Single-host workloads that never share permissions across stamp replacements. |
| **User-Assigned Managed Identity (`UAMI`)** | Standalone ARM resource (`Microsoft.ManagedIdentity/userAssignedIdentities/{name}`) with an independent lifecycle; can be attached to **hundreds of VMs/pods across blue-green stamp upgrades**. | **Default choice for Principal services**: pre-grant RBAC/Key Vault permissions once to the `UAMI`, then swap compute scale sets freely without re-propagating RBAC! |

Under the hood, the workload acquires tokens through one of two local attestation mechanisms:
1. **Azure Instance Metadata Service (`IMDS`, `http://169.254.169.254/metadata/identity/oauth2/token`)**: On Azure VMs and VM Scale Sets, `169.254.169.254` is a non-routable link-local IP intercepted directly by the Azure hypervisor host agent (requiring header `Metadata: true` to defeat SSRF proxies). The host knows cryptographically which VM made the packet request and returns a signed Entra access token (`typically valid for 8 to 24 hours` for managed identities!).
2. **Workload Identity Federation (AKS / Kubernetes OIDC)**: In multi-pod Kubernetes clusters where pods should *not* all share the underlying VM node's `IMDS` identity, Kubernetes mounts a short-lived projected ServiceAccount JWT into the pod filesystem (`AZURE_FEDERATED_TOKEN_FILE`), and `WorkloadIdentityCredential` exchanges that Kubernetes OIDC assertion directly with Entra ID for a `UAMI` access token with zero node-level privilege bleed.

### Three Critical `Azure.Identity` Traps in Production C# Services

Microsoft's official `Azure.Identity` engineering guidance highlights three subtle failure modes that cause real severity-one incidents in `.NET` services[^az-id-bp]:

1. **Trap 1: Using Unconstrained `DefaultAzureCredential` in Production (`Non-Determinism + Fail-Fast Zero Retries!`)**:
   `DefaultAzureCredential` chains developer credentials (`Environment`, `WorkloadIdentity`, `ManagedIdentity`, `VisualStudio`, `AzureCli`, ...) sequentially.
   In production, this creates **two** severe hazards[^az-id-bp]:
   - *Privilege Drift*: If `ManagedIdentityCredential` fails transiently on a VM where an engineer once ran `az login`, `DefaultAzureCredential` silently falls through to `AzureCliCredential` and starts executing production requests under that human's identity!
   - *Zero-Retry "Fail Fast" Mode*: By default (unless `AZURE_TOKEN_CREDENTIALS=ManagedIdentityCredential` is set on `Azure.Identity >= 1.16.0`), `DefaultAzureCredential` runs `ManagedIdentityCredential` in **"Fail fast" mode with zero retries** so local developers don't wait on `169.254.169.254` timeouts! In contrast, instantiating **`ManagedIdentityCredential` directly** (using `ManagedIdentityId.FromUserAssignedClientId(clientId)`) activates **"Resilient mode"**: up to **5 retries starting at `0.8 seconds` with exponential backoff**[^az-id-bp]!
2. **Trap 2: Instantiating `TokenCredential` per Request (`HTTP 429` Entra & `IMDS` Throttling)**:
   The MSAL in-memory token cache lives *inside* the `TokenCredential` instance.
   If a controller creates `new ManagedIdentityCredential(...)` on every incoming HTTP call at `2,000 RPS`, every single request bypasses the cache and hammers `IMDS` / Entra ID, instantly triggering **`HTTP 429 Too Many Requests`** throttling[^az-id-bp]!
   **Always register both your `TokenCredential` and your Azure SDK clients as process-wide Singletons** (`builder.Services.AddAzureClients(...)` with `UseCredential(...)`)[^az-id-bp][^az-sdk-thread].
3. **Trap 3: Ignoring `AccessToken.RefreshOn` When Writing Custom Token Caches**:
   Managed identity tokens often live for hours (`ExpiresOn`), and include an earlier **`RefreshOn`** timestamp (for example, halfway through the token's lifetime)[^az-id-bp].
   If you cache a custom token until `ExpiresOn` expires across 500 worker pods, all 500 pods block request threads simultaneously at expiration (a token stampede), and if `IMDS` has a 2-minute maintenance blip right at `ExpiresOn`, your service goes down!
   Refreshing **proactively in the background as soon as `utcNow >= token.RefreshOn`** (using `Singleflight` coalescing while continuing to serve the still-valid current token if refresh fails!) gives your Data Plane hours of static-stability cushion against `IMDS` or Entra blips[^az-id-bp].

---

## 3. On-Behalf-Of (`OBO`) vs App Roles, and Managed Resource Group (`MRG`) cross-tenant delegation

When Service A calls Service B inside Azure, choose carefully between **Application Permissions (App Roles)** and **Delegated Permissions (`On-Behalf-Of / OBO`)**:
- **Service-to-Service App Roles (Client Credentials / Managed Identity)**: Service A authenticates *as itself* (`sub == oid` of Service A's Managed Identity; no user claims). Entra injects `"roles": ["Telemetry.Ingest"]` into the JWT if Service A's Service Principal was assigned that App Role on Service B. Never trust the caller based solely on `"iss"` (same tenant); always enforce both **`aud` (Service B's URI)** and the required **`roles` claim**!
- **On-Behalf-Of (`OBO`) Flow**: A human user calls `Meridian ARM/Portal API` (`Service A`), which needs to read a policy definition from `Customer Graph / Key Vault` (`Service B`) *using only the permissions that specific human user holds*. If Service A used its own privileged Managed Identity, any low-privilege user could trick Service A into reading secrets the user cannot see (**Confused Deputy**)! Instead, Service A exchanges the inbound user JWT (`aud = Service A`) at Entra's token endpoint (`grant_type=urn:ietf:params:oauth:grant-type:jwt-bearer`, `requested_token_use=on_behalf_of`) for a downstream JWT (`aud = Service B`) preserving the user's `oid`/`scp` identity.

Finally, how does **`Microsoft.Meridian`** deploy and operate isolated Data Plane containers and storage *inside a regulated banking customer's own Azure Subscription* without asking the bank for a Service Principal secret?
Through **Azure Managed Applications and Managed Resource Groups (`MRG`)**:
1. In the bank's subscription, deploying `Microsoft.Solutions/applications` (or an RP with linked Managed Resource Group semantics) creates two resource groups: an **Application Resource Group** (holding the logical application pointer) and a **Managed Resource Group (`MRG`)** holding the actual Cosmos DB / Storage / Container infrastructure inside the customer's subscription.
2. Azure automatically places a system **`denyAssignment`** on the `MRG` (preventing customer scripts from accidentally modifying or breaking internal stamp wiring while letting the customer audit every byte and hold billing/key custody) and projects an explicit **cross-tenant RBAC delegation** granting Meridian's home-tenant Service Principal scoped access **strictly to that single `MRG`**.

Let us implement a production-grade, dependency-free C# **Proactive `RefreshOn` Singleflight Token Cache** and **Cross-Service Audience + AppRole Validator** to prove these exact identity invariants:

```csharp
public readonly record struct SimulatedAccessToken(
    string Token,
    DateTimeOffset RefreshOn,
    DateTimeOffset ExpiresOn);

public interface ITokenSource
{
    Task<SimulatedAccessToken> AcquireTokenAsync(string scope, CancellationToken cancellationToken);
}

public sealed class ResilientProactiveTokenCache
{
    private readonly ITokenSource _source;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _refreshGate = new SemaphoreSlim(1, 1);
    private SimulatedAccessToken? _cached;
    private int _backgroundRefreshInFlight;

    public ResilientProactiveTokenCache(ITokenSource source, TimeProvider timeProvider)
    {
        _source = source;
        _timeProvider = timeProvider;
    }

    public async ValueTask<string> GetTokenAsync(string scope, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        SimulatedAccessToken? snapshot = _cached;

        // Fast path: valid cached token in RAM
        if (snapshot is SimulatedAccessToken current && now < current.ExpiresOn)
        {
            // Proactive RefreshOn window: trigger non-blocking background refresh while serving valid token!
            if (now >= current.RefreshOn && Interlocked.CompareExchange(ref _backgroundRefreshInFlight, 1, 0) == 0)
            {
                _ = RefreshInBackgroundSafeAsync(scope);
            }

            return current.Token;
        }

        // Cold start or fully expired token: coalesce concurrent callers behind a singleflight gate
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = _timeProvider.GetUtcNow();
            if (_cached is SimulatedAccessToken refreshed && now < refreshed.ExpiresOn)
            {
                return refreshed.Token;
            }

            SimulatedAccessToken acquired = await _source.AcquireTokenAsync(scope, cancellationToken).ConfigureAwait(false);
            _cached = acquired;
            return acquired.Token;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task RefreshInBackgroundSafeAsync(string scope)
    {
        await _refreshGate.WaitAsync().ConfigureAwait(false);
        try
        {
            SimulatedAccessToken next = await _source.AcquireTokenAsync(scope, CancellationToken.None).ConfigureAwait(false);
            _cached = next;
        }
        catch
        {
            // Swallow transient IMDS/Entra errors during proactive refresh; existing token remains valid until ExpiresOn!
        }
        finally
        {
            _refreshGate.Release();
            Interlocked.Exchange(ref _backgroundRefreshInFlight, 0);
        }
    }
}
```

---

## 4. Entra ID and Managed Identities in `Microsoft.Meridian`

In **`Microsoft.Meridian`**, every regional stamp provisions two dedicated **User-Assigned Managed Identities (`UAMIs`)** via Bicep before compute pods ever boot: `uami-meridian-ingest` (granted `Storage Blob Data Contributor` and `Event Hubs Data Sender` `dataActions` on that stamp's storage and stream namespaces) and `uami-meridian-evaluator`.
On AKS, pods bind to those `UAMIs` through **Workload Identity Federation** (`WorkloadIdentityCredential` registered as a singleton in DI, never `DefaultAzureCredential`), eliminating VM-node `IMDS` sharing across pods.
When a banking customer deploys Meridian's Tier-4 isolated SKU, Meridian creates a **Managed Resource Group** inside the bank's subscription with a `denyAssignment` protecting the container wiring while Meridian's control plane reconciles resources via cross-tenant RBAC delegation with zero stored client secrets.

---

## Before you move on

Entra ID separates the single-home **Application Object (`appId`)** from per-tenant **Service Principals (`ObjectId`, used in RBAC assignments)**, and separates directory permissions from ARM control-plane `actions` and runtime `dataActions`.
In production `.NET` services, replace `DefaultAzureCredential` with explicit **singleton `ManagedIdentityCredential` or `WorkloadIdentityCredential`** instances (preferring **User-Assigned Managed Identities** decoupled from VM/pod lifecycles) so `ManagedIdentityCredential` runs in `5-retry` resilient mode, MSAL caches tokens across threads without `HTTP 429` throttling, and proactive **`RefreshOn`** renewal keeps your Data Plane statically stable across transient `IMDS` or Entra blips.

Before moving to Module 04, test your intuition on this changed scenario: an AKS microservice runs `50` pods, and inside an ASP.NET Core controller method (`[HttpPost("/ingest")]` receiving `1,500 RPS`), a developer writes `var cred = new DefaultAzureCredential(); var blob = new BlobClient(uri, cred); await blob.UploadAsync(stream);`.
Name the **three separate failure modes** planted in those two lines of C# when a transient 400 ms `IMDS` hiccup or a `2,000 RPS` traffic surge hits the cluster (`token-cache bypass -> 1,500 token requests/sec -> HTTP 429 throttling`, `DefaultAzureCredential fail-fast 0-retry mode on IMDS hiccups`, and `credential-chain probing overhead/privilege ambiguity`), and explain the exact `Program.cs` DI registration that fixes all three at once.
If any of the three is fuzzy, revisit **Section 2** before starting [Module 04: Key Vault, Managed HSM, and Cryptography at Scale](./04-key-vault-managed-hsm-and-cryptography-at-scale.md).

---

### Sources

[^az-id-bp]: **Tier 2: Microsoft Learn, *Authentication Best Practices with the Azure Identity Library for .NET***: Deterministic production credentials vs `DefaultAzureCredential` privilege drift, `ManagedIdentityCredential` "Fail fast" (`0` retries) vs "Resilient" (`5` retries from `0.8s`) modes, singleton credential reuse to prevent Entra `HTTP 429` throttling, and `AccessToken.RefreshOn` proactive renewal ([https://learn.microsoft.com/dotnet/azure/sdk/authentication/best-practices](https://learn.microsoft.com/dotnet/azure/sdk/authentication/best-practices)).
[^entra-mi]: **Tier 2: Microsoft Learn, *Managed Identities for Azure Resources Overview & Best Practices***: Application Objects vs Service Principals, System-Assigned vs User-Assigned Managed Identities, `IMDS` (`169.254.169.254`) vs Workload Identity Federation, and RBAC `actions` vs `dataActions` ([https://learn.microsoft.com/entra/identity/managed-identities-azure-resources/managed-identity-best-practice-recommendations](https://learn.microsoft.com/entra/identity/managed-identities-azure-resources/managed-identity-best-practice-recommendations)).
[^az-sdk-thread]: **Tier 2: Microsoft Learn, *Thread Safety and Client Lifetime Management for Azure SDK Objects***: Singleton lifetime of thread-safe Azure SDK clients and shared `HttpClient` transport pooling ([https://learn.microsoft.com/dotnet/azure/sdk/thread-safety](https://learn.microsoft.com/dotnet/azure/sdk/thread-safety)).
