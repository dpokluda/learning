# 06: Identity, RBAC, Pod Security, and Workload Identity

Zero-trust security inside an `AKS` cluster rests on answering three questions cleanly:
1. **Who can mutate the cluster?** (Human and CI/CD authentication + least-privilege `RBAC` without static admin kubeconfigs.)
2. **What if an attacker achieves Remote Code Execution (`RCE`) inside a `.NET` container?** (Kernel isolation via `Restricted` Pod Security Admission and stripped service-account tokens.)
3. **How does a `.NET` Pod authenticate to Azure (`Cosmos DB`, `Service Bus`, `Key Vault`, `Blob Storage`) without a single connection string or node-wide identity leak?** (**Microsoft Entra Workload Identity Federation**.)

This module connects all three planes with production-grade Kubernetes YAML and C# `Azure.Identity` patterns.

> **Prerequisites & related fundamentals:** Builds on [Module 02](./02-containers-cgroups-and-dotnet-runtime-mechanics.md) and [Module 05](./05-storage-csi-configuration-and-stateful-boundaries.md); see [`../azure-essentials/Module 04`](../azure-essentials/04-entra-id-managed-identities-and-key-vault.md) for Entra App vs Service Principal, `actions` vs `dataActions`, and envelope encryption, and [`../principal-software-engineer/Module 12`](../principal-software-engineer/12-distributed-identity-authorization-and-cryptography.md) for OIDC federation and KMS cryptography.

---

## 1. Entra-backed Kubernetes RBAC and `ServiceAccount` token hygiene

Every `AKS` production cluster should immediately **disable local static cluster-admin accounts (`--disable-local-accounts`)** so `az aks get-credentials --admin` cannot mint an un-auditable, non-expiring client certificate that bypasses Entra Conditional Access[^aks-access].
Instead, integrate **Microsoft Entra ID** paired with **Azure RBAC for Kubernetes Authorization** (or Entra group bindings to native Kubernetes `RoleBinding`s): engineers request time-bound, audited elevation through Entra Privileged Identity Management (`PIM`) scoped to a single namespace (`Azure Kubernetes Service RBAC Writer` on `.../namespaces/meridian`) rather than holding standing `cluster-admin` rights.

Inside the cluster, Kubernetes RBAC is purely additive (there are no deny rules) across two scopes[^k8s-rbac]:
- **`Role` + `RoleBinding`**: Grants permissions (`get`, `list`, `watch`, `patch`) strictly within **one namespace**.
- **`ClusterRole` + `ClusterRoleBinding`**: Grants permissions across **all namespaces** (plus cluster-scoped resources like `Nodes` and `ClusterResourcePlacement`). Never grant `verbs: ["*"]` or `resources: ["secrets"]` cluster-wide to application controllers, because reading namespace `Secret`s often equates to privilege escalation.

Equally important is **stripping unused Kubernetes API tokens from application pods**.
By default, Kubernetes mounts a projected `ServiceAccount` token into `/var/run/secrets/kubernetes.io/serviceaccount/token` inside every Pod.
Because normal `.NET` microservices (`meridian-ingest-api`, `meridian-rule-engine`) never call `kube-apiserver`, set **`automountServiceAccountToken: false`** on the `ServiceAccount` or Pod spec so a deserialization or SSRF vulnerability inside the container finds zero Kubernetes API credentials on disk[^k8s-sa]:

```yaml
apiVersion: v1
kind: ServiceAccount
metadata:
  name: meridian-ingest-sa
  namespace: meridian
  annotations:
    azure.workload.identity/client-id: "22222222-3333-4444-5555-666666666666"
automountServiceAccountToken: false   # Blocks default kube-apiserver token; Entra Workload ID still projects its own OIDC token.
```

---

## 2. Pod Security Admission (`Restricted` profile) and kernel containment

Kubernetes replaces removed `PodSecurityPolicy` with built-in, zero-webhook **Pod Security Admission (`PSA`)**, enforced declaratively via three standard levels (`privileged`, `baseline`, `restricted`) and three modes (`enforce`, `audit`, `warn`) directly on Namespace labels[^k8s-psa]:

```yaml
apiVersion: v1
kind: Namespace
metadata:
  name: meridian
  labels:
    pod-security.kubernetes.io/enforce: restricted
    pod-security.kubernetes.io/audit: restricted
    pod-security.kubernetes.io/warn: restricted
```

Pairing an Ubuntu Chiseled `.NET` image (Module 02) with the **`Restricted`** profile requires an explicit `securityContext` that neutralizes container-escape primitives[^k8s-psa]:

```yaml
spec:
  securityContext:
    runAsNonRoot: true
    runAsUser: 1654
    runAsGroup: 1654
    fsGroup: 1654
    seccompProfile:
      type: RuntimeDefault          # Blocks ~44 dangerous Linux syscalls (kexec_load, bpf, mount, reboot)
  containers:
    - name: ingest-api
      image: meridian.azurecr.io/meridian-ingest:1.4.2@sha256:9f84c2...
      securityContext:
        allowPrivilegeEscalation: false   # Sets Linux PR_SET_NO_NEW_PRIVS (blocks setuid root binaries)
        readOnlyRootFilesystem: true      # Prevents attackers from dropping binaries onto OverlayFS
        capabilities:
          drop: ["ALL"]                   # Drops CAP_NET_RAW, CAP_SYS_ADMIN, CAP_CHOWN, etc.
```

