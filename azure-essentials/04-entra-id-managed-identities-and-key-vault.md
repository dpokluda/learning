# 04: Entra ID, Managed Identities, and Key Vault

Security and identity come up in almost every cloud system-design discussion, especially at Microsoft.
Storing connection strings, storage account keys, or client secrets in configuration files is widely treated as a design flaw because static secrets inevitably leak or cause outages when they expire.
At the same time, naive adoption of cloud identity and key-management services introduces its own reliability hazards: per-request token calls that trigger rate limits, credential chains that behave differently on developer laptops than in production, and request paths that treat hardware-backed key vaults like low-latency caches.

This module covers the identity and key-custody mechanics that actually shape cloud architecture on Azure: **Microsoft Entra ID**'s multi-tenant object model, **Managed Identities** and **Workload Identity Federation**, resilient token caching, and **Azure Key Vault** envelope encryption.

> **Related fundamentals:** See [`../principal-software-engineer/Module 12`](../principal-software-engineer/12-distributed-identity-authorization-and-cryptography.md) for vendor-neutral OIDC/SPIFFE workload identity, stateless JWT verification, and KMS envelope encryption.

---

## 1. Entra ID's multi-tenant model and authorization planes

When designing a B2B SaaS application or multi-tenant platform on Azure, keep two directory concepts distinct[^entra-mi]:

```text
PROVIDER HOME TENANT (Meridian Corp)                 CUSTOMER TENANT (Contoso Bank)
+--------------------------------------------+       +--------------------------------------------+
| 1. Application Object (Global Blueprint)   |       | (No Application Object here)               |
|    * Client ID (appId): 11111111-...       |       |                                            |
|    * Declares scopes, App Roles, redirect  |       |                                            |
|                 |                          |       |                                            |
|                 v (Instantiates locally)   |       | (Created on Customer Admin Consent)        |
| 2. Service Principal (ObjectId: AAAA-...)  |------>| 3. Service Principal (ObjectId: BBBB-...)  |
|    * Receives RBAC inside Meridian Tenant  |       |    * Same global appId: 11111111-...       |
+--------------------------------------------+       |    * Tenant-local ObjectId holds RBAC      |
                                                     +--------------------------------------------+
```

- **Application Object (`appId` / Client ID)**: Exists in **one** home Entra tenant where the app was registered. Think of it as the global class definition declaring redirect URIs, App Roles, and OAuth scopes.
- **Service Principal (`ObjectId` / `principalId`)**: The local *instance* of that application inside a specific Entra tenant. A multi-tenant SaaS application has **one Application Object** in your home tenant and a separate **Service Principal** inside each customer tenant that consents to use it. Azure RBAC role assignments always bind to that tenant-local Service Principal `ObjectId`.

Also separate Azure's **three distinct permission planes**, because having admin access in one plane does not grant access in the others[^entra-mi]:
1. **Entra Directory Roles** (such as `Application Administrator`): Control directory objects like users, groups, and app registrations in Microsoft Graph.
2. **Azure RBAC Control-Plane `actions`** (such as `Microsoft.KeyVault/vaults/write` or `Contributor`): Control ARM infrastructure management (`create`, `update`, `delete` the vault or database).
3. **Azure RBAC Data-Plane `dataActions`** (such as `Storage Blob Data Reader` or `Key Vault Crypto User`): Control runtime access to data *inside* the resource. Being a subscription `Contributor` lets you delete a Storage Account or Key Vault in ARM, yet grants zero permission to read a blob or unwrap an encryption key when RBAC data-plane auth is enabled.

---

## 2. Zero-secret authentication: Managed Identities and token caching

To let Azure compute access Storage, Cosmos DB, SQL, Service Bus, or Key Vault without secrets, Azure provides **Managed Identities** backed by two attestation transports[^entra-mi][^az-id-bp]:

| Dimension | System-Assigned Managed Identity | User-Assigned Managed Identity (`UAMI`) |
| --- | --- | --- |
| **Lifecycle** | Tied `1:1` to a single Azure resource; deleted automatically when that resource is deleted. | Standalone Azure resource with an independent lifecycle; survives blue/green compute replacements. |
| **Sharing** | Exclusive to one VM, App Service, or cluster. | Can be attached to many VMs, Container Apps, or AKS pod identities that share the same role. |
| **When to Pick It** | Simple single-resource workloads with isolated permissions. | **Production default for stamp services**: grant RBAC once to the `UAMI` in IaC, then replace or scale compute freely without re-propagating permissions. |

