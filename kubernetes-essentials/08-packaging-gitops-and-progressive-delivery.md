# 08: Packaging, GitOps, and Progressive Delivery

Once a platform grows past one cluster and three microservices, running `kubectl apply` or `helm upgrade` directly from a GitHub Actions runner creates two severe operational risks:
1. **Credential Blast Radius**: Your CI runner must hold network connectivity and high-privilege RBAC credentials to every production `AKS` cluster across every region.
2. **Silent Configuration Drift & Un-Gated Rollouts**: Hotfixes applied manually during a 3 AM incident drift away from Git, and standard Kubernetes `RollingUpdate` deployments happily roll a `100%`-broken `HTTP 500` release across every pod as long as `/healthz/ready` returns `200 OK`.

This module compares **`Helm`** and **`Kustomize`** without religious dogma, establishes **pull-based GitOps** with **`Flux`** and **`Argo CD`**, and wires **metric-gated progressive delivery** onto `Gateway API`.

> **Prerequisites & related fundamentals:** Builds on [Module 03](./03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md), [Module 04](./04-networking-azure-cni-gateway-api-and-snat.md), and [Module 07](./07-scheduling-topology-disruption-and-autoscaling.md); see [`../azure-essentials/Module 08`](../azure-essentials/08-deployment-stamps-safe-rollouts-and-observability.md) for Safe Deployment Practices (`SDP`) ring gates and SLO burn rates.

---

## 1. Manifest packaging: OCI `Helm` charts vs `Kustomize` overlays

Engineers often debate `Helm` versus `Kustomize` as if they solve identical problems; in practice, one is a **parameterized package manager** and the other is a **template-free structural overlay engine**[^k8s-kustomize][^aks-helm]:

| Dimension | `Helm` (OCI Charts in `ACR`) | `Kustomize` (`kubectl -k` / Flux / Argo) | `Helm` + `Kustomize` Post-Rendering |
| --- | --- | --- | --- |
| **Mental Model** | Go-templated chart archive + typed `values.yaml` (`values.schema.json`) + release revision ledger. | Pure valid YAML `base/` directory patched per environment (`overlays/weu-stamp01/`) via Strategic Merge or JSON6902 patches. | Render upstream vendor Helm chart -> patch organization-specific labels/affinities via Kustomize without forking the chart. |
| **Artifact Storage** | Pushed as immutable signed **OCI artifacts** (`oci://meridian.azurecr.io/charts/ingest:1.4.2`) alongside container images in private `ACR`. | Git directory tree or Flux **OCI Artifact** (`flux push artifact oci://...`). | Upstream OCI chart + Git overlay directory. |
| **Config Hashing** | Manual checksum annotation (`sha256sum` on `ConfigMap` template) to trigger pod rollouts. | Built-in **`configMapGenerator`** automatically appends content hashes (`cfg-9b4e1a`) and updates Deployment references. | Combines both cleanly. |
| **Primary Failure Mode** | **"Go-Template Spaghetti"**: deeply nested `{{- if }}` / `nindent 8` macros that nobody can lint or read until rendered. | Verbose repetition if 40 nearly identical microservices each copy-paste 300 lines of base YAML without a shared base/component. | Slight extra pipeline step (`helm template` / Flux `postBuild` / Kustomize `helmCharts`). |

**Principal Rule of Thumb**: Never turn a Helm chart into a general-purpose programming language.
If you use `Helm` for internal `.NET` services, create **one thin, strict "Golden Microservice Chart"** validated by `values.schema.json` and `kubeconform` in CI, or use **`Kustomize` bases + stamp overlays** for first-party workloads while reserving `Helm` (stored in private `ACR` OCI repositories, never public unauthenticated HTTP chart repos) for third-party infrastructure add-ons.

---

## 2. Pull-based GitOps (`Flux` AKS extension vs `Argo CD`) and zero-credential CI

In a **pull-based GitOps** architecture, your CI pipeline (`GitHub Actions` / `Azure DevOps`) **never talks to `kube-apiserver` and holds zero Kubernetes credentials**[^aks-flux]:

```text
CI Pipeline (Zero AKS Access)                         AKS Cluster (Private VNet Stamp)
+-----------------------------------+                 +------------------------------------------------+
| 1. Build & test .NET 10 Chiseled  |                 |  Flux v2 (microsoft.flux AKS Extension)        |
| 2. Push & sign image@sha256 -> ACR|                 |  or Argo CD Controller                         |
| 3. Commit digest bump to GitOps   |                 |    |                                           |
|    repo (or push signed OCI tag)  |                 |    +--> Pulls Git / ACR OCI over outbound TLS  |
+-----------------------------------+                 |    +--> Reconciles via Server-Side Apply       |
                  |                                   |    +--> Heals manual kubectl edit drift        |
                  v                                   +------------------------------------------------+
        [ GitOps Repo / ACR OCI ] <==============================(Outbound Pull Only)
```

