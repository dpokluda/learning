# 05: VNets, Private Link, SNAT, and Front Door Networking

When a Fortune 500 bank or government agency evaluates `Microsoft.Meridian`, one of the very first architecture review questions is non-negotiable: *"How do our workloads send telemetry to Meridian and query workspace APIs without a single packet traversing the public internet, without opening inbound firewall ports into our Virtual Network, and without colliding with our internal `10.0.0.0/8` IPv4 address space?"*
At the same time, inside your own regional Meridian stamps, a second silent networking killer lurks on the egress path: **Source Network Address Translation (`SNAT`) port exhaustion**, which drops outbound TCP connections during traffic spikes even when CPU and bandwidth sit at 15%.
This module explains how Azure Virtual Networks, **Azure Private Link (`Private Endpoint` + `Private Link Service`)**, **`privatelink.*` split-horizon DNS** (including its notorious `NXDOMAIN` trap), **Azure NAT Gateway**, and **Azure Front Door** fit together into a zero-trust cloud network architecture.

> **Prerequisite:** [Module 01: Azure Fabric Hierarchy and ARM Architecture](./01-azure-fabric-hierarchy-and-arm-architecture.md) (and [`../principal-software-engineer/Module 11`](../principal-software-engineer/11-networking-proxies-and-realtime-protocols.md) for L4/L7 load-balancing fundamentals).

---

## 1. VNet peering vs VNet injection vs Azure Private Link

Historically, connecting a customer's Azure Virtual Network (`VNet`) privately to a SaaS or PaaS backend required **VNet Peering** or **VNet Injection** (deploying your service's worker VMs directly inside a delegated subnet of the customer's VNet).
At multi-tenant Principal scale, both approaches hit severe operational walls:
- **VNet Peering Breaks on Overlapping `RFC 1918` CIDRs**: Almost every enterprise uses `10.0.0.0/16` or `10.1.0.0/16` internally. A multi-tenant stamp cannot peer its VNet simultaneously with 500 customers who all own `10.0.0.0/16`, and VNet peering exposes bidirectional L3 network reachability unless locked down carefully with Network Security Groups (`NSGs`).
- **VNet Injection Multiplies Stamp Footprint and Consumes Customer IPs**: Deploying dedicated compute nodes inside every customer's subnet destroys multi-tenant pool economics and forces customers to carve out `/24` IP blocks per service.

**Azure Private Link** solves both problems cleanly at the software-defined networking (`SDN`) layer[^pl-dns]:

```
CUSTOMER VNET (10.0.0.0/16 - Contoso)                      PROVIDER VNET (10.0.0.0/16 - Same CIDR is 100% Fine!)
+--------------------------------------------------+       +----------------------------------------------------+
|  [ Customer VM: 10.0.1.4 ]                       |       |                                                    |
|         |                                        |       |                                                    |
|         | 1. Connects to 10.0.2.8:443            |       |                                                    |
|         v                                        |       |                                                    |
|  [ Private Endpoint NIC: 10.0.2.8 ]              |======>|  [ Private Link Service (NAT IP Pool: 10.0.99.x) ] |
|    (Approved connection to Meridian PLS)         | (Azure|         |                                          |
|                                                  |Backbone         v                                          |
|  * Zero public IPs!                              | Tunnel)|  [ Internal Standard Load Balancer ]              |
|  * Strictly unidirectional (Customer -> Service)!|       |         |                                          |
+--------------------------------------------------+       |         v                                          |
                                                           |  [ Meridian Regional Stamp Gateways ]              |
                                                           +----------------------------------------------------+
```

Trace three properties of that architecture that make Private Link the gold standard for Azure multi-tenant services:
1. **Zero CIDR Overlap Restrictions**: When Contoso creates a **Private Endpoint** in their subnet (`10.0.2.8`), Azure's SDN fabric encapsulates packets over the Azure backbone and NAT-translates the source IP onto a dedicated `natIpConfiguration` subnet inside your **Private Link Service (`PLS`)** VNet before delivering them to your Internal Standard Load Balancer. Even if Contoso's VNet and Meridian's VNet both use the exact same `10.0.0.0/16` address space, they never collide!
2. **Strictly Unidirectional Initiation**: A Private Endpoint only permits TCP connections initiated *from the customer VNet toward the Private Link Service*; your Meridian stamp pods can **never** open reverse inbound TCP connections back into Contoso's VNet over that link.
3. **Explicit Approval Workflow + Data Exfiltration Guard**: Every Private Endpoint connection carries a control-plane state (`Pending`, `Approved`, `Rejected`) and binds cryptographically to one specific target resource (`ws-contoso`). Even if a malicious insider inside Contoso's VNet tries to exfiltrate data to their own personal `ws-attacker` Meridian workspace over the public internet, blocking outbound internet egress via NSG ensures Contoso VMs can reach *only* the approved `ws-contoso` Private Endpoint!

