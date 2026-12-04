# 12: Reference: Azure Limits, Contracts, KQL, and Bibliography

Keep this lookup module open during architecture reviews, on-call rotations, and system-design prep.
It consolidates the critical Azure service quotas, throttling budgets, wire-protocol headers, sovereign-cloud suffixes, `KQL` optimization rules, production outage playbooks, and verified public documentation links from Modules 01 through 11.

---

## 1. Azure service quotas, partitions, and throttling limits cheat sheet

| Azure Service / Resource | Hard Quota or Throttling Ceiling | Key Principal Takeaway | Module |
| --- | --- | --- | --- |
| **ARM Subscription Reads (`GET`)** | **`250` burst / `25/sec` refill** per principal per region (`3,750` / `375/s` global $15\times$ sub cap) | Never loop ARM `GET` for fleet inventory; use **Azure Resource Graph (`ARG`)** or Event Grid. | [Module 01](./01-azure-fabric-hierarchy-and-arm-architecture.md) |
| **ARM Subscription Writes / Deletes** | **`200` burst / `10/sec` refill** per principal per region (`3,000` / `150/s` global $15\times$ sub cap) | Isolate stamps into **separate subscriptions** so provisioning bursts never contend. | [Module 01](./01-azure-fabric-hierarchy-and-arm-architecture.md) |
| **Key Vault (`RSA-2048` SW vs HSM)** | **`4,000` (SW) / `2,000` (HSM) ops per `10s`** per vault per region (`5x` subscription cap) | Use **Envelope Encryption (`DEK` caching)**; adding $> 5$ vaults in 1 sub buys `0` extra RPS! | [Module 04](./04-key-vault-managed-hsm-and-cryptography-at-scale.md) |
| **Key Vault (`RSA-3072` / `RSA-4096` HSM)** | **`500` (`3072`) / `250` (`4096`) ops per `10s`** (`25 ops/s` max for `RSA-4096` HSM!) | `RSA-4096 HSM` carries an **$8\times$ quota weight**; never unwrap per request without caching. | [Module 04](./04-key-vault-managed-hsm-and-cryptography-at-scale.md) |
| **Key Vault Secrets/Certs & Backups** | `300` create/import per `10s`; `4,000` `GET` per `10s`; **`500` max versions** for `Backup` | Rotate on schedule rather than creating thousands of versions on a single secret. | [Module 04](./04-key-vault-managed-hsm-and-cryptography-at-scale.md) |
| **Managed HSM** | `5` instances/sub/region, `5,000` keys/HSM, `100` versions/key | Single-tenant FIPS 140-3 L3 HSM with independent local HSM RBAC. | [Module 04](./04-key-vault-managed-hsm-and-cryptography-at-scale.md) |
| **NAT Gateway Outbound `SNAT`** | **`64,512` ports per Public IP**, up to `16` IPs (**`1,032,192` ports**); **`65s` `TCP FIN` cooldown** | Eliminates static per-VM LB preallocation exhaustion; pair with singleton `HttpClient` pools. | [Module 05](./05-vnets-private-link-snat-and-front-door-networking.md) |
| **Block Blob Storage** | Up to `50,000` blocks $\times$ `4,000 MiB` (`~190.7 TiB`); Blob Lease = `15–60s` (or infinite) | Stage blocks invisibly via `StageBlock` + atomic `CommitBlockList` with `If-Match` `ETag`. | [Module 06](./06-azure-storage-architecture-and-consistency-physics.md) |
| **Cosmos DB Logical Partition** | **`20 GB` max storage** (and `10,000 RU/s` ceiling via its host physical partition) | Use up to 3-level **Hierarchical Partition Keys (`HPK`)** so large tenants scale past `20 GB`. | [Module 07](./07-cosmos-db-partitioning-ru-economics-and-change-feed.md) |
| **Cosmos DB Physical Partition** | **`50 GB` max storage & `10,000 RU/s` max throughput**; $R_{\text{phys}} = R_{\text{total}} / P$ | Physical splits **never auto-merge**; historical data spikes permanently increase $P$ and dilute `RU/s`! | [Module 07](./07-cosmos-db-partitioning-ru-economics-and-change-feed.md) |
| **Cosmos DB `TransactionalBatch`** | Up to **`100` operations** or **`2 MB` payload** within **1 single logical partition key** | Atomic ACID snapshot commit + automatic **Change Feed** emission (no Outbox polling needed). | [Module 07](./07-cosmos-db-partitioning-ru-economics-and-change-feed.md) |
| **Service Bus `Peek-Lock`** | `LockDuration` up to `5 min`; `MaxAutoLockRenewalDuration` default **`5 min`**; `MaxDeliveryCount = 10` | Raise `MaxAutoLockRenewalDuration` for long handlers; use `SessionId` for per-tenant FIFO convoys. | [Module 08](./08-messaging-fabric-event-hubs-service-bus-and-event-grid.md) |
| **`Azure.Core` `ClientOptions.Retry`** | Default `MaxRetries = 3`, `Delay = 0.8s`, per-try **`NetworkTimeout = 100s`** | Tighten `NetworkTimeout` (`2–5s`) on Data Plane paths so dead sockets don't hang `400+ seconds`! | [Module 10](./10-azure-sdk-for-net-resiliency-and-kql-observability.md) |

