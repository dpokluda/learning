# 10: Azure SDK for .NET Resiliency and KQL Observability

Every Azure service we have studied in Modules 01 through 09 is accessed from C# through modern **`Azure.*` SDK libraries** built on a single shared runtime foundation: **`Azure.Core`**.
Knowing how `Azure.Core`'s HTTP pipeline manages connection lifetimes, retries, timeouts, `RequestFailedException` diagnostics, and `W3C TraceContext` spans prevents the subtle resource leaks and cascading retry storms that take C# microservices down under stress.
And when a live incident *does* strike at two in the morning, every Principal engineer on Azure lives inside **Kusto Query Language (`KQL`)** (powering Azure Monitor Log Analytics and Azure Data Explorer), where knowing how Kusto's columnar shard and term indexes execute a query is the difference between getting your root cause in `800 milliseconds` and watching your query time out after scanning 40 terabytes of JSON!
This module covers both halves of Principal day-to-day C# and operational craft on Azure: **`Azure.Core` pipeline mechanics** and **high-selectivity `KQL` triage**.

> **Prerequisite:** [Module 03: Entra ID, Managed Identities, and Zero-Secret Auth](./03-entra-id-managed-identities-and-zero-secret-auth.md) and [Module 05: VNets, Private Link, SNAT, and Front Door Networking](./05-vnets-private-link-snat-and-front-door-networking.md) (plus [`../principal-software-engineer/Module 22`](../principal-software-engineer/22-observability-distributed-tracing-and-slo-engineering.md) for general observability and SLO fundamentals).

---

## 1. Inside the `Azure.Core` HTTP pipeline: client lifetimes, thread safety, and retry budgets

All modern Track-2 Azure `.NET` SDK packages (`Azure.Storage.Blobs`, `Azure.Security.KeyVault.Keys`, `Azure.Messaging.ServiceBus`, `Azure.Messaging.EventHubs`, `Azure.ResourceManager`, plus `CosmosClient`) share three foundational design invariants[^az-sdk-thread]:

1. **SDK Clients Are Thread-Safe Singletons (and Intentionally NOT `IDisposable`!)**:
   Why does `BlobServiceClient` or `SecretClient` not implement `IDisposable`[^az-sdk-thread]?
   Because internally, all HTTP-based `Azure.Core` clients share a **single static, process-wide `SocketsHttpHandler` connection pool** so creating lightweight subclients (`containerClient.GetBlobClient(name)`) allocates zero OS sockets, while the root service client (`BlobServiceClient`, `SecretClient`, `ServiceBusClient`, `CosmosClient`) holds your configured `HttpPipeline`, retry policy, and MSAL token cache[^az-sdk-thread].
   Register root clients once as **Singletons** via `builder.Services.AddAzureClients(...)`!
2. **SDK Model DTOs Are NOT Thread-Safe**:
   While calling `secretClient.GetSecretAsync(...)` concurrently from 64 threads is 100% thread-safe, mutating an input/output **model object** (such as `secret.Properties.Tags[k] = v`) across parallel `Task.Run` threads without synchronization corrupts its internal `Dictionary`[^az-sdk-thread]! Treat returned SDK models as immutable or single-threaded.
3. **Understanding Per-Call vs Per-Retry Policies in `HttpPipeline`**:
   Every call through an `Azure.Core` client traverses a deterministic middleware pipeline:

```
Caller --> [ DistributedTracingPolicy (Outer Span) ]
              --> [ RetryPolicy (Exponential Backoff + Jitter; Honors Server Retry-After!) ]
                     --> [ Per-Try NetworkTimeout Guard ]
                            --> [ BearerTokenAuthenticationPolicy (Proactive RefreshOn Cache) ]
                                   --> [ HttpPipelineTransport (Shared SocketsHttpHandler) ]
```

