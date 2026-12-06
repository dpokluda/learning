# 02: Containers, cgroups v2, and .NET Runtime Mechanics

Two of the most common production incidents for `.NET` teams on Kubernetes look completely mysterious until you inspect the Linux kernel underneath:
1. An ASP.NET Core API pod exhibits `150 ms` p99 latency spikes even though node CPU sits at `25%` and average pod CPU reads `40%` of its limit.
2. A background worker pod restarts every few hours with `Exit Code 137` (`Reason: OOMKilled`) even though `.NET` managed heap metrics show plenty of free room.

Both failures happen because a container is **not a miniature virtual machine**.
It is an ordinary Linux process executing against the host kernel's scheduler and virtual-memory subsystem under **`cgroups v2`** accounting rules.
This module connects Linux container physics directly to how `.NET 8`, `.NET 9`, and `.NET 10` size garbage-collection heaps, schedule ThreadPool work, and package rootless images.

> **Prerequisites & related fundamentals:** Builds on [Module 01](./01-architecture-control-plane-and-reconciliation.md); for multi-tenant noisy-neighbor economics and resource isolation theory, see [`../principal-software-engineer/Module 21`](../principal-software-engineer/21-multi-tenant-isolation-and-noisy-neighbor-economics.md).

---

## 1. OCI layers, Linux namespaces, and `cgroups v2` physics

When `containerd` starts a container on an AKS worker node, it combines three Linux primitives[^k8s-resources]:
- **`OverlayFS` (Filesystem)**: Mounts immutable, content-addressed OCI image layers read-only beneath a thin ephemeral writable upper layer, allowing twenty `.NET` pods on one node to share the exact same physical RAM page-cache blocks for `libcoreclr.so`.
- **Linux Namespaces (Visibility)**: Restricts *what the process can see* (`pid` makes your `dotnet` process `PID 1`, `net` gives the Pod its own network stack, `mnt` isolates filesystem mounts, `ipc`/`uts`/`user` isolate shared memory, hostnames, and UIDs).
- **`cgroups v2` (Metering & Enforcement)**: Restricts *how much host hardware the process can consume* via `/sys/fs/cgroup/` files (`cpu.weight`, `cpu.max`, `memory.max`).

The critical operational insight is that **CPU is a compressible time-sliced rate, whereas memory is an incompressible finite capacity**[^k8s-resources][^k8s-qos]:

```text
CPU Limit = 500m -> cgroups v2 cpu.max = "50000 100000" (50ms quota per 100ms period)
|<--- 6.25ms: 8 .NET/GC threads burn all 50ms --->|<------- 93.75ms: KERNEL THROTTLES POD ------->|
[################ ACTIVE ########################][.............. FROZEN (nr_throttled++) .......]

Memory Limit = 1Gi -> cgroups v2 memory.max = 1073741824 bytes
[ Managed GC Heap (~750 MiB) | JIT + Stacks + Kestrel/gRPC Native Buffers + tmpfs ] ---> >1Gi = SIGKILL (137)
```