---

## 2. ARM, LRO, and concurrency HTTP wire contract table

| Scenario / Mechanism | Request Headers / Method | Expected Response & Invariant |
| --- | --- | --- |
| **Idempotent Create / Update** | `PUT .../workspaces/{name}?api-version=...` | `201 Created` (new) or `200 OK` (existing/idempotent replay); body includes `properties.provisioningState`. |
| **Conflicting Concurrent Write** | `PUT` / `PATCH` with different goal state while LRO active | **`409 Conflict`** with structured `{ "error": { "code": "...", "message": "..." } }`. |
| **Optimistic Concurrency Guard** | `PUT` / `PATCH` with `If-Match: "0x8DC..."` | **`412 Precondition Failed`** if current persisted `etag` differs; prevents lost updates. |
| **Create-Only Exclusivity** | `PUT` with `If-None-Match: "*"` | **`412 / 409`** if resource or blob already exists. |
| **Idempotent Delete** | `DELETE .../workspaces/{name}` | `200 OK` / `202 Accepted` if deleting existing; **`204 No Content` (NEVER `404`!)** if already deleted. |
| **Async Status Poll (`Preferred`)** | `GET` URL from **`Azure-AsyncOperation`** header | Always **`200 OK`** with JSON `{ "status": "InProgress" \| "Succeeded" \| "Failed" \| "Canceled" }` (+ `"error"` on fail). |
| **Async Status Poll (`Fallback`)** | `GET` URL from **`Location`** header (only if no `Azure-AsyncOperation`) | **`202 Accepted`** while running; **`200 OK`** (with resource) or **`204 No Content`** when finished. |
| **Cosmos DB Session Read-Your-Writes** | Pass `x-ms-session-token` (`SessionToken`) from prior write | Skips lagging replicas whose `LSN < token`, guaranteeing Read-Your-Writes at `1 RU` cost. |

---

## 3. Sovereign cloud environment matrix

| Setting | Azure Public (`AzureCloud`) | Azure US Gov (`AzureUSGovernment`) | Azure China (`AzureChinaCloud`) |
| --- | --- | --- | --- |
| **ARM Endpoint** | `https://management.azure.com` | `https://management.usgovcloudapi.net` | `https://management.chinacloudapi.cn` |
| **Entra Authority** | `https://login.microsoftonline.com` | `https://login.microsoftonline.us` | `https://login.chinacloudapi.cn` |
| **Storage Suffix** | `core.windows.net` | `core.usgovcloudapi.net` | `core.chinacloudapi.cn` |
| **Key Vault Suffix** | `vault.azure.net` | `vault.usgovcloudapi.net` | `vault.azure.cn` |
| **Service Bus / Event Hubs** | `servicebus.windows.net` | `servicebus.usgovcloudapi.net` | `servicebus.chinacloudapi.cn` |

