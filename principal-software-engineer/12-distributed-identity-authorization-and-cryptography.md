# 12: Distributed Identity, Authorization, and Cryptography

In Module 11 we traced how TLS and reverse proxies secure a network hop from the client into a datacenter.
Securing the wire solves only half the problem.
In a Principal system-design review, four security questions come up repeatedly once traffic crosses the edge gateway:
1. **Workload Identity**: How do thousands of ephemeral containers authenticate to databases, queues, and peer services without storing static passwords or API keys in configuration?
2. **Token Verification at Scale**: Should high-throughput services validate opaque session tokens or signed `JWT`s, how do you revoke access quickly without turning the Identity Provider (`IdP`) into a single point of failure, and how do you prevent cross-service Confused Deputy bugs?
3. **Distributed Authorization**: When do `RBAC` and `ABAC` break down, how does relationship-based access control (`ReBAC` / Google Zanzibar) work, and why does eventual consistency create the **"New Enemy"** security bug?
4. **Envelope Encryption**: How do you encrypt millions of records per second with keys rooted in a cloud Hardware Security Module (`KMS` / `Key Vault`) when HSM endpoints throttle at a few thousand calls per second?

This module covers the core distributed-systems mechanics behind those four questions.
For concrete Azure implementations (`Microsoft Entra ID` App Objects vs Service Principals, `Managed Identities`, `IMDS` vs `Workload Identity Federation`, and `Azure Key Vault`), pair this chapter with [`../azure-essentials/Module 04`](../azure-essentials/04-entra-id-managed-identities-and-key-vault.md).

> **Prerequisite:** [Module 03: Time, Clocks, and Ordering of Events](./03-time-clocks-and-ordering-of-events.md), [Module 06: Consistency and Transaction Isolation Models](./06-consistency-and-transaction-isolation-models.md), and [Module 11: Networking, Proxies, and Real-Time Protocols](./11-networking-proxies-and-realtime-protocols.md).

---

## 1. Zero-secret workload identity (`OIDC` Federation and `SPIFFE`)

Historically, teams authenticated backend services to databases and downstream APIs by injecting static secrets (connection strings, API keys, or multi-year client certificates) through environment variables or secret stores.
At fleet scale, static secrets fail in two predictable ways:
1. **Unbounded Blast Radius**: Any leaked log dump, compromised CI runner, or SSRF bug that reads an environment variable captures a credential valid from anywhere until someone rotates it.
2. **Self-Inflicted Rotation Outages**: Rotating a shared secret across hundreds of pods and multiple consumers without carefully staged dual-key overlap routinely causes authentication blackouts.

Modern platforms eliminate static application secrets using **Platform-Attested Workload Identity** (`OIDC Workload Identity Federation`, `Managed Identities`, and `SPIFFE / SPIRE`)[^spiffe-spec][^rfc8693]:

```
CONTAINER HOST / NODE                                       IDENTITY PROVIDER / STS
+---------------------------------------------------+       +-------------------------------------------+
|  [ Application Pod (Zero Stored Secrets) ]        |       |                                           |
|         |                                         |       |                                           |
|         | (1. Request identity via local socket,  |       |                                           |
|         v     projected token, or host endpoint)  |       |                                           |
|  [ Local Node Attestor (kubelet / SPIRE / IMDS) ] |======>|  2. Verifies platform signature & claims  |
|    * Attests pod identity, namespace, service acct|<======|     Issues short-lived scoped access token|
+---------|-----------------------------------------+       +-------------------------------------------+
          | (3. Caches ~1h token in memory & refreshes proactively in background)
          v
  [ Target Database / Storage / Downstream Service ]
```

Two mechanics make this both secretless and resilient:
1. **Local Platform Attestation**: When a container starts, the orchestrator or local host agent inspects kernel and pod metadata (namespace, service account, workload identity binding) and issues a short-lived cryptographic assertion (`15 to 60 minutes` TTL): either an X.509 certificate for mutual TLS (`mTLS`, such as a `SPIFFE X.509-SVID`) or a signed `OIDC` JSON Web Token (`JWT`)[^spiffe-spec].
2. **Federated Token Exchange and Proactive Caching**: The SDK presents that assertion to the target Security Token Service (`STS`), receives a narrowly scoped access token, caches it in process memory, and refreshes it asynchronously well before expiration (`RefreshOn`). No human or CI pipeline ever touches a secret, and proactive background refresh lets running pods survive transient `IdP` blips using already-cached tokens.

