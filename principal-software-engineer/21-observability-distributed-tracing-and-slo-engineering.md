# 21: Observability, Distributed Tracing, and SLO Engineering

In Principal system-design interviews and production reviews, observability questions rarely ask you to name an OpenTelemetry API.
Instead, interviewers probe four concrete failure modes that repeatedly break monitoring and alerting at scale:
1. **High-Cardinality Metrics Explosions**: Why does adding a `tenant_id` or `user_id` tag to a metric crash a Time-Series Database (`TSDB`), and where should high-cardinality fields live instead?
2. **Invalid Percentile Aggregation**: Why is averaging `p99` latencies across 50 pods mathematically wrong, and what data structure fixes it?
3. **Distributed Tracing & Sampling**: How does trace context cross synchronous RPCs and asynchronous message queues, and why does naive head sampling miss the exact rare outages you need to debug?
4. **Alert Fatigue vs Missed Outages**: What is the difference between an `SLI`, `SLO`, `Error Budget`, and `SLA`, and why do multi-window burn-rate alerts replace static threshold alerts?

This module covers those four operational foundations cleanly.
For Azure-specific telemetry and `KQL` triage (`Azure Monitor`, `Application Insights`, `Azure Data Explorer`), pair this chapter with [`../azure-essentials/Module 08`](../azure-essentials/08-deployment-stamps-safe-rollouts-and-observability.md).

> **Prerequisite:** [Module 07: Write-Ahead Logs and Storage Engines](./07-write-ahead-logs-and-storage-engines.md), [Module 09: Data Partitioning and Hashing Schemes](./09-data-partitioning-and-hashing-schemes.md), [Module 10: Probabilistic Data Structures at Scale](./10-probabilistic-data-structures-at-scale.md), and [Module 20: Control Plane vs Data Plane and Cell-Based Architectures](./20-control-plane-vs-data-plane-and-cell-architectures.md).

---

## 1. Metrics, wide events, and the High-Cardinality Trap

OpenTelemetry (`OTel`) standardizes telemetry around three complementary signal shapes, each backed by a different storage engine[^otel-spec][^obs-eng]:

| Signal Type | Storage Shape | What It Answers Best | Primary Misuse Failure Mode |
| --- | --- | --- | --- |
| **Metrics** | Pre-aggregated counters, gauges, and histograms over fixed intervals (`10s - 60s`) per label set. | Fast, constant-cost fleet dashboards and SLO burn-rate alerts at any QPS. | **Cardinality Explosion**: putting unbounded IDs (`TenantId`, `UserId`, `RequestId`) into metric labels OOM-kills the TSDB. |
| **Wide Structured Events (Logs)** | One rich JSON/Protobuf record per request hop (`30 - 80` key-value columns) in a columnar store. | High-cardinality ad-hoc debugging (`WHERE TenantId = 'X' AND Status = 500`). | Emitting 20 unstructured `printf` text lines per request instead of **1 canonical wide event** multiplies log volume by $20\times$. |
| **Distributed Traces** | Directed acyclic graph (`DAG`) of timed **Spans** linked by `(TraceId, ParentSpanId)`. | Visualizing cross-service critical paths, fan-out waterfalls, and N+1 RPC loops. | Capturing `100%` of raw spans at million-RPS scale without sampling exhausts network and storage budgets. |

### 1. Why Unbounded Metric Labels Crash Time-Series Databases

A Time-Series Database (`Prometheus`, `M3DB`, `VictoriaMetrics`, `Thanos`) does **not** index individual requests.
Instead, it allocates an **in-memory inverted index entry and active chunk buffer for every unique combination of label values**[^obs-eng]:

$$
\text{Active Time Series} \le \prod_{i=1}^{k} |\text{DistinctValues}(\text{Label}_i)|
$$

- **Safe Bounded Labels**: `http_requests_total{cell="eu-01", route="/v1/orders", method="POST", status_class="5xx"}` has at most `20 * 30 * 4 * 5 = 12,000` time series total, consuming a few megabytes of RAM whether traffic is `100 RPS` or `5,000,000 RPS`.
- **Fatal Unbounded Labels**: Adding `tenant_id` (`50,000` tenants) and `endpoint_ip` or `build_sha` multiplies the series space into **hundreds of millions of active series**, churning the TSDB index until the monitoring cluster crashes with `OutOfMemory` right during an incident.

**Rule of thumb**: Enforce strict cardinality caps on metric tags (bounded enums only).
Put high-cardinality identifiers (`TenantId`, `UserId`, `OrderId`, `TraceId`, `ClientIp`) into **one Canonical Wide Structured Event per request hop** stored in a **Columnar Store** (`Parquet` + `ClickHouse` / `Azure Data Explorer` / `BigQuery`, Module 07), where dictionary compression and block min/max indexes scan billions of rows in sub-second queries with zero per-series RAM overhead[^obs-eng].

### 2. Why Averaging Percentiles Across Pods Is Mathematically Invalid

