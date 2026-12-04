# 22: Observability, Distributed Tracing, and SLO Engineering

Operating a globally distributed, cell-partitioned platform across 500 million endpoints is impossible if you are flying blind.
Yet observability infrastructure is itself a high-throughput distributed system governed by the exact same storage, hashing, and queueing laws as your primary Data Plane.
In Principal postmortems, telemetry pipelines fail in three recurring ways: an innocent code change adds `device_id` or `tenant_id` to a Prometheus metric label and crashes the entire Time-Series Database (`TSDB`) via combinatorial cardinality explosion; naive `0.1%` head-based trace sampling drops the exact trace spans needed to diagnose a rare multi-service timeout; or noisy static threshold alerts wake on-call engineers five times a week for harmless 90-second blips while missing a slow error leak that exhausts the monthly SLA budget.

This module treats observability as a first-class distributed-systems design problem: **preventing the High-Cardinality Metrics Trap by separating bounded TSDB series from columnar wide events**, **propagating `W3C TraceContext` across synchronous RPCs and asynchronous Kafka/Outbox queues**, **architecting stateful Tail-Based Trace Sampling via consistent hashing**, and **replacing brittle threshold alerts with Google SRE Multi-Window Error-Budget Burn-Rate alerting**.

> **Prerequisite:** [Module 07: Write-Ahead Logs and Storage Engines](./07-write-ahead-logs-and-storage-engines.md), [Module 09: Data Partitioning and Hashing Schemes](./09-data-partitioning-and-hashing-schemes.md), [Module 10: Probabilistic Data Structures at Scale](./10-probabilistic-data-structures-at-scale.md), and [Module 20: Control Plane vs Data Plane and Cell-Based Architectures](./20-control-plane-vs-data-plane-and-cell-architectures.md).

---

## 1. Telemetry data models and the High-Cardinality Metrics Trap

Application telemetry is emitted in three complementary shapes (standardized on the wire by **OpenTelemetry [`OTel`]**)[^otel-spec][^obs-eng]:

| Signal Type | Wire & Storage Shape | Query Strength | Fatal Failure Mode if Misused |
| --- | --- | --- | --- |
| **Metrics** | Numeric counters, gauges, and histograms pre-aggregated over time intervals (`10s - 60s`) per label tuple. | **Constant-cost, sub-second alerting and dashboards** regardless of whether RPS is `100` or `10,000,000`! | **Cardinality Explosion**: adding unbounded IDs (`TenantId`, `DeviceId`, `RequestId`) to metric labels OOM-kills the TSDB. |
| **Wide Structured Events (Logs)** | Append-only JSON / Protobuf records with 30 to 100 rich key-value columns per request or state transition. | Ad-hoc high-cardinality slicing (`WHERE TenantId = 'X' AND ErrorCode = '0x8007'`) in **Columnar Stores**. | Emitting 20 unstructured `printf` lines per request instead of **1 canonical wide event** per hop multiplies I/O by $20\times$. |
| **Distributed Traces** | Directed acyclic graph (`DAG`) of timed **Spans** linked by `(TraceId, ParentSpanId)`. | Pinpointing exact cross-service latency waterfalls, fan-out amplification, and N+1 RPC loops. | Storing `100%` of raw spans at million-RPS scale without head or tail sampling bankrupts network and storage budgets. |

### Why Unbounded Metric Labels Crash Time-Series Databases

To understand why every Principal engineer strictly polices metric tags in code reviews, inspect the storage engine of a Time-Series Database (`Prometheus`, `M3DB`, `Thanos`, `VictoriaMetrics`).
A TSDB does **not** store metrics by request; it maintains an **in-memory inverted index and active chunk buffer for every unique combination of label values**[^obs-eng]:

$$
\text{Active Time Series} \le \prod_{i=1}^{k} |\text{DistinctValues}(\text{Label}_i)|
$$