---

## 2. Token verification at scale: opaque tokens vs stateless `JWT / JWKS`

When clients or peer services send `Authorization: Bearer <token>` at `500,000 RPS`, you choose between two token models with opposite latency and revocation trade-offs[^rfc7519]:

| Dimension | Opaque Reference Tokens (Stateful) | Self-Contained Signed `JWT`s (Stateless) |
| --- | --- | --- |
| **Wire format** | Random high-entropy ID (`"tok_9f8a..."`) referencing server-side session state. | `Header.Payload.Signature` signed with the `IdP`'s private asymmetric key (`ES256` / `RS256`). |
| **Verification cost** | **1 network call per request** (or short-TTL cache) to introspect the central session store. | **Microseconds in local CPU/RAM** using the `IdP`'s cached public key set (`JWKS`). |
| **Availability risk** | Central token store becomes a **Tier-0 hot-path SPOF** if uncached. | **Statically stable**: services keep verifying existing tokens even if the `IdP` goes down. |
| **Revocation** | **Instantaneous** (`DELETE` session row in central store). | **Delayed until `exp`** unless paired with short TTLs or a pushed revocation list. |

### Four Production Guardrails for `JWT` Verification

If you choose stateless `JWT`s (the standard choice for high-QPS APIs), interviewers look for four concrete guardrails:

1. **Stale-Tolerant `JWKS` Caching and Rate-Limited `kid` Refresh**:
   Never fetch `/.well-known/jwks.json` synchronously on request threads, and never evict valid cached signing keys when a background refresh fails.
   Publish rotated keys (`kid`) to `JWKS` hours before signing with them, keep a long stale-if-error grace window (`24+ hours`), and **rate-limit refreshes triggered by unknown `kid` headers** (for example, at most once per minute).
   Without that rate limit, an attacker sending thousands of forged tokens with random `kid` values triggers a cache-penetration flood from your servers straight into your `IdP`.
2. **Strict Algorithm (`alg`), Issuer (`iss`), and Audience (`aud`) Validation**:
   - *Algorithm Confusion*: Never trust the token header's `alg` value blindly (which enables `alg: "none"` or RSA-public-key-as-HMAC-secret exploits). Enforce an explicit server-side asymmetric allowlist (`["ES256", "RS256"]`).
   - *Cross-Service Confused Deputy*: Suppose `BillingService` (`aud = "billing-api"`) and `AdminService` (`aud = "admin-api"`) trust the same corporate `IdP`. If `AdminService` checks the signature and `iss` without verifying `aud == "admin-api"`, a compromised low-privilege service holding a valid user token meant for `billing-api` can replay that exact token against `admin-api` to escalate privileges.
3. **Narrowing Scope Across Hops (`On-Behalf-Of` Token Exchange, `RFC 8693`)**:
   Do not forward a user's broad edge token unchanged across five internal microservices.
   Either exchange the inbound token via **OAuth 2.0 Token Exchange (`RFC 8693`, On-Behalf-Of)** for a downstream-scoped token (`aud = "inventory-api"`, preserving both `sub = user` and `act = caller-service`), or terminate user auth at the gateway and pass explicit caller context over `mTLS`-authenticated internal channels[^rfc8693].
4. **Closing the Stateless Revocation Gap**:
   Keep access-token lifetimes short (`5 to 15 minutes`), backed by stateful **Refresh Tokens** checked at the `IdP` on renewal.
   When immediate revocation is required (compromised account, terminated employee), push revoked session/token IDs (`jti`) asynchronously to a compact in-memory set or local Redis cache at the API gateways so `99.999%` of requests still validate purely in RAM.

---

## 3. Authorization at scale: `RBAC`, `ABAC`, and Google Zanzibar (`ReBAC`)