---

## 2. The `privatelink.*` split-horizon DNS chain (and the `NXDOMAIN` peer-resource trap)

TLS certificates bind to **domain names** (`ws-contoso.meridian.azure.com` or `stcontoso.blob.core.windows.net`), not raw `10.0.2.8` private IP addresses.
If a customer's C# SDK had to change its endpoint URI to `https://10.0.2.8`, X.509 hostname verification in TLS 1.3 would fail immediately!

Azure solves TLS hostname matching transparently through a **`CNAME` indirection chain into a `privatelink.*` subzone**[^pl-dns]:

```
Public Authoritative DNS (Visible Everywhere):
  stcontoso.blob.core.windows.net  --CNAME-->  stcontoso.privatelink.blob.core.windows.net

Case A: External Caller (No Private DNS Zone Linked):
  stcontoso.privatelink.blob.core.windows.net  --CNAME/A-->  20.60.x.x (Public Front Door IP; rejected if publicNetworkAccess="Disabled"!)

Case B: Caller Inside Customer VNet (Linked to Private DNS Zone `privatelink.blob.core.windows.net`):
  stcontoso.privatelink.blob.core.windows.net  ----A------>  10.0.2.8  (Customer's Private Endpoint NIC!)
```

Because public DNS always redirects `stcontoso.blob.core.windows.net` to `stcontoso.privatelink.blob.core.windows.net` via a `CNAME`[^pl-dns], linking an **Azure Private DNS Zone** named `privatelink.blob.core.windows.net` to the customer's VNet intercepts only the second step of resolution, returning `10.0.2.8` while preserving the exact `https://stcontoso.blob.core.windows.net` hostname in the `ClientHello` SNI and HTTP `Host` header!

### The Infamous `privatelink` `NXDOMAIN` Trap!

Look carefully at what happens when two Azure resources share the same service type, a subtle failure documented in Microsoft's Private Endpoint DNS specification that causes countless live-site incidents[^pl-dns]:
1. Contoso links a Private DNS Zone named `privatelink.blob.core.windows.net` to `VNet-App`, containing one `A` record: `stcontoso -> 10.0.2.8`.
2. Now an application inside `VNet-App` tries to download a public SDK archive from a *second* storage account `stpartner.blob.core.windows.net` (owned by a partner who happened to attach a Private Endpoint to `stpartner` inside *their* own private network, while leaving public internet access enabled!).
3. Because `stpartner` has an existing Private Endpoint somewhere in Azure, public DNS resolves `stpartner.blob.core.windows.net` via `CNAME` to **`stpartner.privatelink.blob.core.windows.net`**[^pl-dns]!
4. Azure DNS inside `VNet-App` sees that `VNet-App` has an authoritative Private DNS Zone linked for `privatelink.blob.core.windows.net`, looks up `stpartner` inside Contoso's private zone, finds **no `A` record**, and immediately returns **`NXDOMAIN` (Domain Does Not Exist)** without forwarding to the public internet[^pl-dns]!
- **The Permanent Fix**: Enable **`Fallback to Internet` (`resolutionPolicy: "NxDomainRedirect"`)** on the Private DNS Zone's Virtual Network Link[^pl-dns]! When enabled, any query inside `privatelink.blob.core.windows.net` that misses the customer's local Private DNS Zone automatically falls back to recursive public Azure DNS instead of failing with `NXDOMAIN`[^pl-dns].

---

## 3. Outbound `SNAT` port exhaustion and Azure NAT Gateway

While Private Link governs private *inbound* service projection, **Source Network Address Translation (`SNAT`)** governs how your stamp's private pods and VMs open *outbound* connections to external endpoints (webhooks, public APIs, or unlinked cloud services)[^nat-snat].

Every outbound TCP connection across the internet is identified by a 5-tuple `(Protocol, PublicSourceIP, SourcePort, DestIP, DestPort)`.
When 50 worker pods sit behind a single public egress IP and all 50 pods open concurrent HTTPS connections to the **exact same destination IP and port** (`e.g., 20.150.1.10:443`), every simultaneous connection to that destination requires a **distinct 16-bit `SourcePort` (`SNAT` port)** on that public IP[^nat-snat]!