Compare two instrumentation choices on an Atlas gateway handling `1.67M RPS`:
- **Bounded Operational Labels**: `http_requests_total{stamp="eu-01", route="/v1/sync", method="POST", status_class="2xx"}`.
  Even across `10 stamps * 25 routes * 4 methods * 5 status classes`, the cluster creates at most **$5{,}000$ active time series** total, consuming `< 20 MB` of TSDB RAM whether traffic is `100 RPS` or `50,000,000 RPS`!
  *(Note on Percentiles:* Never compute `p99` latencies inside individual pods and average those percentiles across 100 pods; **averaging percentiles is mathematically invalid**! Instead, emit mergeable **Histogram buckets** or **`t-digest` / `DDSketch` quantiles** from Module 10 so the query engine merges distributions accurately across the fleet.)
- **Unbounded High-Cardinality Label**: A well-meaning developer adds `tenant_id` (`50,000` tenants) and `firmware_build` (`400` builds) to that same counter.
  The series upper bound immediately explodes to $5{,}000 \times 50{,}000 \times 400 = \mathbf{100{,}000{,}000{,}000}$ potential combinations!
  Within minutes of a deployment or DDoS scan, millions of active series churn the TSDB's inverted index, causing the monitoring cluster to crash with `OutOfMemory` right when on-call engineers need dashboards most.

**The Principal Rule for High-Cardinality Observability:**
Enforce strict CI/linter caps on metric label cardinality (`< 1,000` bounded enum values per label).
Put high-cardinality attributes (`TenantId`, `DeviceId`, `UserId`, `RolloutId`, `TraceId`, `ClientIp`) into **one Canonical Wide Structured Event per request hop** and land those events in a **Columnar Analytical Store** (`Apache Parquet` + `ClickHouse` / `Azure Data Explorer` / `BigQuery`, Module 07), where dictionary encoding and block Bloom filters scan billions of rows by `DeviceId` in milliseconds with zero per-series RAM state[^obs-eng]!

---

## 2. Distributed tracing (`W3C TraceContext`) across sync and async boundaries

When a single user action traverses `API Gateway -> Rollout Service -> PostgreSQL Outbox -> Kafka -> Stamp Hydration Worker`, logs scattered across five fleets are useless unless correlated by a globally unique **Trace Context**.
Modern systems standardize propagation on the **`W3C TraceContext`** HTTP/message headers[^w3c-trace]:

```
traceparent: 00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01
             ^^ ^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^ ^^^^^^^^^^^^^^^^ ^^
             |  128-bit TraceId (Global DAG ID)  64-bit ParentId  Flags (01 = Sampled)
             Version
```

Every service hop reads the incoming `traceparent`, generates a fresh random 64-bit `SpanId` for its own unit of work, records `ParentSpanId = incomingParentId` under the **same `TraceId`**, and forwards the updated `traceparent` on outbound calls.

**Critical Nuance: Synchronous Child Spans vs Asynchronous Messaging `Span Links`**
- On a **synchronous RPC (`HTTP / gRPC`)**, the caller blocks waiting for the callee, so modeling the callee's span as a direct `ChildOf` the caller's span accurately reflects the request's critical-path latency waterfall.
- On an **asynchronous queue or stream (`Kafka`, `Service Bus`, `Batch Coalescer`)**, two things break if you naively model consumer execution as a direct `ChildOf` the producer:
  1. If a low-priority background consumer processes the message 15 minutes later, the root trace falsely reports a `15-minute` request duration, ruining latency histograms!
  2. When a batch coalescer (Module 21) reads **200 messages from 200 different producer traces** and flushes them in a single Parquet write, a single span can have only **one** `ParentSpanId`, so 199 producer traces would lose visibility into the flush!
  OpenTelemetry solves both problems with **`Span Links`**[^otel-spec]: the batch consumer starts a **new root/consumer span** (measuring only actual processing duration) and attaches an array of lightweight `SpanLink(ProducerTraceId, ProducerSpanId)` references pointing back to all 200 upstream producer spans!

---

## 3. Head-based vs tail-based sampling at million-RPS scale

