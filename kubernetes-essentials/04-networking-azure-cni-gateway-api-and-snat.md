# 04: Networking, Azure CNI, Gateway API, and SNAT

Kubernetes networking looks deceptively flat on paper: every Pod gets its own IP address and can talk to every other Pod without NAT.
Under real `AKS` traffic, however, four networking traps regularly bite `.NET` platforms: internal gRPC traffic pins itself to two hot pods while eighteen scaled-out pods sit at `0%` CPU, external DNS lookups multiply by `8x` and trigger UDP connection-tracking drops, legacy `Ingress` controllers run into community retirement walls or VNet IP exhaustion, and outbound HTTPS calls time out on one busy node due to `SNAT` port starvation.

This module traces east-west service discovery, `AKS` CNI and Cilium eBPF dataplanes, north-south routing with **Kubernetes `Gateway API`**, and outbound `SNAT` resilience.

> **Prerequisites & related fundamentals:** Builds on [Module 01](./01-architecture-control-plane-and-reconciliation.md) and [Module 03](./03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md); see [`../principal-software-engineer/Module 11`](../principal-software-engineer/11-networking-proxies-and-realtime-protocols.md) for L4 vs L7 proxying and HTTP/2 multiplexing, and [`../azure-essentials/Module 03`](../azure-essentials/03-networking-ingress-and-private-connectivity.md) for `Front Door`, `Private Link`, and `NAT Gateway`.

---

## 1. East-west networking: `Services`, `EndpointSlices`, `.NET` gRPC L7 balancing, and `LocalDNS`

Because Pod IPs change on every rollout or node reschedule, callers address logical **`Service`** objects backed by **`EndpointSlice`** resources (which shard endpoints into chunks of up to `100` IPs, avoiding the $O(N^2)$ watch payload amplification of legacy monolithic `Endpoints` objects on large clusters)[^k8s-endpointslices]:
- **`ClusterIP`**: Allocates a virtual IP (`VIP`) routed inside node kernels (via Cilium eBPF maps or `kube-proxy` `iptables`/`IPVS`) across healthy `ready` pod IPs at **Layer 4 (`TCP`/`UDP`)**.
- **`Headless` (`clusterIP: None`)**: Allocates no `VIP`; CoreDNS returns the actual `A`/`AAAA` records of all ready backing Pods directly to the client.
- **`LoadBalancer`**: Provisions an Azure Standard Load Balancer (public or internal via `service.beta.kubernetes.io/azure-load-balancer-internal: "true"`).

### The `.NET` gRPC + `ClusterIP` Load-Balancing Trap

A standard `ClusterIP` distributes **new TCP connections**, not individual Layer-7 requests.
Because `.NET`'s `SocketsHttpHandler` multiplexes thousands of concurrent HTTP/2 and gRPC streams onto a **single persistent TCP socket**, calling `https://meridian-rule-engine` via a `ClusterIP` pins traffic to whichever pods existed at startup, leaving newly scaled `HPA` pods completely idle.
Solve this without deploying a full service mesh by pairing a **Headless Service (`clusterIP: None`)** with `Grpc.Net.Client`'s built-in DNS periodic refresh and client-side round-robin balancer[^dotnet-grpc-lb]:

```csharp
namespace Meridian.Ingest.Clients;

using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Balancer;
using Grpc.Net.Client.Configuration;
using Microsoft.Extensions.DependencyInjection;

public static class RuleEngineGrpcRegistration
{
    public static IServiceCollection AddRuleEngineGrpcClient(this IServiceCollection services)
    {
        services.AddSingleton<ResolverFactory>(static _ => new DnsResolverFactory(refreshInterval: TimeSpan.FromSeconds(15)));

        services.AddSingleton<GrpcChannel>(static sp =>
        {
            var handler = new SocketsHttpHandler
            {
                EnableMultipleHttp2Connections = true,
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                KeepAlivePingDelay = TimeSpan.FromSeconds(30),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(10)
            };

            return GrpcChannel.ForAddress(
                "dns:///meridian-rule-engine-headless.meridian.svc.cluster.local:8080",
                new GrpcChannelOptions
                {
                    HttpHandler = handler,
                    Credentials = ChannelCredentials.Insecure,
                    ServiceProvider = sp,
                    ServiceConfig = new ServiceConfig
                    {
                        LoadBalancingConfigs = { new RoundRobinConfig() }
                    }
                });
        });

        return services;
    }
}
```

