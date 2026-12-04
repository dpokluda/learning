# Exercise Companion: Sections 01 to 11

> Read [`00-HOW-TO-USE.md`](./00-HOW-TO-USE.md) first.
> Answer **Part A** in writing with the module closed, implement **Part B** until your tests pass, and only then check [`ANSWER-BOOK.md`](./ANSWER-BOOK.md).

## Exercise Index

| Section | Module | Core Azure invariant proved in Part B |
| --- | --- | --- |
| [Section 01](#section-01-azure-fabric-hierarchy-and-arm-architecture) | 01 Fabric & ARM Architecture | Hierarchical ARM Resource ID parsing across child/extension scopes; regional per-principal and $15\times$ subscription token buckets. |
| [Section 02](#section-02-building-resource-providers-and-async-lro-contracts) | 02 Resource Providers & LROs | Declarative `PUT` idempotency, `409` active-LRO exclusivity, `412` `ETag` guards, `Azure-AsyncOperation` status, and `204` `DELETE`. |
| [Section 03](#section-03-entra-id-managed-identities-and-zero-secret-auth) | 03 Entra ID & Managed Identities | Singleflight cold-start token caching with proactive `RefreshOn` background renewal across `IMDS` outages; `aud` + AppRole validation. |
| [Section 04](#section-04-key-vault-managed-hsm-and-cryptography-at-scale) | 04 Key Vault & Managed HSM | Weighted 10-second HSM quota math (`RSA-4096` = $8\times$ `RSA-2048`); versionless `CMK` wrapping with cached versioned unwrap and TTL revocation. |
| [Section 05](#section-05-vnets-private-link-snat-and-front-door-networking) | 05 Private Link, DNS & SNAT | `privatelink.*` split-horizon `NXDOMAIN` reproduction and `FallbackToInternet` fix; `NAT Gateway` multi-destination SNAT reuse and `65s` cooldown. |
| [Section 06](#section-06-azure-storage-architecture-and-consistency-physics) | 06 Azure Storage Physics | Invisible uncommitted `StageBlock` uploads until atomic `CommitBlockList` with `ETag` CAS and `15-60s` bounded Blob Lease enforcement. |
| [Section 07](#section-07-cosmos-db-partitioning-ru-economics-and-change-feed) | 07 Cosmos DB Partitioning & RUs | Monotonic `50 GB / 10K RU` physical partition splits permanently diluting per-partition `RU/s`; `x-ms-session-token` `LSN` read-your-writes. |
| [Section 08](#section-08-messaging-fabric-event-hubs-service-bus-and-event-grid) | 08 Event Hubs, Service Bus & Grid | Service Bus `MessageId` dedup, `$DeadLetterQueue` isolation, and `SessionId` FIFO Sequential Convoys; Event Hubs `OwnerLevel` epoch fencing. |
| [Section 09](#section-09-safe-deployment-practices-stamps-and-sovereign-clouds) | 09 SDP Stamps & Sovereign Clouds | Dual bake-time + minimum-sample-volume + SLO burn promotion gates; air-gapped Sovereign Cloud endpoint resolution without hardcoded suffixes. |
| [Section 10](#section-10-azure-sdk-for-net-resiliency-and-kql-observability) | 10 `Azure.Core` & KQL Triage | Server `Retry-After` floor + non-idempotent timeout safety in `HttpPipeline`; Kusto `datetime` shard + inverted term-index pruning before JSON parse. |
| [Section 11](#section-11-capstone-designing-microsoftmeridian-end-to-end) | 11 Capstone: `Microsoft.Meridian` | End-to-end sovereign stamp workspace provisioning, statically stable Data Plane ingestion during Control Plane outage, `CMK` caching, and `SDP` gating. |

---

## Section 01: Azure Fabric Hierarchy and ARM Architecture

### Part A: Active Recall Questionnaire

1. Distinguish **Geographies**, **Regions**, **Availability Zones (`AZs`)**, and **Paired Regions** on Azure. Why must modern Azure services never assume every primary region has a native paired twin?
2. Contrast **Locally Redundant**, **Zonal (Pinned)**, and **Zone-Redundant** deployments: in each mode, who is responsible for cross-zone replication and traffic failover when Zone 2 loses power?
3. Why does an Azure **Resource Group** have its own `location` property if it can hold child resources in any region, and what breaks versus stays healthy during an outage of the Resource Group's metadata region?
4. Trace the five governance steps **Azure Resource Manager (`ARM`)** executes synchronously before forwarding a `PUT` request to a Resource Provider, and explain why an RP endpoint must verify ARM's mutual-TLS client certificate.
5. State ARM's **Regional Token-Bucket Throttling** limits for `reads`, `writes`, and `deletes` (both per-principal and the subscription-wide multiplier), and explain why old `12,000 reads/hour per ARM instance` mental models no longer describe ARM behavior.
6. Instead of polling thousands of individual ARM `GET` endpoints in a loop to inventory subscription state, which Azure service should fleet controllers query to avoid exhausting subscription read buckets?

### Part B: Hands-On C# Drill (`Chapter01.cs`)

**The invariant to implement:** Parse canonical ARM Resource IDs accurately across root resources, multi-level child resources (`workspaces/policies`), and attached extension resources (`/providers/Microsoft.Authorization/locks/...`) without fragile fixed-index array splits. Separately, enforce ARM's regional write token bucket (`200` burst, `10/sec` refill per service principal) paired with the $15\times$ subscription-wide global bucket (`3,000` burst, `150/sec` refill).

**Starter stub:**

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter01
{
    [TestMethod]
    public void Arm_resource_id_parser_extracts_nested_child_and_extension_scopes_accurately()
    {
        throw new NotImplementedException();
    }

    [TestMethod]
    public void Arm_regional_token_bucket_enforces_both_per_principal_and_15x_global_subscription_ceilings()
    {
        throw new NotImplementedException();
    }
}
```

---

## Section 02: Building Resource Providers and Async LRO Contracts

### Part A: Active Recall Questionnaire

1. Contrast the normative ARM Resource Provider contract for **`PUT`**, **`PATCH`**, and **`DELETE`**. What exact HTTP status code must `DELETE` return when the target resource has already been deleted, and why?
2. How should an RP respond when a second `PUT` arrives for the same resource while an asynchronous provisioning operation is still non-terminal: (a) if the payload matches the in-flight goal state versus (b) if the payload requests a conflicting SKU?
3. How do `If-Match` and `If-None-Match: "*"` `ETag` headers prevent lost updates and duplicate creations?
4. Name the **only three terminal values** of `properties.provisioningState` recognized by ARM, and explain what happens to a Bicep deployment if a crashed worker leaves `provisioningState` set to `"Provisioning"` indefinitely.
5. Contrast polling **`Azure-AsyncOperation`** against polling **`Location`** (header precedence, HTTP status codes while in progress vs completed, and response JSON body shape).
6. Why does a caller granted RBAC permission *only* at the leaf resource scope receive `403 Forbidden` when polling `/subscriptions/{sub}/providers/Microsoft.Meridian/locations/{region}/operationStatuses/{opId}`, and how do you prevent that?

### Part B: Hands-On C# Drill (`Chapter02.cs`)

**The invariant to implement:** Implement a declarative `MeridianResourceProvider` supporting goal-state idempotent `PUT` (`201` on creation, `200` on identical replay), `409 Conflict` on conflicting mutations while non-terminal, `400` on immutable `location` changes, `412 Precondition Failed` on `If-Match` `ETag` mismatch, `Azure-AsyncOperation` status transitions (`InProgress -> Succeeded/Failed`), and idempotent `DELETE` (`200` then `204`).

**Starter stub:**

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter02
{
    [TestMethod]
    public void Put_is_goal_state_idempotent_blocks_conflicting_in_flight_mutations_and_tracks_async_status()
    {
        throw new NotImplementedException();
    }

    [TestMethod]
    public void Etag_optimistic_concurrency_and_idempotent_delete_honor_arm_rpc_contract()
    {
        throw new NotImplementedException();
    }
}
```

---

## Section 03: Entra ID, Managed Identities, and Zero-Secret Auth

### Part A: Active Recall Questionnaire

1. Distinguish an Entra **Application Object (`appId`)** from a **Service Principal (`ObjectId`)** in a multi-tenant SaaS architecture. Which identifier is placed in `principalId` when creating an Azure RBAC `RoleAssignment`?
2. Contrast **Entra Directory Roles**, **Azure RBAC `actions`**, and **Azure RBAC `dataActions`**. Why can a subscription `Contributor` delete a Key Vault or Cosmos DB account yet fail with `403` when reading a secret or document?
3. When should a Principal service choose a **User-Assigned Managed Identity (`UAMI`)** over a **System-Assigned Managed Identity**, and how does **Workload Identity Federation** on AKS differ from VM-level **`IMDS` (`169.254.169.254`)**?
4. State the **two production hazards** of using unconstrained `DefaultAzureCredential` on an Azure host (privilege fallback and `ManagedIdentityCredential` retry mode).
5. Why must `TokenCredential` instances be registered as **Singletons**, and how does proactive renewal at **`AccessToken.RefreshOn`** protect Data Plane static stability during an `IMDS` or Entra ID blip?
6. Contrast **App Roles** (`client_credentials`) with **On-Behalf-Of (`OBO`)** token exchange, and explain how **Managed Resource Groups (`MRG`) + `denyAssignments`** enable secretless cross-tenant customer-hosted data planes.

### Part B: Hands-On C# Drill (`Chapter03.cs`)

**The invariant to implement:** Implement `ResilientProactiveTokenCache` (coalescing concurrent cold-start callers via singleflight locking, triggering non-blocking background refresh once `now >= RefreshOn`, and continuing to serve the valid cached token if `IMDS` fails during the `RefreshOn..ExpiresOn` window) plus `EntraAppRoleValidator` (blocking Confused Deputy audience replay and missing App Roles).

**Starter stub:**

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter03
{
    [TestMethod]
    public Task Proactive_refresh_on_token_cache_coalesces_cold_starts_and_survives_imds_outage_inside_refresh_window()
    {
        throw new NotImplementedException();
    }

    [TestMethod]
    public void Entra_s2s_token_validator_rejects_confused_deputy_audience_mismatch_and_missing_app_roles()
    {
        throw new NotImplementedException();
    }
}
```

---

## Section 04: Key Vault, Managed HSM, and Cryptography at Scale

### Part A: Active Recall Questionnaire

1. Compare **Key Vault Standard**, **Key Vault Premium**, and **Key Vault Managed HSM** across cryptographic hardware boundaries, RBAC governance independence, and object limits.
2. Why must every production Key Vault use **Azure RBAC authorization** (`enableRbacAuthorization: true`) rather than legacy Vault Access Policies, and why are **Soft Delete + Purge Protection** mandatory for Customer-Managed Keys (`CMK`)?
3. State Key Vault's **10-second per-vault regional transaction limits** for `RSA-2048` software keys, `RSA-2048` HSM keys, `RSA-3072` HSM keys, and `RSA-4096` HSM keys. Why does switching from `RSA-2048 HSM` to `RSA-4096 HSM` reduce throughput by $8\times$?
4. Why does creating `20` separate Key Vaults inside **one single Azure Subscription** fail to increase aggregate `UnwrapKey` throughput past $5\times$ a single vault's limit?
5. When implementing **`CMK` Envelope Encryption** with Key Vault **Autorotation** enabled, why must your configuration store a **versionless Key URI** for wrapping new `DEK`s while your ciphertext header stores the **exact versioned `KeyId`** for unwrapping?
6. Describe the **Two-Phase Dual-Valid Rotation Protocol** (including **Subject Name + Issuer [`SN+I`]** trust) for rotating X.509 client certificates across a fleet with zero downtime.

### Part B: Hands-On C# Drill (`Chapter04.cs`)

**The invariant to implement:** Implement `WeightedKeyVaultThrottleGate` (enforcing the shared 4,000-unit 10-second rolling budget where `RSA-2048 SW = 1`, `RSA-2048 HSM = 2`, `RSA-3072 HSM = 8`, and `RSA-4096 HSM = 16`, returning `RetryAfterSeconds` on exhaustion) and `CmkEnvelopeEncryptor` (wrapping `AES-256-GCM` `DEK`s against the latest autorotated key of a versionless `CMK` URI, caching unwrapped `DEK`s by versioned `KeyId` for a 15-minute TTL, and failing deterministically after TTL expiration if customer access is revoked).

**Starter stub:**

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter04
{
    [TestMethod]
    public void Weighted_key_vault_budget_throttles_rsa4096_hsm_eight_times_faster_than_rsa2048_hsm()
    {
        throw new NotImplementedException();
    }

    [TestMethod]
    public void Versionless_cmk_uri_wraps_with_latest_autorotated_version_and_unwraps_historical_versions_from_cache()
    {
        throw new NotImplementedException();
    }
}
```

---

## Section 05: VNets, Private Link, SNAT, and Front Door Networking

### Part A: Active Recall Questionnaire

1. Why does **Azure Private Link (`Private Endpoint` + `Private Link Service`)** scale cleanly for multi-tenant PaaS/SaaS services where **VNet Peering** (`RFC 1918` CIDR overlap) and **VNet Injection** fail, and in which direction can TCP connections be initiated across a Private Endpoint?
2. Trace the **`privatelink.*` public `CNAME` indirection chain** (`stcontoso.blob.core.windows.net -> stcontoso.privatelink.blob.core.windows.net`) for both an external internet caller and a VNet caller with a linked Private DNS Zone.
3. Walk through the exact **`privatelink` `NXDOMAIN` peer-resource bug**: why does linking `privatelink.blob.core.windows.net` to your VNet break resolution to a partner's *public* storage account if that partner also attached a Private Endpoint in their own VNet, and what VNet Link setting fixes it?
4. Contrast **Default Load Balancer Outbound SNAT (`Static Preallocation`)** with **Azure NAT Gateway (`Dynamic On-Demand SNAT`)**, including NAT Gateway's port count per Public IP, maximum Public IPs, multi-destination port reuse rule, and `TCP FIN` cooldown timer.
5. How does **Azure Front Door Premium (`AFD`)** accelerate global TLS handshakes (`Split-TCP Anycast`), and how does `AFD -> Private Link Origin` allow regional stamps to operate with zero public ingress IPs?
6. Why does attaching a 1-million-port NAT Gateway **not** excuse instantiating `new HttpClient()` per outbound call in `.NET`?

### Part B: Hands-On C# Drill (`Chapter05.cs`)

**The invariant to implement:** Implement `SplitHorizonPrivateDnsResolver` (demonstrating `NXDOMAIN` on peer `privatelink` CNAMEs when `enableFallbackToInternet` is `false` and proper public fallback when `true`) and `SimulatedNatGateway` (allowing simultaneous reuse of the same SNAT port across distinct destination endpoints while enforcing a `65,000 ms` cooldown after `TCP FIN` toward the same destination).

**Starter stub:**

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter05
{
    [TestMethod]
    public void Split_horizon_privatelink_dns_causes_nxdomain_on_peer_private_endpoint_resources_until_fallback_is_enabled()
    {
        throw new NotImplementedException();
    }

    [TestMethod]
    public void Nat_gateway_reuses_snat_ports_across_distinct_destinations_and_enforces_65s_tcp_fin_cooldown_per_destination()
    {
        throw new NotImplementedException();
    }
}
```

---

## Section 06: Azure Storage Architecture and Consistency Physics

### Part A: Active Recall Questionnaire

1. What consistency guarantee does Azure Storage provide inside the primary region? Compare **`LRS`**, **`ZRS`**, **`GRS`**, and **`GZRS`** across availability-zone survival, paired-region dependency, and unplanned regional failover **`RPO`**.
2. Why is **`ZRS`** superior to plain **`GRS`** when a single datacenter suffers a fire or cooling failure, and why does `GZRS` fail to deploy in newer Azure regions like `italynorth` or `polandcentral`?
3. When should you enable **ADLS Gen2 Hierarchical Namespace (`isHnsEnabled: true`)** over flat Blob Storage?
4. Trace how **`StageBlock` (`Put Block`) + `CommitBlockList` (`Put Block List`)** guarantees atomic reader visibility on multi-gigabyte blobs, and explain how `If-Match` and `If-None-Match: "*"` `ETag` conditions prevent lost updates.
5. What are the valid bounded durations of an **Azure Blob Lease**, why should automated fleets avoid `-1` infinite leases, and why is a Blob Lease alone insufficient to fence writes against a *separate* database?
6. Contrast **Account/Service SAS** with **User Delegation SAS**: why does setting `allowSharedKeyAccess: false` break Service SAS, and how does User Delegation SAS sign Valet Key URLs using Entra ID credentials?

### Part B: Hands-On C# Drill (`Chapter06.cs`)

**The invariant to implement:** Implement `SimulatedBlockBlobContainer` supporting invisible uncommitted block staging (`StageBlock`), atomic `CommitBlockList` assembly guarded by `If-None-Match: "*"`, `If-Match` `ETag` Compare-And-Swap (`412` on mismatch), and `15-60s` time-bounded exclusive **Blob Leases** that automatically expire if the lease holder crashes.

**Starter stub:**

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter06
{
    [TestMethod]
    public void Staged_blocks_remain_invisible_until_commit_block_list_and_etag_preconditions_block_lost_updates()
    {
        throw new NotImplementedException();
    }

    [TestMethod]
    public void Bounded_blob_lease_blocks_unleased_writes_until_lease_expires_after_worker_crash()
    {
        throw new NotImplementedException();
    }
}
```

---

## Section 07: Cosmos DB Partitioning, RU Economics, and Change Feed

### Part A: Active Recall Questionnaire

1. Contrast a Cosmos DB **Logical Partition** (`20 GB` cap) with a **Physical Partition** (`50 GB` and `10,000 RU/s` cap). Write the formula for the maximum `RU/s` available to a single physical partition when a container has $R_{\text{total}}$ `RU/s` across $P$ physical partitions, and explain why historical data spikes cause permanent `RU` dilution!
2. How do **Hierarchical Partition Keys (`HPK`, up to 3 levels)** allow a single tenant to grow past `20 GB` and `10,000 RU/s` while avoiding full `1,000`-partition fan-out on tenant-prefix queries, and when is a low-cardinality Level-1 key problematic during initial ingestion?
3. Compare the `RU` cost of a `1 KB` **`ReadItemAsync(id, pk)` point read** versus a `SELECT * FROM c WHERE c.id = ...` SQL query, and explain how customizing the **Indexing Policy** reduces write `RU` consumption.
4. Name Cosmos DB's **five consistency levels** from strongest to weakest. How does **Dynamic Quorum** improve availability on `3+`-region `Strong` accounts, and why is `Bounded Staleness` an anti-pattern on multi-region write accounts?
5. How does **`Session` consistency** guarantee Read-Your-Writes at `1 RU` cost using **`x-ms-session-token`**, and what happens when stateless web servers fail to pass that token across requests?
6. What are the transactional scope and limits of **`TransactionalBatch`**, and why should **Cosmos DB Change Feed** producers use **Soft-Delete (`isDeleted = true` + `TTL`)** instead of hard `DeleteItemAsync` calls?

### Part B: Hands-On C# Drill (`Chapter07.cs`)

**The invariant to implement:** Implement `CosmosContainerThroughputModel` (modeling monotonic physical partition splits at `50 GB` or `10,000 RU/s` and proving that shrinking data/RU later still divides `ProvisionedContainerRu / PhysicalPartitionCount` evenly, triggering hot-partition `429`s) and `CosmosPartitionReplicaSet` (proving `Session` consistency returns stale lagging-replica reads unless the caller propagates the `x-ms-session-token` `LSN` barrier).

**Starter stub:**

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter07
{
    [TestMethod]
    public void Physical_partition_splits_permanently_dilute_per_partition_ru_budget_causing_hot_partition_429s()
    {
        throw new NotImplementedException();
    }

    [TestMethod]
    public void Session_consistency_requires_propagating_partition_lsn_token_across_stateless_callers_to_read_own_writes()
    {
        throw new NotImplementedException();
    }
}
```

---

## Section 08: Messaging Fabric: Event Hubs, Service Bus, and Event Grid

### Part A: Active Recall Questionnaire

1. Contrast **Azure Event Hubs**, **Azure Service Bus**, and **Azure Event Grid** across data model (`stream` vs `brokered command` vs `discrete event`), cursor ownership, ordering guarantees, dead-lettering, and duplicate detection.
2. In **Event Hubs**, how does `EventProcessorClient` coordinate partition ownership across pods, how do **`OwnerLevel` (`Epoch`) receivers** fence off zombie split-brain consumers at the AMQP broker layer, and when must `UpdateCheckpointAsync` be called?
3. Explain the **Service Bus `Peek-Lock` + `MaxAutoLockRenewalDuration` trap**: what happens at `5 minutes and 1 second` when a default `ServiceBusProcessor` runs a `7-minute` provisioning task?
4. How does Service Bus handle poison messages via `MaxDeliveryCount` and **`$DeadLetterQueue` (`DLQ`)** compared to an Event Hubs partition log?
5. Explain how Service Bus **Message Sessions (`RequiresSession = true`, `SessionId = tenantId`)** implement the **Sequential Convoy** pattern so thousands of tenants run in parallel while each individual tenant's commands execute in strict FIFO order without races.
6. What is **Event Hubs Capture**, and how does it eliminate custom stream-to-lakehouse archiver fleets?

### Part B: Hands-On C# Drill (`Chapter08.cs`)

**The invariant to implement:** Implement `SimulatedServiceBusSessionQueue` (enforcing `MessageId` duplicate detection, exclusive per-`SessionId` worker locking and non-interleaved FIFO delivery, `Peek-Lock` timeout reclamation, and automatic `$DeadLetterQueue` routing after `maxDeliveryCount` abandons without blocking other tenant sessions) plus `EventHubPartitionEpochGate` (fencing stale `OwnerLevel` consumers upon rebalance).

**Starter stub:**

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter08
{
    [TestMethod]
    public void Service_bus_sessions_enforce_per_tenant_fifo_convoy_dedup_and_dead_letter_without_blocking_other_tenants()
    {
        throw new NotImplementedException();
    }

    [TestMethod]
    public void Event_hubs_epoch_receiver_fences_stale_consumer_upon_partition_rebalance()
    {
        throw new NotImplementedException();
    }
}
```

---

## Section 09: Safe Deployment Practices, Stamps, and Sovereign Clouds

### Part A: Active Recall Questionnaire

1. In the **Deployment Stamps** pattern on Azure, why should each production stamp live inside its **own dedicated Azure Subscription** rather than inside separate Resource Groups of one shared subscription?
2. Why is flipping a global feature flag or configuration setting across all regions at once a violation of **Safe Deployment Practices (`SDP`)**?
3. State the **AZ and Regional Serialization Rules** of `SDP` during broad rollout waves.
4. Why is a time-only bake gate (`Wait 12 hours in Canary`) vulnerable to the **Quiet Weekend Trap**, and what three conditions must a sound `SDP` promotion gate check simultaneously?
5. Contrast the ARM, Entra Authority, Storage, and Key Vault domain suffixes across **`AzureCloud`**, **`AzureUSGovernment`**, and **`AzureChinaCloud`**.
6. How do you structure Bicep outputs, `TokenCredentialOptions.AuthorityHost`, and CI checks so a single C# service binary deploys cleanly into Sovereign Clouds with zero code changes?

### Part B: Hands-On C# Drill (`Chapter09.cs`)

**The invariant to implement:** Implement `SdpPromotionGate.EvaluateRingHealth` (blocking promotion when bake duration or minimum observed sample volume is unmet, and triggering `RollbackRequired` when short- or long-window SLO burn rates breach threshold) and `SovereignCloudCatalog` (resolving ARM, Entra Authority, Storage, and Key Vault endpoints dynamically across `AzureCloud`, `AzureUSGovernment`, and `AzureChinaCloud`).

**Starter stub:**

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter09
{
    [TestMethod]
    public void Sdp_promotion_gate_requires_both_bake_duration_and_sample_volume_and_halts_on_burn_spike()
    {
        throw new NotImplementedException();
    }

    [TestMethod]
    public void Sovereign_cloud_catalog_builds_air_gapped_endpoints_without_hardcoded_public_azure_domains()
    {
        throw new NotImplementedException();
    }
}
```

---

## Section 10: Azure SDK for .NET Resiliency and KQL Observability

### Part A: Active Recall Questionnaire

1. Why are modern `Azure.Core` SDK clients (`BlobServiceClient`, `SecretClient`) **thread-safe Singletons** that do **not** implement `IDisposable`, while SDK input/output **model DTOs** (`KeyVaultSecret.Properties.Tags`) are *not* thread-safe?
2. Trace the order of policies inside **`Azure.Core.HttpPipeline`**, and explain why the default `Retry.NetworkTimeout = 100s` across `MaxRetries = 3` can stall a Data Plane request for `> 400 seconds` if not tightened!
3. When a network call throws a per-try timeout (`OperationCanceledException`), why is it safe to retry an idempotent `PUT` or `GET` yet **unsafe** to automatically retry a non-idempotent `POST` without an idempotency key?
4. In **Kusto Query Language (`KQL`)**, state the selectivity ordering rule for `where` clauses (`datetime` shard pruning -> string term index -> numeric scan), and explain why `has` and `==` beat `contains` and `=~`.
5. Why is `where DynamicCol has "0x80072EE2" | where DynamicCol.ErrorCode == "0x80072EE2"` orders of magnitude faster than `where DynamicCol.ErrorCode == "0x80072EE2"` alone over 500M rows?
6. In `KQL`, which table belongs on the **left** side of a `join`, when should you add `hint.strategy=broadcast` vs `hint.shufflekey=<key>`, and what problem does `summarize arg_max(Timestamp, *) by Id` + `join kind=leftanti` solve during incident triage?

### Part B: Hands-On C# Drill (`Chapter10.cs`)

**The invariant to implement:** Implement `ResilientHttpPipeline` (enforcing linked per-try `CancelAfter` timeouts, honoring server `Retry-After` headers when larger than exponential backoff on `429/503`, and refusing blind retries on timed-out non-idempotent requests) and `KustoSelectiveExecutor` (pruning columnar extents by `datetime` min/max and inverted term index before parsing JSON rows).

**Starter stub:**

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter10
{
    [TestMethod]
    public Task Pipeline_honors_server_retry_after_on_429_and_refuses_unsafe_retry_on_non_idempotent_timeout()
    {
        throw new NotImplementedException();
    }

    [TestMethod]
    public void Kusto_shard_and_term_index_planner_skips_extents_by_time_and_token_before_parsing_json()
    {
        throw new NotImplementedException();
    }
}
```

---

## Section 11: Capstone: Designing `Microsoft.Meridian` End to End

### Part A: Active Recall Questionnaire

1. Walk through how **`Microsoft.Meridian`** separates its ARM Control Plane (`99.9%`, `PC/EC`) from its regional cellular Data Plane stamps (`99.99%`, `PA/EL`) so a complete 4-hour ARM or RP Control Plane outage causes **zero** Data Plane ingestion errors.
2. Why does `Microsoft.Meridian` deploy `ZRS` Storage and Zone-Redundant Cosmos DB across 3 AZs rather than relying on `GRS` region pairs when launching in regions like `italynorth`?
3. Trace how a customer's VNet workload connects privately to `Microsoft.Meridian` alongside roaming edge agents connecting via **Azure Front Door Premium**, while keeping **zero public IPs** on Meridian's regional stamp VNets.
4. How does `Microsoft.Meridian` satisfy both `800,000 events/sec` throughput and a `15-minute` Customer-Managed Key (`CMK`) revocation SLA when a banking customer supplies an `RSA-4096 HSM` key (`25 ops/sec` vault ceiling)?
5. Why does `Microsoft.Meridian` use **Hierarchical Partition Keys** (`["/workspaceId", "/clusterId", "/findingId"]`) in Cosmos DB, **Event Hubs + Capture** for raw telemetry, and **Service Bus Sessions** for workspace provisioning sagas?
6. Explain how `Microsoft.Meridian` supports regulated Tier-4 customers who require compute and storage inside their own Azure subscription (`Managed Resource Group` + `denyAssignment` + cross-tenant delegated identity) and runs identically in `AzureUSGovernment`.

### Part B: Capstone C# Drill (`Chapter11.cs`)

**The invariant to implement:** Build `MeridianPlatformCoordinator` uniting Sovereign Cloud endpoint resolution (`AzureUSGovernment` vs `AzureCloud`), capacity-bounded subscription-isolated stamp placement (`italynorth` and `usgovvirginia`), asynchronous ARM `201` + `Azure-AsyncOperation` workspace provisioning that hydrates a stamp-local snapshot, statically stable Data Plane ingestion with cached per-workspace `AES-256-GCM` `CMK` `DEK`s while `ControlPlaneOffline = true`, and `SDP` ring promotion gating.

**Starter stub:**

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter11
{
    [TestMethod]
    public void Meridian_capstone_provisions_sovereign_stamp_workspace_async_and_evaluates_statically_stable_data_plane()
    {
        throw new NotImplementedException();
    }

    [TestMethod]
    public void Meridian_capstone_isolates_tenant_subscriptions_and_blocks_unsafe_rollout_promotion()
    {
        throw new NotImplementedException();
    }
}
```