Look closely at the **Per-Operation Timeout vs Per-Try `NetworkTimeout` trap** in `ClientOptions.Retry`:
- By default, `RetryOptions` attempts `MaxRetries = 3` (`4` total tries) with `Delay = 0.8s` exponential backoff, and sets `NetworkTimeout = 100 seconds` *per individual HTTP attempt*!
- If a downstream storage VIP blackholes packets during a switch failure and you do not pass a bounded per-call `CancellationToken` (`e.g., 5 seconds`) or tighten `Retry.NetworkTimeout` (`e.g., 2 seconds`), a single incoming API call can hang for **`4 * 100s + backoff > 400 seconds`** before throwing `TaskCanceledException`, starving your upstream request queue (`Little's Law`, `../principal-software-engineer/Module 02`)!
- Always configure **tight per-try `NetworkTimeout` values** on latency-sensitive Data Plane paths, pass the inbound `HttpContext.RequestAborted` (or a bounded `CancellationTokenSource`) into every `*Async(..., cancellationToken)` SDK method, and catch **`RequestFailedException`** inspecting `ex.Status` (`404`, `409`, `412`, `429`) and `ex.ErrorCode` (`"BlobNotFound"`, `"ConditionNotMet"`) rather than parsing fragile exception message strings!

*(Testing Tip matching `OPINIONS.md`:* You never need `Moq` to test code that calls Azure SDKs! Either wrap the narrow domain boundary in your own focused interface [`ISnapshotStore`] backed by a 20-line state-based `TestSnapshotStore` in unit tests, or when testing custom `Azure.Core` pipeline policies directly, inject a tiny custom `HttpPipelineTransport` subclass in `BlobClientOptions { Transport = ... }`!)*

---

## 2. High-selectivity Kusto Query Language (`KQL`) for live-site incident triage

Azure Monitor Log Analytics and Azure Data Explorer (`ADX` / Kusto) store billions of wide structured telemetry rows in **compressed, immutable columnar extents (shards)** indexed automatically by **`datetime` ingestion/event bounds** and an **inverted term index** over tokenized strings (`ASCII alphanumeric words of >= 4 characters`)[^kql-bp].

When you are paged for a severity-one incident and run a `KQL` query over 50 billion rows, following Kusto's official selectivity rules determines whether your query returns in **`0.6 seconds`** or **times out at `10 minutes`**[^kql-bp]:

| Common Slow Anti-Pattern (Scans Billions of Rows!) | Principal Fast `KQL` Idiom (Shard + Term-Index Pruned!) | Why It Is $10\times$ to $100\times$ Faster |
| --- | --- | --- |
| Filtering `Timestamp` late (after `extend` / `parse_json`) or storing Unix `long` epochs | **`MeridianRequests \| where Timestamp between (ago(30m) .. now())`** on line 1! | Prunes 99.9% of columnar extents immediately via shard `datetime` min/max metadata without opening files[^kql-bp]! |
| `where Message contains "ConditionNotMet"` or `where Status =~ "failed"` or `search "*"` | **`where Message has "ConditionNotMet"`** and case-sensitive **`where Status == "Failed"`** | `has` probes the **inverted term index** in $O(1)$ per shard without decompressing string blocks; `contains` scans substrings byte-by-byte[^kql-bp]! |
| `where DynamicProps.ErrorCode == "0x80072EE2"` directly over 500M JSON rows | **`where DynamicProps has "0x80072EE2" \| where DynamicProps.ErrorCode == "0x80072EE2"`** | Pre-filtering with `has` skips `99.99%` of extents via the term index and runs `parse_json` *only* on matching rows[^kql-bp]! |
| `LargeFactTable \| join (SmallDimTable) on TenantId` (Large table on the left!) | **`SmallDimTable \| join kind=inner hint.strategy=broadcast (LargeFactTable) on TenantId`** (or `Large \| lookup Small on TenantId`) | Kusto builds the in-memory hash table on the **left** table; putting the small (`<= 100 MB`) table first (or using `lookup`) avoids multi-GB memory spills[^kql-bp]! |
| `summarize count() by DeviceId` when `DeviceId` has `50M` distinct values | **`summarize count() by DeviceId` with `hint.shufflekey=DeviceId`** | Hash-partitions the aggregation key across cluster nodes so no single coordinator node OOMs[^kql-bp]! |