### `CoreDNS` `ndots:5` Amplification and AKS `LocalDNS`

By default, Kubernetes writes `options ndots:5` and three search domains (`<ns>.svc.cluster.local`, `svc.cluster.local`, `cluster.local`) into every Pod's `/etc/resolv.conf`.
Any hostname containing fewer than `5` dots (including external Azure FQDNs like `meridian-eh.servicebus.windows.net`, which has `3` dots) triggers **four sequential domain-appended searches** (`A` + `AAAA` = `8` DNS queries) before finally querying the real external name.
Mitigate DNS amplification and Linux `nf_conntrack` UDP table races in two ways[^aks-localdns]:
1. Enable **AKS `LocalDNS`** (preconfigured on `AKS Automatic` and configurable per node pool on `AKS Standard`; never enable unmanaged OSS `NodeLocal DNSCache` alongside `LocalDNS`)[^aks-localdns]. Pods query a local node cache without creating `conntrack` entries, slashing DNS tail latency and CoreDNS CPU.
2. Append a trailing dot (`meridian-eh.servicebus.windows.net.`) on ultra-high-frequency external hostnames where SDKs allow, or tune Pod `dnsConfig.options` (`ndots: "2"`) when code uses fully qualified internal service names.

---

## 2. AKS CNI models, Cilium eBPF dataplane, and `NetworkPolicy`

Legacy `Kubenet` is retired on AKS; modern clusters choose between two `Azure CNI` IP topologies, optionally accelerated by **Cilium**[^aks-cilium]:

| Networking Model | Pod IP Source & VNet Cost | Dataplane & Policy Engine | When to Choose It |
| --- | --- | --- | --- |
| **Azure CNI Overlay + Cilium** | Private cluster CIDR (`e.g., 100.64.0.0/16`); **consumes VNet IPs only for VM nodes**, scaling to `1,000+` nodes cleanly. | **Cilium eBPF** ($O(1)$ kernel socket/map routing + L3/L4/DNS `CiliumNetworkPolicy`, zero `iptables` chain lag). | **Recommended default for almost all new `AKS` production clusters** (and default in `AKS Automatic`). |
| **Flat Azure CNI (Dynamic IP)** | Assigns real routable VNet subnet IPs to every Pod from a dedicated Pod subnet. | Cilium eBPF or Azure NPM. | Only when legacy on-prem/peered VMs must address individual Pod IPs directly without a Service VIP or NAT. |
| **Service Mesh (`Istio` Add-on)** | Runs atop CNI Overlay (sidecar Envoy or node-level `ztunnel` ambient mode). | Mutual TLS (`mTLS`) X.509 SPIFFE identity + L7 traffic splitting/retries. | Add **only** when compliance mandates cryptographic east-west mTLS or polyglot L7 routing that `.NET` `Resilience` + Cilium L4 policy cannot satisfy. |

Remember that Kubernetes namespaces provide **zero network isolation by default**.
In multi-service clusters, apply a default-deny `NetworkPolicy` per namespace that blocks unexpected lateral movement while explicitly permitting egress `UDP/TCP 53` to `kube-system` DNS and declared service-to-service ports[^aks-cilium].

---

## 3. North-south routing (`Gateway API` & `AGC`) and outbound `SNAT`

Two industry shifts define modern Kubernetes ingress in 2026:
1. Legacy `networking.k8s.io/v1` `Ingress` lacked standard fields for header routing, gRPC, traffic weights, or multi-team delegation, forcing brittle vendor annotations.
2. Kubernetes SIG Network and the Security Response Committee **officially retired community `ingress-nginx` in March 2026**, halting all bug fixes and CVE patches[^ingress-nginx-retire].

**Kubernetes `Gateway API` (`gateway.networking.k8s.io/v1`)** supersedes `Ingress` by splitting governance across role-scoped resources[^k8s-gateway-api][^aks-agc]:

