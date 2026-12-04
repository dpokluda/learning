# 04: Key Vault, Managed HSM, and Cryptography at Scale

Nearly every enterprise Azure service relies on **Azure Key Vault** or **Azure Key Vault Managed HSM** to custody encryption keys, TLS certificates, and partner webhook secrets, and to support **Customer-Managed Keys (`CMK`)** where regulated tenants control their own root encryption keys.
Yet treating Key Vault like an in-memory Redis cache is one of the fastest ways to cause a multi-region outage on Azure.
Hardware Security Modules (`HSMs`) perform expensive modular exponentiation and elliptic-curve math inside tamper-resistant silicon, and Azure enforces strict **weighted 10-second per-vault throttling budgets** to protect multi-tenant HSM pools.
If your service calls Key Vault on every incoming request, chooses `RSA-4096` keys without checking their $8\times$ quota multiplier, or binds to pinned secret version URIs without a zero-downtime rotation loop, a traffic spike or routine key rotation will take your Data Plane offline.
This module compares Key Vault Standard, Premium, and Managed HSM boundaries, walks through the exact 10-second throttling math, builds `CMK` envelope encryption in C#, and establishes zero-downtime secret and X.509 certificate rotation.

> **Prerequisite:** [Module 03: Entra ID, Managed Identities, and Zero-Secret Auth](./03-entra-id-managed-identities-and-zero-secret-auth.md) (and [`../principal-software-engineer/Module 12`](../principal-software-engineer/12-distributed-identity-authorization-and-cryptography.md) for general envelope encryption mechanics).

---

## 1. Standard Vault vs Premium Vault vs Managed HSM

Azure offers three distinct cryptographic custody tiers under the Key Vault umbrella, and regulated enterprise architecture reviews routinely probe when Managed HSM is required over a Premium Vault[^kv-limits]:

| Dimension | Key Vault Standard | Key Vault Premium | Key Vault Managed HSM |
| --- | --- | --- | --- |
| **Cryptographic Boundary** | Software-protected keys (`FIPS 140` validated software module). | Keys protected in **multi-tenant shared HSM pools** (`RSA-HSM`, `EC-HSM`, `oct-HSM` AES). | **Single-tenant, customer-dedicated `FIPS 140-3 Level 3` HSM cluster** (3+ hardware partitions isolated to one customer). |
| **Control & Data Governance** | Azure RBAC (or legacy vault access policies). | Azure RBAC (or legacy vault access policies). | **Dedicated Local HSM RBAC** totally independent of Azure Subscription Owners (subscription admins cannot grant themselves decrypt access!). |
| **Object & Input Limits** | Unlimited keys/secrets/certs (`<= 500` versions for backup). | Same + **`oct-HSM` symmetric `wrapKey`/`encrypt` up to `4,096 bytes`**. | Up to `5` HSM instances/sub/region, `5,000` keys/instance, `100` versions/key[^kv-limits]. |
| **When Principal Engineers Pick It** | App secrets, TLS certs, software signing in commercial stamps. | Default choice for SaaS **`CMK` (`RSA-2048/3072-HSM` or `oct-HSM`)** at low fixed cost. | Sovereign, defense, banking, or first-party root CAs requiring **single-tenant HSM isolation** or **high-throughput Secure Key Release (`SKR`)**. |

Two governance rules apply to every Key Vault you provision in production:
1. **Always Use `Azure RBAC` Permission Mode (`enableRbacAuthorization: true`), Never Legacy Access Policies**: Legacy Vault Access Policies grant flat vault-wide permissions (any service allowed to read *one* secret in the vault can read *every* secret in that vault!). Azure RBAC mode enables **per-secret and per-key scope assignments** (`Key Vault Crypto Service Encryption User` scoped strictly to `/keys/tenant-cmk-01`).
2. **Soft Delete (`7-90 days`) and Purge Protection Are Mandatory for `CMK`**: If a rogue script or compromised admin deletes a Key Vault or key used for Customer-Managed Key encryption without **Purge Protection** enabled, purging the vault permanently crypto-shreds the customer's production database! Azure Storage, Cosmos DB, and compliant RPs require both Soft Delete and Purge Protection to be active on any customer vault before accepting a `CMK` URI.