Authentication (`AuthN`) proves *who* the caller is; Authorization (`AuthZ`) decides *whether* that principal may perform an action on a specific resource.
Large platforms use three authorization models:
- **Role-Based Access Control (`RBAC`)**: Grants coarse roles (`Reader`, `Contributor`, `Admin`) at scopes (`Organization -> Project -> Resource`). Fast and simple, but explodes into thousands of custom roles when users share individual documents, folders, or ad-hoc resources across team boundaries.
- **Attribute-Based Access Control (`ABAC`)**: Evaluates policy predicates over principal, resource, and environment attributes (`user.Region == resource.Region && device.Compliant == true`). Expressive for compliance guardrails, but hard to reverse-index (*"List every resource Alice can edit"* requires scanning resources unless attributes are indexed).
- **Relationship-Based Access Control (`ReBAC` / Google Zanzibar)**: Models group memberships, folder hierarchies, and direct shares uniformly as a directed graph of **Relation Tuples** (`object#relation@subject`)[^zanzibar-2019]:
  - `doc:design-spec#viewer@group:platform-eng#member` (*"Members of `platform-eng` can view `doc:design-spec`."*)
  - `group:platform-eng#member@user:alice` (*"`alice` is a member of `platform-eng`."*)
  Checking `Can(alice, viewer, doc:design-spec)` becomes a bounded reachability walk over cached relation tuples.

### The "New Enemy" Problem and Causal Tokens (`Zookies`)

Why can't a global authorization service simply replicate ACL changes asynchronously with eventual consistency?
Because stale authorization replicas create the **New Enemy Problem**[^zanzibar-2019]:

```
t1: Alice removes Bob from group:sre            ---> Committed on AuthZ Primary at Version = 101
t2: Alice creates secret incident doc D1        ---> Committed at Version = 102 (ACL: group:sre#member)
    (assuming Bob can no longer see group:sre)
t3: Bob calls Read(D1)                          ---> Routed to lagging AuthZ Replica B (still at Version = 100)
    Replica B still has group:sre#member@bob from v100 => FALSELY GRANTS BOB ACCESS TO D1!
```

Notice why this violates causal order ($t_1 \rightarrow t_2$): Bob was removed *before* `D1` existed, yet reading from a replica lagging behind that causal boundary resurrects his revoked membership against new content.

At the same time, forcing every `Check()` call at millions of RPS to pay a cross-region consensus quorum read (`100+ ms`) would ruin read latency.
Google Zanzibar solves both constraints using an opaque causal consistency token called a **`Zookie`**[^zanzibar-2019]:
1. When an application updates sensitive ACLs or creates protected content (like saving `D1` at `t2`), the AuthZ store returns a monotonic commit watermark (**`zookie = 102`**), which the application stores alongside `D1`'s metadata.
2. When Bob reads `D1`, the document service passes `minZookie = 102` into `AuthZ.Check(doc:D1, viewer, bob, minZookie: 102)`.
3. **Fast Path (`> 99%` of reads)**: Any local AuthZ replica whose applied replication watermark is `>= 102` answers out of local RAM in `< 1 ms` with zero cross-region calls.
4. **Causal Guard Path (`< 1%` right after a write)**: If a replica is lagging (`watermark < 102`), it refuses to answer from stale state and waits briefly for replication to catch up (or forwards to a fresh replica), blocking the New Enemy leak deterministically.
*(Note: this is the exact same causal session-token pattern used by `Cosmos DB` Session consistency and `Read-Your-Writes` watermarks in Module 06.)*

---

## 4. KMS Envelope Encryption (`KEK` vs `DEK`)

Suppose every tenant's files or database payloads must be encrypted at rest using keys backed by a cloud Hardware Security Module (`AWS KMS`, `Azure Key Vault`, `Cloud KMS`).
Root keys inside an HSM (**Key Encryption Keys, `KEKs`**) never leave the hardware boundary in plaintext, and KMS APIs enforce strict regional rate limits (typically a few thousand crypto operations per second, at `5 to 15 ms` network RTT).
Calling `Kms.Encrypt(kekId, recordBytes)` directly on every incoming `2 KB` write at `100,000 RPS` will immediately fail with `HTTP 429` throttling and add milliseconds to every request.

Storage engines and cloud services avoid hot-path KMS calls using **Envelope Encryption**[^aws-kms-envelope]:

```
1. Mint / Wrap Data Key (1 KMS call per file, SSTable, or N-minute window):
   [ Service ] --GenerateDataKey(KekId)--> [ Cloud KMS / HSM ]
               <--(PlaintextDEK, WrappedDEK)-- (32-byte DEK encrypted under HSM-resident KEK)

2. Bulk Local Encryption (Millions of ops/sec in CPU AES-NI, 0 KMS network calls):
   Plaintext + PlaintextDEK ===(Local AES-256-GCM)===> { WrappedDEK, KekVersion, Nonce, Ciphertext, AuthTag }

3. Decryption (Bounded in-memory LRU cache of Hash(WrappedDEK) -> PlaintextDEK):
   Cache Miss? Call KMS.UnwrapKey(WrappedDEK) once -> Cache DEK with short TTL -> Decrypt locally in CPU!
```