At `1.67 million RPS`, if every request generates just 6 spans of `800 bytes` each, capturing 100% of traces produces **`8 GB/sec` (`~700 TB/day`)** of raw span traffic.
To keep observability COGS below `2% to 5%` of total infrastructure spend, you must sample traces; and *where* you make the sampling decision determines whether rare outages remain diagnosable[^dapper-2010][^obs-eng]:

```
1. Head-Based Sampling (Stateless Coin Flip at Ingress Gateway):
   [ Request ] -> Gateway flips Hash(TraceId) < 0.001 -> Sets flags=01 or 00 -> Fast, but DROPS 99.9% of 500 Errors!

2. Tail-Based Sampling (Two-Tier Consistent-Hash Collector Ring):
   [ App Pod 1 (Span A of Trace T9) ] \
   [ App Pod 8 (Span B of Trace T9) ] ---> Route by RendezvousHash(TraceId="T9") ---> [ Stateful Collector Node #4 ]
   [ DB Proxy  (Span C of Trace T9) ] /                                                 * Buffers T9 spans for 15s
                                                                                        * Error or Latency > 250ms? -> KEEP 100%!
                                                                                        * Healthy fast trace?       -> Keep 0.1%
```

Compare the two architectures carefully:
1. **Head-Based Sampling (`Dapper` Classic)**[^dapper-2010]: The edge gateway decides at millisecond zero whether to sample the trace (`flags = 01`) or drop it (`flags = 00`), propagating that bit downstream so you always capture *complete* traces rather than orphaned spans. Head sampling requires zero collector memory and scales infinitely, **but at a `0.1%` sample rate, if a new rollout bug causes `50` devices to fail with a rare `500 Internal Server Error`, head sampling throws away `99.9%` of those failures before knowing an error will occur downstream**!
2. **Tail-Based Sampling (Consistent-Hash Collector Tier)**[^obs-eng]: Every microservice emits 100% of spans over localhost to a lightweight daemon, which forwards each span to a **Tail-Sampling Collector Fleet** partitioned deterministically by **`Hash(TraceId)`** (using Consistent or Rendezvous Hashing from Module 09).
   - Because every span belonging to `TraceId = T9` hashes to the **exact same collector pod** regardless of which microservice emitted it, that collector assembles the complete trace in a bounded ring buffer (`e.g., 15-second TTL`).
   - Once the root span completes (or the TTL expires), the collector inspects the whole trace: **if *any* span in the trace recorded an unhandled error, a retry storm, or latency exceeding `p99`, it retains `100%` of the trace**; otherwise, it retains a small deterministic baseline sample (`0.1%`) for healthy baseline comparison!
   - *Operational Guardrail:* What if a massive downstream outage causes `100%` of requests to return `HTTP 500` simultaneously, turning "keep 100% of errors" into an `8 GB/sec` flood that crashes your trace storage? Always attach a **Token-Bucket Rate Limiter per error signature** (Module 14) on the tail sampler's export path so each distinct failure mode is capped at a safe export ceiling (for example, `500 error traces/sec`).

---

## 4. SLIs, SLOs, Error Budgets, and Multi-Window Burn-Rate Alerting

Collecting metrics and traces is pointless if your alerting rules either page humans for non-issues or sleep through customer-impacting degradation.
Principal reliability engineering anchors operations around four precise quantities[^sre-workbook]:

1. **Service Level Indicator (`SLI`)**: A ratio of *good events* to *total valid events* measured as close to the customer's experience as possible:
   $$
   \text{Availability SLI} = \frac{\text{Valid requests returning non-5xx}}{\text{Total valid requests}}, \qquad \text{Latency SLI} = \frac{\text{Valid requests completing in } < 50\text{ ms}}{\text{Total valid requests}}
   $$
   *(Notice why `HTTP 400 / 401 / 429` client errors are excluded from server availability bugs, while latency is expressed as the **fraction of requests meeting a target threshold** rather than a raw average!)*