---

## 2. The physics of Key Vault's weighted 10-second throttling budgets

Unlike ARM's per-second token buckets (Module 01), Azure Key Vault enforces **rolling 10-second transaction budgets per vault per region** (plus a **subscription-wide ceiling equal to $5\times$ the single-vault limit** across all vaults in that subscription and region)[^kv-limits].

Look closely at the exact numbers from the Azure Key Vault service limits specification, because **key size and key protection type change your throughput ceiling by up to $16\times$**[^kv-limits]:

| Key / Object Type | Create / Import / Release Limit (per 10s, per Vault) | Crypto / Read Operations (`GET`, `wrapKey`, `unwrapKey`, `sign`) per 10s | Equivalent Sustained Ceiling |
| --- | --- | --- | --- |
| **`RSA 2,048-bit` (Software)** | `20` | **`4,000` per 10s** | `400 ops/sec` |
| **`RSA 2,048-bit` (HSM) / `ECC P-256..P-521` (HSM) / `oct-HSM`** | `10` (`CREATE` + `RELEASE` combined) | **`2,000` per 10s** | `200 ops/sec` |
| **`RSA 3,072-bit` (HSM)** | `10` | **`500` per 10s** ($4\times$ weight!) | `50 ops/sec` |
| **`RSA 4,096-bit` (HSM)** | `10` | **`250` per 10s** (**$8\times$ weight vs RSA-2048 HSM!**) | **`25 ops/sec`!** |
| **Secrets & Certificates** | `300` collective (`CREATE secret + IMPORT cert + IMPORT key`) | **`4,000` per 10s** | `400 ops/sec` |

Pause and absorb that **`RSA 4,096-bit HSM`** row[^kv-limits]:
- Key Vault enforces a **weighted sum** across key types inside each 10-second window. One `RSA-4096 HSM` `unwrapKey` or `GET` operation consumes **8x the quota** of an `RSA-2048 HSM` operation (`250` per 10 seconds = **`25 operations/second` max** for the entire vault!)[^kv-limits].
- Worse, suppose your multi-tenant SaaS stamp puts 50 tenants' keys into 20 separate Key Vaults inside **one Azure subscription** to scale past single-vault limits. Because Azure enforces a **$5\times$ subscription-wide cap per region**[^kv-limits], adding a 6th, 10th, or 20th Key Vault inside the *same* subscription buys you **zero additional aggregate RPS** (`5 * 25 = 125 RSA-4096 ops/sec` across the entire subscription)! Scaling vault throughput horizontally across stamps requires **sharding stamps across dedicated Azure subscriptions** (which is already a core Deployment Stamp best practice, Module 09).

---

## 3. Customer-Managed Keys (`CMK`), Envelope Encryption, and Zero-Downtime Rotation

How does `Microsoft.Meridian` ingest `800,000 events/sec` encrypted under customer-controlled `RSA-4096 HSM` keys when a customer's Key Vault throttles at `25 ops/sec`?
And how do you rotate secrets, TLS certificates, and `CMK` versions every 30 to 90 days with zero failed requests?

### 1. Customer-Managed Keys (`CMK`) with Versionless Key URIs and Bounded `DEK` Caching

