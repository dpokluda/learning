# 03: Pod Lifecycle, Workloads, Probes, and Graceful Shutdown

Getting a `.NET` container running inside a Pod is easy; replacing `50` pods during a midday deployment or scaling down idle workers without dropping a single HTTP request or duplicating `Service Bus` jobs is where most production setups fail.
Teams routinely wire liveness probes straight to database ping queries (turning transient database hiccups into cluster-wide restart storms) or assume Kubernetes stops sending traffic to a pod *before* sending `SIGTERM` (it does not: both happen concurrently).

This module unpacks Pod container ordering (including modern **native sidecar containers**), chooses cleanly across Kubernetes's five core workload controllers, designs non-cascading ASP.NET Core `HealthChecks`, and solves the `SIGTERM` versus `EndpointSlice` shutdown race end to end.

> **Prerequisites & related fundamentals:** Builds on [Module 01](./01-architecture-control-plane-and-reconciliation.md) and [Module 02](./02-containers-cgroups-and-dotnet-runtime-mechanics.md); for circuit breaking, load shedding, and cascading-failure theory, see [`../principal-software-engineer/Module 14`](../principal-software-engineer/14-rate-limiting-throttling-and-resiliency.md).

---

## 1. Pod anatomy, native sidecars (`restartPolicy: Always`), and workload controllers

A **Pod** is the atomic unit of scheduling in Kubernetes: a thin sandbox (`pause` container) holding a shared network namespace (one Pod IP and `localhost` loopback) and shared volumes across one or more co-located containers[^k8s-sidecars].
Modern Kubernetes distinguishes four container roles inside a Pod spec:
1. **Regular `initContainers`**: Run strictly sequentially to completion *before* any app container starts (for example, fetching bootstrap config). If one fails, `kubelet` restarts it until it succeeds.
2. **Native Sidecar Containers (`initContainers` with `restartPolicy: Always`)**: Enabled by default since Kubernetes `1.29` and **generally available (locked on) since Kubernetes `1.33`**[^k8s-sidecars]. Historically, placing an OpenTelemetry forwarder, Cloud SQL/Key Vault proxy, or log shipper alongside your app in `.spec.containers` created two nasty bugs: the app could start before the proxy was ready, and a `batch/v1` `Job` would hang forever after your `.NET` batch process exited `0` because the sidecar container stayed running. Declaring a sidecar inside `initContainers` with `restartPolicy: Always` fixes both: `kubelet` starts it in strict order, waits for its `startupProbe` to pass before starting your `.NET` container, includes its `readinessProbe` in Pod readiness, and **automatically terminates sidecars in reverse order only after all main `.spec.containers` have exited**[^k8s-sidecars].
3. **App `containers`**: Your primary workload processes (almost always one container per Pod unless tightly coupled over `localhost` or shared memory).
4. **`ephemeralContainers`**: Injected dynamically into a running Pod via `kubectl debug` without restarting it (essential for attaching `.NET` diagnostic tools to shell-less Chiseled containers in Module 10).

Never create bare `Pod` objects in production; always delegate lifecycle management to the appropriate **workload controller**[^k8s-workloads]:

| Controller | Pod Identity & Storage | Rollout & Failure Semantics | Primary Use Case on AKS |
| --- | --- | --- | --- |
| **`Deployment`** | Fungible random hashes (`api-7d9f-xk2p`); shared or stateless storage | Manages immutable **`ReplicaSet`s** for declarative rolling updates (`maxSurge`/`maxUnavailable`) and instant `rollout undo`. | Stateless ASP.NET Core APIs, gRPC services, and `KEDA`-scaled queue workers. |
| **`StatefulSet`** | Sticky ordinals (`engine-0`, `engine-1`), stable headless DNS, per-pod `volumeClaimTemplates` | Ordered or parallel rollout; **never auto-deletes pods on an unreachable node** without explicit node deletion/fencing to prevent split-brain double-mounts. | Partitioned local-NVMe caches, Lucene/RocksDB shards, ZooKeeper/Kafka/RabbitMQ. |
| **`DaemonSet`** | Exactly `1` pod per matching node | Schedules automatically onto every new node (bypassing unschedulable cordons via default tolerations). | Node-level infrastructure: Cilium CNI, CSI node drivers, OTel log/metrics collectors. |
| **`Job` / `CronJob`** | Run-to-completion (`OnFailure` or `Never`) | Tracks `completions`, `parallelism`, and `backoffLimit`; `CronJob` adds `concurrencyPolicy: Forbid` (`Replace`/`Allow`). | Schema migrations, one-shot backfills, and scheduled reconciliation tasks (must be idempotent). |

