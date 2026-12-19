# 03: Networking, Ingress, and Private Connectivity

Networking questions in Azure interviews cluster around three real-world problems:
1. **Ingress and API routing**: Which load balancer or gateway belongs at the global edge versus inside a region?
2. **Private multi-tenant connectivity**: How do regulated enterprise customers call your SaaS service (or how does your app call managed databases) without traversing the public internet or colliding on private IP ranges?
3. **Outbound connection exhaustion**: Why do cloud clusters suddenly start timing out on outbound HTTPS calls under bursty load even when CPU and bandwidth look completely idle?

This module gives you a clear mental map of Azure's ingress layers, **Azure Private Link** (and its split-horizon DNS model), and **SNAT port exhaustion** with **Azure NAT Gateway**.

> **Related fundamentals:** See [`../principal-software-engineer/Module 11`](../principal-software-engineer/11-networking-proxies-and-realtime-protocols.md) for L4 vs L7 load balancing and TLS termination mechanics.

---

## 1. Global vs regional ingress: Front Door, App Gateway, Load Balancer, and APIM

Azure provides four distinct front-door and load-balancing services because Layer-4 (`L4` TCP/UDP) packet forwarding, regional Layer-7 (`L7` HTTP/HTTPS) routing, global edge acceleration, and API product governance solve different problems[^lb-tree].
At the global edge, **Azure Front Door** operates across more than a hundred Microsoft Edge Points of Presence (`PoPs`), running **Web Application Firewall (`WAF`)** rules and **split-TCP** termination (completing the client's TCP and TLS handshakes at a nearby local `PoP` in a few milliseconds rather than paying multiple trans-oceanic round trips to the origin region)[^lb-tree]:

```text
                       [ Global Internet Clients ]
                                    |
                                    v
        +-------------------------------------------------------+
        | Azure Front Door (Global L7 Anycast Edge + WAF + CDN) |
        |  * Terminates TCP/TLS at nearest local Microsoft PoP  |
        |  * Health-probes & routes across Region A / Region B  |
        +---------------------------|---------------------------+
                                    | (Microsoft Global Backbone; can tunnel via Private Link)
              +---------------------+---------------------+
              v (Region: East US 2)                       v (Region: West Europe)
+-----------------------------------+       +-----------------------------------+
| Regional Ingress / API Layer      |       | Regional Ingress / API Layer      |
|  * APIM (Auth, quotas, API plans) |       |  * APIM / App Gateway /           |
|  * OR App Gateway / AKS Ingress   |       |    Internal Load Balancer (L4)    |
+-----------------------------------+       +-----------------------------------+
```

Use two axes (**OSI Layer `L4 vs L7`** and **Scope `Global vs Regional`**) plus **API Governance** to tell them apart cleanly[^lb-tree]:

| Service | Layer & Scope | What It Actually Does | When to Pick It in System Design |
| --- | --- | --- | --- |
| **Azure Front Door (`AFD`)** | **Global L7** (HTTP/HTTPS Anycast Edge) | Terminates client TCP/TLS at 100+ edge PoPs (**split-TCP**), caches static assets, runs global **WAF** / DDoS rules, and fails traffic across regions. | Default global entry point for multi-region internet-facing web apps and HTTP APIs. *(Replaces legacy Traffic Manager DNS for HTTP workloads; keep **Traffic Manager** only for non-HTTP global DNS routing.)* |
| **Application Gateway** | **Regional L7** (HTTP/HTTPS inside 1 VNet) | Regional reverse proxy with path/host routing, TLS termination, and regional WAF inside your Virtual Network. | Single-region L7 routing, or when VNet-internal callers need a managed regional L7 WAF/reverse proxy without building Envoy/NGINX. |
| **Azure Load Balancer** | **Regional L4** (TCP/UDP, Public or Internal) | Pass-through software-defined L4 VIP distributing TCP/UDP flows across zonal backend VMs/nodes with sub-millisecond overhead. | Non-HTTP protocols (`AMQP`, `gRPC` L4 pass-through, custom TCP), or sitting internally behind Private Link / AKS ingress controllers. |
| **Azure API Management (`APIM`)** | **L7 API Gateway** (Regional or multi-region gateway units) | Enforces JWT/OAuth validation, per-tenant rate limits & quotas, API keys/subscriptions, payload transformation, and developer portal catalogs. | Monetized/partner B2B APIs, centralized multi-team auth/throttling policies, or AI gateway token-rate limiting in front of LLM backends. |

**Practical Composition Rule**: Avoid stacking four Layer-7 proxies in series (`Front Door -> Application Gateway -> APIM -> Envoy Ingress -> Pod`) just because diagrams sometimes show every Azure icon.
Each extra L7 hop adds TLS handshakes, serialization latency, failure modes, and cost.
A clean multi-region architecture typically uses **`Azure Front Door` (with WAF)** at the global edge connecting directly (often over **Private Link** so regional VNets expose zero public IPs) into either **`APIM`** (if external B2B API governance is needed) or your regional **`AKS` / `ACA` ingress** fronted by an **Internal Standard Load Balancer**.

---

## 2. Private connectivity: VNet Peering vs VNet Injection vs Private Link

Inside a region, workloads deploy into an **Azure Virtual Network (`VNet`)** partitioned into subnets protected by **Network Security Groups (`NSGs`)** (stateful L4 IP/port allow/deny rules).
When your application needs private access to a managed database (`Storage`, `Cosmos DB`, `SQL`, `Key Vault`), or when an enterprise banking customer demands private access from *their* VNet into *your* multi-tenant SaaS platform, three patterns exist:

1. **VNet Peering**: Connects two VNets seamlessly over the Azure backbone at Layer 3. Great inside **your own** hub-and-spoke network topology, **but breaks down across multi-tenant customer boundaries** because (a) most enterprises reuse overlapping `RFC 1918` ranges like `10.0.0.0/16` (which cannot peer), and (b) L3 peering is bidirectional across entire subnets unless heavily policed.
2. **VNet Injection**: Deploys dedicated service compute VMs directly into a delegated subnet inside the customer's VNet. Provides strong isolation, **but destroys multi-tenant pool economics** and consumes large chunks of the customer's private IP space.
3. **Azure Private Link (`Private Endpoint` + `Private Link Service`)**: The modern standard for both consuming Azure PaaS services privately and exposing multi-tenant SaaS endpoints to customers[^pl-dns]:

```text
CUSTOMER VNET (10.0.0.0/16)                                PROVIDER VNET (Can ALSO be 10.0.0.0/16)
+----------------------------------------------+           +------------------------------------------------+
| [ App Pod: 10.0.1.5 ]                        |           |                                                |
|        |                                     |           |                                                |
|        | Connects to 10.0.2.8:443            |           |                                                |
|        v                                     |           |                                                |
| [ Private Endpoint NIC: 10.0.2.8 ] ========= | ========> | [ Private Link Service (NAT IP translation) ]  |
|   * Unidirectional (Customer -> Provider)    |  (Azure   |        |                                       |
|   * Bound to 1 approved target resource      | Backbone) |        v                                       |
+----------------------------------------------+           | [ Internal Standard Load Balancer -> Gateways ]|
                                                           +------------------------------------------------+
```

Three properties make **Private Link** worth highlighting in any security-conscious system design:
- **Overlapping CIDRs Work Cleanly**: Because Private Link performs NAT translation at the provider's **Private Link Service (`PLS`)** boundary, 500 enterprise customers can all use `10.0.0.0/16` internally and connect privately to your `10.0.0.0/16` regional stamp with zero IP conflicts.
- **Strictly Unidirectional + Exfiltration-Resistant**: Connections can only be opened *from* the Private Endpoint *toward* the target service (your stamp can never initiate inbound connections back into the customer's network), and the Private Endpoint is bound to one approved resource instance rather than opening access to the entire service domain.
- **Split-Horizon `privatelink.*` DNS Preserves TLS Certificates**: Clients still connect to the normal public hostname (such as `https://stmeridian.blob.core.windows.net`) so standard TLS certificate validation succeeds[^pl-dns]. Under the hood, public DNS aliases that name via a `CNAME` to `stmeridian.privatelink.blob.core.windows.net`. Inside the VNet, a linked **Azure Private DNS Zone** for `privatelink.blob.core.windows.net` resolves that name to the private NIC (`10.0.2.8`), while external callers get blocked when `publicNetworkAccess` is disabled[^pl-dns].

One DNS edge case comes up often in real deployments: suppose your VNet links a Private DNS Zone for `privatelink.blob.core.windows.net` (holding your own `stmeridian` record), and an application in your VNet tries to download a public file from an external partner's storage account (`stpartner.blob.core.windows.net`) that happens to use a Private Endpoint inside *the partner's* VNet.
Because `stpartner` also redirects publicly via `CNAME` into `privatelink.blob.core.windows.net`, Azure DNS checks your local Private DNS Zone first, finds no `stpartner` record, and returns **`NXDOMAIN` (domain does not exist)** instead of querying public DNS.
Enabling **`Fallback to Internet` (`NxDomainRedirect`)** on the Private DNS Zone's VNet link tells Azure DNS to fall back to public resolution whenever a `privatelink.*` name is absent from your local private zone[^pl-dns].

---

## 3. Outbound connectivity and `SNAT` port exhaustion

Inbound traffic gets all the whiteboard attention, yet **outbound `SNAT` (Source Network Address Translation) exhaustion** is one of the most frequent causes of mysterious connection timeouts in Azure Kubernetes and App Service fleets[^nat-snat].

Whenever private pods or VMs make outbound TCP connections to a public internet endpoint (such as a payment gateway, customer webhook receiver, or external API), Azure translates their private source IP onto a shared public egress IP.
Every concurrent TCP connection to the **same external `(Destination IP, Destination Port)`** requires its own unique 16-bit source port (**`SNAT` port**) on that public egress IP, and closed TCP ports remain held in a brief cooldown window (~60 seconds) before they can be safely reused toward that exact same destination[^nat-snat].

Two mistakes combine to bring services down during traffic spikes:
1. **Application Mistake (Socket Churn)**: Creating a fresh `HttpClient` or closing TCP sockets on every outbound webhook call instead of pooling persistent `HTTP/1.1` or `HTTP/2` connections burns one `SNAT` port per request and leaves closed ports tied up in cooldown timers.
2. **Infrastructure Mistake (Static Load Balancer Preallocation)**: By default, outbound rules on a Standard Load Balancer **statically divide** available `SNAT` ports across backend VMs (for example, `1,024` ports per node across a 50-node cluster)[^nat-snat]. If **one node** lands several noisy webhook-delivery pods and opens 1,100 concurrent connections to the same partner SIEM endpoint, **that node drops outbound `SYN` packets** even while 49,000 ports sit unused on the other 49 nodes[^nat-snat].

**The Dual Fix**:
- Pool outbound `HttpClient` / SDK client instances as long-lived singletons so thousands of requests multiplex over a handful of warm sockets.
- Attach an **Azure NAT Gateway** to outbound worker subnets[^nat-snat]. Because the 16-bit TCP port field provides roughly `64,000` usable ephemeral ports per Public IP (`64,512` in Azure), `NAT Gateway` pools all **`~64,000` `SNAT` ports per attached Public IP** (up to 16 Public IPs, or ~1 million ports) **dynamically on demand** across whichever VM or pod in the subnet needs them right now, rather than slicing tiny static quotas per node[^nat-snat].

---

## 4. Networking in `Meridian`

Meridian's regional stamps stay completely dark to direct public IP scans:
- **Public & Roaming Clients**: Enter at the nearest Microsoft edge PoP via **Azure Front Door Premium + WAF**, which tunnels into each regional stamp's internal **Private Link Service** (fronted by an Internal Standard Load Balancer and `APIM` / `AKS` ingress) with zero public IPs exposed on stamp VNets.
- **Enterprise VNet Customers**: Provision a customer-owned **Private Endpoint** in their own VNet pointing directly to Meridian's regional **Private Link Service**, keeping telemetry off the public internet regardless of overlapping `10.x.x.x` address ranges.
- **Intra-Stamp & Outbound Traffic**: Meridian's AKS pods reach `Storage`, `Cosmos DB`, `Key Vault`, `Event Hubs`, and `Service Bus` exclusively over internal **Private Endpoints**, while outbound customer SIEM webhook workers egress through a subnet **Azure NAT Gateway** using pooled HTTP clients.

---

## Before you move on

- Use **Azure Front Door** for global L7 HTTP routing, WAF, and cross-region failover; **Application Gateway** for regional VNet L7 routing; **API Management (`APIM`)** for B2B auth, per-tenant quotas, and API governance; and **Azure Load Balancer** for ultra-fast regional L4 TCP/UDP forwarding.
- Prefer **Azure Private Link** over VNet Peering across tenant or service boundaries: it avoids overlapping `RFC 1918` CIDR collisions, enforces unidirectional initiation, and preserves TLS hostnames via **`privatelink.*` split-horizon DNS**.
- Prevent outbound **SNAT port exhaustion** by pairing application-level HTTP connection pooling with a subnet **Azure NAT Gateway** (eliminating static per-node port preallocation).

Quick self-check before moving on: during a flash sale, 1 of your 30 AKS worker nodes begins failing outbound HTTPS calls to Stripe's single webhook/payment VIP with connection timeouts, while CPU is 20%, inbound user traffic looks normal, and the other 29 nodes succeed.
What is the root cause at both the application layer and the Azure networking layer, and what two changes fix it permanently?
Next up is [Module 04: Entra ID, Managed Identities, and Key Vault](./04-entra-id-managed-identities-and-key-vault.md).

---

### Sources

[^lb-tree]: **Microsoft Azure Architecture Center, *Load-Balancing Options in Azure***: Decision guide comparing Azure Front Door, Traffic Manager, Application Gateway, and Azure Load Balancer across global/regional and L4/L7 boundaries ([https://learn.microsoft.com/azure/architecture/guide/technology-choices/load-balancing-overview](https://learn.microsoft.com/azure/architecture/guide/technology-choices/load-balancing-overview)).
[^pl-dns]: **Microsoft Learn, *Azure Private Link Overview* & *Private Endpoint DNS Configuration***: Private Endpoint to Private Link Service NAT encapsulation, `privatelink.*` split-horizon CNAME resolution, and `Fallback to Internet` behavior ([https://learn.microsoft.com/azure/private-link/private-endpoint-dns](https://learn.microsoft.com/azure/private-link/private-endpoint-dns)).
[^nat-snat]: **Microsoft Learn, *Source Network Address Translation (SNAT) with Azure NAT Gateway***: Dynamic subnet-wide port pooling vs static Load Balancer preallocation ([https://learn.microsoft.com/azure/nat-gateway/nat-gateway-snat](https://learn.microsoft.com/azure/nat-gateway/nat-gateway-snat)).