A classic interview trap asks: *"Each of your 50 API pods reports its local `p99` latency once per minute, and your dashboard averages those 50 numbers. What is wrong?"*
Percentiles are **non-additive order statistics**: if 49 idle pods serve `1` fast request each (`p99 = 5 ms`) while 1 overloaded pod serves `10,000` slow requests (`p99 = 900 ms`), the true fleet `p99` is ~`900 ms`, yet the average of the 50 pod `p99`s reports ~`23 ms` and hides the outage completely.

Instead, pods must emit **mergeable distribution sketches**: either fixed/exponential **Histogram buckets** (`le="10ms"`, `le="50ms"`, ...) or logarithmic relative-error sketches like **`DDSketch` / `t-digest`**, which sum/merge across arbitrary pod subsets before computing the fleet-wide `p99`.

---

## 2. Distributed tracing (`W3C TraceContext`) and Head vs Tail Sampling

### Propagating Context Across Sync RPCs and Async Queues

To correlate work across services without vendor lock-in, services propagate the **`W3C TraceContext`** header[^w3c-trace]:

```
traceparent: 00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01
             ^^ ^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^^ ^^^^^^^^^^^^^^^^ ^^
             v0  128-bit TraceId (Global Graph)   64-bit ParentId  Flags (01 = Sampled)
```

Every downstream service keeps the incoming `TraceId`, generates a new 64-bit `SpanId` for its own work, sets `ParentSpanId` to the caller's span, and forwards the updated header.

One distinction matters whenever queues or streams (`Kafka`, `Service Bus`, `SQS`) sit in the path[^otel-spec]:
- **Synchronous RPC (`HTTP / gRPC`)**: Model the callee as a direct **`ChildOf`** span because the caller waits on the callee's critical path.
- **Asynchronous Queue or Batch Consumer**: Modeling a delayed background consumer as a direct `ChildOf` inflates the parent trace duration to include minutes of queue wait time, and breaks completely when one batch worker processes `100` messages from `100` different producer traces (since a span has only one `ParentSpanId`). Instead, start a fresh consumer root span and attach **`Span Links`** pointing back to the upstream producer `(TraceId, SpanId)` contexts.

### Head-Based vs Tail-Based Sampling

At `1,000,000 RPS`, storing `100%` of multi-hop spans generates hundreds of terabytes per day.
Where you make the sampling decision determines whether rare failures remain visible[^dapper-2010][^obs-eng]:

```
1. Head-Based Sampling (Stateless Coin Flip at Ingress):
   [ Request ] -> Edge flips Hash(TraceId) < 0.1% -> Fast & stateless, but DROPS 99.9% of rare 500 errors!

2. Tail-Based Sampling (Stateful Collector Tier Routed by TraceId):
   [ Pod A (Span 1 of Trace T9) ] \
   [ Pod B (Span 2 of Trace T9) ] ---> Route by Hash(TraceId="T9") ---> [ Collector Shard #4 ]
   [ DB    (Span 3 of Trace T9) ] /                                      * Buffers T9 spans briefly (e.g. 10-15s)
                                                                         * Any error or p99 spike? -> KEEP 100%
                                                                         * Healthy fast trace?     -> Keep 0.1%
```