---

## 3. Entra Workload Identity Federation, Key Vault, and ACR supply-chain trust

Why did Kubernetes on Azure move away from VM-level Managed Identities (`IMDS` at `169.254.169.254`) and retire legacy `aad-pod-identity`?
With node-level `IMDS`, **every pod scheduled onto that worker VM can reach `169.254.169.254` and steal the union of permissions granted to that node**; legacy `aad-pod-identity` tried to intercept `169.254.169.254` with `DaemonSet` `iptables` rules (`NMI`), introducing startup race conditions and throughput bottlenecks.

**Microsoft Entra Workload Identity Federation** eliminates node-level identity sharing completely using standard OIDC token exchange[^aks-wi]:

```text
1. Pod Startup (pod label: azure.workload.identity/use: "true" -> fail-close mutating webhook)
   kubelet mounts short-lived OIDC JWT -> /var/run/secrets/azure/tokens/azure-identity-token
   (iss = AKS OIDC Issuer URL, sub = "system:serviceaccount:meridian:meridian-ingest-sa", aud = "api://AzureADTokenExchange")
        |
        v  2. Singleton WorkloadIdentityCredential reads projected JWT file + env vars (AZURE_CLIENT_ID, AZURE_TENANT_ID)
[ .NET Pod ] ========================= HTTPS Token Exchange =========================> [ Microsoft Entra ID ]
                                                                                        * Fetches AKS OIDC public JWKS
                                                                                        * Matches FederatedIdentityCredential (iss + sub)
                                                                                        * Returns UAMI Access Token (cached in MSAL RAM)
```

Notice two critical operational details in this flow[^aks-wi][^az-id-bp]:
1. **Fail-Close Pod Label**: Labeling the Pod `azure.workload.identity/use: "true"` instructs the AKS mutating webhook to inject `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_FEDERATED_TOKEN_FILE`, and `AZURE_AUTHORITY_HOST` plus the projected token volume (refreshed automatically by `kubelet` before its default 1-hour expiry) **before** the Pod is admitted.
2. **Singleton `WorkloadIdentityCredential` in C#**: Just as in `azure-essentials`, **never instantiate `new DefaultAzureCredential()` or `new WorkloadIdentityCredential()` per request**. Registering an explicit `WorkloadIdentityCredential` as a **DI Singleton** shares MSAL's thread-safe in-memory token cache across all Kestrel threads and refreshes Entra tokens proactively in the background (`RefreshOn`) with transient retry resilience[^az-id-bp]:

```csharp
namespace Meridian.Ingest.Identity;

using Azure.Core;
using Azure.Identity;
using Azure.Messaging.EventHubs.Producer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

public static class AzureClientRegistration
{
    public static IServiceCollection AddMeridianAzureClients(this IServiceCollection services)
    {
        // Singleton TokenCredential shares MSAL cache + proactive background refresh across all threads.
        services.AddSingleton<TokenCredential>(static _ => new WorkloadIdentityCredential());

        services.AddSingleton<EventHubProducerClient>(static sp =>
        {
            var opts = sp.GetRequiredService<IOptions<IngestOptions>>().Value;
            var credential = sp.GetRequiredService<TokenCredential>();
            return new EventHubProducerClient(opts.EventHubsFullyQualifiedNamespace, opts.EventHubName, credential);
        });

        return services;
    }
}
```

### `Secrets Store CSI Driver` vs Direct SDK + Envelope Encryption

When workloads still must consume non-Entra third-party API keys or TLS certificates from **Azure Key Vault**, compare two patterns[^aks-kv-csi]:
- **`Secrets Store CSI Driver` (`SecretProviderClass`)**: Mounts Key Vault secrets/certs into a memory-backed CSI volume at Pod startup (authenticated via Workload Identity). Avoid enabling `secretObjects` (`syncSecret`) unless **AKS KMS `etcd` envelope encryption** is active, because syncing CSI mounts into native Kubernetes `Secret` objects writes plaintext base64 secrets into `etcd` and widens RBAC exposure.
- **Direct `.NET` SDK + Envelope Encryption**: For high-throughput tenant encryption (`CMK`) or dynamic secret lookup, inject singleton `KeyClient` / `SecretClient` directly via `WorkloadIdentityCredential` and wrap cached in-memory `AES-256-GCM` Data Encryption Keys (`DEK`s) so Key Vault HSM transaction limits never touch your `50,000 RPS` request path.