```text
[ Azure Front Door Premium ] ===(Private Link)===> [ Application Gateway for Containers (AGC) ]
                                                            |  (Reconciles Gateway + HTTPRoute)
   Platform Team owns: GatewayClass + Gateway (TLS, ports)  v
   Service Team owns:  HTTPRoute / GRPCRoute ------------> Direct routing to CNI Overlay Pod IPs
```

On AKS, **Application Gateway for Containers (`AGC`)** implements `Gateway API` as a managed Azure L7 proxy outside your worker nodes that routes directly to `CNI Overlay` Pod IPs with sub-second readiness convergence (while **Envoy Gateway** or the AKS **App Routing Istio Gateway** add-on fits teams wanting an in-cluster proxy behind an Azure L4 Internal Load Balancer)[^aks-agc]:

```yaml
apiVersion: gateway.networking.k8s.io/v1
kind: HTTPRoute
metadata:
  name: meridian-ingest-route
  namespace: meridian
spec:
  parentRefs:
    - name: meridian-regional-gateway
      namespace: platform-ingress
  hostnames:
    - "ingest.eu.meridian.contoso.com"
  rules:
    - matches:
        - path:
            type: PathPrefix
            value: /v2/events
      backendRefs:
        - name: meridian-ingest-api
          port: 8080
          weight: 95
        - name: meridian-ingest-api-canary
          port: 8080
          weight: 5
```

### Eliminating Outbound `SNAT` Port Exhaustion

For **outbound** calls from AKS pods to external FQDNs (partner webhooks, public APIs, or Azure services without Private Endpoints), source IPs translate through node-level **SNAT**[^az-nat].
Default Load Balancer outbound rules slice static SNAT port buckets per VM node: if one pod churns `new HttpClient()` sockets to a single destination `IP:443`, that node's `1,024`-port slice exhausts (`TIME_WAIT`) and fails outbound calls even while 29 other nodes sit idle.
Eliminate SNAT exhaustion at both layers:
1. **Application Layer (`.NET`)**: Always inject `IHttpClientFactory` or singleton Azure SDK clients backed by `SocketsHttpHandler` (`PooledConnectionLifetime = TimeSpan.FromMinutes(2)`) so thousands of RPS reuse a handful of warm TCP sockets while still respecting DNS rotation.
2. **Infrastructure Layer (`Azure NAT Gateway`)**: Attach a zone-resilient **Azure NAT Gateway** to the AKS egress subnet so all nodes share up to `64,512` SNAT ports per public IP dynamically on demand (up to `16` IPs = `~1M` ports)[^az-nat], and route high-volume Azure PaaS traffic over **Private Endpoints** (zero public SNAT ports consumed).

---

## 4. Networking in `Meridian`

Each **`Meridian`** regional stamp runs **`AKS` with Azure CNI Overlay powered by Cilium** and **`LocalDNS`** enabled.
Global traffic enters **`Azure Front Door Premium`**, traverses **Private Link** into **`Application Gateway for Containers`**, and routes via `Gateway API` `HTTPRoute`s to `meridian-ingest-api` pods without exposing public regional VNet IPs.
East-west calls from `meridian-ingest-api` to `meridian-rule-engine` use `GrpcChannel` client-side `RoundRobinConfig` over a Headless Service, Cilium eBPF enforces namespace `NetworkPolicy`, and an **Azure NAT Gateway** backs customer webhook egress.

---

## Before you move on

- **`ClusterIP` balances TCP connections (`L4`), not HTTP/2 streams (`L7`)**: `.NET` gRPC internal services need a **Headless Service (`clusterIP: None`) + `DnsResolverFactory` (`RoundRobinConfig`)** (or an L7 proxy) so scaled-out pods actually receive traffic.
- **Standardize on `Azure CNI Overlay` + `Cilium` + `LocalDNS`**: Overlay preserves VNet address space, Cilium eBPF eliminates `iptables` latency and enforces `NetworkPolicy`, and `LocalDNS` curbs `ndots:5` CoreDNS and `conntrack` pressure.
- **Adopt `Gateway API` (`AGC` or Envoy/Istio Gateway) over retired `ingress-nginx`**, and pair `.NET` `SocketsHttpHandler` pooling with an **Azure NAT Gateway** + **Private Link** to eradicate outbound `SNAT` exhaustion.