Compare what happens under default Load Balancer egress versus **Azure NAT Gateway**[^nat-snat]:
- **Default Outbound Load Balancer Rules (`Static Preallocation Trap`)**: An outbound rule on a Standard Load Balancer *statically preallocates* a fixed slice of SNAT ports per backend VM (for example, `1,024 ports per VM` on a 50-VM pool). If **Pod #3 on VM #1** experiences a burst of 1,100 outbound webhook calls while the other 49 VMs sit completely idle, **VM #1 exhausts its 1,024 preallocated SNAT ports and drops packets (`SYN` timeouts)** even though 49,000 SNAT ports sit unused across the rest of the pool[^nat-snat]!
- **Azure NAT Gateway (`Dynamic On-Demand Pool + Port Reuse`)**: Attaching an **Azure NAT Gateway** to your egress subnet eliminates static per-VM preallocation completely[^nat-snat]:
  1. Each Public IP attached to a NAT Gateway contributes **`64,512` SNAT ports**, scaling up to **`16` Public IPs (`1,032,192` TCP SNAT ports + `1,032,192` UDP SNAT ports)** shared **dynamically on demand** by whichever VM or pod in the subnet needs them right now[^nat-snat].
  2. The **exact same SNAT port** (`65.52.1.1:1234`) can be used simultaneously to connect to *different* destination `(IP, Port)` endpoints[^nat-snat].
  3. When a connection to a destination closes via `TCP FIN`, NAT Gateway places that SNAT port into a **`65-second` cooldown timer** before reusing it toward the *exact same* destination tuple (so upstream stateful firewalls with 20-to-60-second `TIME_WAIT` tables never drop the reused port!)[^nat-snat].
  4. **Application-Layer Partner Rule**: Even with 1 million NAT Gateway ports, never instantiate `new HttpClient()` per outbound call in C#! Use singleton `SocketsHttpHandler` pools (`IHttpClientFactory` or singleton `Azure.Core` SDK clients, Module 10) so thousands of HTTP/1.1 and HTTP/2 requests multiplex over a handful of warm persistent TCP sockets.

---

## 4. Global edge ingress: Azure Front Door (`AFD`) + WAF + Private Link origins

For internet-facing traffic (such as roaming edge agents or global portal users), **Azure Front Door (`AFD` Premium)** acts as Azure's global Layer-7 Anycast edge network[^waf-az].
Two properties make it essential for stamp architectures:
- **Split-TCP Anycast Acceleration**: A client in Tokyo completes its TCP and TLS 1.3 handshake at the nearest local Microsoft Edge Point-of-Presence (`PoP`) in `~5 ms` rather than paying three `150 ms` trans-Pacific round trips, and `AFD` forwards the HTTP request over warm persistent backbone connections to the healthiest regional Meridian stamp.
- **Zero-Public-IP Regional Stamps (`AFD -> Private Link Origin`)**: In `AFD Premium`, your regional stamp's Internal Load Balancer does **not** even need a public IP whitelisted to Front Door CIDR ranges! `AFD` itself establishes an approved **Private Endpoint connection** directly into each regional stamp's **Private Link Service**, keeping 100% of your regional stamp compute completely dark to the public internet while `AFD` enforces Web Application Firewall (`WAF`) rate limits and bot rules at the global edge.

Let us implement both the **Split-Horizon `privatelink` DNS Resolver (demonstrating the `NXDOMAIN` trap vs `FallbackToInternet`)** and a **Destination-Scoped `NAT Gateway` SNAT Port Allocator with `65-second` Cooldown** in clean C#:

```csharp
public sealed class SplitHorizonPrivateDnsResolver
{
    private readonly Dictionary<string, string> _publicCnames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _publicARecords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _linkedPrivateZones =
        new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _fallbackToInternetZones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public void RegisterPublicService(string publicFqdn, string? privatelinkFqdn, string publicIp)
    {
        if (privatelinkFqdn is not null)
        {
            _publicCnames[publicFqdn] = privatelinkFqdn;
            _publicARecords[privatelinkFqdn] = publicIp;
        }
        else
        {
            _publicARecords[publicFqdn] = publicIp;
        }
    }

    public void LinkPrivateDnsZone(string zoneName, bool enableFallbackToInternet)
    {
        _linkedPrivateZones[zoneName] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (enableFallbackToInternet)
        {
            _fallbackToInternetZones.Add(zoneName);
        }
    }

    public void AddPrivateEndpointARecord(string zoneName, string recordName, string privateIp)
    {
        _linkedPrivateZones[zoneName][recordName] = privateIp;
    }

    // Returns resolved IPv4 string, or null representing NXDOMAIN!
    public string? ResolveFromVnet(string fqdn)
    {
        string target = _publicCnames.TryGetValue(fqdn, out string? cname) ? cname : fqdn;

        foreach ((string zone, Dictionary<string, string> records) in _linkedPrivateZones)
        {
            string suffix = "." + zone;
            if (target.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                string label = target[..^suffix.Length];
                if (records.TryGetValue(label, out string? privateIp))
                {
                    return privateIp;
                }

                // Authoritative Private DNS Zone miss: NXDOMAIN unless FallbackToInternet is enabled!
                if (!_fallbackToInternetZones.Contains(zone))
                {
                    return null;
                }
            }
        }

        return _publicARecords.GetValueOrDefault(target);
    }
}
```