Finally, secure **container image pull and provenance**: attach a private **Azure Container Registry (`ACR`)** (over Private Link, optionally enabling **ACR Artifact Streaming** to cut large image cold-pull times), pin immutable `@sha256:...` digests in production manifests, and verify cryptographic **Notation (`notaryproject`)** signatures at admission so unsigned images can never run in production.

---

## 4. Zero-trust identity in `Meridian`

Every **`Meridian`** namespace enforces `pod-security.kubernetes.io/enforce: restricted`, disables `automountServiceAccountToken`, blocks `169.254.169.254` (`IMDS`) via Cilium policy, and binds each microservice (`meridian-ingest-api`, `meridian-rule-engine`, `meridian-remediation-worker`) to its own least-privilege **User-Assigned Managed Identity (`UAMI`)** via **Entra Workload Identity Federation**.
`meridian-ingest-api` holds only `Azure Event Hubs Data Sender` on the ingestion hub, while `meridian-remediation-worker` holds `Azure Service Bus Data Receiver` on its queue, completely eliminating cross-service blast radius without storing a single secret in YAML or `etcd`.

---

## Before you move on

- **Disable local admin accounts (`--disable-local-accounts`), scope human/controller RBAC by namespace, and set `automountServiceAccountToken: false`** on every workload Pod that does not talk to `kube-apiserver`.
- **Enforce `Restricted` Pod Security Admission (`PSA`) on application namespaces**: non-root UID (`1654`), `readOnlyRootFilesystem: true`, `allowPrivilegeEscalation: false`, `capabilities: drop: ["ALL"]`, and `seccompProfile: RuntimeDefault`.
- **Use Entra Workload Identity Federation (`azure.workload.identity/use: "true"`) with a singleton `WorkloadIdentityCredential` in C#**, avoiding VM-wide `IMDS`, `new DefaultAzureCredential()` per-request churn, and unencrypted `syncSecret` copies into `etcd`.

Quick self-check before moving on: a developer adds a `.NET` payment service to AKS, leaves `automountServiceAccountToken` at its default, creates `new DefaultAzureCredential()` inside an ASP.NET Core controller action called at `2,500 RPS` to unwrap a secret via `SecretClient.GetSecretAsync`, and enables `Secrets Store CSI` `secretObjects` (`syncSecret`) in a namespace where junior devs have `get/list` on `Secrets`.
Identify **four** distinct security and reliability flaws in that setup and how you would remediate each in code review.
Re-read Sections 1 and 3 if needed, then move to **Part III** in [Module 07: Scheduling, Topology, Disruption, and Autoscaling](./07-scheduling-topology-disruption-and-autoscaling.md).

---

### Sources

[^aks-access]: **Microsoft Learn, *Access and Identity Options for AKS***: Disabling local accounts, Microsoft Entra ID integration, and Azure RBAC for Kubernetes Authorization ([https://learn.microsoft.com/azure/aks/concepts-identity](https://learn.microsoft.com/azure/aks/concepts-identity)).
[^k8s-rbac]: **Kubernetes Documentation, *Using RBAC Authorization***: `Role`/`ClusterRole` least privilege and secret-access escalation risks ([https://kubernetes.io/docs/reference/access-authn-authz/rbac/](https://kubernetes.io/docs/reference/access-authn-authz/rbac/)).
[^k8s-sa]: **Kubernetes Documentation, *Configure Service Accounts for Pods***: Projected bound service account tokens and opting out via `automountServiceAccountToken: false` ([https://kubernetes.io/docs/tasks/configure-pod-container/configure-service-account/](https://kubernetes.io/docs/tasks/configure-pod-container/configure-service-account/)).
[^k8s-psa]: **Kubernetes Documentation, *Pod Security Standards & Pod Security Admission***: `Privileged`, `Baseline`, and `Restricted` profiles, namespace enforcement labels, and required `securityContext` fields ([https://kubernetes.io/docs/concepts/security/pod-security-standards/](https://kubernetes.io/docs/concepts/security/pod-security-standards/)).
[^aks-wi]: **Microsoft Learn, *Use Microsoft Entra Workload ID with AKS***: OIDC issuer, `ServiceAccount` client-id annotation, fail-close `azure.workload.identity/use: "true"` pod label, and projected token exchange ([https://learn.microsoft.com/azure/aks/workload-identity-overview](https://learn.microsoft.com/azure/aks/workload-identity-overview)).
[^az-id-bp]: **Microsoft Learn, *Authentication Best Practices with the Azure Identity Library for .NET***: Deterministic production credentials (`WorkloadIdentityCredential`), singleton lifetime registration, and MSAL token caching ([https://learn.microsoft.com/dotnet/azure/sdk/authentication/best-practices](https://learn.microsoft.com/dotnet/azure/sdk/authentication/best-practices)).
[^aks-kv-csi]: **Microsoft Learn, *Use the Azure Key Vault Provider for Secrets Store CSI Driver in AKS***: Volume secret projection and security implications of syncing to Kubernetes `Secret`s ([https://learn.microsoft.com/azure/aks/csi-secrets-store-driver](https://learn.microsoft.com/azure/aks/csi-secrets-store-driver)).