How the running process obtains its Entra token depends on the compute host[^entra-mi]:
- **On VMs, App Service, Functions, and Container Apps (Instance Metadata Service, `IMDS`)**: The SDK calls a local non-routable host endpoint (`169.254.169.254` on VMs, or a local environment endpoint on PaaS hosts). The Azure host agent attests which workload is calling and returns a signed Entra JWT.
- **On AKS (`Workload Identity Federation`)**: You do *not* want fifty different microservice pods on the same Kubernetes worker node sharing the underlying VM's `IMDS` identity. Instead, Kubernetes mounts a short-lived projected ServiceAccount OIDC token into the pod, and the Azure Identity SDK exchanges that OIDC token directly with Entra ID for a pod-specific `UAMI` access token.

### Three Production Identity Rules That Prevent Outages

1. **Use Explicit Production Credentials Instead of `DefaultAzureCredential`**:
   `DefaultAzureCredential` is convenient for local development because it probes a chain of developer tools (`Environment`, `WorkloadIdentity`, `ManagedIdentity`, `AzureCli`, `VisualStudio`).
   In production, Microsoft recommends instantiating **`ManagedIdentityCredential`** or **`WorkloadIdentityCredential`** explicitly (or constraining the credential via environment config)[^az-id-bp].
   Why? First, it eliminates non-deterministic fallback if someone left a CLI session on a host. Second, standalone `ManagedIdentityCredential` enables resilient retry backoff against transient host blips rather than fast-failing the probe chain[^az-id-bp].
2. **Register Credentials and SDK Clients as Singletons**:
   The in-memory token cache (managed under the hood by the Microsoft Authentication Library, **`MSAL`**) lives inside the credential instance[^az-id-bp].
   Creating a new credential instance on every incoming HTTP request bypasses that cache, hammering `IMDS` and Entra ID thousands of times per second until your service fails with `HTTP 429` throttling.
3. **Proactive Background Renewal (`RefreshOn`) Preserves Static Stability**:
   Managed identity tokens typically live for several hours (`ExpiresOn`) and expose an earlier **`RefreshOn`** timestamp well before expiration[^az-id-bp].
   Refreshing tokens asynchronously in the background at `RefreshOn` while continuing to serve the still-valid cached token means **your running Data Plane survives a 30-minute Entra ID or `IMDS` outage with zero failed customer requests**.

*(Cross-Service Delegation Note:* When Service A calls Service B purely as backend infrastructure, use **App Roles** and validate both the token's `aud` [audience] and `roles` claims. When Service A acts on behalf of a signed-in human user and must respect *that user's* permissions on downstream Service B, use the OAuth 2.0 **On-Behalf-Of (`OBO`)** token exchange flow so Service A never becomes a Confused Deputy.)*

---

## 3. Azure Key Vault and envelope encryption

**Azure Key Vault** stores secrets, X.509 TLS certificates, and cryptographic keys (Standard tier uses software-protected keys; Premium uses shared multi-tenant HSMs; Managed HSM provides single-tenant dedicated FIPS 140-3 Level 3 hardware for strict regulatory or banking mandates)[^kv-limits].

Because HSM hardware performs expensive asymmetric math inside tamper-resistant boundaries, Key Vault enforces strict regional rate limits (hundreds to low thousands of cryptographic operations per second per vault, plus subscription-wide regional ceilings across vaults)[^kv-limits].
That physical constraint dictates a clear architectural rule: Key Vault belongs on control and bootstrap paths, never on a high-throughput request path:

```text
ANTI-PATTERN (Hot-Path Vault Dependency):
  50,000 RPS API ---> Calls Key Vault Decrypt/GetSecret on every request ---> Immediate HTTP 429 + Latency Spike

PRODUCTION PATTERN (Envelope Encryption + Bounded In-Memory Cache):
  1. Bootstrap / Periodic:  Worker asks Key Vault (KEK) to wrap/unwrap a 256-bit Data Encryption Key (DEK)
  2. Hot Path (50,000 RPS): Worker encrypts/decrypts payloads locally in CPU RAM (AES-GCM) using cached DEK
                            (Zero Key Vault network calls on the request path)
```

Keep four practical Key Vault design rules in your toolkit:
1. **Envelope Encryption for High-Throughput Data & Customer-Managed Keys (`CMK`)**:
   Never send bulk records or per-request payloads to Key Vault.
   Generate a symmetric **Data Encryption Key (`DEK`)** for a batch, time window, or file, encrypt the data locally with `AES-256-GCM`, and call Key Vault once to wrap (`wrapKey`) that `DEK` under the root **Key Encryption Key (`KEK`)**.
   Cache unwrapped `DEK`s in worker memory with a bounded TTL (for example, `5 to 15 minutes`) so throughput is unlimited while a customer revoking their `CMK` still cuts off access within a predictable SLA.
