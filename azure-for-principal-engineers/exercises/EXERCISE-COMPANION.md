# Exercise Companion: Sections 01 to 09

> Read [`00-HOW-TO-USE.md`](./00-HOW-TO-USE.md) first.
> Talk through or jot down your answers to **Part A** and **Part B** with the chapter closed before checking [`ANSWER-BOOK.md`](./ANSWER-BOOK.md).

## Section Index

| Section | Module | Core interview skill practiced |
| --- | --- | --- |
| [Section 01](#section-01-azure-hierarchy-regions-and-arm-fundamentals) | [01 Hierarchy, Regions & ARM](../01-azure-hierarchy-regions-and-arm-fundamentals.md) | Designing across AZs and unpaired regions; Subscription scale boundaries; Control vs Data Plane |
| [Section 02](#section-02-compute-hosting-and-execution-models) | [02 Compute Hosting](../02-compute-hosting-and-execution-models.md) | Picking and defending `Container Apps` vs `AKS` vs `App Service` vs `Functions` |
| [Section 03](#section-03-networking-ingress-and-private-connectivity) | [03 Networking & Private Link](../03-networking-ingress-and-private-connectivity.md) | Composing `Front Door`, `APIM`, and `Private Link`; diagnosing DNS and `SNAT` failures |
| [Section 04](#section-04-entra-id-managed-identities-and-key-vault) | [04 Entra ID & Key Vault](../04-entra-id-managed-identities-and-key-vault.md) | Zero-secret Managed Identities, resilient token caching, and `Key Vault` envelope encryption |
| [Section 05](#section-05-blob-storage-relational-databases-and-caching) | [05 Storage, SQL & Redis](../05-storage-relational-databases-and-caching.md) | `ZRS` vs `GRS`, atomic blob patterns, `PostgreSQL`/`SQL` tiers + pooling, and `Managed Redis` |
| [Section 06](#section-06-cosmos-db-partitioning-consistency-and-change-feed) | [06 Cosmos DB](../06-cosmos-db-partitioning-consistency-and-change-feed.md) | Physical partition `RU` dilution, Hierarchical Partition Keys, `Session` tokens, and Change Feed |
| [Section 07](#section-07-messaging-event-hubs-service-bus-and-event-grid) | [07 Messaging Services](../07-messaging-event-hubs-service-bus-and-event-grid.md) | Matching workloads to `Event Hubs`, `Service Bus` (`Peek-Lock` + Sessions), and `Event Grid` |
| [Section 08](#section-08-deployment-stamps-safe-rollouts-and-observability) | [08 Stamps, SDP & Observability](../08-deployment-stamps-safe-rollouts-and-observability.md) | `Subscription-per-Stamp` cells, `SDP` promotion gates, SDK timeouts, and `KQL` triage |
| [Section 09](#section-09-capstone-end-to-end-azure-system-design) | [09 End-to-End Capstone](../09-capstone-end-to-end-azure-system-design.md) | Synthesizing a multi-region Azure SaaS architecture and handling interviewer pushback |

---

## Section 01: Azure Hierarchy, Regions, and ARM Fundamentals

### Part A: Active Recall

1. Why do Availability Zones inside a region allow synchronous `RPO = 0` replication without hurting latency, whereas cross-region replication usually has `RPO > 0`?
2. Why is it unsafe to assume every primary Azure region has a native Azure Paired Region when designing disaster recovery?
3. Why should large Azure platforms isolate production environments or stamps into separate **Subscriptions** rather than putting everything into separate **Resource Groups** inside one subscription?
4. Why does an Azure Resource Group have its own `location` property even though its child resources can live in other regions, and what operational rule follows from that?
5. Why must high-QPS runtime services never call Azure Resource Manager (`ARM`) on the request path, and what service replaces ARM `GET` polling loops for infrastructure inventory?

### Part B: Principal Design & Troubleshooting Scenarios

1. **Architecture Scenario (Unpaired European Expansion)**: Your B2B SaaS currently runs in `East US 2` and `West US 2` and relies on Azure's native region pairing (`GRS` storage and paired update serialization). Product asks you to launch an EU data-residency deployment primary in `Italy North` with `RPO = 0` for single-datacenter failures and cross-region disaster recovery inside the EU. How do you adapt your high-availability and DR design?
2. **Troubleshooting Scenario (Subscription-Wide Deployment Brownout)**: Forty microservice teams share one `"Production"` Azure subscription, separated cleanly by Resource Groups. After an internal platform team rolls out a custom Kubernetes operator across 30 clusters to check Azure resource tags every 3 seconds via ARM `GET` calls, unrelated teams start seeing CI/CD Bicep deployments fail with `HTTP 429`. Explain the mechanism and both the immediate and structural fixes.

---

## Section 02: Compute Hosting and Execution Models

### Part A: Active Recall

1. What managed components sit underneath **Azure Container Apps (`ACA`)**, and when should a team graduate from `ACA` to **`AKS`**?
2. Contrast **pod-level autoscaling** (`HPA` / `KEDA` on existing warm nodes) with **node-level autoscaling** on `AKS`: how do their scaling latencies differ during a sudden traffic spike?
3. Why should `AKS` clusters isolate cluster-critical pods (`CoreDNS`, metrics, networking) onto a tainted `System` node pool separate from `User` application node pools?
4. When is **Azure App Service** a better engineering choice than containers or serverless functions?
5. Name two pitfalls of placing a core production API or high-volume 24/7 stream processor onto basic Consumption-plan **Azure Functions**, and state which Functions plans support VNet private networking and warm instances.

### Part B: Principal Design & Troubleshooting Scenarios

1. **Architecture Scenario (Right-Sizing Compute for a 12-Person Team)**: A 12-engineer team is building a containerized B2B SaaS consisting of 4 REST APIs (`500 RPS` steady), 3 `Service Bus` background workers whose queue depth spikes `20x` at the top of every business hour, and 1 nightly cleanup job. Nobody on the team wants to spend full-time capacity operating Kubernetes upgrades. Propose the cleanest Azure compute setup and state what future requirement would justify moving to `AKS`.
2. **Troubleshooting Scenario (Serverless Burst Melts the Database)**: An engineering team builds an event-driven webhook processor on **Azure Functions** that writes directly to a relational `PostgreSQL` database. During a partner marketing campaign, webhook volume jumps `50x` in 15 seconds; Functions scales out effortlessly to 300 instances, and 5 seconds later almost all requests fail with database connection errors. Diagnose the architectural mismatch and redesign the flow.

---

## Section 03: Networking, Ingress, and Private Connectivity

### Part A: Active Recall

1. Distinguish **Azure Front Door**, **Application Gateway**, **Azure API Management (`APIM`)**, and **Azure Load Balancer** across scope (global vs regional), OSI layer (`L4` vs `L7`), and primary responsibility.
2. Why is stacking `Front Door -> Application Gateway -> APIM -> Kubernetes Ingress` in series usually an anti-pattern, and how does Front Door Premium connect to regional backends without exposing public regional IPs?
3. Why does **Azure Private Link** succeed in multi-tenant B2B SaaS scenarios where **VNet Peering** fails?
4. How does Azure's **`privatelink.*` split-horizon DNS** allow an application inside a VNet to connect to a private IP (`10.0.2.8`) while still passing TLS certificate hostname validation for a public domain name?
5. Explain how **outbound `SNAT` port exhaustion** happens on a single cluster node even when the rest of the cluster is idle, and name the two fixes (application-level and infrastructure-level) that eliminate it.

### Part B: Principal Design & Troubleshooting Scenarios

1. **Architecture Scenario (Zero-Public-Internet Bank Onboarding)**: A tier-1 bank wants their workloads in Azure (`10.0.0.0/16` VNet) to send sensitive requests to your multi-tenant SaaS (`also using 10.0.0.0/16` internally) with zero public internet traversal, zero inbound firewall rules opened into the bank's VNet, and assurance that compromised VMs inside the bank cannot use that network path to exfiltrate data to an attacker's tenant on your SaaS. Walk through the Azure networking design.
2. **Troubleshooting Scenario (The Broken Partner Storage Lookup)**: After your security team enables a Private Endpoint and links a Private DNS Zone (`privatelink.blob.core.windows.net`) in your production VNet for your own storage account (`stinternal`), a data-import worker inside that VNet suddenly starts failing with `NXDOMAIN` (host not found) when downloading public files from an external vendor's storage account (`stvendor.blob.core.windows.net`), even though `stvendor` works fine from your laptop. Why did `stvendor` break, and what single DNS link setting fixes it?

---

## Section 04: Entra ID, Managed Identities, and Key Vault

### Part A: Active Recall

1. Distinguish an Entra **Application Object (`appId`)** from a **Service Principal (`ObjectId`)** in a multi-tenant application, and explain which one receives Azure RBAC role assignments.
2. Why can an engineer with the subscription `Contributor` role delete a Key Vault or Storage Account yet receive `403 Forbidden` when trying to read a secret or blob?
3. Why are **User-Assigned Managed Identities (`UAMIs`)** usually preferred over System-Assigned Managed Identities in production stamps, and how does **Workload Identity Federation** on `AKS` improve security over node-level `IMDS`?
4. Name two reasons to register an explicit **`ManagedIdentityCredential` / `WorkloadIdentityCredential` singleton** in production rather than creating `new DefaultAzureCredential()` per request.
5. How does **Envelope Encryption** allow a service to encrypt `100,000 records/sec` under a customer's Key Vault key (`CMK`) without hitting Key Vault throttling limits, while still honoring key autorotation and bounded revocation?

### Part B: Principal Design & Troubleshooting Scenarios

1. **Architecture Scenario (Customer-Managed Keys with Zero-Downtime Autorotation)**: Regulated enterprise customers demand the ability to encrypt all stored tenant data in your SaaS using a root key in *their* own Azure Key Vault, with automatic 90-day key rotation and a guarantee that revoking access cuts off decryption within 15 minutes. Design the identity delegation, write path, read path, and caching model.
2. **Troubleshooting Scenario (Auth Collapse Under Traffic + Confused Deputy Risk)**: During a load test at `3,000 RPS`, an API service begins throwing `HTTP 429` errors from `IMDS` / Entra ID. While reviewing the code, you also notice the API accepts a user's frontend bearer token and uses its own privileged Managed Identity to fetch downstream customer documents without checking whether the calling user has access to those documents. Fix both flaws.

---

## Section 05: Blob Storage, Relational Databases, and Caching

### Part A: Active Recall

1. Why does **`ZRS`** (Zone-Redundant Storage) protect against a single datacenter fire better than plain **`GRS`** (Geo-Redundant Storage), and what happens to in-flight writes during an unplanned `GRS` regional failover?
2. When should you enable **Hierarchical Namespace (`ADLS Gen2`)** on an Azure Storage account, and how do **`Stage Block` + `Commit Block List`** prevent readers from seeing partial uploads?
3. Why are shared Storage Account Keys disabled (`allowSharedKeyAccess: false`) in hardened Azure services, and how do you still grant external clients temporary direct-upload URLs?
4. Compare **Zone-Redundant General Purpose**, **Business Critical**, and **Hyperscale** relational architectures in Azure SQL / PostgreSQL: what architectural change lets Hyperscale reach `100+ TB` with rapid read replicas?
5. Why must **Azure Managed Redis** never be used as the sole durable system of record even when zone redundancy is enabled?

### Part B: Principal Design & Troubleshooting Scenarios

1. **Architecture Scenario (Multi-Gigabyte Config Bundle Distribution)**: Every 5 minutes, a control-plane compiler produces a `600 MB` binary rule index that `200` regional gateway pods download into memory; readers must never observe a torn half-uploaded file, and two compiler instances racing during a deployment must never silently clobber each other's metadata state. Design the storage workflow using native Azure Blob Storage primitives.
2. **Troubleshooting Scenario (Cache Stampede & Connection Starvation)**: Every day at `09:00:00 UTC`, a batch job invalidates or expires `20,000` cached tenant dashboard keys in **Azure Managed Redis** at the exact same second; within 2 seconds, `PostgreSQL Flexible Server` hits 100% connection saturation and rejects transactional user logins. Identify both failure mechanisms and how to harden the cache and database tiers.

---

## Section 06: Cosmos DB Partitioning, Consistency, and Change Feed

### Part A: Active Recall

1. When should you choose **Azure SQL / PostgreSQL** over **Cosmos DB**, and when does **Cosmos DB** clearly win?
2. Explain the relationship between **Logical Partitions** and **Physical Partitions** in Cosmos DB, including why historical data spikes permanently affect per-partition `RU/s` ceilings ($R_{\text{total}} / P$).
3. How do **Hierarchical Partition Keys (`HPK`)** solve the classic multi-tenant dilemma between partitioning solely by `/tenantId` versus solely by `/itemId`?
4. Compare **Point Reads** (`ReadItem` by `(partitionKey, id)`) against single-item `SELECT` queries, and explain how custom **Indexing Policies** and native **`TTL`** reduce write `RU` costs.
5. Contrast Cosmos DB's **`Strong`**, **`Bounded Staleness`**, and **`Session`** consistency levels, and explain why a stateless load-balanced web app using `Session` consistency can accidentally serve stale reads right after a user's write.

### Part B: Principal Design & Troubleshooting Scenarios

1. **Architecture Scenario (Multi-Tenant Activity & Outbox Store)**: You are designing the operational event/findings store for a B2B platform with `8,000` small tenants (`< 50 MB` each) and `15` Fortune 100 tenants (`150 GB` and `15,000 RU/s` peak each). Queries almost always filter by `tenantId` (and often `tenantId + workspaceId`), items expire after `90 days`, and every state change must trigger downstream search indexing reliably without dual-write bugs. Design the Cosmos DB container configuration end to end.
2. **Troubleshooting Scenario (Mystery `429`s at `12%` Utilization)**: On-call pages you because Cosmos DB is returning thousands of `HTTP 429` throttling errors per minute, yet the main Azure Monitor container `RU` consumption chart sits calmly at `12%` of your `50,000 RU/s` autoscale ceiling. How do you confirm the root cause in 60 seconds, why didn't raising container `RU/s` slightly fix it, and what is the long-term fix?

---

## Section 07: Messaging: Event Hubs, Service Bus, and Event Grid

### Part A: Active Recall

1. Summarize the core architectural difference between **Azure Event Hubs**, **Azure Service Bus**, and **Azure Event Grid** in terms of cursor ownership, replayability, and target workload.
2. In **Event Hubs**, what caps maximum consumer parallelism inside a single Consumer Group, how does `OwnerLevel` (epoch) prevent split-brain processing during pod rebalances, and when should checkpoints be committed?
3. In **Service Bus**, why can a healthy 8-minute background job execute **twice concurrently** and throw `MessageLockLost` at completion under default `Peek-Lock` settings, and how do you prevent it?
4. How do Service Bus **Message Sessions (`SessionId`)** provide strict per-tenant FIFO ordering across 50 competing worker pods without creating 10,000 separate queues?
5. How should a Service Bus producer send a job referencing a `40 MB` PDF document without degrading broker performance?

### Part B: Principal Design & Troubleshooting Scenarios

1. **Architecture Scenario (IoT Telemetry + Command Dispatch)**: Connected industrial sensors send `400,000` temperature/vibration readings per second that must feed (a) a real-time anomaly detector, (b) a machine-learning feature builder replaying the last 7 days of raw readings, and (c) a cold Parquet data lake; whenever an anomaly is confirmed, the platform dispatches an ordered shutoff/maintenance workflow per factory that retries transient ERP errors and isolates malformed commands for human inspection. Map each path to the right Azure messaging service and justify why one service should not handle both.
2. **Troubleshooting Scenario (Stalled Partition vs Duplicate Execution)**: Team A used **Event Hubs** for an invoice-processing queue and complains that one corrupt JSON payload halted 20,000 healthy invoices behind it in Partition 3. Team B used **Service Bus** for VM-provisioning jobs and complains that slow 6-minute jobs sometimes run twice. Diagnose both teams' mistakes.

---

## Section 08: Deployment Stamps, Safe Rollouts, and Observability

### Part A: Active Recall

1. Give two concrete reasons why placing each **Deployment Stamp** inside its own dedicated **Azure Subscription** beats putting all stamps inside one large regional subscription.
2. How does the Deployment Stamps pattern let one Bicep codebase serve both cost-efficient **Pooled SaaS** tenants and isolated **Single-Tenant** enterprise customers?
3. Why must **feature flags and configuration changes** follow the exact same progressive **`SDP` ring schedule** as binary code deployments?
4. Why is a time-only canary gate (*"promote after 12 hours if error rate `< 0.1%`"*) unsafe on its own, and what two additional conditions make an `SDP` promotion gate trustworthy?
5. State the four selectivity habits that keep **`KQL`** live-site triage queries sub-second across billions of log rows.

### Part B: Principal Design & Troubleshooting Scenarios

1. **Architecture Scenario (Global Rollout Pipeline for 6 Regions)**: Design a Safe Deployment Practices (`SDP`) rollout topology for a mission-critical Azure service running across `12` Deployment Stamps in `6` regions (`3` Availability Zones per stamp), ensuring neither a bad binary, a bad Bicep change, nor a bad feature flag can take down a full region or two failover regions simultaneously.
2. **Troubleshooting Scenario (Slow Incident Triage & Hung Threads)**: During a regional storage brownout where one storage VIP drops packets silently, your C# gateway pods hang all incoming worker threads for over `6 minutes` per call before failing; meanwhile, the on-call engineer's `KQL` query (`Logs | where parse_json(Body).TenantId contains "contoso" | where Timestamp > ago(1h)`) times out after 5 minutes. Fix both the SDK client behavior and the `KQL` query.

---

## Section 09: Capstone: End-to-End Azure System Design

### Part A: Active Recall

1. In a 60-minute Principal system-design interview on Azure, what sequence of phases keeps your presentation structured and prevents premature diving into SKU details?
2. How do you achieve **Static Stability** between a SaaS Control Plane (where tenants edit rules, keys, and plans) and high-throughput Regional Data Plane Stamps?
3. When does pairing **PostgreSQL Flexible Server** (control/relational state) with **Cosmos DB** (high-write partitioned state) and **`ZRS` `ADLS Gen2`** (cold analytical Parquet lake) make sense, and when would you simplify to fewer stores?
4. How do **Azure Front Door Premium**, **Private Link**, and **NAT Gateway** work together so a regional stamp has zero public inbound IPs yet serves both public internet users and private VNet customers while calling external webhooks safely?
5. What are the trade-offs between **Active-Passive** and **Active-Active** multi-region disaster recovery on Azure when operating in unpaired multi-AZ regions?

### Part B: Principal Design & Troubleshooting Scenarios

1. **Full Whiteboard Prompt (`Multi-Region Enterprise AI Gateway & Audit Platform`)**: Design a multi-tenant enterprise AI Gateway on Azure serving `5,000` companies at `40,000 RPS` across `US` and `EU` geographies. Requirements: private customer VNet connectivity option, per-tenant token-rate quotas, prompt/response safety filtering, zero-data-loss regional audit logging (`7-year` retention with optional `CMK`), near-real-time tenant usage/cost dashboards, and safe rollout isolation across Azure OpenAI / model backend capacity pools. Sketch the Azure components, data stores, and key failure defenses.
2. **Adversarial Scope-Cut Follow-Up**: Halfway through your design above, the interviewer says: *"Your VP tells you the v1 launch is in 8 weeks with 5 engineers and 50 pilot customers (`200 RPS` total), not 5,000 customers. What do you cut or simplify immediately on Azure while preserving a clean path to v2 scale?"* Explain what stays and what gets deferred.