---

## 4. Production Azure incident debugging playbook

| Live-Site Symptom | Root Cause on Azure | Immediate Mitigation & Permanent Fix |
| --- | --- | --- |
| **`HTTP 429` from Entra ID or `IMDS` (`169.254.169.254`) during normal load** | App instantiates `new ManagedIdentityCredential()` or `new DefaultAzureCredential()` per request, bypassing MSAL's in-memory cache. | Register one **Singleton `ManagedIdentityCredential` / `WorkloadIdentityCredential`** via `AddAzureClients` ([Module 03](./03-entra-id-managed-identities-and-zero-secret-auth.md)). |
| **App authenticates as an engineer's personal account on a VM or fails with `0` retries on `IMDS` blips** | `DefaultAzureCredential` ran in `0-retry` fail-fast mode or fell through to a stale `az login` CLI cache on disk. | Replace `DefaultAzureCredential` in production with explicit **`ManagedIdentityCredential`** (`5-retry` resilient mode, [Module 03](./03-entra-id-managed-identities-and-zero-secret-auth.md)). |
| **Customer gets `403` when polling Bicep/SDK deployment status even though `PUT` returned `201`** | Caller has RBAC only on the leaf resource, lacking `*/locations/operationStatuses/read` at RG/Sub scope. | Include `locations/operationStatuses/read` in built-in RP Contributor/Operator roles ([Module 02](./02-building-resource-providers-and-async-lro-contracts.md)). |
| **VNet pods resolve own Private Endpoint fine, but get `NXDOMAIN` calling a partner's public Storage Account** | VNet links `privatelink.blob.core.windows.net`, and partner's storage account has a Private Endpoint in *their* VNet (triggering public `CNAME` to `privatelink.*`). | Enable **`Fallback to Internet` (`NxDomainRedirect`)** on the Private DNS Zone's VNet Link ([Module 05](./05-vnets-private-link-snat-and-front-door-networking.md)). |
| **Intermittent outbound `SYN` timeouts from 1 AKS node while other 19 nodes are healthy** | Static Load Balancer **SNAT port preallocation** exhausted on 1 node (`new HttpClient()` churn to same destination IP:port). | Attach **Azure NAT Gateway** (`64,512` dynamic ports/IP) and pool singleton `HttpClient` / `Azure.Core` clients ([Module 05](./05-vnets-private-link-snat-and-front-door-networking.md)). |
| **Cosmos DB returns `HTTP 429` at `3,000 RU/s` on a container provisioned for `60,000 RU/s`** | Container has $P = 20$ physical partitions (from past size/RU peaks), capping each physical partition at `60,000 / 20 = 3,000 RU/s` on a hot key! | Verify `NormalizedRUConsumption` by `PartitionKeyRangeId`; redesign hot key using **Hierarchical Partition Keys (`HPK`)** ([Module 07](./07-cosmos-db-partitioning-ru-economics-and-change-feed.md)). |
| **Service Bus job executes twice concurrently and throws `MessageLockLost` on completion** | Handler exceeded **`MaxAutoLockRenewalDuration` (default `5 min`)**, allowing broker `Peek-Lock` to expire mid-run. | Raise `MaxAutoLockRenewalDuration`, split into shorter idempotent saga steps, and pass lock-lost cancellation ([Module 08](./08-messaging-fabric-event-hubs-service-bus-and-event-grid.md)). |

---

## 5. Consolidated public bibliography

