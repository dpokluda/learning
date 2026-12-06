# 09: Custom Resources, Operators, and C# Controllers

Kubernetes's greatest superpower (and one of its biggest engineering traps) is that its API is extensible at runtime.
By registering a **`CustomResourceDefinition` (`CRD`)** and deploying a reconciliation loop, you can teach `kube-apiserver` brand-new nouns that behave just like built-in `Deployments` or `HTTPRoutes`.
At Principal scope, however, **knowing when to talk a team *out* of writing a custom Kubernetes Operator is just as valuable as knowing how to build one cleanly in C#**.

This module establishes a sharp decision boundary for Operators, walks through production `CRD` design (`CEL` validation, `status` subresources, `OwnerReferences` vs `finalizers`, and `Server-Side Apply`), builds a leader-elected C# controller using the official **`KubernetesClient`** SDK, and replaces fragile admission webhooks with **`ValidatingAdmissionPolicy`**.

> **Prerequisites & related fundamentals:** Builds on [Module 01](./01-architecture-control-plane-and-reconciliation.md) (`resourceVersion` optimistic concurrency and informers) and [Module 06](./06-identity-rbac-pod-security-and-workload-identity.md) (RBAC); see [`../principal-software-engineer/Module 05`](../principal-software-engineer/05-consensus-leases-and-split-brain.md) for lease coordination versus fencing tokens.

---

## 1. Principal judgment: when (and when NOT) to write an Operator

Every custom Operator makes your team an API vendor: you now own `CRD` schema version migrations (`v1alpha1 -> v1`), `etcd` storage limits (`1 MiB` per object, thousands of objects max), watch-cache memory, leader-election failovers, and the risk that a bug in your controller deletes production resources across a stamp[^k8s-operator]:

| Scenario Proposed in Design Review | Build an Operator? | Better Architectural Choice & Why |
| --- | --- | --- |
| **"Model customer orders or billing onboarding sagas as `Order` CRDs"** | **NO** | **`PostgreSQL` / `Cosmos DB` + `Service Bus` + `.NET` `BackgroundService`**. `etcd` is a cluster control-plane store, not a `10,000,000`-row OLTP database or message queue. |
| **"Bundle our Deployment + Service + ConfigMap behind a `Microservice` CRD"** | **NO** | **Kustomize base or thin OCI Helm chart**. Static composition needs build-time packaging (Module 08), not a runtime control loop with extra `RBAC` privileges. |
| **"Run a nightly data-cleanup script"** | **NO** | **Kubernetes `CronJob`** (or Azure Functions). Zero custom API surface needed. |
| **"Provision isolated per-enterprise `HTTPRoute`s, Cilium `NetworkPolicy`s, and dedicated `KEDA` consumer pools dynamically when a tenant upgrades to Enterprise Isolated"** | **YES** | **Focused Kubernetes Controller (`TenantRoute` CRD)**. Desired state lives natively in GitOps/cluster topology and continuously reconciles Kubernetes child primitives. |

---

## 2. Production `CRD` design: `CEL` schemas, `status` subresource, `OwnerReferences`, and `finalizers`

Well-designed `CRD`s (`apiextensions.k8s.io/v1`) bake four safety invariants directly into the schema[^k8s-crd][^k8s-crd-cel]:

```yaml
apiVersion: apiextensions.k8s.io/v1
kind: CustomResourceDefinition
metadata:
  name: tenantroutes.routing.meridian.io
spec:
  group: routing.meridian.io
  names:
    kind: TenantRoute
    plural: tenantroutes
  scope: Namespaced
  versions:
    - name: v1
      served: true
      storage: true
      subresources:
        status: {}                         # 1. Isolates .spec writes from controller .status updates.
      schema:
        openAPIV3Schema:
          type: object
          required: ["spec"]
          properties:
            spec:
              type: object
              required: ["tenantId", "dedicatedRpsQuota"]
              x-kubernetes-validations:    # 2. In-process CEL validation (GA K8s 1.29, zero webhook hop)
                - rule: "self.tenantId == oldSelf.tenantId"
                  message: "tenantId is immutable once created."
              properties:
                tenantId:
                  type: string
                  pattern: "^tnt-[a-z0-9]{8}$"
                dedicatedRpsQuota:
                  type: integer
                  minimum: 100
                  maximum: 50000
            status:
              type: object
              properties:
                observedGeneration:
                  type: integer
                phase:
                  type: string
```

