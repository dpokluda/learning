# 05: Safe Upgrades, Security, Observability, and Incident Triage

Service Fabric built its **Health Manager** for one primary mission: **automating zero-downtime, self-rolling-back upgrades across stateful clusters without human babysitting**[^sf-health].
In production, however, two gaps routinely bite engineering teams: shipping upgrades that rely only on process-alive checks while leaving `UpgradeDomainTimeout` infinite, and pinning X.509 certificate **thumbprints** that brick the cluster on 90-day renewal.

This module covers monitored upgrade timers and custom C# health gates, zero-secret security on `SFMC` (Entra ID, Managed Identities, and Common Name certificate rotation), `.NET` OpenTelemetry integration, and a 2 AM live-site runbook for `ReplicationQueueFull`, stuck `InBuild` replicas, and `QuorumLoss`.

> **Prerequisites & related fundamentals:** Builds on [Module 01](./01-cluster-architecture-rings-and-managed-clusters.md) and [Module 03](./03-stateful-replication-reliable-collections-and-transactions.md); see [`../azure-essentials/Module 04`](../azure-essentials/04-entra-id-managed-identities-and-key-vault.md), [`Module 08`](../azure-essentials/08-deployment-stamps-safe-rollouts-and-observability.md), and [`../principal-software-engineer/Module 22`](../principal-software-engineer/22-observability-distributed-tracing-and-slo-engineering.md).

---

## 1. Monitored rolling upgrades and the hierarchical Health Model

In production, always deploy changes via **`Monitored`** rolling upgrades with **`FailureAction = Rollback`**, stepping sequentially through `UD 0, UD 1, ..., UD N`[^sf-upgrade]:

```text
UD_i Rollout : [ SwapPrimary + Upgrade UD_i + Wait Quorum (UpgradeReplicaSetCheckTimeout) ]
               ---> [ HealthCheckWaitDuration ] ---> [ Evaluate Health Store ]
                    * Healthy for HealthCheckStableDuration (e.g., 180s) ---> Advance to UD_{i+1}
                    * Unhealthy past HealthCheckRetryTimeout (e.g., 600s)
                      OR UpgradeDomainTimeout (e.g., 1200s) expires     ---> Auto-Rollback UD_i..UD_0
```

Look closely at three parameters teams frequently misconfigure[^sf-upgrade]:
1. **Explicitly bound `UpgradeDomainTimeout` (`e.g., 20m`) and `UpgradeTimeout` (`e.g., 90m`)**: Both default to **infinite (`Never`)**; without explicit timeouts, a replica stuck in `RunAsync` cancellation hangs your deployment pipeline indefinitely instead of rolling back.
2. **Keep `MaxPercentUnhealthyDeployedApplications = 0` and consider `ConsiderWarningAsError = true`**: By default, `Warning` health reports do **not** block upgrade progression (`ConsiderWarningAsError = false`), meaning a partition screaming `ReplicationQueueFull` warnings in `UD 0` will happily roll out to `100%` of the cluster unless you either report `HealthState.Error` on SLO breaches or treat warnings as errors during upgrades.
3. **Emit semantic C# health reports into the Health Store hierarchy**: Out-of-the-box system checks only verify that your `.NET` process started and joined quorum, not whether a serialization bug broke `90%` of tenant requests[^sf-health]. The Health Store aggregates `Ok`, `Warning`, and `Error` states up two parallel branches (`Cluster -> Application -> Service -> Partition -> Replica` and `Cluster -> Node -> DeployedApplication -> DeployedServicePackage`):

```text
                             [ Cluster Health ]
                            /                  \
                   [ Node (UD_i) ]        [ Application (fabric:/Meridian.Quota) ]
                         |                                   |
              [ DeployedApplication ]             [ Service (PolicyCoordinator) ]
                         |                                   |
             [ DeployedServicePackage ]            [ Partition (Guid) ] ---> [ Replica ]
             (MaxPercentUnhealthy = 0%)           (ReportPartitionHealth)
```

Reporting `HealthState.Error` from C# with an auto-expiring `TimeToLive` triggers an automatic `UD 0` rollback before `UD 1` is ever touched[^sf-report-health]:

```csharp
namespace Meridian.Quota.PolicyCoordinator;

using System.Fabric;
using System.Fabric.Health;

public static class PartitionHealthGate
{
    public static void ReportSloHealth(IServicePartition partition, double errorRatePercent)
    {
        HealthState state = errorRatePercent >= 2.0
            ? HealthState.Error
            : (errorRatePercent >= 0.5 ? HealthState.Warning : HealthState.Ok);

        HealthInformation info = new("Meridian.SloWatchdog", "QuotaEvaluationErrorRate", state)
        {
            Description = $"Observed 1-minute error rate: {errorRatePercent:F2}%.",
            TimeToLive = TimeSpan.FromMinutes(5),
            RemoveWhenExpired = (state == HealthState.Ok) // Keep Error/Warning sticky until cleared or expired intentionally.
        };

        partition.ReportPartitionHealth(info);
    }
}
```

---

## 2. Zero-secret security on `SFMC` (Entra ID, Managed Identity, and Cert `CN` rotation) & OpenTelemetry

Modernizing security and telemetry on **Service Fabric Managed Clusters (`SFMC`)** eliminates static credentials and fragile certificate rollovers[^sf-sfmc][^sf-cert-cn][^sf-mi]:
- **Cluster Management Plane (`Microsoft Entra ID`)**: Configure Entra ID authentication on the cluster (`Admin` and `ReadOnly` app/group roles) for `sfctl`, PowerShell, and Service Fabric Explorer (`SFX`) instead of distributing shared client-admin `.pfx` files across engineer laptops[^sf-entra].
- **Certificate Pinning by Subject Common Name (`CN`), Never Thumbprint**: Classic Service Fabric outages notoriously occurred when a TLS or cluster certificate expired or rotated in Key Vault, changing its SHA-1 thumbprint and breaking inter-node Federation or HTTPS endpoints. On `SFMC`, cluster node certificates auto-rotate every `90` days out of the box; for all custom application/HTTPS certificates pulled via the Key Vault VMSS extension, **declare certificates by `CertificateCommonName` (`CN=quota.meridian.internal`) + `IssuerCertThumbprint`** so renewed certificates activate cleanly with zero manifest edits[^sf-cert-cn].
- **Secretless Workload Auth (`Managed Identity`)**: Assign a **User-Assigned Managed Identity** (`vmManagedIdentity` on `SFMC` node types, or Service Fabric's Managed Identity Token Service per application) and use a singleton `ManagedIdentityCredential(clientId)` in `.NET` to access `Key Vault`, `Cosmos DB`, `Blob Storage`, and `Event Hubs` without storing connection strings in `Settings.xml`[^sf-mi].
- **`.NET` OpenTelemetry alongside `EventSource`**: Service Fabric system diagnostics (`System.RA`, `System.Replicator`, `System.FM`) emit structured Windows ETW / Linux LTTng events collected via Azure Monitor Agent (`AMA`). In your C# services, pair a singleton `ManagedIdentityCredential` with standard **`System.Diagnostics.ActivitySource` and `IMeterFactory` (OpenTelemetry)** (tagging low-cardinality `sf.service.name` and `sf.partition.id`, never raw `TenantId`s on metrics) so traces span seamlessly across `AKS` and `SFMC` stamps:

```csharp
namespace Meridian.Quota.Telemetry;

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Fabric;
using Azure.Identity;

public sealed class ReplicaDiagnostics
{
    public static readonly ActivitySource ActivitySource = new("Meridian.Quota.PolicyCoordinator");
    private readonly Histogram<double> _commitLatencyMs;

    public ReplicaDiagnostics(StatefulServiceContext context, IMeterFactory meterFactory)
    {
        Meter meter = meterFactory.Create("Meridian.Quota.PolicyCoordinator");
        _commitLatencyMs = meter.CreateHistogram<double>("meridian.sf.commit.duration.ms");
        ServiceName = context.ServiceName.ToString();
        PartitionId = context.PartitionId.ToString();
    }

    public string ServiceName { get; }

    public string PartitionId { get; }

    public static ManagedIdentityCredential CreateNodeIdentity(string userAssignedClientId)
    {
        // Register once as a DI Singleton so MSAL caches Entra tokens in memory across all partitions on the host.
        return new ManagedIdentityCredential(userAssignedClientId);
    }

    public void RecordCommit(double elapsedMs, string outcome)
    {
        TagList tags = new()
        {
            { "sf.service.name", ServiceName },
            { "sf.partition.id", PartitionId },
            { "commit.outcome", outcome }
        };
        _commitLatencyMs.Record(elapsedMs, tags);
    }
}
```

---

## 3. 2 AM live-site triage: `ReplicationQueueFull`, `InBuild` stuck replicas, and `QuorumLoss`

When an on-call page fires on a stateful Service Fabric cluster, inspect **`Get-ServiceFabricClusterHealth` / `SFX` Unhealthy Evaluations** first and match the symptom against these three canonical failure modes[^sf-sys-health][^sf-dr]:

| 2 AM Health Event & Source | Exact Underlying Mechanism | Safe Immediate Triage & Structural Fix | Dangerous Reaction to Avoid |
| --- | --- | --- | --- |
| **`ReplicationQueueFull`** (`System.Replicator` Warning + C# `FabricTransientException`) | Primary's in-memory replication buffer (`MaxPrimaryReplicationQueueMemorySize`) filled up because one or more `ActiveSecondary` disks/NICs are stalling ACKs, or single transactions exceed `80 KB` / write RPS exceeds NVMe IOPS[^sf-sys-health]. | Identify the lagging secondary (`LastAppliedReplicationSequenceNumber << CommittedSequenceNumber` in `Get-ServiceFabricDeployedReplicaDetail`); check noisy-neighbor disk IOPS, shrink values `< 80 KB`, throttle concurrent C# writers (`SemaphoreSlim`), or raise queue memory settings. | Retrying failed writes in a tight `0 ms` loop without backoff, which amplifies queue saturation. |
| **Stuck `InBuild` Replica** (`System.RAP` `IReplicator.BuildReplica` / `System.PLB` Warning) | A new `IdleSecondary` is copying the full checkpoint from `Primary`, taking longer than `servicePlacementTimeLimit`, or an undisposed `Snapshot` `ITransaction` / huge `100+ GB` partition is stalling checkpoint transfer, or NSG/firewall blocks `ReplicatorEndpoint`[^sf-sys-health]. | Verify `ReplicatorEndpoint` port connectivity across nodes, check network/disk throughput on source and target VMs, ensure all C# `CreateEnumerableAsync` transactions call `Dispose()`, and keep partitions `< 20 GB`. | Restarting the `Primary` replica while `ActiveSecondary` count is already near `MinReplicaSetSize`, risking `QuorumLoss`. |
| **Partition in `QuorumLoss`** (`System.FM` Error; all writes blocked) | Fewer than $\lfloor \text{ViewSize}/2 \rfloor + 1$ replicas are up (e.g., `2` of `3` VMs down simultaneously, or `3/2` anti-pattern). For `HasPersistedState = true`, Service Fabric **waits indefinitely** rather than losing committed data[^sf-dr]. | **1. Bring the stopped/partitioned VMs and OS/data disks back online** (in reverse failure order if `3/2` downshifted). **2. Only if VMs/disks are permanently destroyed**, invoke `Repair-ServiceFabricPartition` (`StartDataLoss`) to bump `Epoch.DataLossNumber` and trigger `OnDataLossAsync` restore from periodic Azure Blob backups[^sf-dr]. | Running `Repair-ServiceFabricPartition -All` reflexively during a transient VM reboot, **permanently truncating committed transactions** and causing avoidable data loss. |

---

## Before you move on

- **Every production rollout belongs in `Monitored` mode with `FailureAction = Rollback`**, finite `UpgradeDomainTimeout` / `UpgradeTimeout`, `MaxPercentUnhealthyDeployedApplications = 0`, and semantic C# `ReportPartitionHealth` SLO gates.
- **Eliminate certificate-expiry outages and static secrets on `SFMC`**: use Entra ID for admin RBAC, User-Assigned Managed Identity for Azure SDK calls, and **Common Name (`CN`) + Issuer pinning** rather than X.509 thumbprints.
- **Never force-clear `QuorumLoss` (`Repair-ServiceFabricPartition`) while failed VMs are recoverable**: persisted partitions freeze intentionally to preserve `RPO = 0` until majority disk state returns.

Quick self-check before moving on: at 2:15 AM during an Azure host maintenance event, one `PolicyCoordinator` partition (`HasPersistedState = true`, configured years ago with `Target = 3, Min = 2`) enters `QuorumLoss` after `Node A` and then `Node B` reboot; `Node A` finishes booting first, yet the partition stays in `QuorumLoss`, and an anxious engineer suggests running `Repair-ServiceFabricPartition` immediately.
Explain why `Node A` returning did not clear `QuorumLoss`, why running `Repair-ServiceFabricPartition` right now would cause data loss, and what two actions fix the incident and prevent recurrence.
Next, continue to [Module 06: Architectural Tradeoffs and Migrating to AKS](./06-architectural-tradeoffs-and-migrating-to-aks.md).

---

### Sources

[^sf-health]: **Microsoft Learn, *Introduction to Service Fabric Health Monitoring***: Replicated Health Store hierarchy, aggregation rules, and upgrade integration ([https://learn.microsoft.com/azure/service-fabric/service-fabric-health-introduction](https://learn.microsoft.com/azure/service-fabric/service-fabric-health-introduction)).
[^sf-upgrade]: **Microsoft Learn, *Service Fabric Application Upgrade & Parameters***: Monitored upgrade lifecycle, `HealthCheckWaitDuration`, `HealthCheckStableDuration`, `UpgradeDomainTimeout`, `ConsiderWarningAsError`, and `FailureAction = Rollback` ([https://learn.microsoft.com/azure/service-fabric/service-fabric-application-upgrade-parameters](https://learn.microsoft.com/azure/service-fabric/service-fabric-application-upgrade-parameters)).
[^sf-report-health]: **Microsoft Learn, *Report and Check Service Health***: Emitting custom `HealthInformation` with `TimeToLive` via `ReportPartitionHealth` and `ReportReplicaHealth` ([https://learn.microsoft.com/azure/service-fabric/service-fabric-diagnostics-how-to-report-and-check-service-health](https://learn.microsoft.com/azure/service-fabric/service-fabric-diagnostics-how-to-report-and-check-service-health)).
[^sf-sfmc]: **Microsoft Learn, *Service Fabric Managed Clusters Overview***: 90-day managed cluster certificate auto-rotation and automatic OS image upgrades ([https://learn.microsoft.com/azure/service-fabric/overview-managed-cluster](https://learn.microsoft.com/azure/service-fabric/overview-managed-cluster)).
[^sf-cert-cn]: **Microsoft Learn, *Deploy a Service Fabric Cluster Using Certificate Common Name***: Zero-downtime certificate rollover via Subject `CN` and Issuer pinning versus thumbprint pinning ([https://learn.microsoft.com/azure/service-fabric/service-fabric-create-cluster-using-cert-cn](https://learn.microsoft.com/azure/service-fabric/service-fabric-create-cluster-using-cert-cn)).
[^sf-mi]: **Microsoft Learn, *Managed Identity on Service Fabric Managed Clusters***: User-assigned managed identities on `SFMC` node types and applications ([https://learn.microsoft.com/azure/service-fabric/how-to-managed-identity-managed-cluster-virtual-machine-scale-sets](https://learn.microsoft.com/azure/service-fabric/how-to-managed-identity-managed-cluster-virtual-machine-scale-sets)).
[^sf-entra]: **Microsoft Learn, *Configure Service Fabric Managed Cluster for Microsoft Entra ID Client Access***: Role-based `Admin` and `ReadOnly` cluster authentication ([https://learn.microsoft.com/azure/service-fabric/how-to-managed-cluster-azure-active-directory-client](https://learn.microsoft.com/azure/service-fabric/how-to-managed-cluster-azure-active-directory-client)).
[^sf-sys-health]: **Microsoft Learn, *Use System Health Reports to Troubleshoot***: Diagnosing `System.Replicator` `ReplicationQueueFull`, `IReplicator.BuildReplica` (`InBuild`), and `IReplicator.CatchupReplicaSet` ([https://learn.microsoft.com/azure/service-fabric/service-fabric-understand-and-troubleshoot-with-system-health-reports](https://learn.microsoft.com/azure/service-fabric/service-fabric-understand-and-troubleshoot-with-system-health-reports)).
[^sf-dr]: **Microsoft Learn, *Disaster Recovery in Azure Service Fabric***: Persisted vs volatile `QuorumLoss` behavior, `OnDataLossAsync`, and backup/restore recovery ([https://learn.microsoft.com/azure/service-fabric/service-fabric-disaster-recovery](https://learn.microsoft.com/azure/service-fabric/service-fabric-disaster-recovery)).