1. **Azure Well-Architected Framework: Regions & Availability Zones**: [https://learn.microsoft.com/azure/well-architected/design-guides/regions-availability-zones](https://learn.microsoft.com/azure/well-architected/design-guides/regions-availability-zones)
2. **ARM Regional Token-Bucket Throttling & Limits**: [https://learn.microsoft.com/azure/azure-resource-manager/management/request-limits-and-throttling](https://learn.microsoft.com/azure/azure-resource-manager/management/request-limits-and-throttling)
3. **ARM Asynchronous Operations (`Azure-AsyncOperation` & `Location`)**: [https://learn.microsoft.com/azure/azure-resource-manager/management/async-operations](https://learn.microsoft.com/azure/azure-resource-manager/management/async-operations)
4. **Reliability in Azure Resource Manager**: [https://learn.microsoft.com/azure/reliability/reliability-resource-manager](https://learn.microsoft.com/azure/reliability/reliability-resource-manager)
5. **Authentication Best Practices with `Azure.Identity` for `.NET`**: [https://learn.microsoft.com/dotnet/azure/sdk/authentication/best-practices](https://learn.microsoft.com/dotnet/azure/sdk/authentication/best-practices)
6. **Managed Identities Best Practice Recommendations**: [https://learn.microsoft.com/entra/identity/managed-identities-azure-resources/managed-identity-best-practice-recommendations](https://learn.microsoft.com/entra/identity/managed-identities-azure-resources/managed-identity-best-practice-recommendations)
7. **Azure Key Vault & Managed HSM Service Limits**: [https://learn.microsoft.com/azure/key-vault/general/service-limits](https://learn.microsoft.com/azure/key-vault/general/service-limits)
8. **Azure Key Vault Throttling Guidance**: [https://learn.microsoft.com/azure/key-vault/general/overview-throttling](https://learn.microsoft.com/azure/key-vault/general/overview-throttling)
9. **Azure Private Endpoint Private DNS Zone Configuration**: [https://learn.microsoft.com/azure/private-link/private-endpoint-dns](https://learn.microsoft.com/azure/private-link/private-endpoint-dns)
10. **Source Network Address Translation (`SNAT`) with Azure NAT Gateway**: [https://learn.microsoft.com/azure/nat-gateway/nat-gateway-snat](https://learn.microsoft.com/azure/nat-gateway/nat-gateway-snat)
11. **Azure Storage Redundancy (`LRS`, `ZRS`, `GRS`, `GZRS`)**: [https://learn.microsoft.com/azure/storage/common/storage-redundancy](https://learn.microsoft.com/azure/storage/common/storage-redundancy)
12. **Azure Blob Storage `Put Block List` REST Specification**: [https://learn.microsoft.com/rest/api/storageservices/put-block-list](https://learn.microsoft.com/rest/api/storageservices/put-block-list)
13. **Partitioning and Horizontal Scaling in Azure Cosmos DB**: [https://learn.microsoft.com/azure/cosmos-db/partitioning-overview](https://learn.microsoft.com/azure/cosmos-db/partitioning-overview)
14. **Hierarchical Partition Keys in Azure Cosmos DB**: [https://learn.microsoft.com/azure/cosmos-db/hierarchical-partition-keys](https://learn.microsoft.com/azure/cosmos-db/hierarchical-partition-keys)
15. **Consistency Levels in Azure Cosmos DB**: [https://learn.microsoft.com/azure/cosmos-db/consistency-levels](https://learn.microsoft.com/azure/cosmos-db/consistency-levels)
16. **Choose Between Azure Event Grid, Event Hubs, and Service Bus**: [https://learn.microsoft.com/azure/service-bus-messaging/compare-messaging-services](https://learn.microsoft.com/azure/service-bus-messaging/compare-messaging-services)
17. **Deployment Stamps Pattern (Azure Architecture Center)**: [https://learn.microsoft.com/azure/architecture/patterns/deployment-stamp](https://learn.microsoft.com/azure/architecture/patterns/deployment-stamp)
18. **Thread Safety and Client Lifetime Management for Azure SDK Objects**: [https://learn.microsoft.com/dotnet/azure/sdk/thread-safety](https://learn.microsoft.com/dotnet/azure/sdk/thread-safety)
19. **Best Practices for Kusto Query Language (`KQL`) Queries**: [https://learn.microsoft.com/kusto/query/best-practices](https://learn.microsoft.com/kusto/query/best-practices)