When an enterprise customer configures `CMK` on their `Microsoft.Meridian` workspace:
1. **Explicit User-Assigned Identity Delegation**: The customer creates a User-Assigned Managed Identity (`uami-contoso-meridian`) in their subscription, grants it **only** `Key Vault Crypto Service Encryption User` (`wrapKey`, `unwrapKey`, `get`) on their specific Key Vault key, and attaches `uami-contoso-meridian` plus a **versionless Key URI** (`https://kv-contoso.vault.azure.net/keys/meridian-cmk`, omitting the trailing `/<version-guid>`!) to the Meridian workspace resource.
2. **Why Versionless Key URIs Are Mandatory for Auto-Rotation**: If your workspace configuration stores a *pinned* key version URI (`.../keys/meridian-cmk/a1b2c3...`) and the customer enables Key Vault **Autorotation**, wrapping new data continues using the old version (violating compliance) or breaks completely when the old version expires! Instead:
   - On **Write (`WrapKey`)**, call `CryptographyClient` against the **versionless key URI** (`.../keys/meridian-cmk`) so Key Vault automatically encrypts the new 256-bit `AES-GCM` **Data Encryption Key (`DEK`)** under whatever latest key version is currently active, and **persist the exact returned `KeyId` (including version GUID!) inside your ciphertext envelope header**.
   - On **Read (`UnwrapKey`)**, construct/invoke the `CryptographyClient` targeting the **exact versioned `KeyId` stored in that ciphertext's header** (since older blobs were wrapped under `v1` while newer blobs were wrapped under `v2`), caching `(VersionedKeyId, Hash(WrappedDek)) -> PlaintextDek` in worker RAM for a bounded TTL (`e.g., 15 minutes`, honoring revocation SLAs while cutting `UnwrapKey` RPS by $10{,}000\times$!).

### 2. Zero-Downtime X.509 Certificate and Secret Rotation (`Dual-Slot Overlap`)

Never rotate a secret or client certificate by revoking the old credential at `12:00:00` and pushing the new credential to 200 pods via a config deployment at `12:00:01`; pods take minutes to pull updates, creating an outage window.
Follow the **Two-Phase Dual-Valid Rotation Protocol**:
1. **Stage (Create New Version While Old Remains Valid)**: Generate X.509 certificate `v2` (or secret `v2`) in Key Vault *days before* `v1` expires (`KeyVault.CertificateNearExpiry` emits an **Event Grid** notification automatically, Module 08). For mTLS/JWT client authentication, register **Subject Name + Issuer (`SN+I`)** trust with Entra ID (rather than pinning a brittle SHA-1 certificate thumbprint!) so `v2` signed by your trusted CA works immediately without updating receiver ACLs!
2. **Propagate Asynchronously & Swap Atomically**: Background refresh loops on running pods poll Key Vault every `15–30 minutes` with jitter (respecting the `4,000 GET / 10s` secret/cert limit) or listen to Event Grid -> Service Bus notifications, loading `v2` into memory via an atomic reference swap (`Interlocked.Exchange`) with zero process restarts before `v1` is ever disabled.

Let us write a deterministic C# **Weighted Key Vault Throttling & Versionless-`CMK` Auto-Rotating Envelope Encryptor** that enforces the exact `RSA-2048` vs `RSA-4096` 10-second weighted quota math and versioned unwrap resolution:

```csharp
using System.Security.Cryptography;

public enum VaultKeyAlgorithm
{
    Rsa2048Software = 1, // Weight 1 -> 4,000 ops / 10s
    Rsa2048Hsm = 2,      // Weight 2 -> 2,000 ops / 10s
    Rsa3072Hsm = 8,      // Weight 8 ->   500 ops / 10s
    Rsa4096Hsm = 16      // Weight 16 ->  250 ops / 10s (4000 / 16 = 250!)
}

public sealed class WeightedKeyVaultThrottleGate
{
    private const int TenSecondBudgetUnits = 4_000;
    private long? _windowStartMs;
    private int _consumedUnits;

    public (bool Allowed, int RetryAfterSeconds) TryConsumeCryptoOp(VaultKeyAlgorithm algorithm, long nowMs)
    {
        if (_windowStartMs is null || nowMs - _windowStartMs.Value >= 10_000)
        {
            _windowStartMs = nowMs;
            _consumedUnits = 0;
        }

        int cost = (int)algorithm;
        if (_consumedUnits + cost > TenSecondBudgetUnits)
        {
            int remainingMs = (int)Math.Max(1_000, 10_000 - (nowMs - _windowStartMs.Value));
            int retrySec = (remainingMs + 999) / 1_000;
            return (Allowed: false, RetryAfterSeconds: retrySec);
        }

        _consumedUnits += cost;
        return (Allowed: true, RetryAfterSeconds: 0);
    }
}
```