Notice what changes operationally:
- **Hard Security Boundary**: Compromising a CI build runner cannot execute `kubectl exec` or dump `Secret`s from production clusters; every production mutation must land as an audited, signed commit (or signed `ACR` OCI manifest) matching branch-protection policies.
- **Continuous Drift Reconciliation & Disaster Recovery**: If an on-call engineer runs a manual `kubectl edit` during an incident and forgets to backport it, the GitOps controller overwrites or alerts on drift within its sync interval (`e.g., 1 to 5 minutes`). And if you spin up a brand-new regional stamp (`stamp09`), pointing its bootstrap GitOps extension at the stamp directory brings up networking policies, KEDA scalers, CRDs, and `.NET` services deterministically in minutes.

Compare the two CNCF Graduated GitOps engines on `AKS`[^aks-flux]:

| Dimension | `Flux v2` (`microsoft.flux` AKS Extension) | `Argo CD` |
| --- | --- | --- |
| **Azure Integration** | **First-party Microsoft-supported AKS & Arc cluster extension** (`az k8s-configuration flux create`), managed lifecycle, native Workload Identity / ACR OCI pull. | Self-managed in-cluster (or vendor-hosted) installation; rich CNCF ecosystem (`ApplicationSet`, `Argo Rollouts`). |
| **Architecture & UX** | Composable Kubernetes-native microservices (`source-controller`, `kustomize-controller`, `helm-controller`); CLI/CRD-first (lightweight, ideal for headless cellular stamps). | Rich **web UI** showing live resource topology graphs, visual YAML diffs, RBAC SSO, and manual sync controls for application developers. |
| **Dependency Ordering** | Native `spec.dependsOn` across `Kustomization` and `HelmRelease` CRDs (`CRDs -> Policies -> Databases -> Apps`). | Sync Waves (`argocd.argoproj.io/sync-wave: "-1"`) and Sync Hooks (`PreSync`, `Sync`, `PostSync`). |

Here is a production `Flux` `Kustomization` resource illustrating ordered rollout, Server-Side Apply validation, and health gating[^aks-flux]:

```yaml
apiVersion: kustomize.toolkit.fluxcd.io/v1
kind: Kustomization
metadata:
  name: meridian-data-plane
  namespace: flux-system
spec:
  interval: 2m
  retryInterval: 30s
  timeout: 5m
  prune: true                        # Garbage-collects resources removed from Git
  wait: true                         # Waits for Deployment readiness + healthChecks before marking Ready
  dependsOn:
    - name: meridian-crds-and-policies
  sourceRef:
    kind: OCIRepository              # Pulls immutable signed manifest bundle directly from private ACR.
    name: meridian-manifests-oci
  path: ./stamps/weu-stamp01
  healthChecks:
    - apiVersion: apps/v1
      kind: Deployment
      name: meridian-ingest-api
      namespace: meridian
```

---

## 3. Progressive delivery: beyond `RollingUpdate` with metric-gated canaries

A standard Kubernetes `Deployment` `RollingUpdate` (`maxUnavailable: 0`, `maxSurge: "25%"`) protects only against **hard crash loops and failed local readiness probes**.
If a subtle C# regression throws `NullReferenceException` (`HTTP 500`) on `15%` of real customer payloads while `/healthz/ready` still returns `200 OK`, Kubernetes cheerfully promotes the broken `ReplicaSet` to `100%` of pods in ninety seconds.

Progressive delivery controllers (**`Flagger`** paired with `Flux`, or **`Argo Rollouts`** paired with `Argo CD`) close that gap by manipulating **`Gateway API` `HTTPRoute` backend weights** dynamically against live telemetry[^flagger-gateway]:

```text
New Image Digest Detected ---> Deploy Canary ReplicaSet (0% live weight)
  |
  +--> Step 1: Set HTTPRoute weight = 5% Canary / 95% Primary (Bake 5m)
  |      Query Managed Prometheus: HTTP 5xx < 0.2% AND p99 < 120ms AND RequestCount >= 500?
  |        * NO  ---> Immediately set Canary weight = 0%, scale Canary down, fire alert
  |        * YES ---> Advance to 20% -> 50% -> 100%, then promote Primary & drain Canary.
```