---

## 5. Networking architecture in `Microsoft.Meridian`

In **`Microsoft.Meridian`**, regional stamps expose **zero public ingress IPs** on their virtual networks.
Each regional stamp deploys an Internal Standard Load Balancer fronted by an **Azure Private Link Service (`PLS`)**.
Enterprise customers with private VNets drop a **Private Endpoint** directly into their own VNet (with automatic `privatelink.{region}.meridian.azure.com` DNS zone registration and `NxDomainRedirect` internet fallback guidance), while public/roaming agents enter through **Azure Front Door Premium + WAF**, which connects into the exact same regional `PLS` via Front Door's managed Private Endpoint!
On the egress path, every Meridian worker subnet attaches an **Azure NAT Gateway** provisioned with a `/30` Public IP Prefix (`4 * 64,512 = 258,048` dynamic on-demand SNAT ports) paired with pooled singleton `SocketsHttpHandler` clients for customer webhook delivery.

---

## Before you move on

**Azure Private Link** projects a specific resource into a customer's VNet via a **Private Endpoint** connected over the Azure backbone to your **Private Link Service**, eliminating CIDR overlap conflicts and reverse-inbound risk.
**`privatelink.*` split-horizon DNS** preserves public FQDNs and TLS certificates via a public `CNAME`, though linking a `privatelink.*` Private DNS Zone will return **`NXDOMAIN`** for peer public resources that happen to have Private Endpoints elsewhere unless **`Fallback to Internet` (`NxDomainRedirect`)** is enabled on the VNet link.
On egress, **Azure NAT Gateway** pools `64,512` SNAT ports per IP dynamically across the subnet (reusing ports across distinct destinations and enforcing a `65s` `TCP FIN` cooldown per destination), while **Azure Front Door Premium** terminates global Anycast TLS/WAF at the edge and tunnels into dark stamps over Private Link.

Test your diagnostic reflexes on a changed outage scenario before moving on: a microservice running on a 20-node AKS cluster (without NAT Gateway, using a default Load Balancer outbound rule preallocating `1,024` SNAT ports per node) sends webhook notifications to **one single enterprise SIEM gateway (`198.51.100.42:443`)** by constructing `using var client = new HttpClient();` inside each webhook handler at `60` webhooks/sec on Node 4.
Why does Node 4 start throwing socket exhaustion / `SYN` timeout errors after ~17 seconds even though total cluster outbound RPS is tiny and the other 19 AKS nodes have 99% free SNAT ports, and why must you fix **both** the C# `HttpClient` lifetime *and* attach a subnet **NAT Gateway**?
If either half of that root cause is unclear, review **Section 3** before starting [Module 06: Azure Storage Architecture and Consistency Physics](./06-azure-storage-architecture-and-consistency-physics.md).

---

### Sources

[^pl-dns]: **Tier 1: Microsoft Learn, *Azure Private Endpoint DNS Configuration***: Normative `privatelink.*` public `CNAME` indirection architecture, Private DNS Zone mappings, the `NXDOMAIN` failure on third-party public resources with Private Endpoints, and `Fallback to Internet` VNet link resolution ([https://learn.microsoft.com/azure/private-link/private-endpoint-dns](https://learn.microsoft.com/azure/private-link/private-endpoint-dns)).
[^nat-snat]: **Tier 1: Microsoft Learn, *Source Network Address Translation (SNAT) with Azure NAT Gateway***: Dynamic on-demand `64,512` SNAT ports per IP (up to `16` IPs / `> 1M` ports) vs static Load Balancer preallocation, simultaneous multi-destination port reuse, and the `65-second` `TCP FIN` cooldown timer ([https://learn.microsoft.com/azure/nat-gateway/nat-gateway-snat](https://learn.microsoft.com/azure/nat-gateway/nat-gateway-snat)).
[^waf-az]: **Tier 2: Microsoft Azure Well-Architected Framework, *Using Availability Zones, Regions, and Azure Front Door***: Global traffic acceleration and multi-region stamp routing ([https://learn.microsoft.com/azure/well-architected/design-guides/regions-availability-zones](https://learn.microsoft.com/azure/well-architected/design-guides/regions-availability-zones)).