---

## 4. Key Vault and Managed HSM in `Microsoft.Meridian`

In **`Microsoft.Meridian`**, platform-internal root signing keys live inside regional **Azure Key Vault Managed HSM** pools (giving Meridian FIPS 140-3 Level 3 hardware isolation and separating crypto-officer quorum administration from Azure subscription contributors).
Customer-Managed Keys (`CMK`) reference **versionless Key URIs** inside the customer's own Key Vault via a customer-delegated **User-Assigned Managed Identity**.
Meridian's ingestion coalescers wrap one `AES-256-GCM` Data Encryption Key per tenant per 5-minute window (`0.003 ops/sec` against the customer's vault, staying orders of magnitude below even `RSA-4096 HSM`'s `25 ops/sec` ceiling!), store the exact returned versioned `KeyId` in every Parquet footer so key autorotation never breaks historical reads, and evict cached `DEK`s strictly after 15 minutes so customer key revocation takes effect within a bounded SLA.

---

## Before you move on

Azure Key Vault Standard (software), Premium (multi-tenant HSM), and Managed HSM (single-tenant FIPS 140-3 Level 3 HSM with independent local RBAC) must always be deployed with **Azure RBAC authorization, Soft Delete, and Purge Protection**, never placed directly on high-QPS per-record hot paths.
Key Vault enforces **weighted 10-second per-vault regional budgets** (`4,000` units = `4,000` RSA-2048 software ops, `2,000` RSA-2048/ECC HSM ops, `500` RSA-3072 HSM ops, or just **`250` RSA-4096 HSM ops**) capped at **$5\times$ per subscription per region**.
Combining **Envelope Encryption (`DEK` caching)**, **versionless `CMK` URIs on write + version-pinned `KeyId` headers on read**, and **Subject-Name + Issuer (`SN+I`) dual-slot certificate rotation** eliminates both throttling and rotation blackouts.

Test yourself on a changed calculation before moving to Part II (Cloud Networking and Stateful Data Planes): suppose a security compliance team mandates migrating an existing service's Key Vault keys from **`RSA 2,048-bit HSM`** to **`RSA 4,096-bit HSM`**, and the service currently executes `150` `UnwrapKey` calls per second against a single Key Vault (`1,500` calls per 10 seconds, comfortably below `RSA-2048 HSM`'s `2,000 / 10s` limit).
First, what happens immediately in production when the key switches to `RSA-4096 HSM` (`250 / 10s = 25 ops/sec` limit)?
Second, why will splitting those keys across **10 separate Key Vaults inside the same Azure subscription** *still* fail to support `150` `RSA-4096 HSM` ops/sec (`5 * 25 = 125 ops/sec` subscription-wide cap!), whereas adding a **5-minute in-memory `WrappedDEK` unwrap cache** solves it in 20 lines of code without adding a single vault?
If that quota math is not crystal clear, review **Section 2** before starting [Module 05: VNets, Private Link, SNAT, and Front Door Networking](./05-vnets-private-link-snat-and-front-door-networking.md).

---

### Sources

[^kv-limits]: **Tier 1: Microsoft Learn, *Azure Key Vault Service Limits* & *Throttling Guidance***: Normative 10-second per-vault regional transaction limits (`4,000` RSA-2048 SW, `2,000` RSA-2048/ECC/oct HSM, `500` RSA-3072 HSM, `250` RSA-4096 HSM), weighted quota enforcement, $5\times$ subscription-wide regional limit, `4,096-byte` `oct-HSM` input cap, `500`-version backup limit, and Managed HSM instance/key limits ([https://learn.microsoft.com/azure/key-vault/general/service-limits](https://learn.microsoft.com/azure/key-vault/general/service-limits), [https://learn.microsoft.com/azure/key-vault/general/overview-throttling](https://learn.microsoft.com/azure/key-vault/general/overview-throttling)).