Look closely at the CPU timeline above.
Kubernetes translates `requests.cpu` into `cpu.weight` (which **only** arbitrates share when the node's CPUs are `100%` contended) and translates `limits.cpu` into `cpu.max` **Completely Fair Scheduler (`CFS`) bandwidth control** over a `100 ms` (`100000 us`) window.
If you set `limits.cpu: "500m"` on a multi-threaded `.NET` service and a burst of requests or a parallel GC phase wakes `8` threads simultaneously, those `8` threads consume `8 * 6.25 ms = 50 ms` of CPU time in just **`6.25 ms` of wall-clock time**.
The Linux kernel then **freezes every thread in that container for the remaining `93.75 ms`** (`container_cpu_cfs_throttled_periods_total`), adding `90+ ms` to p99 latency even if 28 other cores on the AKS node are completely idle.

Memory behaves the opposite way: if a container's working-set RSS (including native allocations and memory-backed `emptyDir` files) crosses `memory.max`, there is no swap on standard Kubernetes nodes, so the kernel OOM killer immediately sends uncatchable **`SIGKILL` (`128 + 9 = Exit Code 137`)**.
Kubernetes assigns every Pod a **Quality of Service (`QoS`)** class from its container `requests` and `limits`, determining both scheduler bin-packing (which uses **only `requests`**, never `limits`) and who `kubelet` evicts first if host RAM runs low[^k8s-qos]:

| QoS Class | How Kubernetes Assigns It | Node Memory-Pressure Eviction Priority | Production Role |
| --- | --- | --- | --- |
| **Guaranteed** | Every container sets `requests == limits` for **both** CPU and memory. | Evicted **last** (protected up to limit). | Latency-critical stateful caches or strict isolated engines where fixed core pinning beats CPU bursting. |
| **Burstable** | At least one container sets a `request` or `limit` without meeting `Guaranteed`. | Evicted **second** (ranked by usage exceeding `requests.memory`). | **Recommended default for `.NET` microservices** (`requests.memory == limits.memory`, CPU `request` set, CPU `limit` omitted). |
| **BestEffort** | Zero CPU or memory `requests` or `limits` on any container. | Evicted **first** the moment the node feels pressure. | Never use for production services; acceptable only for disposable scratch jobs. |

---

## 2. How `.NET 8/9/10` interacts with `cgroups v2`: `DATAS`, `GCHeapHardLimit`, and ThreadPool

Classic `.NET` `Server GC` was engineered for bare-metal Windows/Linux servers where `dotnet` owned the whole box: it allocated one independent GC heap and high-priority GC thread per logical CPU and allowed heaps to balloon aggressively before collecting to maximize raw RPS[^dotnet-datas].
Inside dense AKS nodes, that model caused two notorious traps:
1. **Heap Count Explosion**: If you omitted `limits.cpu` on a `32`-core AKS node, `.NET` `Server GC` saw `32` cores (`Environment.ProcessorCount == 32`), created `32` separate SOH/LOH/POH heap segments, and burned hundreds of megabytes of baseline overhead before serving a single request.
2. **OOM Before GC**: If you set `requests.memory: 256Mi` and `limits.memory: 2Gi` to "let pods burst," `.NET` read `memory.max` (`2 GiB`) and cheerfully grew its heap to `1.5 GiB` across twenty pods, driving the node into memory-pressure evictions even though all objects were dead garbage.

Modern `.NET` (`8`, `9`, and `10`) resolves these tensions when paired with disciplined pod sizing[^dotnet-gc-config][^dotnet-datas]:

- **`GCHeapHardLimit` (`75%` Default in Containers)**: When `cgroups v2` sets `memory.max` (`limits.memory`), the `.NET` runtime automatically caps total managed GC heap reservations at **`75%` of the container memory limit** (or `20 MiB`, whichever is larger) and enables automatic Large Object Heap (`LOH`) compaction as usage approaches that ceiling[^dotnet-gc-config]. The remaining `25%` is your headroom for JIT code, thread stacks (`~1 MiB` default per thread on Linux), Kestrel/gRPC `SocketsHttpHandler` native TLS buffers, and native libraries. If your service allocates heavy unmanaged memory (such as OpenSSL buffers, SkiaSharp/ImageSharp, or RocksDB), lower **`DOTNET_GCHeapHardLimitPercent`** (specified in hexadecimal, e.g., `"0x3C"` = `60%`) so managed + unmanaged memory stays safely below `memory.max`.
- **`DATAS` (`Dynamic Adaptation To Application Sizes`)**: Introduced as opt-in in `.NET 8` (`DOTNET_GCDynamicAdaptationMode=1`) and **enabled by default in `.NET 9` and `.NET 10`**, `DATAS` replaces static `Server GC` hoarding with an adaptive hybrid[^dotnet-datas]. `DATAS` starts with **1 heap**, scales the heap count up and down dynamically based on real allocation thread contention, ties Gen0 allocation budgets to actual surviving long-lived data size, and triggers compacting GCs when traffic drops. On a `32`-core AKS node **without CPU limits**, a `.NET 9/10` pod now bursts cleanly across idle host cores during traffic spikes while shrinking its idle RAM working set by `50% to 80%` overnight (trading ~`2-3%` peak synthetic throughput for massive memory stability; ultra-low-latency steady-throughput services can still opt out via `DOTNET_GCDynamicAdaptationMode=0` + explicit `DOTNET_PROCESSOR_COUNT`)[^dotnet-datas].
- **ThreadPool Starvation Amplified by CFS Throttling**: `.NET`'s ThreadPool hill-climbing algorithm injects new worker threads slowly (~`1-2 threads/sec`) once existing threads block. If C# code commits sync-over-async sins (`.Result`, `.Wait()`, or synchronous I/O) inside a CPU-limited container, blocked threads stall the queue while CFS quota throttling freezes the ThreadPool gatekeeper thread itself, turning a `50 ms` downstream hiccup into a `10-second` pod brownout.

### The Production `.NET` Resource Sizing Pattern

Putting `cgroups v2` and `DATAS` together yields the standard `.NET 9/10` resource block on AKS:

```yaml
resources:
  requests:
    cpu: "500m"          # Guarantees scheduler capacity & cgroup cpu.weight under contention
    memory: "1Gi"        # Matches limits.memory -> zero memory overcommit & predictable eviction rank
  limits:
    # cpu intentionally omitted: avoids artificial 100ms CFS throttling while DATAS bounds GC heaps.
    memory: "1Gi"        # Sets cgroup memory.max -> .NET GCHeapHardLimit defaults to 75% (~768 MiB)
```

*(Note: If your organization enforces `ResourceQuota` rules requiring every pod to specify `limits.cpu`, set `limits.cpu` to a generous `4x to 8x` multiple of `requests.cpu` rather than `1x`, or use `Guaranteed` QoS with whole integer cores >= `2`.)*

---

## 3. Hardened `.NET` OCI images: Chiseled rootless, `readOnlyRootFilesystem`, and R2R vs AOT

Production `.NET` containers on AKS should minimize attack surface, cold-pull latency, and JIT startup stalls[^dotnet-chiseled]:

```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src
COPY ["Directory.Packages.props", "src/Meridian.Ingest/Meridian.Ingest.csproj", "src/Meridian.Ingest/"]
RUN dotnet restore "src/Meridian.Ingest/Meridian.Ingest.csproj"
COPY src/ src/
RUN dotnet publish "src/Meridian.Ingest/Meridian.Ingest.csproj" -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS final
WORKDIR /app
COPY --from=build /app/publish .
USER $APP_UID
ENTRYPOINT ["dotnet", "Meridian.Ingest.dll"]
```

Copying only `.csproj` and `Directory.Packages.props` before `src/` caches the NuGet `dotnet restore` layer across code edits (or you can build OCI images directly without a `Dockerfile` via `dotnet publish /t:PublishContainer`).
Targeting **Ubuntu Chiseled (`-noble-chiseled`)** strips the shell (`/bin/sh`), `apt` package manager, and root utilities, cuts image size by ~`100 MB`, runs as built-in non-root **`$APP_UID` (`1654`)**, and binds Kestrel to unprivileged **`ASPNETCORE_HTTP_PORTS=8080`**[^dotnet-chiseled].
When you also set `securityContext.readOnlyRootFilesystem: true` in Kubernetes, mount a small `emptyDir: {}` at **`/tmp`** so `.NET` diagnostic IPC sockets (`dotnet-counters` / `dotnet-gcdump` via ephemeral debug containers in Module 10) and temp buffers still work cleanly.

Choose your `.NET` compilation mode based on scale-out frequency versus peak steady-state throughput:

| Compilation Mode | Cold Start | Image Size | Steady-State Peak RPS | Tradeoff on AKS |
| --- | --- | --- | --- | --- |
| **Standard Tiered JIT + Dynamic PGO** | Moderate (`1-3s` warm-up) | Smallest app layer | **Highest** (CPU-specific AVX/Arm64 Dynamic PGO) | **Default for long-lived `AKS` APIs and stream workers** (`meridian-ingest-api`, `meridian-rule-engine`). |
| **`PublishReadyToRun` (`R2R`)** | Fast (pre-JIT baseline + Tier 1 PGO) | Larger (`+30-60%` native blobs) | High (Dynamic PGO still re-JITs hot paths) | Great middle ground when `HPA` scales ASP.NET Core pods frequently and first-request latency matters. |
| **Native AOT (`PublishAot=true`)** | **Instant (`< 50 ms`)**, lowest RAM | Small self-contained binary (no JIT/IL) | Slightly below Dynamic PGO on polymorphic paths | Best for scale-to-zero `KEDA` jobs or tiny CLI/controller binaries; restricts runtime reflection/dynamic DI. |

---

## 4. Container mechanics in `Meridian`

In **`Meridian`**, `meridian-ingest-api` and `meridian-remediation-worker` run `.NET 10` on `-noble-chiseled` rootless images (`UID 1654`, `readOnlyRootFilesystem: true`, `/tmp` `emptyDir`) with `DATAS` active, `requests.memory == limits.memory`, and CPU limits omitted so bursts absorb cleanly without CFS throttling.
By contrast, **`meridian-rule-engine`** holds `6 GiB` of tenant policy snapshots plus `1.5 GiB` of native memory-mapped RocksDB indexes; to prevent native index memory plus the default `75%` GC limit from exceeding `8 GiB` `memory.max`, Meridian sets `DOTNET_GCHeapHardLimitPercent="0x37"` (`55%`) and runs `meridian-rule-engine` with `Guaranteed` QoS (`4` dedicated vCPUs, `8Gi` RAM) on compute-optimized nodes.

---

## Before you move on

- **CPU is compressible (`cpu.max` CFS 100ms periods); memory is incompressible (`memory.max` `SIGKILL` `137`)**: tight CPU limits cause severe p99 tail-latency throttling on multi-threaded `.NET` services even on mostly idle nodes, whereas setting `requests.memory < limits.memory` invites surprise OOMs and node-pressure evictions.
- **`.NET 9/10` enables `DATAS` by default and caps managed heaps at `75%` of `limits.memory`**: pair `requests.memory == limits.memory` (adjusting `DOTNET_GCHeapHardLimitPercent` downward if native allocations exceed `25%`) with accurate `requests.cpu` and omitted (or wide-burst) `limits.cpu`.
- **Ship non-root Ubuntu Chiseled images (`$APP_UID` `1654`, port `8080`)** with `/tmp` mounted as `emptyDir` under `readOnlyRootFilesystem: true`, keeping Dynamic PGO JIT (or `R2R`) for long-lived services and `Native AOT` for fast-starting `KEDA` workers or controllers.

Quick self-check before moving on: a `.NET 8` image-processing worker (`Server GC` without `DATAS`, using `ImageSharp`/native `libvips` buffers) has `requests.memory: 512Mi`, `limits.memory: 2Gi`, and `limits.cpu: "250m"`, and crashes every afternoon with `Exit Code 137` while showing `600 ms` p99 spikes beforehand.
Name the **three** independent misconfigurations interacting here (CFS `25 ms` quota starvation, `75%` managed heap limit + native `libvips` buffers exceeding `2Gi`, and `requests < limits` overcommit), and state exact manifest + env fixes.
Review Sections 1 and 2 if needed, then continue to [Module 03: Pod Lifecycle, Workloads, Probes, and Graceful Shutdown](./03-pod-lifecycle-workloads-probes-and-graceful-shutdown.md).

---

### Sources

[^k8s-resources]: **Kubernetes Documentation, *Resource Management for Pods and Containers***: CPU `requests`/`limits`, `cgroups v2` `cpu.weight` and `cpu.max` CFS quota enforcement, and `memory.max` `OOMKilled` semantics ([https://kubernetes.io/docs/concepts/configuration/manage-resources-containers/](https://kubernetes.io/docs/concepts/configuration/manage-resources-containers/)).
[^k8s-qos]: **Kubernetes Documentation, *Pod Quality of Service Classes***: `Guaranteed`, `Burstable`, and `BestEffort` classification rules and kubelet node-pressure eviction ordering ([https://kubernetes.io/docs/concepts/workloads/pods/pod-qos/](https://kubernetes.io/docs/concepts/workloads/pods/pod-qos/)).
[^dotnet-datas]: **Microsoft Learn, *Dynamic Adaptation to Application Sizes (DATAS)***: Adaptive heap count and allocation budget behavior, `.NET 8` opt-in versus `.NET 9+` default enablement, and throughput/working-set tradeoffs ([https://learn.microsoft.com/dotnet/standard/garbage-collection/datas](https://learn.microsoft.com/dotnet/standard/garbage-collection/datas)).
[^dotnet-gc-config]: **Microsoft Learn, *Runtime Configuration Options for Garbage Collection***: Container `75%` default `GCHeapHardLimitPercent`, LOH compaction under hard limits, and `DOTNET_GCDynamicAdaptationMode` ([https://learn.microsoft.com/dotnet/core/runtime-config/garbage-collector](https://learn.microsoft.com/dotnet/core/runtime-config/garbage-collector)).
[^dotnet-chiseled]: **Microsoft Learn, *What's New in Containers for .NET 8+ & Default Port 8080***: Ubuntu Chiseled distroless images, built-in non-root `$APP_UID` (`1654`), and `ASPNETCORE_HTTP_PORTS=8080` ([https://learn.microsoft.com/dotnet/core/whats-new/dotnet-8/containers](https://learn.microsoft.com/dotnet/core/whats-new/dotnet-8/containers)).