2. **Service Level Objective (`SLO`)**: The target threshold for an SLI over a rolling compliance window (for example, `99.9%` over `30 days`).
3. **Error Budget**: The complement of the SLO ($1 - \text{SLO}$), representing the exact volume of unreliability the business has agreed to tolerate in exchange for shipping velocity. At `99.9%` over 30 days (`43,200 minutes`) and `100M` requests, your monthly Error Budget is `0.1%` (`100,000 failed requests`, or `43.2 minutes` of total outage). While Error Budget remains healthy, teams ship features aggressively; if a bad release exhausts the Error Budget, feature rollouts freeze automatically until reliability work restores stability.
4. **Service Level Agreement (`SLA`)**: The external legal contract with customers (always set *looser* than the internal SLO, such as `99.5%` SLA vs `99.9%` internal SLO, so engineering is paged and mitigates issues long before breaching contractual penalties).

### Multi-Window, Multi-Burn-Rate Alerting

Why should you delete alerts like *"Page on-call if `5xx rate > 0.1%` for 5 minutes"*?
Because a `0.1%` error rate is a **Burn Rate of $1.0\times$** against a `99.9%` SLO: at $1.0\times$ burn, it takes **30 full days** to exhaust the monthly budget, so paging an engineer at 3:00 AM for a 5-minute blip that consumed `0.01%` of the monthly budget causes pure alert fatigue!
Instead, the Google SRE standard alerts on **Error-Budget Burn Rate ($B$)**[^sre-workbook]:

$$
\text{Burn Rate } B = \frac{\text{Observed Error Ratio in Window}}{1 - \text{SLO}}
$$

- At **$B = 14.4\times$** (an error rate of `1.44%` for a `99.9%` SLO), the service burns **`2%` of its entire 30-day error budget in just `1 hour`** (exhausting 100% of the budget in `50 hours`) -> **Urgent Page (`Severity 1/2`)**!
- At **$B = 6.0\times$**, the service burns **`5%` of its 30-day budget in `6 hours`** -> **Page**!
- At **$B = 1.0\times$ to $3.0\times$**, the service burns **`10%` of its 30-day budget over `1 to 3 days`** -> **Daytime Ticket (No 3:00 AM Page)**!

**Why Every Burn-Rate Rule Pairs a Long Window with a Short Window (`1h AND 5m`):**
Suppose a severe `100%` outage lasts for **2 minutes** and immediately recovers on its own.
Over a `1-hour` rolling window, a 2-minute `100%` outage averages to a `3.33%` error rate ($B = 33.3 \ge 14.4$).
If you alerted *only* on the `1-hour` window:
1. The alert would fire cleanly at minute 2, **but it would stay stuck in `FIRING` state for the next 58 minutes** long after the outage ended (**slow reset**)!
Conversely, if you alerted *only* on a `5-minute` window, brief single-minute jitter would trigger false pages (**poor precision**).
By requiring **BOTH** the **Long Window (`1 hour`, $B_{1\text{h}} \ge 14.4$)** *and* the **Short Window (`5 minutes`, $B_{5\text{m}} \ge 14.4$, set at $\frac{1}{12}$ of the long window)** to exceed the threshold simultaneously, you only wake an engineer when **material error budget has already been burned (`1h`) AND the fire is still actively burning right now (`5m`)**[^sre-workbook]!

Let us encode both the **Tail-Based Trace Sampler** and the **Multi-Window SLO Burn-Rate Evaluator** in clean C#:

```csharp
public readonly record struct TraceSpanRecord(
    string TraceId,
    string SpanId,
    int DurationMs,
    bool IsError);

public sealed class TailBasedTraceSampler
{
    private readonly int _slowLatencyThresholdMs;
    private readonly uint _baselineSampleCeiling;

    public TailBasedTraceSampler(int slowLatencyThresholdMs, double baselineSampleProbability)
    {
        _slowLatencyThresholdMs = slowLatencyThresholdMs;
        _baselineSampleCeiling = (uint)(baselineSampleProbability * uint.MaxValue);
    }

    // Deterministically routes all spans of the same TraceId to the same collector shard.
    public static int SelectCollectorNode(string traceId, int collectorCount)
    {
        uint hash = HashTraceId(traceId);
        return (int)(hash % (uint)collectorCount);
    }

    // Evaluates a completed trace buffer: retains 100% of error or high-latency traces,
    // and samples healthy traces deterministically by TraceId hash.
    public bool ShouldRetainTrace(ReadOnlySpan<TraceSpanRecord> completedTraceSpans)
    {
        if (completedTraceSpans.IsEmpty)
        {
            return false;
        }

        foreach (TraceSpanRecord span in completedTraceSpans)
        {
            if (span.IsError || span.DurationMs >= _slowLatencyThresholdMs)
            {
                return true;
            }
        }

        uint hash = HashTraceId(completedTraceSpans[0].TraceId);
        return hash < _baselineSampleCeiling;
    }

    private static uint HashTraceId(string traceId)
    {
        uint h = 2166136261u;
        foreach (char c in traceId)
        {
            h ^= c;
            h *= 16777619u;
        }

        return h;
    }
}

public static class SloBurnRateEvaluator
{
    public static (bool ShouldPage, double LongBurnRate, double ShortBurnRate) EvaluateMultiWindowPage(
        double sloTarget,
        long longWindowErrors,
        long longWindowTotal,
        long shortWindowErrors,
        long shortWindowTotal,
        double burnRateThreshold = 14.4)
    {
        double errorBudget = 1.0 - sloTarget;
        double longErrorRatio = longWindowTotal == 0 ? 0.0 : (double)longWindowErrors / longWindowTotal;
        double shortErrorRatio = shortWindowTotal == 0 ? 0.0 : (double)shortWindowErrors / shortWindowTotal;

        double longBurn = longErrorRatio / errorBudget;
        double shortBurn = shortErrorRatio / errorBudget;

        bool shouldPage = longBurn >= burnRateThreshold && shortBurn >= burnRateThreshold;
        return (shouldPage, longBurn, shortBurn);
    }
}
```

---

## 5. Observability and SLOs in the Atlas platform

In **Atlas**, observability scales alongside the `500M`-device Data Plane without endangering cluster stability:
- **Strict Cardinality Firewall + Columnar Wide Events**: Atlas's OpenTelemetry pipeline restricts Prometheus/TSDB metrics to `<= 6` bounded dimensions (`stamp`, `service`, `endpoint`, `status_class`, `ring`), keeping total TSDB series under `50,000` per region. Every gateway and worker emits **one canonical wide structured event** per request or batch into regional columnar storage (Module 21), allowing on-call engineers and MCP incident agents (Module 23) to slice by `TenantId`, `DeviceId`, and `FirmwareVersion` in sub-second queries.
- **Tail-Sampled `W3C TraceContext` with Kafka `Span Links`**: Gateways propagate `traceparent` headers into Kafka record headers, where batch coalescing workers attach `Span Links` back to upstream batches. A Rendezvous-hashed **Tail-Sampling Collector Ring** retains `100%` of rollout error traces and `> 200 ms` tail spikes while sampling healthy device syncs at `0.05%` (guarded by a Token Bucket export cap during major incidents).
- **Multi-Window SLO Governance per Stamp**: Each regional Data Plane stamp enforces a `99.99%` Sync Availability SLO (`4.32 minutes/month` error budget), paging on-call only when both `1h` and `5m` windows exceed $14.4\times$ burn (`0.144%` error rate) or `6h` and `30m` windows exceed $6\times$ burn, and automatically halting progressive deployment rings (Module 20) whenever a canary stamp's short-window burn rate spikes.

---

## Before you move on