---

## 2. `startupProbe`, `readinessProbe`, and `livenessProbe` in ASP.NET Core

`kubelet` evaluates three distinct probes with completely different blast radii[^k8s-probes]:

| Probe Type | Question It Answers | Action on Failure | Golden Rule for `.NET` Engineers |
| --- | --- | --- | --- |
| **`startupProbe`** | *"Has cold boot (JIT, DI graph, initial cache load) finished?"* | Kills & restarts container if `failureThreshold * periodSeconds` expires; **suppresses liveness/readiness until it succeeds once**. | Give generous headroom (e.g., `periodSeconds: 5, failureThreshold: 24` = `120s`) so slow cold node scale-outs never enter crash-loop death spirals. |
| **`readinessProbe`** | *"Should load balancers send new requests to this Pod right now?"* | **Removes Pod IP from `EndpointSlice`**; container stays alive to recover or finish draining. | Check local readiness (warm rule snapshot loaded, local thread/queue capacity healthy). Avoid brittle transitive checks across optional dependencies. |
| **`livenessProbe`** | *"Is this process irreversibly wedged/deadlocked so only `kill -9` can save it?"* | **Kills and restarts the container (`RestartCount++`)**. | **NEVER check databases, Redis, or downstream APIs in liveness.** If Cosmos DB blips for 15s, liveness will kill all `50` healthy API pods at once. |

In ASP.NET Core, enforce this separation cleanly using tagged `HealthChecks` and controller/endpoint routing (following explicit block conventions)[^aspnet-health]:

```csharp
namespace Meridian.Ingest.Hosting;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

public static class HealthCheckEndpoints
{
    public static IServiceCollection AddMeridianHealthChecks(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddCheck<RuleSnapshotWarmupHealthCheck>("rule_snapshot_loaded", tags: new[] { "ready" });
        return services;
    }

    public static void MapMeridianHealthChecks(this IEndpointRouteBuilder endpoints)
    {
        // Liveness & Startup: Predicate = false runs ZERO external dependency checks; verifies Kestrel + ThreadPool respond.
        endpoints.MapHealthChecks("/healthz/live", new HealthCheckOptions
        {
            Predicate = static _ => false
        });

        // Readiness: verifies local warm state before EndpointSlice admits live customer traffic.
        endpoints.MapHealthChecks("/healthz/ready", new HealthCheckOptions
        {
            Predicate = static registration => registration.Tags.Contains("ready")
        });
    }
}
```

---

## 3. Solving the `SIGTERM` vs `EndpointSlice` shutdown race in `.NET`

Here is why default rolling updates drop requests even when `readinessProbe` is configured.
When `Deployment` terminates an old pod, `kube-apiserver` marks the Pod `Terminating` and triggers **two independent asynchronous paths at $t = 0$**[^k8s-termination]:

```text
t = 0s: Pod marked Terminating (terminationGracePeriodSeconds: 40)
  |
  +---> Path A (Node kubelet): Runs preStop hook (sleep 5s) ---> Sends SIGTERM (t=5s) ---> SIGKILL at t=40s
  |                                                                |
  |                                                  Kestrel stops accepting new sockets,
  |                                                  drains in-flight HTTP/gRPC & BackgroundService (ShutdownTimeout: 25s)
  |
  +---> Path B (Cluster Network): Endpoint controller updates EndpointSlice ---> Cilium / kube-proxy / AGC
                                  removes Pod IP across nodes & ingress (takes ~1 to 4 seconds)
```