Understand why each piece matters at 2 AM:
1. **`subresources: { status: {} }`**: Separates `/status` from the main object endpoint. Users edit `.spec` (incrementing `metadata.generation`), while your C# controller holds RBAC permission to update **only `tenantroutes/status`** (writing `status.observedGeneration = metadata.generation` and standard `Conditions`). Without the status subresource, every status timestamp update looks like a spec edit and can trigger infinite self-watch loops.
2. **CRD `CEL` Validation (`x-kubernetes-validations`, GA in K8s `1.29`)**: Enforces cross-field invariants and field immutability (`self.tenantId == oldSelf.tenantId`) inside `kube-apiserver` in microseconds with zero external webhook pods[^k8s-crd-cel].
3. **`OwnerReferences` vs `Finalizers`**: Whenever your controller creates **in-cluster** child objects (`HTTPRoute`, `Deployment`, `ConfigMap`), set `metadata.ownerReferences` (`controller: true, blockOwnerDeletion: true`) pointing to the parent `TenantRoute` `UID` and apply child specs idempotently via **Server-Side Apply** (`PatchType.ApplyPatch` with `fieldManager: "meridian-routing-controller"`). Kubernetes Garbage Collection then deletes every child automatically when `TenantRoute` is deleted. Add a **`metadata.finalizers`** entry **only** when your controller must tear down **external** non-Kubernetes resources (such as an Azure Event Hub consumer group); if your controller crashes while a finalizer is present, `TenantRoute` (and its entire `Namespace`) hangs indefinitely in `Terminating`[^k8s-finalizers].

---

## 3. Resilient C# controllers (`KubernetesClient` + `Lease` election) and `ValidatingAdmissionPolicy`

Although Go (`controller-runtime`) dominates upstream infrastructure operators, `.NET` platform teams can write clean, low-footprint internal controllers in C# (including Native AOT binaries) using the official CNCF **`KubernetesClient`** NuGet package (`k8s`) instead of introducing a second language ecosystem[^k8s-csharp].

To run `2` controller pods across Availability Zones for high availability without two pods fighting over reconciliations, coordinate active leadership via a **`coordination.k8s.io/v1` `Lease`** (`LeaseLock` + `LeaderElector`)[^k8s-csharp].
Keep one distributed-systems truth from `principal-software-engineer` Module 05 front of mind: **a Kubernetes `Lease` is cooperative advisory coordination, not a hardware fencing token**.
If the active leader suffers a 20-second GC/network stall past `LeaseDuration`, the standby pod acquires the `Lease` and starts reconciling.
Therefore, every reconciliation step must be **idempotent** (`Server-Side Apply` on children) and pass **`metadata.resourceVersion`** on status updates so stale writes fail safely with **`HTTP 409 Conflict`**:

```csharp
namespace Meridian.RoutingController;

using System.Diagnostics.Metrics;
using System.Net;
using k8s;
using k8s.Autorest;
using k8s.LeaderElection;
using k8s.LeaderElection.ResourceLock;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

public sealed class TenantRouteControllerWorker : BackgroundService
{
    private readonly IKubernetes _client;
    private readonly ControllerOptions _options;
    private readonly Counter<long> _reconcileCounter;
    private readonly ILogger<TenantRouteControllerWorker> _logger;

    public TenantRouteControllerWorker(
        IKubernetes client,
        IOptions<ControllerOptions> options,
        IMeterFactory meterFactory,
        ILogger<TenantRouteControllerWorker> logger)
    {
        _client = client;
        _options = options.Value;
        var meter = meterFactory.Create("Meridian.RoutingController");
        _reconcileCounter = meter.CreateCounter<long>("meridian.controller.reconciliations");
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var leaseLock = new LeaseLock(_client, _options.Namespace, "meridian-routing-leader", _options.PodIdentity);
        var electionConfig = new LeaderElectionConfig(leaseLock)
        {
            LeaseDuration = TimeSpan.FromSeconds(15),
            RenewDeadline = TimeSpan.FromSeconds(10),
            RetryPeriod = TimeSpan.FromSeconds(2)
        };

        while (!stoppingToken.IsCancellationRequested)
        {
            using var elector = new LeaderElector(electionConfig);
            using var leaderCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            Task activeLoop = Task.CompletedTask;

            elector.OnStartedLeading += () =>
            {
                activeLoop = RunWatchLoopAsync(leaderCts.Token);
            };
            elector.OnStoppedLeading += () =>
            {
                _logger.LogWarning("Lost Lease leadership; cancelling active reconciliation loop.");
                leaderCts.Cancel();
            };

            await elector.RunUntilLeadershipLostAsync(stoppingToken);
            leaderCts.Cancel();

            try
            {
                await activeLoop;
            }
            catch (OperationCanceledException)
            {
                // Expected on leadership loss or pod shutdown.
            }
        }
    }

    private async Task RunWatchLoopAsync(CancellationToken token)
    {
        using var generic = new GenericClient(_client, "routing.meridian.io", "v1", "tenantroutes");
        while (!token.IsCancellationRequested)
        {
            await foreach (var (eventType, route) in generic.WatchNamespacedAsync<TenantRoute>(
                _options.Namespace,
                onError: ex => _logger.LogError(ex, "Watch stream error."),
                cancel: token))
            {
                if (eventType == WatchEventType.Bookmark || eventType == WatchEventType.Deleted)
                {
                    continue;
                }

                await ReconcileIdempotentlyAsync(route, token);
            }
        }
    }

    private async Task ReconcileIdempotentlyAsync(TenantRoute route, CancellationToken token)
    {
        if (route.Status?.ObservedGeneration == route.Metadata.Generation)
        {
            return;
        }

        // 1. Apply child HTTPRoute / NetworkPolicy idempotently via Server-Side Apply + OwnerReference (omitted for brevity).
        // 2. Update /status subresource guarded by route.Metadata.ResourceVersion optimistic concurrency:
        route.Status = new TenantRouteStatus
        {
            ObservedGeneration = route.Metadata.Generation ?? 1,
            Phase = "Ready"
        };

        try
        {
            await _client.CustomObjects.ReplaceNamespacedCustomObjectStatusAsync(
                route, "routing.meridian.io", "v1", route.Metadata.NamespaceProperty, "tenantroutes", route.Metadata.Name, cancellationToken: token);
            _reconcileCounter.Add(1);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
        {
            _logger.LogInformation("409 Conflict on {Name}; next watch event will reconcile latest revision.", route.Metadata.Name);
        }
    }
}
```

*(Note: In production controllers with hundreds of objects, pair the watch stream with an initial `LIST` cache + periodic resync or `KubernetesClient` `ResourceInformer` + bounded `Channel<string>` workqueue so transient downstream errors retry with exponential backoff without stalling the watch reader.)*

### Replacing Fragile Admission Webhooks with `ValidatingAdmissionPolicy` (`CEL`)