Two rules from `azure-essentials` Module 08 apply directly inside every `AKS` canary analysis template:
1. **Gate on Both Duration AND Request Sample Volume**: Never let a canary pass at 3 AM Sunday on `0` requests; run continuous synthetic canary probes or enforce a minimum request count query in Prometheus before advancing weights.
2. **Expand-Contract Schema Compatibility**: Because both `v1.4.1` (Primary) and `v1.4.2` (Canary) run concurrently against the same stamp `PostgreSQL` / `Cosmos DB` and `Service Bus` contracts during every canary window, database migrations and message schemas must **always** be additive/backward-compatible (`add nullable column -> deploy code -> backfill -> drop old column in a later release`), never destructive in place.

---

## 4. Packaging and GitOps in `Meridian`

**`Meridian`** builds `.NET 10` container images and Kustomize stamp bundles in GitHub Actions, signs both with `Notation`, and pushes them as **OCI artifacts into geo-replicated Azure Container Registry (`ACR`)** without holding any `AKS` credentials in CI.
Inside each regional stamp, the **`microsoft.flux` AKS GitOps extension** authenticates to `ACR` via Managed Identity, applies manifests in strict `dependsOn` order (`CRDs & Policies -> KEDA Scalers -> Services`), and hands `meridian-ingest-api` rollouts to **`Flagger`**, which shifts `Application Gateway for Containers` (`HTTPRoute`) traffic from `5% -> 25% -> 100%` gated on Managed Prometheus error rate and p99 latency.

---

## Before you move on

- **Keep `Helm` charts thin and schema-validated (stored as OCI artifacts in `ACR`), and use `Kustomize` overlays (`configMapGenerator` hashes)** to avoid unreadable Go-template sprawl.
- **Prefer pull-based GitOps (`Flux` AKS extension or `Argo CD`) over push CI pipelines**: CI holds zero production `AKS` credentials, and the cluster continuously heals manual `kubectl` drift.
- **Recognize that `Deployment` `RollingUpdate` only checks `readinessProbe`**: critical customer paths need **metric-gated progressive delivery (`Flagger` / `Argo Rollouts` + `Gateway API` `HTTPRoute` weights)** backed by minimum sample volume and expand-contract schema discipline.

Quick self-check before moving on: a platform team's GitHub Actions workflow holds `cluster-admin` service-account tokens for `18` regional `AKS` clusters and runs `helm upgrade --install --force` using a 900-line templated chart while executing destructive `ALTER TABLE DROP COLUMN` SQL inside a Helm `pre-upgrade` Job hook.
Name **three** major reliability and security failure modes in that pipeline and redesign it using OCI `ACR`, `Flux` / `Argo CD`, `Flagger` / `Argo Rollouts`, and expand-contract migrations.
Review Sections 2 and 3 if needed, then continue to [Module 09: Custom Resources, Operators, and C# Controllers](./09-custom-resources-operators-and-csharp-controllers.md).

---

### Sources

[^k8s-kustomize]: **Kubernetes Documentation, *Declarative Management of Kubernetes Objects Using Kustomize***: Bases, overlays, `configMapGenerator` content hashing, and strategic merge patching ([https://kubernetes.io/docs/tasks/manage-kubernetes-objects/kustomization/](https://kubernetes.io/docs/tasks/manage-kubernetes-objects/kustomization/)).
[^aks-helm]: **Microsoft Learn, *Push and Pull Helm Charts to Azure Container Registry (OCI)***: Storing and versioning Helm charts as OCI artifacts in private `ACR` ([https://learn.microsoft.com/azure/container-registry/container-registry-helm-repos](https://learn.microsoft.com/azure/container-registry/container-registry-helm-repos)).
[^aks-flux]: **Microsoft Learn, *GitOps Flux v2 Configurations with AKS and Azure Arc***: Pull-based `microsoft.flux` cluster extension architecture, `Kustomization` health checks, `dependsOn`, and OCI sources ([https://learn.microsoft.com/azure/azure-arc/kubernetes/conceptual-gitops-flux2](https://learn.microsoft.com/azure/azure-arc/kubernetes/conceptual-gitops-flux2)).
[^flagger-gateway]: **CNCF Flagger & Argo Rollouts Documentation, *Kubernetes Gateway API Progressive Delivery***: Automated `HTTPRoute` canary weight shifting and Prometheus metric rollback gates ([https://docs.flagger.app/tutorials/gatewayapi-progressive-delivery](https://docs.flagger.app/tutorials/gatewayapi-progressive-delivery)).