Quick self-check before moving on: during a traffic spike, `HPA` scales a `.NET` gRPC backend from `3` to `15` pods behind a standard `ClusterIP` Service, yet CPU stays pinned at `95%` on the original `3` pods while the `12` new pods sit at `2%` CPU, AND one caller node starts logging intermittent `SocketException` timeouts calling an external OAuth JWKS endpoint.
Diagnose both root causes and state the exact code + AKS infrastructure fixes.
Review Sections 1 and 3 if needed, then continue to [Module 05: Storage, CSI, Configuration, and Stateful Boundaries](./05-storage-csi-configuration-and-stateful-boundaries.md).

---

### Sources

[^k8s-endpointslices]: **Kubernetes Documentation, *EndpointSlices & Services***: Scalable `EndpointSlice` sharding (`<= 100` endpoints), `ClusterIP` vs `Headless` DNS behavior ([https://kubernetes.io/docs/concepts/services-networking/endpoint-slices/](https://kubernetes.io/docs/concepts/services-networking/endpoint-slices/)).
[^dotnet-grpc-lb]: **Microsoft Learn, *gRPC Client-Side Load Balancing in .NET***: Why L4 `ClusterIP` pins HTTP/2 streams, `DnsResolverFactory`, `RoundRobinConfig`, and `EnableMultipleHttp2Connections` ([https://learn.microsoft.com/aspnet/core/grpc/loadbalancing](https://learn.microsoft.com/aspnet/core/grpc/loadbalancing)).
[^aks-localdns]: **Microsoft Learn, *DNS Resolution and LocalDNS in AKS***: `CoreDNS` behavior, `LocalDNS` node-local caching, avoiding `conntrack` exhaustion, and not mixing `NodeLocal DNSCache` with `LocalDNS` ([https://learn.microsoft.com/azure/aks/dns-concepts#localdns-in-azure-kubernetes-service](https://learn.microsoft.com/azure/aks/dns-concepts#localdns-in-azure-kubernetes-service)).
[^aks-cilium]: **Microsoft Learn, *Configure Azure CNI Powered by Cilium in AKS***: `Azure CNI Overlay` IP scaling, eBPF dataplane service routing, and network policy enforcement ([https://learn.microsoft.com/azure/aks/azure-cni-powered-by-cilium](https://learn.microsoft.com/azure/aks/azure-cni-powered-by-cilium)).
[^ingress-nginx-retire]: **Kubernetes Official Blog, *Ingress NGINX Retirement: What You Need to Know***: March 2026 end-of-maintenance retirement by SIG Network and Security Response Committee and migration to `Gateway API` ([https://kubernetes.io/blog/2025/11/11/ingress-nginx-retirement/](https://kubernetes.io/blog/2025/11/11/ingress-nginx-retirement/)).
[^k8s-gateway-api]: **Kubernetes Gateway API Documentation, *Gateway API Concepts (`v1`)***: Role-oriented `GatewayClass`, `Gateway`, `HTTPRoute`, `GRPCRoute`, and `ReferenceGrant` resources ([https://gateway-api.sigs.k8s.io/concepts/api-overview/](https://gateway-api.sigs.k8s.io/concepts/api-overview/)).
[^aks-agc]: **Microsoft Learn, *What Is Application Gateway for Containers?***: Managed `Gateway API` L7 proxy for AKS and direct routing to `CNI Overlay` pods ([https://learn.microsoft.com/azure/application-gateway/for-containers/overview](https://learn.microsoft.com/azure/application-gateway/for-containers/overview)).
[^az-nat]: **Microsoft Learn, *SNAT for Outbound Connections with Azure NAT Gateway***: Dynamic ~64K port pooling versus static Load Balancer SNAT port preallocation ([https://learn.microsoft.com/azure/nat-gateway/nat-gateway-snat](https://learn.microsoft.com/azure/nat-gateway/nat-gateway-snat)).