Memorize this battle-tested **Principal Incident Triage `KQL` Query** that computes per-stamp multi-window error ratios, `p50/p99` latency, and isolates the top offending error codes and tenants in a single sub-second pass:

```kusto
let lookback = 1h;
let targetStamp = "weu-stamp02";
MeridianGatewayEvents
| where Timestamp >= ago(lookback)
| where StampId == targetStamp
| summarize
    TotalRequests = count(),
    ServerErrors  = countif(HttpStatus >= 500),
    Throttled429s = countif(HttpStatus == 429),
    P50LatencyMs  = percentile(DurationMs, 50),
    P99LatencyMs  = percentile(DurationMs, 99)
    by bin(Timestamp, 1m), Route
| extend ErrorRatio = todouble(ServerErrors) / TotalRequests
| order by Timestamp desc
```

And when you need the **latest known state per workspace or device** before joining against errors (deduplicating append-only state events), reach immediately for **`summarize arg_max(Timestamp, *) by WorkspaceId`**, followed by **`join kind=leftanti`** when hunting for "silent drops" (for example, workspaces that accepted an `HTTP 202` `ProvisioningStarted` event in the last hour with **zero** matching terminal `ProvisioningCompleted` event!).

Let us implement a deterministic C# **`Azure.Core`-Style Retry + Per-Try NetworkTimeout + `Retry-After` Pipeline Simulator** to verify how bounded timeouts and server `Retry-After` headers interact cleanly:

```csharp
public readonly record struct SimulatedHttpRequest(string Method, string Path, bool IsIdempotent);

public readonly record struct SimulatedHttpResponse(int StatusCode, int? RetryAfterSeconds = null);

public interface IPipelineTransport
{
    Task<SimulatedHttpResponse> SendAsync(SimulatedHttpRequest request, CancellationToken cancellationToken);
}

public sealed class ResilientHttpPipeline
{
    private readonly IPipelineTransport _transport;
    private readonly int _maxRetries;
    private readonly TimeSpan _baseDelay;
    private readonly TimeSpan _perTryTimeout;

    public List<TimeSpan> RecordedBackoffDelays { get; } = new List<TimeSpan>();

    public ResilientHttpPipeline(
        IPipelineTransport transport,
        int maxRetries,
        TimeSpan baseDelay,
        TimeSpan perTryTimeout)
    {
        _transport = transport;
        _maxRetries = maxRetries;
        _baseDelay = baseDelay;
        _perTryTimeout = perTryTimeout;
    }

    public async Task<SimulatedHttpResponse> ExecuteAsync(
        SimulatedHttpRequest request,
        CancellationToken callerToken = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            callerToken.ThrowIfCancellationRequested();

            bool timedOutThisTry = false;
            SimulatedHttpResponse response = default;

            using CancellationTokenSource tryCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            tryCts.CancelAfter(_perTryTimeout);

            try
            {
                response = await _transport.SendAsync(request, tryCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
            {
                timedOutThisTry = true;
            }

            bool isTransientStatus = response.StatusCode is 408 or 429 or 500 or 502 or 503 or 504;
            if (!timedOutThisTry && !isTransientStatus)
            {
                return response;
            }

            // Never retry non-idempotent mutations after a network timeout (server may have already committed!)
            bool safeToRetry = request.IsIdempotent || (!timedOutThisTry && response.StatusCode is 429 or 503);
            if (!safeToRetry || attempt >= _maxRetries)
            {
                if (timedOutThisTry)
                {
                    throw new TimeoutException($"Per-try timeout ({_perTryTimeout}) exceeded after {attempt + 1} attempt(s).");
                }

                return response;
            }

            TimeSpan exponential = TimeSpan.FromMilliseconds(_baseDelay.TotalMilliseconds * (1 << attempt));
            TimeSpan serverFloor = response.RetryAfterSeconds is int sec
                ? TimeSpan.FromSeconds(sec)
                : TimeSpan.Zero;
            TimeSpan chosenDelay = serverFloor > exponential ? serverFloor : exponential;
            RecordedBackoffDelays.Add(chosenDelay);
        }
    }
}
```

