# 12: Distributed Identity, Authorization, and Cryptography

In Module 11 we traced how TLS and reverse proxies secure a single network hop from the edge into a datacenter.
Securing the wire, however, solves only half the trust problem.
Once an encrypted request crosses the API gateway and triggers calls across dozens of internal microservices, background queue workers, and multi-tenant storage shards, three distributed-systems questions immediately arise.
First, how do thousands of ephemeral containers authenticate to databases and peer services **without** storing static passwords or API keys that inevitably leak or expire during an incident?
Second, how does a high-throughput Data Plane verify caller tokens and fine-grained permissions (`RBAC`, `ABAC`, or relationship graphs) in sub-millisecond latency **without** taking a synchronous hot-path dependency on a central Identity Provider or serving stale permissions after an access revocation?
Third, how do you encrypt millions of tenant records per second using hardware-backed cloud Key Management Services (`KMS`) when HSM hardware throttles at a few thousand requests per second?

This module answers all three questions from vendor-neutral distributed-systems principles: **Workload Identity Federation (`OIDC` and `SPIFFE`)**, **statically stable `JWT / JWKS` verification and token exchange**, **Google Zanzibar's global relationship-based authorization (`ReBAC` and causal `zookies`)**, and **KMS Envelope Encryption (`KEK` / `DEK` hierarchies)**.

> **Prerequisite:** [Module 03: Time, Clocks, and Ordering of Events](./03-time-clocks-and-ordering-of-events.md), [Module 06: Consistency and Transaction Isolation Models](./06-consistency-and-transaction-isolation-models.md), and [Module 11: Networking, Proxies, and Real-Time Protocols](./11-networking-proxies-and-realtime-protocols.md).

---

## 1. Zero-trust workload identity: eliminating static secrets with OIDC and SPIFFE

Historically, teams authenticated microservices to databases and downstream APIs by generating long-lived static secrets (database passwords, API keys, or client certificates with two-year expirations) and injecting them via environment variables or secret stores.
At fleet scale, static secrets fail in two ways:
1. **Blast Radius and Exfiltration**: Any log dump, SSRF vulnerability, or compromised CI runner that reads an environment variable obtains a credential valid from anywhere until manually rotated.
2. **Rotation Outages**: Rotating a shared secret across 500 pods and 10 consumer services without dual-key overlap windows routinely causes self-inflicted authentication blackouts.

Modern cloud platforms eliminate static application secrets altogether using **Platform-Attested Workload Identity** (`OIDC Workload Identity Federation` and `SPIFFE / SPIRE`)[^spiffe-spec][^rfc8693]:

```
CONTAINER HOST / NODE                                       CLOUD IAM / TRUST AUTHORITY
+---------------------------------------------------+       +-------------------------------------------+
|  [ Application Pod (Zero Stored Secrets!) ]       |       |                                           |
|         |                                         |       |                                           |
|         | (1. Request identity over localhost     |       |                                           |
|         v     Unix socket / IMDS loopback)        |       |                                           |
|  [ Local Node Attestor (SPIRE Agent / kubelet) ]  |       |                                           |
|    * Verifies kernel PID, cgroup, container hash  |       |                                           |
|    * Signs or fetches short-lived OIDC JWT / SVID |======>|  2. Validates OIDC issuer signature &     |
|                                                   |<======|     claims (sub="ns:prod:sa:twin-writer") |
|         | (3. Returns 1-hour scoped token / cert) |       |     Issues short-lived scoped access token|
+---------|-----------------------------------------+       +-------------------------------------------+
          v
  [ Target Storage / Downstream Service ]
```