2. **Versionless Key URIs on Write, Versioned Key IDs on Read**:
   When enterprise customers configure `CMK` with automatic key rotation, store the **versionless** key URI (`https://<vault>.vault.azure.net/keys/<name>`) in tenant configuration so new writes automatically wrap `DEK`s under the latest active key version.
   Persist the **exact versioned `KeyId`** returned by `wrapKey` inside each encrypted blob's metadata header so historical data encrypted under `v1` or `v2` continues to unwrap cleanly after `v3` rotates in.
3. **Azure RBAC Mode + Soft Delete + Purge Protection**:
   Always deploy Key Vault with **Azure RBAC authorization** (`enableRbacAuthorization: true`) rather than legacy flat Vault Access Policies so each microservice's Managed Identity can be scoped to *only* the single secret or key it owns.
   For any vault holding `CMK` encryption keys, **Soft Delete** and **Purge Protection** must be enabled so an accidental deletion or compromised admin cannot permanently crypto-shred production data.
4. **Zero-Downtime Secret and Certificate Rotation (Dual-Slot Overlap)**:
   Never invalidate an old secret or certificate at the same instant you publish a new one.
   Publish `v2` into Key Vault days before `v1` expires, let running workers pick up `v2` asynchronously via background refresh or **Event Grid** (`KeyVault.CertificateNearExpiry` / `SecretNewVersionCreated`) without process restarts, and retire `v1` only after telemetry confirms zero callers still use it.

---

## 4. Identity and key management in `Meridian`

- Every regional `Meridian` stamp provisions dedicated **User-Assigned Managed Identities** per workload role (`ingest`, `evaluator`, `provisioning-worker`), bound to AKS pods via **Workload Identity Federation** and registered as singletons so token refreshes happen quietly in the background at `RefreshOn`.
- Meridian holds zero database passwords or storage account keys anywhere in configuration; `Cosmos DB`, `Blob Storage`, `Event Hubs`, and `Service Bus` all authorize Meridian pods via Data-Plane RBAC `dataActions`.
- Enterprise customers who require **Customer-Managed Keys (`CMK`)** grant a customer-owned User-Assigned Managed Identity `wrapKey`/`unwrapKey` permissions on a versionless key URI in their own Purge-Protected Key Vault, and Meridian's ingestion workers wrap one `AES-256-GCM` `DEK` per tenant every few minutes with a 15-minute unwrap cache.

---

## Before you move on

- Distinguish the global **Application Object (`appId`)** from per-tenant **Service Principals (`ObjectId`)**, and separate ARM Control-Plane `actions` from runtime Data-Plane `dataActions`.
- Prefer **User-Assigned Managed Identities** (via **Workload Identity Federation** on AKS) registered as **singleton** SDK credentials so MSAL caches tokens across threads and refreshes proactively at `RefreshOn` before `ExpiresOn`.
- Keep **Key Vault** off high-QPS request paths: cache secrets/certs in memory with background rotation, and use **Envelope Encryption** (`KEK` in Key Vault + cached local `AES-GCM` `DEK`s, versionless URI on write, versioned ID on read) for bulk data and `CMK`.

Quick self-check before moving on: a service team encrypts sensitive webhook payloads at `10,000 RPS` by calling Key Vault's `EncryptAsync` API on every incoming request, and notices severe `HTTP 429` throttling; their proposed fix is to split traffic across 10 Key Vaults in the same subscription.
Why is splitting across vaults the wrong architectural fix (both because subscription-wide regional vault ceilings exist and because every request still pays network + HSM latency), and how does envelope encryption eliminate the bottleneck completely?
Continue to [Module 05: Blob Storage, Relational Databases, and Caching](./05-storage-relational-databases-and-caching.md).

---

### Sources

[^entra-mi]: **Microsoft Learn, *Managed Identities for Azure Resources & Entra Application Model***: Application Objects vs Service Principals, System-Assigned vs User-Assigned Managed Identities, `IMDS` vs Workload Identity Federation, and RBAC `actions` vs `dataActions` ([https://learn.microsoft.com/entra/identity/managed-identities-azure-resources/managed-identity-best-practice-recommendations](https://learn.microsoft.com/entra/identity/managed-identities-azure-resources/managed-identity-best-practice-recommendations)).
[^az-id-bp]: **Microsoft Learn, *Authentication Best Practices with the Azure Identity Library***: Production credential selection, singleton credential caching, and proactive `RefreshOn` token renewal ([https://learn.microsoft.com/dotnet/azure/sdk/authentication/best-practices](https://learn.microsoft.com/dotnet/azure/sdk/authentication/best-practices)).
[^kv-limits]: **Microsoft Learn, *Azure Key Vault Throttling Guidance & Best Practices***: Vault and subscription throttling boundaries, caching, RBAC authorization, Purge Protection, and envelope encryption ([https://learn.microsoft.com/azure/key-vault/general/overview-throttling](https://learn.microsoft.com/azure/key-vault/general/overview-throttling)).