Observability at scale requires matching each telemetry question to the storage engine and sampling law built for its cardinality.
**Time-Series Databases (`TSDBs`)** index every unique combination of label values ($\prod |L_i|$), providing constant-time alerting on bounded dimensions (`stamp`, `route`, `status_class`) and mergeable histograms/`t-digests`, while high-cardinality dimensions (`TenantId`, `DeviceId`) belong in **Columnar Wide Structured Events**.
**`W3C TraceContext`** correlates synchronous hops via parent-child spans and asynchronous batch/queue hops via **`Span Links`**, while **Tail-Based Sampling** routes spans by **`Hash(TraceId)`** onto a stateful collector ring to retain `100%` of errors and latency outliers at a fraction of raw storage cost.
Finally, **SLO Engineering** replaces noisy static thresholds with **Multi-Window Burn-Rate Alerting** ($B = \frac{\text{ErrorRatio}}{1 - \text{SLO}}$ across paired `1h + 5m` windows), waking engineers only when real customer error budget is actively burning.

To test your mastery before moving to Module 23 (where automated AI incident agents query these exact telemetry lakes and TSGs), work through this concrete scenario: a stamp service has a 30-day Availability **SLO of `99.9%`** (so allowed error budget $1 - \text{SLO} = 0.001$, or `0.1%`).
1. At `10:00 UTC`, a bad config push causes a **`5.0%` error rate** (`50x` the `0.1%` budget!) for **6 minutes** (`10:00` to `10:06`), after which an automated rollback restores the error rate to **`0.0%`** from `10:06` onward.
2. Compute the `1-hour` burn rate $B_{1\text{h}}$ and the `5-minute` burn rate $B_{5\text{m}}$ at **`10:05 UTC`** (during the outage) versus at **`10:15 UTC`** (9 minutes *after* the rollback succeeded).
Why does the paired **`B_1h >= 14.4 AND B_5m >= 14.4`** alert fire promptly at `10:05 UTC` and **automatically resolve by `10:15 UTC`**, whereas a single-window `B_1h >= 14.4` alert would keep paging until `11:00 UTC`?
If that burn-rate math is clear, proceed to [Module 23: Production AI and Agentic Engineering Systems](./23-production-ai-and-agentic-engineering-systems.md).

---

### Sources

[^dapper-2010]: **Tier 1: Benjamin H. Sigelman, Luiz André Barroso, Mike Burrows, Pat Stephenson, Manoj Plakal, Donald Beaver, Saul Jaspan, and Chandan Shanbhag, "Dapper, a Large-Scale Distributed Systems Tracing Infrastructure" (*Google Technical Report*, 2010)**: Foundational distributed tracing architecture, span trees, low-overhead context propagation, and adaptive sampling at hyperscale.
[^w3c-trace]: **Tier 1: W3C Recommendation, *Trace Context* (November 2021)**: Normative specification of `traceparent` (`version-trace_id-parent_id-trace_flags`) and `tracestate` headers for cross-vendor distributed trace propagation ([https://www.w3.org/TR/trace-context/](https://www.w3.org/TR/trace-context/)).
[^sre-workbook]: **Tier 2: Betsy Beyer, Niall Richard Murphy, David K. Rensin, Kent Kawahara, and Stephen Thorne, *The Site Reliability Workbook* (O'Reilly, 2018), Chapter 5: "Alerting on SLOs"**: Formal derivation of SLIs, SLOs, Error Budgets, Burn Rate ($B$), and Multi-Window Multi-Burn-Rate (`1h/5m` at $14.4\times$, `6h/30m` at $6\times$) alerting precision and reset latency.
[^obs-eng]: **Tier 2: Charity Majors, Liz Fong-Jones, and George Miranda, *Observability Engineering* (O'Reilly, 2022)**: High-cardinality wide structured events vs pre-aggregated TSDB cardinality limits, columnar telemetry storage, and consistent-hash tail-based trace sampling.
[^otel-spec]: **Tier 3: CNCF OpenTelemetry Specification (*Traces, Metrics, Logs, and Span Links*)**: Unified telemetry data model, `Span Links` for asynchronous producer-consumer and batch-coalescing queues, and collector pipeline architecture ([https://opentelemetry.io/docs/specs/otel/](https://opentelemetry.io/docs/specs/otel/)).