Without a **`preStop` delay**, `kubelet` sends `SIGTERM` at **$t = 0.05\text{ s}$**, ASP.NET Core immediately closes its listening socket, and for the next **`1 to 4 seconds`** while `EndpointSlice` updates are still propagating to Cilium maps and `Application Gateway for Containers`, upstream proxies forward new customer requests to a closed socket (`502 Bad Gateway` / `ECONNRESET`).

Eliminating rolling-update `502`s and partial background-job corruption requires aligning **three timeouts** (`preStop + HostOptions.ShutdownTimeout < terminationGracePeriodSeconds`)[^k8s-termination][^dotnet-host]:

```yaml
spec:
  terminationGracePeriodSeconds: 40
  containers:
    - name: ingest-api
      image: meridian.azurecr.io/meridian-ingest:1.4.2
      lifecycle:
        preStop:
          exec:
            # Standard OS images can run ["sleep", "5"], whereas Chiseled images have no /bin/sh or sleep binary.
            command: ["/bin/sleep", "5"]
```

Pay close attention to how this interacts with **Ubuntu Chiseled** containers from Module 02.
Because Chiseled images deliberately contain **no `/bin/sh` or `/bin/sleep` binary**, an `exec: ["/bin/sleep", "5"]` `preStop` hook fails on a Chiseled container.
In a Chiseled `.NET` service, handle the drain delay natively in C# by intercepting `SIGTERM` (via `IHostApplicationLifetime.ApplicationStopping` or a custom `IHostLifetime` / readiness state flag that flips `/healthz/ready` to `503` for `5 seconds` before Kestrel unbinds), and ensure every `BackgroundService` honors its `CancellationToken`:

```csharp
namespace Meridian.Remediation.Workers;

using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

public sealed class RemediationQueueWorker : BackgroundService
{
    private readonly ServiceBusProcessor _processor;
    private readonly WorkerOptions _options;
    private readonly ILogger<RemediationQueueWorker> _logger;

    public RemediationQueueWorker(
        ServiceBusProcessor processor,
        IOptions<WorkerOptions> options,
        ILogger<RemediationQueueWorker> logger)
    {
        _processor = processor;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _processor.ProcessMessageAsync += HandleMessageAsync;
        _processor.ProcessErrorAsync += HandleErrorAsync;
        await _processor.StartProcessingAsync(stoppingToken);

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Expected when Kubernetes sends SIGTERM.
        }

        _logger.LogInformation("SIGTERM received; draining in-flight Service Bus messages within {Seconds}s.", _options.DrainSeconds);
        using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(_options.DrainSeconds));
        await _processor.StopProcessingAsync(drainCts.Token);
    }

    private Task HandleMessageAsync(ProcessMessageEventArgs args)
    {
        return args.CompleteMessageAsync(args.Message, args.CancellationToken);
    }

    private Task HandleErrorAsync(ProcessErrorEventArgs args)
    {
        _logger.LogError(args.Exception, "Service Bus error on {EntityPath}.", args.EntityPath);
        return Task.CompletedTask;
    }
}
```

Also override `HostOptions.ShutdownTimeout` (whose `.NET` default is **`30 seconds`**) to e.g. `30s` while setting `terminationGracePeriodSeconds: 45`, ensuring `StopProcessingAsync` commits or abandons `Peek-Lock` messages cleanly *before* `kubelet`'s `SIGKILL` deadline fires[^dotnet-host].

---

## 4. Pod lifecycle engineering in `Meridian`

In **`Meridian`**, `meridian-ingest-api` runs an OpenTelemetry log/trace forwarder as a **native sidecar container** (`initContainers` with `restartPolicy: Always`), guaranteeing telemetry starts before Kestrel accepts requests and flushes buffered spans *after* Kestrel finishes draining on `SIGTERM`.
Because Meridian uses shell-less `-noble-chiseled` images, `meridian-ingest-api` flips its in-memory readiness flag to `503` on `SIGTERM` and delays Kestrel socket shutdown by `5 seconds` (`HostOptions.ShutdownTimeout = 30s`, `terminationGracePeriodSeconds = 45`), delivering zero-error rolling deployments at `80,000 RPS`.