Envelope encryption gives you three operational wins worth naming in any design review:
1. **Throughput and Static Stability**: Bulk `AES-256-GCM` runs in microseconds on CPU hardware instructions (`AES-NI`) with zero per-record KMS calls.
2. **Zero-Re-Encryption Key Rotation**: Rotating a root `KEK` from `v1` to `v2` does **not** require reading and re-encrypting petabytes of historical ciphertext. New `DEK`s are wrapped under `KEK v2`, older records retain `KekVersion = v1` in their header so decryption keeps working, and if policy requires retiring `v1` completely, a background job re-wraps only the tiny `32-byte` `WrappedDEK` headers without touching the multi-gigabyte data blocks.
3. **Bounded Customer-Managed Key (`CMK`) Revocation**: Bounding how long any plaintext `DEK` may live in worker memory (for example, `5 minutes` TTL) ensures that if an enterprise customer revokes their root `CMK` in their vault, all workers fail `UnwrapKey` within at most 5 minutes.

---

## Before you move on

Make sure you can state these four patterns concisely if asked in an interview:
- **Secretless Workload Identity**: Eliminate stored passwords/keys by having the local host attest container identity and exchange short-lived `OIDC` assertions or `SPIFFE` certificates, caching access tokens in memory with proactive background refresh.
- **Stateless `JWT` Guardrails**: Verify asymmetric `JWT`s locally against a stale-tolerant `JWKS` cache (rate-limiting unknown-`kid` refreshes), validate `alg`, `iss`, and **`aud`** (preventing Confused Deputy replays), narrow downstream tokens via `On-Behalf-Of` exchange, and combine short access-token TTLs with refresh tokens or pushed revocation lists.
- **Zanzibar `ReBAC` & Causal `Zookies`**: Store permissions as `object#relation@subject` tuples, and attach a monotonic causal version token (`zookie`) to protected resources so lagging replicas cannot grant revoked users access to newly created secrets (**New Enemy** bug).
- **Envelope Encryption**: Keep HSM-resident `KEK`s off the hot path by encrypting bulk data locally with short-lived symmetric `DEK`s and storing the KMS-wrapped `DEK` alongside the ciphertext.

Self-check: an API service verifies `JWT`s by fetching `/.well-known/jwks.json` synchronously whenever it sees an unknown `kid` header, checks `iss` and `exp` (but skips `aud`), and calls `KeyVault.EncryptAsync` on every `4 KB` document upload.
Identify the three distinct production failures (one availability/DDoS, one privilege escalation, and one throughput bottleneck) and state the exact fix for each.

---

### Sources

[^zanzibar-2019]: **Tier 1: Ruoming Pang et al., "Zanzibar: Google's Consistent, Global Authorization System" (*USENIX ATC*, 2019, pp. 33-46)**: Relation-tuple data model (`ReBAC`), the "New Enemy" causal consistency anomaly, and `zookie` consistency watermarks.
[^spiffe-spec]: **Tier 1: CNCF SPIFFE Specification (*Secure Production Identity Framework for Everyone*)**: Workload attestation and short-lived `X.509-SVID` / `JWT-SVID` issuance without static secrets ([https://spiffe.io/docs/latest/spiffe-about/overview/](https://spiffe.io/docs/latest/spiffe-about/overview/)).
[^rfc7519]: **Tier 1: M. Jones, J. Bradley, and N. Sakimura, *RFC 7519: JSON Web Token (JWT)* & *RFC 7517: JSON Web Key (JWK)* (IETF, May 2015)**: Signed compact claims, `iss`/`aud`/`exp` validation, and `JWKS` public key rotation.
[^rfc8693]: **Tier 1: M. Jones, A. Nadalin, B. Campbell, J. Bradley, and C. Mortimore, *RFC 8693: OAuth 2.0 Token Exchange* (IETF, January 2020)**: Standard protocol for On-Behalf-Of (`OBO`) delegation and audience-restricted service-to-service tokens.
[^aws-kms-envelope]: **Tier 3: AWS KMS Cryptographic Details & Microsoft Azure Key Vault Envelope Encryption Architecture Guides**: HSM-resident Key Encryption Keys (`KEK`), locally cached Data Encryption Keys (`DEK`), authenticated `AES-GCM` envelopes, and key rotation.