- **Head-Based Sampling (`Dapper` style)**[^dapper-2010]: The ingress gateway sets the `Sampled` flag at millisecond zero with probability $p$ (say `0.1%`), and every downstream hop honors that bit. It requires zero collector state and always captures whole traces, **but because the decision happens before request execution, `99.9%` of rare downstream `500` errors or tail latency spikes are discarded**.
- **Tail-Based Sampling**[^obs-eng]: Services emit spans to a collector tier partitioned deterministically by **`ConsistentHash(TraceId)`** (Module 09) so every span of `Trace T9` lands on the **same collector node**. After buffering for a short completion window (`10 - 15s`), the collector inspects the complete trace: it keeps **`100%` of traces containing an error or slow span**, plus a small baseline (`0.1%`) of healthy traces for comparison.
  *(Operational guardrail:* Attach a **Token Bucket rate limiter** on the collector's error-export path so a total downstream outage returning `100%` `500`s cannot flood trace storage.)

---

## 3. SLIs, SLOs, Error Budgets, and Multi-Window Burn-Rate Alerting

Keep the four reliability terms distinct when framing operational goals[^sre-workbook]:
1. **Service Level Indicator (`SLI`)**: The measured ratio of *good events* to *total valid events* as experienced by the caller:
   $$
   \text{Availability SLI} = \frac{\text{Valid requests returning non-5xx}}{\text{Total valid requests}}, \qquad \text{Latency SLI} = \frac{\text{Valid requests completing in } < 100\text{ ms}}{\text{Total valid requests}}
   $$
   *(Exclude client-side `400 / 401 / 429` responses from server availability bugs, and express latency SLIs as the fraction of requests meeting a target rather than a raw mean.)*
2. **Service Level Objective (`SLO`)**: The internal reliability target for an SLI over a rolling window (for example, `99.9%` over `30 days`).
3. **Error Budget**: The allowed unreliability ($1 - \text{SLO}$). At `99.9%` over 30 days (`43,200 minutes`), the monthly error budget is `0.1%` (`43.2 minutes` of full outage, or `100,000` failed calls out of `100M`). Error budgets turn "ship fast vs be stable" arguments into an objective rule: ship aggressively while budget remains; prioritize reliability fixes and halt risky rollouts when budget is exhausted.
4. **Service Level Agreement (`SLA`)**: The external customer contract carrying financial credits/penalties, set **looser** than the internal SLO (for example, `99.5%` SLA behind a `99.9%` internal SLO) so on-call mitigates problems well before breaching customer commitments.

### Why Multi-Window Burn-Rate Alerts Beat Static Thresholds

Paging an engineer whenever `5xx rate > 0.1% for 5 minutes` against a `99.9%` SLO causes constant false alarms: a `0.1%` error rate is a **`1.0x` burn rate** that takes **30 full days** to exhaust the monthly budget, so a 5-minute blip consumes only `0.01%` of the budget.

Google SRE alerts instead on **Error-Budget Burn Rate ($B$)**[^sre-workbook]:

$$
B = \frac{\text{Observed Error Ratio}}{1 - \text{SLO}}
$$

- **$B \ge 14.4\times$** (`1.44%` error rate against a `99.9%` SLO) burns **`2%` of the 30-day budget in 1 hour** (100% exhaustion in ~50 hours) -> **Urgent Page**.
- **$B \ge 6.0\times$** burns **`5%` of the 30-day budget in 6 hours** -> **Page**.
- **$B \in [1\times, 3\times]$** -> **Ticket during business hours (do not wake humans at 3 AM)**.

**Why pair a Long Window with a Short Window (`1h AND 5m`)?**
- Alerting on a **`1-hour` window alone** suffers from **slow reset**: if a 3-minute `100%` outage recovers at `10:03`, the 1-hour rolling average (`5%` error rate, $B = 50\times$) stays above `14.4x` and keeps firing for the next **57 minutes** after the system is already healthy.
- Alerting on a **`5-minute` window alone** suffers from **noisy false positives** on brief spikes that barely dent the monthly budget.
- Requiring **both `B_1h >= 14.4` AND `B_5m >= 14.4`** (short window $\approx \frac{1}{12}$ of long window) pages only when **significant budget has been burned (`1h`) AND errors are still actively burning right now (`5m`)**, clearing within minutes of recovery[^sre-workbook].

---

## Before you move on

Make sure you can answer these four questions crisply:
- **Metrics vs Wide Events**: Why must metric labels stay strictly bounded ($\prod |L_i|$ TSDB series RAM), while high-cardinality fields (`TenantId`, `UserId`, `RequestId`) go into canonical wide structured events in columnar storage?
- **Percentiles**: Why does averaging per-pod `p99`s lie under skewed load, and why do histograms / `DDSketch` fix it?
- **Tracing**: When do you use `Span Links` instead of `ChildOf`, and how does consistent-hash **Tail-Based Sampling** keep `100%` of errors without storing `100%` of traffic?
- **SLOs**: How do `SLI`, `SLO`, `Error Budget`, and `SLA` relate, and why does burn-rate alerting require a paired `1h + 5m` window?

Self-check: a service has a 30-day `99.9%` availability SLO (`0.1%` budget). A bad deployment causes a `5.0%` error rate (`50x` burn) from `10:00` to `10:06`, then rolls back cleanly to `0.0%` errors from `10:06` onward.
Compute $B_{1\text{h}}$ and $B_{5\text{m}}$ at `10:05` versus `10:15` (assuming uniform RPS), and verify why `B_1h >= 14.4 AND B_5m >= 14.4` pages at `10:05` and resolves by `10:15`.

---

### Sources

[^dapper-2010]: **Tier 1: Benjamin H. Sigelman et al., "Dapper, a Large-Scale Distributed Systems Tracing Infrastructure" (*Google Technical Report*, 2010)**: Span trees, low-overhead context propagation, and sampling trade-offs at scale.
[^w3c-trace]: **Tier 1: W3C Recommendation, *Trace Context* (November 2021)**: Specification of `traceparent` and `tracestate` headers ([https://www.w3.org/TR/trace-context/](https://www.w3.org/TR/trace-context/)).
[^sre-workbook]: **Tier 2: Betsy Beyer et al., *The Site Reliability Workbook* (O'Reilly, 2018), Chapter 5: "Alerting on SLOs"**: Derivation of SLIs, SLOs, Error Budgets, Burn Rate ($B$), and Multi-Window Multi-Burn-Rate (`1h/5m` at $14.4\times$, `6h/30m` at $6\times$) alerting.
[^obs-eng]: **Tier 2: Charity Majors, Liz Fong-Jones, and George Miranda, *Observability Engineering* (O'Reilly, 2022)**: High-cardinality wide structured events vs TSDB cardinality ceilings, columnar telemetry stores, and consistent-hash tail-based trace sampling.
[^otel-spec]: **Tier 3: CNCF OpenTelemetry Specification (*Traces, Metrics, Logs, and Span Links*)**: Unified telemetry signals, histograms, and `Span Links` for asynchronous messaging ([https://opentelemetry.io/docs/specs/otel/](https://opentelemetry.io/docs/specs/otel/)).