---

## Before you move on

- **Declare long-lived helper containers under `initContainers` with `restartPolicy: Always` (GA in K8s `1.33`)**: they start in order before your app, stay alive, allow `Job`s to exit cleanly, and shut down *after* your `.NET` container finishes draining.
- **Keep `livenessProbe` strictly local (`Predicate = _ => false`)**: use `startupProbe` to protect cold boots and `readinessProbe` to gate `EndpointSlice` traffic without turning downstream database blips into cluster-wide pod restart storms.
- **Coordinate `EndpointSlice` drain (`~5s`), `HostOptions.ShutdownTimeout` (`~25-30s`), and `terminationGracePeriodSeconds` (`45s`)**: remember that shell-less Chiseled containers cannot run `exec: ["sleep", "5"]` and must delay socket teardown inside `.NET` instead.

Quick self-check before moving on: a team migrates a `.NET 9` API from `mcr.microsoft.com/dotnet/aspnet:9.0` to `9.0-noble-chiseled` while keeping their existing YAML (`preStop: exec: command: ["/bin/sh", "-c", "sleep 10"]`, `HostOptions.ShutdownTimeout = 30s` default, and `terminationGracePeriodSeconds: 30`), and also checks `SELECT 1` against Azure SQL in `/healthz/live`.
Predict **two** distinct failures that will occur during (a) every pod termination and (b) a 20-second Azure SQL failover, and state how to fix both.
Re-read Sections 2 and 3 if unsure, then move to **Part II** in [Module 04: Networking, Azure CNI, Gateway API, and SNAT](./04-networking-azure-cni-gateway-api-and-snat.md).

---

### Sources

[^k8s-sidecars]: **Kubernetes Documentation, *Sidecar Containers***: Native sidecars (`initContainers` with `restartPolicy: Always`), stable status since Kubernetes `v1.33`, startup ordering, Job completion, and reverse termination order ([https://kubernetes.io/docs/concepts/workloads/pods/sidecar-containers/](https://kubernetes.io/docs/concepts/workloads/pods/sidecar-containers/)).
[^k8s-workloads]: **Kubernetes Documentation, *Workloads (`Deployment`, `StatefulSet`, `DaemonSet`, `Jobs`)***: Controller semantics, sticky identities, and node-failure safety ([https://kubernetes.io/docs/concepts/workloads/](https://kubernetes.io/docs/concepts/workloads/)).
[^k8s-probes]: **Kubernetes Documentation, *Configure Liveness, Readiness and Startup Probes***: `kubelet` probe execution, `EndpointSlice` removal vs container restart, and avoiding cascading dependency failures ([https://kubernetes.io/docs/tasks/configure-pod-container/configure-liveness-readiness-startup-probes/](https://kubernetes.io/docs/tasks/configure-pod-container/configure-liveness-readiness-startup-probes/)).
[^aspnet-health]: **Microsoft Learn, *Health Checks in ASP.NET Core***: `AddHealthChecks`, tag-based `Predicate` filtering for liveness versus readiness endpoints ([https://learn.microsoft.com/aspnet/core/host-and-deploy/health-checks](https://learn.microsoft.com/aspnet/core/host-and-deploy/health-checks)).
[^k8s-termination]: **Kubernetes Documentation, *Pod Lifecycle: Termination of Pods***: Concurrent `EndpointSlice` removal and `preStop`/`SIGTERM`/`SIGKILL` sequence within `terminationGracePeriodSeconds` ([https://kubernetes.io/docs/concepts/workloads/pods/pod-lifecycle/#pod-termination](https://kubernetes.io/docs/concepts/workloads/pods/pod-lifecycle/#pod-termination)).
[^dotnet-host]: **Microsoft Learn, *.NET Generic Host (`HostOptions.ShutdownTimeout` and `BackgroundService`)***: Graceful `SIGTERM` handling and `30s` default shutdown timeout ([https://learn.microsoft.com/dotnet/core/extensions/generic-host#host-shutdown](https://learn.microsoft.com/dotnet/core/extensions/generic-host#host-shutdown)).