Historically, enforcing custom organization policies (for example, *"no `Deployment` may omit memory limits or pull outside `meridian.azurecr.io`"*) required deploying an HTTPS **Validating Admission Webhook** pod (`OPA Gatekeeper` / `Kyverno` / custom C# webhook).
Admission webhooks carry a notorious cluster-outage hazard: if `failurePolicy: Fail` is set without excluding `kube-system` and all webhook pods die during a node failure, **`kube-apiserver` blocks creating the very system/webhook pods needed to recover the cluster.**

Since Kubernetes `1.30` (GA), **`ValidatingAdmissionPolicy`** and **`ValidatingAdmissionPolicyBinding`** (`admissionregistration.k8s.io/v1`) evaluate parameterized `CEL` rules **directly inside `kube-apiserver` memory** with sub-millisecond latency and zero external webhook pods to crash[^k8s-vap]:

```yaml
apiVersion: admissionregistration.k8s.io/v1
kind: ValidatingAdmissionPolicy
metadata:
  name: require-acr-and-equal-memory.meridian.io
spec:
  failurePolicy: Fail
  matchConstraints:
    resourceRules:
      - apiGroups: ["apps"]
        apiVersions: ["v1"]
        operations: ["CREATE", "UPDATE"]
        resources: ["deployments"]
  validations:
    - expression: "object.spec.template.spec.containers.all(c, c.image.startsWith('meridian.azurecr.io/') && c.resources.requests.memory == c.resources.limits.memory)"
      message: "All containers must pull from meridian.azurecr.io and set requests.memory == limits.memory."
```

---

## 4. Extensibility in `Meridian`

**`Meridian`** deliberately rejected proposals to put tenant onboarding workflows into CRDs (keeping those in `Service Bus` + `PostgreSQL`), and built **only one** focused Native-AOT C# controller: `meridian-routing-controller`, which reconciles `TenantRoute` CRDs into `HTTPRoute`s and `KEDA` `ScaledObject`s using `OwnerReferences`, `Server-Side Apply`, and `Lease` leader election.
Platform guardrails (`meridian.azurecr.io` image origin, `requests.memory == limits.memory`, and banned `:latest` tags) run zero-webhook in-process **`ValidatingAdmissionPolicy` `CEL` rules** (in `[Warn, Audit]` mode in dev and `[Deny]` in prod).

---

## Before you move on

- **Default against custom Operators** for business workflows, OLTP data, or static YAML templating; build a controller only when domain resources genuinely require continuous Kubernetes control-loop reconciliation.
- **Design `CRD`s with `subresources: { status: {} }`, `x-kubernetes-validations` (`CEL`), and `OwnerReferences` + `Server-Side Apply`**, adding `finalizers` only when external non-Kubernetes state requires cleanup.
- **Coordinate HA C# controllers (`KubernetesClient`) via `LeaseLock` + `LeaderElector`, guard writes with `resourceVersion` (`409 Conflict`)**, and prefer in-process **`ValidatingAdmissionPolicy` (`CEL`, GA K8s `1.30`)** over custom admission webhooks.

Quick self-check before moving on: a platform engineer writes a C# operator without `/status` subresource separation (writing `LastCheckedUtc = DateTime.UtcNow` directly onto the main CRD every reconciliation), attaches a `finalizer` to clean up child `ConfigMap`s inside the same namespace, and deploys a custom HTTPS Validating Webhook (`failurePolicy: Fail`, matching `*` namespaces) with `replicas: 1`.
Explain all **three** severe production incidents waiting to happen and how to eliminate each one.
Review Sections 2 and 3 if needed, then continue to [Module 10: Observability, AKS Upgrades, and Multi-Cluster Stamps](./10-observability-aks-upgrades-and-multi-cluster-stamps.md).

---

### Sources

[^k8s-operator]: **Kubernetes Documentation, *Operator Pattern***: Extending the control plane with CRDs and custom controllers, and operational responsibilities ([https://kubernetes.io/docs/concepts/extend-kubernetes/operator/](https://kubernetes.io/docs/concepts/extend-kubernetes/operator/)).
[^k8s-crd]: **Kubernetes Documentation, *Custom Resources & Status Subresource***: `apiextensions.k8s.io/v1` schemas, `/status` isolation, `generation` vs `observedGeneration` ([https://kubernetes.io/docs/tasks/extend-kubernetes/custom-resources/custom-resource-definitions/](https://kubernetes.io/docs/tasks/extend-kubernetes/custom-resources/custom-resource-definitions/)).
[^k8s-crd-cel]: **Kubernetes Documentation, *CRD Validation Rules (CEL)***: In-process `x-kubernetes-validations` and `oldSelf` transition rules, GA since Kubernetes `v1.29` ([https://kubernetes.io/docs/tasks/extend-kubernetes/custom-resources/custom-resource-definitions/#validation-rules](https://kubernetes.io/docs/tasks/extend-kubernetes/custom-resources/custom-resource-definitions/#validation-rules)).
[^k8s-finalizers]: **Kubernetes Documentation, *Owners and Dependents & Finalizers***: Automatic garbage collection via `ownerReferences` versus external cleanup `finalizers` ([https://kubernetes.io/docs/concepts/overview/working-with-objects/finalizers/](https://kubernetes.io/docs/concepts/overview/working-with-objects/finalizers/)).
[^k8s-csharp]: **GitHub / CNCF, *Official Kubernetes Client Library for C# (`kubernetes-client/csharp`)***: `IKubernetes`, `GenericClient.WatchNamespacedAsync`, `LeaseLock`, and `LeaderElector` ([https://github.com/kubernetes-client/csharp](https://github.com/kubernetes-client/csharp)).
[^k8s-vap]: **Kubernetes Documentation, *Validating Admission Policy***: Declarative in-process `CEL` admission policies (`admissionregistration.k8s.io/v1`), GA since Kubernetes `v1.30` ([https://kubernetes.io/docs/reference/access-authn-authz/validating-admission-policy/](https://kubernetes.io/docs/reference/access-authn-authz/validating-admission-policy/)).