---

## 3. `Azure.Core` and `KQL` in `Microsoft.Meridian`

In **`Microsoft.Meridian`**, `Program.cs` registers a single `ManagedIdentityCredential` (`WorkloadIdentityCredential` on AKS) and singleton `BlobServiceClient`, `SecretClient`, `ServiceBusClient`, and `CosmosClient` instances via `Microsoft.Extensions.Azure`, overriding Data Plane `Retry.NetworkTimeout = TimeSpan.FromSeconds(3)` so a wedged storage socket fails fast onto a healthy replica rather than hanging for `100 seconds`.
Every gateway and background worker emits one canonical OpenTelemetry structured row per operation into a regional **Azure Data Explorer (`Kusto`)** cluster (`IngestionBatching` + `Timestamp` + typed `StampId`, `TenantId`, `HttpStatus`, `DurationMs` columns), where automated `SDP` health monitors execute `1h / 5m` `KQL` burn-rate queries in `< 150 ms` to gate stamp rollouts.

---

## Before you move on

`Azure.Core` clients are **thread-safe, non-disposable singletons** sharing an internal `HttpClient` pool (whereas returned **SDK model DTOs are not thread-safe**), and production reliability requires tightening per-try **`NetworkTimeout`** (`default 100s`), propagating `CancellationToken`, honoring server **`Retry-After`** headers on `429/503`, and never retrying non-idempotent calls blindly after ambiguous socket timeouts.
In **`KQL`**, filter **`Timestamp` first** for shard pruning, prefer case-sensitive **`==` and `has`** term-index lookups (including pre-filtering `dynamic` JSON with `has` before property extraction), and place the **smaller table on the left** of `join` (or use `lookup` / `hint.shufflekey`).

Test your `KQL` and `Azure.Core` instincts on a changed scenario before moving to the Capstone: during a live incident, an engineer runs `MeridianLogs | where parse_json(RawContext).CorrelationId == "c9812a4f-991b-42d0-8812-112233445566" | where Timestamp > ago(15m)` across a 20-billion-row table and wonders why the query times out after scanning terabytes of cold shards; meanwhile, in C#, another engineer wraps `using var blobService = new BlobServiceClient(...)` inside a `foreach` loop (which doesn't even compile because `BlobServiceClient` is not `IDisposable`, so they drop `using` and instantiate `new BlobServiceClient(uri, new ManagedIdentityCredential())` 500 times per second!).
Rewrite that two-line `KQL` filter in its optimal `3-stage` shard + term-index order (`Timestamp` -> `RawContext has "c9812a4f..."` -> `parse_json`), and state what breaks inside `new BlobServiceClient(..., new ManagedIdentityCredential())` at `500 RPS` even though `HttpClient` is shared (`500 fresh MSAL token caches -> 500 IMDS/Entra token requests/sec -> HTTP 429`!).
If both fixes are second nature, proceed to [Module 11: Capstone: Designing `Microsoft.Meridian` End to End](./11-capstone-designing-meridian-on-azure.md).

---

### Sources

[^az-sdk-thread]: **Tier 2: Microsoft Learn, *Thread Safety and Client Lifetime Management for Azure SDK Objects***: Singleton thread-safe client lifetimes, non-`IDisposable` shared `HttpClient` design, and non-thread-safe SDK model objects ([https://learn.microsoft.com/dotnet/azure/sdk/thread-safety](https://learn.microsoft.com/dotnet/azure/sdk/thread-safety)).
[^kql-bp]: **Tier 2: Microsoft Learn, *Best Practices for Kusto Query Language (KQL) Queries***: Selectivity ordering (`datetime` shard pruning first, then `has`/`==` term-index operators), pre-filtering `dynamic` columns with `has` before JSON parsing, small-table-left `join` / `lookup` / `hint.strategy=broadcast` (`<= 100 MB`), and `hint.shufflekey` (`> 1M` cardinality) ([https://learn.microsoft.com/kusto/query/best-practices](https://learn.microsoft.com/kusto/query/best-practices)).