Trace why no human or deployment pipeline ever handles a secret in this flow:
1. **Local Kernel Attestation**: When a pod starts, the orchestrator or local **SPIRE Agent** inspects kernel-level process metadata (Unix domain socket peer credentials, container image digest, namespace, and service account) and issues the workload a short-lived cryptographic identity document (`15 to 60 minutes` TTL): either a **SPIFFE Verifiable Identity Document (`X.509-SVID`)** for mTLS or a signed **OIDC JSON Web Token (`JWT-SVID`)** carrying the canonical subject claim `spiffe://atlas.prod/ns/ingest/sa/twin-writer`[^spiffe-spec].
2. **Federated Token Exchange (`OIDC`)**: When the workload needs to access a cloud resource (even across cloud providers or into a customer's account in a `BYOA` architecture, Module 21), it presents that short-lived OIDC token to the target Security Token Service (`STS`). The target `STS` verifies the cryptographic signature against the cluster's public OIDC discovery keys and mints a narrowly scoped access token. Because tokens auto-refresh in memory every 30 minutes via the local node agent, secret rotation is continuous and invisible.

Although every cloud vendor brands these primitives differently, the underlying distributed architecture is identical across providers:

| Architectural Primitive | Open / CNCF Standard | AWS | Microsoft Azure | Google Cloud |
| --- | --- | --- | --- | --- |
| **Secretless Service Identity** | `SPIFFE / SPIRE` (`X.509` or `JWT SVID`) | IAM Roles (`IRSA` / Pod Identity) | Managed Identity & Workload Identity Federation | Workload Identity Federation |
| **Delegated Storage Token (`Valet Key`)** | Scoped capability URL (`HMAC` / signed token) | S3 Presigned URL | Storage Shared Access Signature (`SAS`) | Cloud Storage Signed URL |
| **Hardware Key Custody & Envelope Root** | PKCS#11 HSM / KMIP | AWS KMS / CloudHSM | Azure Key Vault / Managed HSM | Cloud KMS / Cloud HSM |

---

## 2. Token verification at scale: stateless JWT/JWKS vs revocation and static stability

When an external client or peer service sends `Authorization: Bearer <token>` at `500,000 RPS`, how should your Data Plane verify who the caller is?
You must choose between two token representations with opposite consistency and availability profiles[^rfc7519]:

- **Opaque Reference Tokens (Stateful Introspection)**: The token is a random 128-bit string (`"tok_9f8a..."`) indexing a row in a central session store or Identity Provider (`IdP`). Revocation is instantaneous (`DELETE` the row), **but every API call requires a network lookup against the central token store**, adding latency and turning the token store into a Tier-0 single point of failure.
- **Self-Contained Signed JWTs (`RFC 7519`, Stateless Verification)**: The token is a compact `Header.Payload.Signature` structure signed with the `IdP`'s private asymmetric key (`ECDSA ES256` or `RSA RS256`). Every API gateway and microservice caches the `IdP`'s public **JSON Web Key Set (`JWKS`)** in RAM and verifies signatures locally in microseconds with **zero network calls per request**.

### Protecting Static Stability and Security on the JWT Verification Path

Relying on JWTs in production requires four non-negotiable engineering guardrails:

1. **Statically Stable `JWKS` Caching (Surviving an `IdP` Outage)**:
   Never fetch the `IdP`'s `/.well-known/jwks.json` endpoint synchronously on a request thread, and never evict valid cached public keys when a background refresh fails!
   Pre-publish new signing keys (`kid = "2026-12-key"`) to `JWKS` hours *before* the `IdP` begins signing tokens with them, cache the key set in memory with a long stale-if-error grace window (`24+ hours`), and rate-limit unknown-`kid` refreshes (`at most 1 refresh per minute`) so an attacker sending random bogus `kid` headers cannot trigger a cache-penetration DDoS against your Identity Provider.
   With that guardrail in place, **even if your central Identity Provider goes completely offline, existing authenticated sessions continue working across the Data Plane with zero errors** (preserving Static Stability, Module 20).
2. **Strict Algorithm, Issuer (`iss`), and Audience (`aud`) Validation**:
   Two classic vulnerabilities break naive JWT middleware:
   - *Algorithm Confusion*: Accepting the `alg` header blindly allows an attacker to set `alg: "none"` or trick a library into verifying an `HMAC-SHA256` signature using the server's *public* RSA key bytes as the symmetric secret. Always hardcode an explicit asymmetric algorithm allowlist (`["ES256", "RS256"]`).
   - *Cross-Service Confused Deputy*: Suppose Service A (`aud = "billing-api"`) and Service B (`aud = "rollout-admin-api"`) both trust tokens signed by the same corporate `IdP`. If Service B verifies the cryptographic signature and `iss` claim *without* verifying `aud == "rollout-admin-api"`, a compromised low-privilege service holding a valid token meant for `billing-api` can replay that exact token against `rollout-admin-api` to escalate privileges!
3. **Token Exchange (`On-Behalf-Of`, `RFC 8693`) Across Service Hops**:
   When a user calls Frontend Gateway -> `RolloutService` -> `StorageCatalogService`, do not forward the user's broad browser token across five internal hops. Instead, either exchange the inbound token via **OAuth 2.0 Token Exchange (`RFC 8693`)** for a downstream-scoped token (`aud = "storage-catalog"`, carrying both `sub = user` and `act = rollout-service`), or verify the user at the edge and pass signed internal claims over mTLS-authenticated workload channels.
4. **Solving the Stateless JWT Revocation Gap**:
   Because stateless JWTs are not checked against a central database on every call, how do you revoke a compromised user session or leaked device credential immediately?
   Combine **short access-token lifetimes (`5 to 15 minutes`)** (renewed via stateful refresh tokens at the `IdP`) with an asynchronously pushed **Revocation Push Stream / Compact Bitset** (identical to the Emergency Kill-Switch propagation in Module 20): gateways evaluate `99.999%` of tokens purely in local RAM while checking `revokedSessionIds.Contains(jti)` against a tiny stamp-local memory set updated within seconds.

---

## 3. Global authorization: RBAC, ABAC, and Google Zanzibar (`ReBAC` and the "New Enemy" problem)

Authentication (`AuthN`) proves *who* the caller is; Authorization (`AuthZ`) decides *what* that caller is allowed to do on a specific resource.
Enterprise platforms evolve through three authorization models:
- **Role-Based Access Control (`RBAC`)**: Assigns principals coarse roles (`TenantAdmin`, `RolloutReader`) scoped to a hierarchy (`Tenant -> Project`). Simple and fast, but explodes into thousands of bespoke roles when sharing individual resources across teams or organizations.
- **Attribute-Based Access Control (`ABAC`)**: Evaluates boolean policy predicates over principal, resource, and environment attributes (`user.Region == resource.Region && device.RiskScore < 20`). Expressive for compliance guardrails, but expensive to reverse-index (*"List all documents Alice can view"* requires scanning resources unless predicates are indexed).
- **Relationship-Based Access Control (`ReBAC` / Google Zanzibar)**: Models all permissions, group memberships, and resource hierarchies as a uniform directed graph of **Relation Tuples**[^zanzibar-2019]:

$$
\langle \text{Object} \rangle \# \langle \text{Relation} \rangle @ \langle \text{User or Userset} \rangle
$$

For example, just two tuples express nested group inheritance cleanly:
- `rollout:eu-patch-9#viewer@group:eu-operators#member` (*"All members of `eu-operators` are viewers of `rollout:eu-patch-9`."*)
- `group:eu-operators#member@user:alice` (*"`alice` is a member of `eu-operators`."*)

Answering `Check(rollout:eu-patch-9, viewer, user:alice)` walks the tuple graph (with distributed memoization and consistent-hash routing by object ID so hot group expansions stay cached in RAM across millions of QPS)[^zanzibar-2019].

### The "New Enemy" Causal Consistency Bug (and How `Zookies` Solve It)

Why could Google not simply replicate Zanzibar's relation tuples asynchronously using eventual consistency?
Because stale authorization replicas create a severe security vulnerability known as the **New Enemy Problem**[^zanzibar-2019]:

```
Timeline of the "New Enemy" Bug under Eventual Consistency:
===========================================================
t1: Admin Alice removes Bob from group:sre       ---> Written to AuthZ Primary (Version = 101)
t2: Alice creates secret incident doc D1,        ---> D1 saved in Doc Store; ACL grants group:sre access (Version = 102)
    assuming Bob can no longer see group:sre!
t3: Bob calls Read(D1). Doc service checks AuthZ ---> Routed to lagging AuthZ Replica B (still at Version = 100!)
    Replica B sees group:sre#member@bob (from v100) + new D1 ACL => FALSELY ALLOWS BOB TO READ D1!
```

Look at why this violates causal safety ($t_1 \rightarrow t_2$): Bob never had access to `D1` at any valid point in history, because his membership was revoked *before* `D1` even existed!
Yet reading from a replica lagging behind causal order resurrects his revoked membership and grants him access to new secrets.

On the other hand, forcing *every* `Check()` call at `10,000,000 RPS` to execute a cross-continent linearizable Paxos quorum read (`150 ms`) would destroy Data Plane latency.
Zanzibar resolves both constraints simultaneously using an opaque causal consistency token called a **`Zookie`** (backed by Google Spanner's TrueTime external-consistency timestamps, Module 03)[^zanzibar-2019]:
1. Whenever an application modifies sensitive access control or creates a protected content version (such as Alice removing Bob at `t1` and saving `D1` at `t2`), Zanzibar commits the tuple mutation and returns a **`Zookie` (`V_min = 102`)**, which the application stores right inside `D1`'s metadata row.
2. When Bob requests `D1`, the document service loads `D1`'s metadata (`zookie = 102`) and calls `Authz.Check(doc:D1, viewer, user:bob, minZookie: 102)`.
3. **Fast Path (`> 99%` of requests)**: Any local regional AuthZ replica whose replicated log watermark `ReplicaVersion >= 102` evaluates the graph **immediately out of local memory in `< 1 ms`** with zero cross-region coordination!
4. **Causal Guard Path (`< 1%` fresh mutations)**: If `ReplicaVersion < 102` (like Replica B sitting at `100`), the replica **refuses to answer from stale state**; it either waits a few milliseconds for its replication stream to reach `102` or forwards that specific check to an up-to-date quorum replica, blocking the New Enemy leak deterministically!

---

## 4. KMS Envelope Encryption at scale (`KEK` vs `DEK`)

Suppose every tenant's telemetry payloads and device secrets must be encrypted at rest using tenant-specific keys rooted in a FIPS 140-3 Hardware Security Module (`Cloud KMS / Key Vault`).
Hardware security modules intentionally never export raw root key material (`Key Encryption Keys`, or **`KEKs`**) outside the HSM boundary, and cloud KMS endpoints enforce strict rate limits (typically `2,000 to 10,000 cryptographic operations/second` per key, at `5 to 15 ms` network RTT).
If your `1.67M writes/sec` ingestion fleet called `KmsClient.EncryptAsync(payload)` on every 1 KB record, your service would hit `HTTP 429` throttling within 10 milliseconds!

Distributed storage systems solve this universal bottleneck with **Envelope Encryption**[^aws-kms-envelope]:

```
1. Mint / Wrap Data Key (1 KMS RPC per N minutes or per Blob/SSTable):
   [ Worker ] --GenerateDataKey(KekId)--> [ Cloud KMS / HSM ]
              <--(PlaintextDEK, WrappedDEK)-- (DEK encrypted under HSM-resident KEK)

2. High-Speed Local Encryption (Millions of records/sec in CPU AES-NI, 0 KMS RPCs!):
   Plaintext Record + PlaintextDEK ===(Local AES-256-GCM)===> { WrappedDEK, KekVersion, Nonce, Ciphertext, AuthTag }

3. Decryption (With Bounded Local LRU Cache on Hash(WrappedDEK) -> PlaintextDEK):
   Read { WrappedDEK, ... } -> Cache Miss? Call KMS.UnwrapKey(WrappedDEK) once -> Decrypt locally in nanoseconds!
```

Trace the three operational wins of Envelope Encryption:
1. **Orders-of-Magnitude Higher Throughput and Lower Latency**: Encrypting a 64 MB SSTable or 50,000 streaming events with `AES-256-GCM` in CPU hardware (`AES-NI`) using a cached **Data Encryption Key (`DEK`)** takes microseconds and makes **zero hot-path KMS network calls**.
2. **Zero-Re-Encryption Key Rotation**: When compliance requires rotating a tenant's root `KEK` from `v1` to `v2`, you do **not** immediately read and re-encrypt 5 petabytes of historical Parquet files. New `DEK`s are wrapped under `KEK v2`, historical `WrappedDEK` headers still record `KekVersion = v1` for seamless decryption, and a background metadata job can re-wrap existing `32-byte` `WrappedDEK` envelopes from `v1` to `v2` without touching the underlying multi-gigabyte ciphertexts.
3. **Bounded Crypto-Shredding / Customer Key Revocation (`CMK`)**: By bounding both the max lifetime (`e.g., 5 minutes`) and max message count of any cached plaintext `DEK` in worker memory (and zeroing key bytes on eviction), revoking a tenant's root `CMK` in their cloud account guarantees that every worker fails `KMS.UnwrapKey` within at most 5 minutes, rendering all stored ciphertexts unreadable.

Let us implement both **Zanzibar Causal-Zookie Authorization** and an **Envelope Encryption Key Ring** in clean, deterministic C# to see the invariants directly:

```csharp
using System.Security.Cryptography;

public readonly record struct RelationTuple(string ObjectId, string Relation, string Subject);

public sealed class ZanzibarReplica
{
    private readonly HashSet<RelationTuple> _tuples = new HashSet<RelationTuple>();
    private readonly Dictionary<(string ObjectId, string Relation), List<string>> _usersetRules =
        new Dictionary<(string ObjectId, string Relation), List<string>>();

    public long AppliedWatermark { get; private set; }

    public void ApplyLogEntry(long version, bool isAdd, RelationTuple tuple)
    {
        if (version <= AppliedWatermark)
        {
            return;
        }

        if (isAdd)
        {
            _tuples.Add(tuple);
            if (tuple.Subject.Contains('#', StringComparison.Ordinal))
            {
                (string ObjectId, string Relation) key = (tuple.ObjectId, tuple.Relation);
                if (!_usersetRules.TryGetValue(key, out List<string>? targets))
                {
                    targets = new List<string>();
                    _usersetRules[key] = targets;
                }

                targets.Add(tuple.Subject);
            }
        }
        else
        {
            _tuples.Remove(tuple);
        }

        AppliedWatermark = version;
    }

    // Evaluates access only if this replica has caught up to at least minZookie,
    // preventing the "New Enemy" stale-ACL vulnerability.
    public (bool IsFreshEnough, bool Allowed) Check(
        string objectId,
        string relation,
        string user,
        long minZookie)
    {
        if (AppliedWatermark < minZookie)
        {
            return (IsFreshEnough: false, Allowed: false);
        }

        return (IsFreshEnough: true, Allowed: EvaluateGraph(objectId, relation, user));
    }

    private bool EvaluateGraph(string objectId, string relation, string user)
    {
        if (_tuples.Contains(new RelationTuple(objectId, relation, user)))
        {
            return true;
        }

        if (_usersetRules.TryGetValue((objectId, relation), out List<string>? indirectUsersets))
        {
            foreach (string userset in indirectUsersets)
            {
                int hashIdx = userset.IndexOf('#', StringComparison.Ordinal);
                string groupObj = userset[..hashIdx];
                string groupRel = userset[(hashIdx + 1)..];
                if (EvaluateGraph(groupObj, groupRel, user))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
```

---

## 5. Identity, authorization, and cryptography in the Atlas platform

In **Atlas**, these four security invariants protect `500 million` devices and thousands of enterprise tenants without introducing single points of failure:
- **SPIFFE / OIDC Workload Identity Across Stamps and Customer Accounts**: Zero Atlas microservices hold database passwords or storage account keys. Intra-stamp services authenticate via `SPIFFE` mTLS certificates rotated hourly, and Control Plane reconciliation workers access Tier-4 customer-hosted `Managed Resource Groups` (Module 21) via federated `OIDC` tokens scoped exclusively to that customer's resource group.
- **Statically Stable Edge JWT Verification + Revocation Bitset**: Tenant admin APIs verify asymmetric `ES256` JWTs locally against a `24-hour` stale-tolerant `JWKS` cache, checking strict `aud = "https://api.atlas.io"` claims while enforcing instant session/device revocation via the stamp-local revocation bitset.
- **Zanzibar `Zookies` on Firmware Rollout Approvals**: When an admin revokes an operator from `group:prod-approvers` and creates a restricted defense firmware package, the package metadata stores the returned `Zookie` so no lagging regional authorization cache can ever permit the removed operator to approve or download the new package.
- **Envelope Encryption per Tenant Coalesced Row Group**: Telemetry coalescing workers (Module 21) mint one `AES-256-GCM` `DEK` per tenant every 5 minutes via KMS (`1 KMS call` instead of `500,000`), encrypting Parquet Row Groups at memory speed while honoring customer-managed key (`CMK`) revocation SLAs.

---

## Before you move on

Zero-trust distributed security replaces static secrets and synchronous hot-path bottlenecks with cryptographic delegation and causal bounds.
**Workload Identity Federation (`OIDC` and `SPIFFE`)** attests container identity locally via the host agent to eliminate stored credentials.
**Stateless `JWT` verification** paired with stale-tolerant **`JWKS` caching**, strict **`aud` / `alg` validation**, **`RFC 8693` token exchange**, and **short TTLs + pushed revocation sets** keeps the Data Plane statically stable even when the central Identity Provider goes down.
**Google Zanzibar (`ReBAC`)** models permissions as directed `object#relation@subject` tuples and attaches monotonic causal **`Zookies`** to protected resources so lagging replicas never suffer the **New Enemy** vulnerability.
Finally, **Envelope Encryption** wraps short-lived local **Data Encryption Keys (`DEK`)** under HSM-resident **Key Encryption Keys (`KEK`)**, running bulk `AES-GCM` encryption in CPU hardware without throttling cloud KMS endpoints.

To test your understanding before moving to Module 13, analyze this changed case: an engineer designs a high-security microservice that encrypts every incoming `2 KB` user document by calling `KeyVaultClient.EncryptAsync(tenantKekId, documentBytes)` directly on the HTTP request path, and verifies caller `JWT`s by configuring the middleware to fetch `https://login.idp.example/.well-known/openid-configuration` synchronously whenever a token arrives with an unrecognized `kid` header (with no rate limit on refreshes).
1. At `25,000 write RPS` for a single large enterprise tenant, what happens to the `KeyVaultClient.EncryptAsync` path, and how does **Envelope Encryption with bounded `DEK` caching** change the KMS request rate?
2. What happens to your microservice and your Identity Provider if an external attacker sends `10,000 requests/second` carrying forged JWTs with random UUIDs in the unverified `kid` header (`"kid": "random-1"`, `"kid": "random-2"`, ...)?
If either failure mode is not immediately obvious, review **Section 2** and **Section 4** before continuing.

---

### Sources

[^zanzibar-2019]: **Tier 1: Ruoming Pang, Ramon Caceres, Mike Burrows, Zhifeng Chen, Pratik Dave, Nathan Germer, Alexander Golynski, Kevin Graney, Nina Kang, Karthik Channakeshava, Jeffrey L. Korn, Abhishek Parmar, D. K. Srinivasan, andicheng Zhang, "Zanzibar: Google's Consistent, Global Authorization System" (*USENIX ATC*, 2019, pp. 33–46)**: Relation-tuple data model (`ReBAC`), the "New Enemy" causal consistency anomaly, `zookie` consistency tokens over Spanner TrueTime, and Leopard/consistent-hash graph evaluation.
[^spiffe-spec]: **Tier 1: CNCF SPIFFE Specification (*Secure Production Identity Framework for Everyone*)**: Workload attestation, `spiffe://` trust-domain URI naming, and short-lived `X.509-SVID` / `JWT-SVID` issuance without static secrets ([https://spiffe.io/docs/latest/spiffe-about/overview/](https://spiffe.io/docs/latest/spiffe-about/overview/)).
[^rfc7519]: **Tier 1: M. Jones, J. Bradley, and N. Sakimura, *RFC 7519: JSON Web Token (JWT)* & *RFC 7517: JSON Web Key (JWK)* (IETF, May 2015)**: Normative specifications for signed compact claims, `iss`/`aud`/`exp` validation, and `JWKS` public key rotation.
[^rfc8693]: **Tier 1: M. Jones, A. Nadalin, B. Campbell, J. Bradley, and C. Mortimore, *RFC 8693: OAuth 2.0 Token Exchange* (IETF, January 2020)**: Standard protocol for On-Behalf-Of (`OBO`) delegation, `act` actor claims, and audience-restricted service-to-service tokens.
[^aws-kms-envelope]: **Tier 3: AWS Key Management Service Cryptographic Details & Microsoft Azure Key Vault Envelope Encryption Architecture Guides**: HSM-resident Key Encryption Keys (`KEK`), locally cached Data Encryption Keys (`DEK`), authenticated `AES-GCM` envelopes, and crypto-shredding bounds.
