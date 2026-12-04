# 10: Probabilistic Data Structures at Scale

Exactness is expensive.
If a service needs to check whether a 64-byte string key exists in a set of 1 billion keys, storing those 1 billion keys in an exact `HashSet<string>` requires over 64 GB of RAM (plus object header and bucket pointer overhead).
If you need to track the request frequency of every unique IPv6 address or URL across a stream of 10 billion events per hour to detect heavy hitters, an exact `Dictionary<string, long>` will exhaust server memory in minutes.
And if you need to count the number of unique devices (`COUNT(DISTINCT DeviceId)`) that connected across 50 regions today, shipping raw sets of hundreds of millions of IDs across the network to intersect them is prohibitively slow.
Likewise, if a service records 1 billion request latency measurements per day across 1,000 servers, storing and sorting every raw observation just to compute global `p95` and `p99` tail latencies is far too expensive.

At Principal scale, the first question to ask when confronted with a massive state problem is: **"Do we actually need 100% mathematical exactness, or can we trade a tiny, provably bounded error rate (`< 1%`) for a $50\times$ to $1000\times$ reduction in memory?"**
When the answer is the latter, we reach for **probabilistic data structures (sketches)**.
This module covers the four essential probabilistic structures in systems engineering, which form a clean progression across four distinct questions:
- **Bloom Filter $\to$ membership**: *"Have I probably seen $X$ before?"* (compresses set membership into bits)
- **Count-Min Sketch $\to$ frequency**: *"Approximately how many times have I seen $X$?"* (compresses per-key counts into rows of counters)
- **HyperLogLog $\to$ cardinality**: *"Approximately how many distinct values have I seen?"* (compresses distinct-count evidence into leading-zero registers)
- **`t-digest` $\to$ distribution**: *"How are observed values distributed, and what are `p50`, `p95`, and `p99`?"* (compresses the shape of a numeric distribution into weighted centroids)

> **Prerequisite:** [Module 07: Write-Ahead Logs and Storage Engines](./07-write-ahead-logs-and-storage-engines.md) (specifically SSTable read paths) and [Module 09: Data Partitioning and Hashing Schemes](./09-data-partitioning-and-hashing-schemes.md).

---

## 1. Bloom filters: zero false negatives in under 10 bits per key

Suppose an LSM-Tree tablet server (Module 07) holds 20 immutable SSTable files on disk, and a client queries a key `K` that happens to exist only in the oldest SSTable (or does not exist in the database at all).
Without an in-memory filter, the storage engine would have to binary-search the index and perform a disk read on all 20 SSTables just to discover that 19 of them do not contain `K`[^bigtable-2006].
We want a tiny in-memory structure per SSTable that answers the question *"Could key `K` possibly be in this file?"* with two asymmetric guarantees:
1. **Zero False Negatives (`FN = 0%`)**: If the filter says *"No, `K` is not in the set,"* then `K` is **100% guaranteed not to be in the set**, and we can safely skip the disk read!
2. **Bounded False Positives (`FP = p`, e.g., `1%`)**: If the filter says *"Maybe, `K` might be in the set,"* there is a small probability $p$ that `K` is not actually there and we perform one wasted disk read, which the SSTable block index immediately resolves cleanly.

Invented by Burton Howard Bloom in 1970, a **Bloom Filter** provides that exact asymmetric contract[^bloom-1970]:

```
Bloom Filter: m = 16 bits (initialized to 0), k = 3 hash functions (h1, h2, h3)

Insert("Atlas"):   h1 -> 2,   h2 -> 7,   h3 -> 13
Insert("Quorum"):  h1 -> 5,   h2 -> 7,   h3 -> 11

Bit Index:   0   1   2   3   4   5   6   7   8   9  10  11  12  13  14  15
           +---+---+---+---+---+---+---+---+---+---+---+---+---+---+---+---+
Bit Array: | 0 | 0 | 1 | 0 | 0 | 1 | 0 | 1 | 0 | 0 | 0 | 1 | 0 | 1 | 0 | 0 |
           +---+---+---+---+---+---+---+---+---+---+---+---+---+---+---+---+
                     ^           ^       ^               ^       ^
                     |           |       |               |       |
  Query("Raft"):     |           |       |               |       |
    h1("Raft") -> 2 (1)          |       |               |       |
    h2("Raft") -> 9 -------------+-------+---> Bit 9 is 0! DEFINITELY NOT IN SET!

  Query("Paxos"):
    h1("Paxos") -> 2 (1), h2("Paxos") -> 5 (1), h3("Paxos") -> 11 (1)
    All 3 bits are 1 (set by "Atlas" and "Quorum") -> FALSE POSITIVE ("Maybe in set")
```

### Mechanics and Sizing Intuition

A standard Bloom filter consists of **one shared bit array** of $m$ bits, all initialized to `0`, and $k$ hash functions $h_1, h_2, \dots, h_k$, each mapping an input key to a bit position in $\{0, 1, \dots, m - 1\}$:
- **To `Add(item)`**: Compute the $k$ bit positions $h_1(\text{item}), \dots, h_k(\text{item})$ in that bit array and set all $k$ bits to `1`.
- **To `MightContain(item)`**: Compute the same $k$ bit positions. If **any** of the $k$ bits is `0`, return `false` (*definitely absent*). If **all** $k$ bits are `1`, return `true` (*possibly present*, because those bits might have been set by a combination of other keys).

In practice, instead of running $k$ separate hash functions on every lookup, implementations compute **two** hashes $g_1(x)$ and $g_2(x)$ and generate all $k$ bit positions via $h_i(x) = (g_1(x) + i \cdot g_2(x)) \bmod m$ (**double hashing**[^kirsch-mitzenmacher-2006]).

How do you size a Bloom filter for $n$ expected items and a target false-positive rate $p$?
As you insert more items, more bits flip to `1`; if too many bits are `1`, false positives climb.
False positives are minimized when exactly **half of the bit array is `1` and half is `0`**, which gives two compact sizing formulas[^bloom-1970]:

$$
\frac{m}{n} = -\frac{\ln p}{(\ln 2)^2} \approx -1.44 \log_2(p) \text{ bits per key}, \qquad k = \frac{m}{n} \ln 2 \approx 0.693 \cdot \frac{m}{n} \text{ hashes}
$$

For system design interviews, memorize one rule of thumb:
- **1% false-positive rate (`p = 0.01`)**: requires **~10 bits per key** ($9.6$) and **$k = 7$ hash functions**.
- For **1 billion keys**, an exact 64-byte string set takes `> 64 GB`; a 1% Bloom filter takes $10^9 \times 10\text{ bits} = \mathbf{1.25\text{ GB}}$ **of RAM**, regardless of whether each key is 8 bytes or 8 kilobytes!
- **0.1% false-positive rate (`p = 0.001`)**: add ~4.8 more bits per key (**~14.4 bits/key**, $k = 10$).

### Why Standard Bloom Filters Cannot Delete

Why can you not delete an item `"Atlas"` from a standard Bloom filter by setting its $k$ bits back to `0`?
Look back at the diagram above: bit `7` was set to `1` by *both* `"Atlas"` and `"Quorum"`.
If you clear bit `7` to `0` when deleting `"Atlas"`, a subsequent lookup for `"Quorum"` will see `0` at bit `7` and falsely report that `"Quorum"` is not in the set, **creating a false negative and breaking the core guarantee of the filter!**
- In LSM-Trees (BigTable, RocksDB, Cassandra), this is a non-issue because **SSTables are immutable**: you never delete from an SSTable's Bloom filter; when compaction writes a new merged SSTable, it builds a brand-new Bloom filter from scratch.
- If a mutable in-memory filter must support deletes, use a **Counting Bloom Filter** (replacing each 1-bit slot with a small 4-bit counter that increments on `Add` and decrements on `Remove`, costing $4\times$ memory).

---

## 2. Count-Min Sketch: streaming frequencies in fixed memory

A Bloom filter answers a boolean membership question: *"Have I probably seen `x` before?"* using a bit array (`0` or `1`).
What if you need to answer a frequency question over an unbounded stream of billions of events: *"Approximately how many times has item `x` appeared in the stream (`EstimateCount(x)`), and which items are the heavy hitters exceeding 1% of total traffic?"*

Introduced by Graham Cormode and S. Muthukrishnan in 2005, the **Count-Min Sketch (CMS)** replaces single bits with integer counters and organizes them into a **2D matrix of depth $d$ rows and width $w$ columns**, initialized to all zeros[^cms-2005]:

```
Count-Min Sketch: depth d = 3 hash functions (h1, h2, h3), width w = 8 counters per row

Stream events applied: Increment("URL_A") x 50, Increment("URL_B") x 10, Increment("URL_C") x 5

         Col 0   Col 1   Col 2   Col 3   Col 4   Col 5   Col 6   Col 7
       +-------+-------+-------+-------+-------+-------+-------+-------+
Row h1 |   0   |   0   |  50   |   0   |  15   |   0   |   0   |   0   |  <- h1("URL_B")=4 collided with "URL_C"! (10+5=15)
       +-------+-------+-------+-------+-------+-------+-------+-------+
Row h2 |   0   |  10   |   0   |   0   |   0   |  55   |   0   |   0   |  <- h2("URL_B")=1 (no collision: 10)
       +-------+-------+-------+-------+-------+-------+-------+-------+
Row h3 |  60   |   0   |   0   |   5   |   0   |   0   |   0   |   0   |  <- h3("URL_B")=0 collided with "URL_A"! (10+50=60)
       +-------+-------+-------+-------+-------+-------+-------+-------+

EstimateCount("URL_B") = min( Row1[4]=15, Row2[1]=10, Row3[0]=60 ) = 10!
```

### Operations and Error Bounds

Each row $r \in \{0, \dots, d - 1\}$ has its own independent hash function $h_r : \text{Key} \to \{0, \dots, w - 1\}$:
- **To `Increment(item, count = 1)`**: For each row $r$ from `0` to $d - 1$, compute column $c = h_r(\text{item})$ and add `count` to `table[r, c]`.
- **To `EstimateFrequency(item)`**: For each row $r$ from `0` to $d - 1$, read `table[r, h_r(item)]` and return the **minimum** across all $d$ rows:
  $$
  \hat{f}(\text{item}) = \min_{0 \le r < d} \text{table}\bigl[r, h_r(\text{item})\bigr]
  $$

Why do we take the **minimum** across all $d$ rows?
Because every increment is positive, hash collisions with other keys in row $r$ can only **increase** `table[r, h_r(item)]` above the true frequency $f(\text{item})$; a counter can **never** be smaller than $f(\text{item})$.
Therefore, every row is an upper bound ($\ge f(\text{item})$), and the **smallest** of those $d$ rows is the tightest, least-collided estimate (**zero underestimation**)!

How do width $w$ and depth $d$ control accuracy?
- **Width $w$ (columns)** spreads keys across more buckets in each row, reducing the size of collision overcounts ($w = \lceil e / \varepsilon \rceil$ bounds overestimation to $\le \varepsilon N$ of total stream volume $N$).
- **Depth $d$ (rows)** adds independent hash functions, exponentially reducing the chance that an item collides with a heavy hitter in *every* row ($d = \lceil \ln(1 / \delta) \rceil$).
- In practice, a matrix of just **`w ≈ 2,700` columns $\times$ `d = 7` rows takes `~150 KB` of fixed memory** (`< 0.1%` error at `99.9%` confidence), whether the stream has 1 million or 100 billion events!

Two properties make Count-Min Sketch a staple in distributed systems interviews:
- **Distributed merging**: Two sketches with identical `(d, w)` and hash seeds from different servers merge simply by **adding their matrices element-wise** (`merged[r, c] = nodeA[r, c] + nodeB[r, c]`).
- **Tracking Top-$K$ Heavy Hitters**: Pair a Count-Min Sketch with a small **Min-Heap of size $K$** (Module 25). Whenever `Increment(item)` returns an estimated count greater than the smallest item at the root of the Min-Heap, update or insert `item` in the Min-Heap.

---

## 3. HyperLogLog and streaming quantiles

Rounding out the probabilistic toolkit are two structures that compress **cardinality** (`HyperLogLog`) and **numeric distributions** (`t-digest`).

### HyperLogLog (HLL) for Cardinality Estimation (`COUNT(DISTINCT)`)

Suppose you want to know how many *distinct* devices connected to Atlas today, where the same device might send 500 heartbeats.
A Bloom filter tests whether a specific device was seen (`membership`), and a Count-Min Sketch counts how many heartbeats a specific device sent (`frequency`), but neither tells you the total number of *unique* devices without storing every key.
Built natively into Redis (`PFADD / PFCOUNT`), BigQuery, and PostgreSQL, **HyperLogLog** estimates the distinct cardinality of billions of items using **1.5 KB to 12 KB of memory**[^hll-2007].

The core intuition is coin flipping on uniform binary hashes:
If you hash every incoming item $X$ to a uniform 64-bit integer, half of all unique hashes start with `1...`, a quarter start with `01...`, an eighth start with `001...`, and only $1 \text{ in } 2^Y$ unique hashes start with $Y$ leading zeros.
Therefore, if the longest run of leading zeros you have seen is $Y = 20$, you have likely seen on the order of $2^{20} \approx 1\text{ million}$ distinct items.

However, relying on **one single global maximum $Y$** is far too noisy: a single lucky hash on your third item could start with 20 zeros and make the estimate jump to 1 million immediately.
HyperLogLog fixes this by keeping an array of $m = 2^b$ registers (for example, $b = 10$ gives $m = 2^{10} = 1{,}024$ registers; $b = 14$ gives $16{,}384$ registers in **12 KB of RAM**):

1. **One incoming item updates only ONE register (do NOT slice one hash into $m$ pieces).**
   Each item's hash is split into two parts:
   - The **first $b$ bits** select **one register index** $j \in [0, m - 1]$.
   - The **remaining bits** are scanned to count the leading-zero run $\rho$, and only register $j$ is updated with the largest run it has seen: `M[j] = max(M[j], rho)`.
2. **Estimating `COUNT(DISTINCT)` combines ALL registers (do NOT take the max across registers).**
   Taking `max(M[j])` across all registers would collapse us right back to one noisy outlier.
   Instead, each register tracks the longest leading-zero run for its $1/m$ slice of the stream, and HyperLogLog statistically combines **all $m$ registers** (using a harmonic mean that dampens outliers) to achieve `< 1%` error in 12 KB.
   To merge two HLL sketches from different servers, simply take the element-wise maximum of each register (`merged[j] = max(nodeA[j], nodeB[j])`).

```
HyperLogLog: b = 10 bits -> m = 2^10 = 1,024 registers (M[0] .. M[1023])

Incoming item X1:
  hash(X1) =  0110101011 | 000011010110...
              \________/   \_____________/
               first 10b    remaining bits:
               j = 427      leading-zero run rho = 5

  Update ONLY register 427:  M[427] = max(M[427], 5)

Subsequent items each route to one register:
  X2 -> j = 93,  rho = 8  ==>  M[93]  = max(old, 8)
  X3 -> j = 427, rho = 3  ==>  M[427] = max(5, 3) = 5 (unchanged)

Registers:  M[0]=6 | M[1]=4 | ... | M[93]=8 | ... | M[427]=5 | ... | M[1023]=5
                                        |
                                        v
Query COUNT(DISTINCT): statistically combine ALL 1,024 registers (harmonic mean, NOT max!)
```

### Streaming Quantiles (`t-digest`) for Distribution Estimation

Why can we not monitor service latency using simple averages?
If 99 requests take `10 ms` and 1 request takes `5,000 ms`, the average is `~60 ms`, hiding the fact that `p99` is `5 seconds`.
To measure user experience, we need **quantiles (percentiles)** such as `p50`, `p95`, and `p99` (the value below which $50\%$, $95\%$, or $99\%$ of observations fall).
Storing and sorting billions of raw latencies per day is too expensive, and **averaging the `p99` values of 50 servers is mathematically invalid**.

Instead, each server maintains a **`t-digest`**[^tdigest-2019]: a compact (`2 KB - 10 KB`) streaming sketch that summarizes a numeric distribution and merges cleanly across servers.

#### 1. What a `t-digest` stores: `(mean, count)` centroids, not fixed buckets

Unlike a fixed-bucket histogram (`0-10 ms`, `10-20 ms`), a `t-digest` stores a sorted array of adaptive clusters called **centroids**:

$$
C_i = (\text{mean}_i,\, \text{count}_i)
$$

- **The `mean` is a moving average, not a fixed center**: Every time a new latency $x$ is merged into $C_i$, its `mean` is recalculated as a weighted average ($\frac{\text{mean}_i \times \text{count}_i + x}{\text{count}_i + 1}$) and its `count` increments by `1`.
- **No `[min, max]` range or width is stored**: Once ten measurements (`27..34 ms`) are merged into `(mean = 30 ms, count = 10)`, the digest no longer knows the original individual values or their min/max width.

#### 2. Unequal compression: large centroids in the middle, tiny centroids at the tails

A `t-digest` does not compress the distribution evenly:
- Around the middle (`p50`), where distinguishing `20.1 ms` from `20.2 ms` does not matter, a single centroid is allowed to hold a **large percentage** of total observations $N$ (hundreds or thousands of measurements).
- Near the tails (`p99`, `p99.9`), where distinguishing `200 ms` from `700 ms` is critical, the maximum allowed count per centroid shrinks toward **1 observation** so tail latency stays sharp.

```
t-digest unequal centroid sizing across the distribution:

  p0 (Min)                            p50 (Median)                        p99.9+ (Max)
  |-----------------------------------------|-----------------------------------------|
   [tiny] [small]    [   LARGE   ]   [  VERY LARGE  ]   [   LARGE   ]    [small] [tiny]
   count: 1..5       count: 100s      count: 1,000s      count: 100s     count: 1..5
  (high precision)                 (aggressive compression)             (high precision)
```

#### 3. How `Add(x)` works and why memory stays bounded

When a new latency $x$ arrives, `t-digest` looks at the closest centroid $C_i = (\text{mean}_i, \text{count}_i)$ in the sorted array:
- **If $C_i$ is below the size limit for its position in the distribution**, $x$ is merged into $C_i$ (updating its weighted average `mean` and incrementing `count`).
- **If $C_i$ is already full**, `t-digest` inserts a new centroid `(mean = x, count = 1)` right next to $C_i$ in the sorted array.
  - *What if $x$ equals $C_i.\text{mean}$ (e.g., `20.3 ms` arrives when `(20.3 ms, 10)` is already full)?* Because centroids live in a **sorted array** rather than a hash table keyed by `mean`, two adjacent centroids can have the exact same mean: `(20.3 ms, 10)` followed by `(20.3 ms, 1)`.
  - *Why doesn't creating new centroids exceed `100%` or make memory grow forever?* The percentage limit at a position (say `10%` of total count $N$ near the middle) is only a **ceiling** for one centroid, and it is evaluated dynamically against the current total $N$:
    1. When total $N = 100$ and a full centroid `(20.3 ms, count = 10)` (`10%`) cannot absorb the 101st item, inserting `(20.5 ms, count = 1)` brings total $N$ to `101`. The old centroid's share drops to `10/101` (`9.9%`), the new centroid is `1/101` (`1%`), and all counts still sum to `100%`.
    2. Once more items arrive and total $N$ reaches `150`, a `10%` ceiling allows **15 items** per middle centroid. Now those two adjacent centroids (`10` and `1`) have combined count `11 <= 15`, so they **merge back together** into a single centroid (`count = 11`), keeping the array bounded at roughly `100-200` centroids (`2-10 KB`).

#### 4. How `t-digest` answers quantile (`p75`, `p99`) and CDF ($P(\text{latency} \le X)$) queries

Suppose $N = 1{,}000$ latency measurements are summarized in six sorted centroids:

| Centroid | $\text{mean}_i$ | $\text{count}_i$ | Cumulative count ($\sum_{j=1}^{i} \text{count}_j$) |
| --- | ---: | ---: | ---: |
| `C1` | `10 ms` | `100` | `100` |
| `C2` | `20 ms` | `200` | `300` |
| `C3` | `30 ms` | `300` | `600` |
| `C4` | `40 ms` | `200` | `800` |
| `C5` | `60 ms` | `150` | `950` |
| `C6` | `150 ms` | `50` | `1,000` |

- **To find a quantile like `p75` ($q = 0.75$)**: Compute the target rank $0.75 \times 1{,}000 = 750$, walk the centroids until the cumulative count crosses `750` (between `C3` at `30 ms` and `C4` at `40 ms`), and **interpolate between those two neighboring centroid means** (`p75 ≈ 37 ms`).
- **To find $P(\text{latency} \le X)$ (the CDF)**: Sum the counts of centroids at or below $X$ and divide by total count $N$:
  $$
  P(\text{latency} \le 30\text{ ms}) \approx \frac{100 + 200 + 300}{1{,}000} = 0.60 \text{ (or } \approx 0.80 \text{ if including up to the boundary)}
  $$
- **To merge across servers**: Combine the servers' centroid arrays in sorted order and merge adjacent centroids that fit within the percentage limit for the combined total $N$.

### Mental Model Cheat Sheet and Comparison

When choosing or reviewing a probabilistic structure, anchor on the single word that describes **what it compresses** and **how it queries**:

| Probabilistic structure | Core meaning | What it stores | How it queries | Error type | Typical memory footprint | Mergeable across nodes? |
| --- | --- | --- | --- | --- | --- | --- |
| **Bloom Filter** | **Membership** | 1 bit array of $m$ bits set at $k$ hash positions | Are **all $k$ bits** equal to `1`? (`0` $\to$ definitely absent) | False positives (`p`), **zero false negatives** | ~1.2 bytes (9.6 bits) per element for `p = 1%` | Yes (bitwise `OR` if same `m, k, seeds`) |
| **Count-Min Sketch** | **Frequency** | $d$ rows $\times w$ columns of integer counters ($1$ hash per row) | $\min_{r} \text{table}[r, h_r(x)]$ across all $d$ rows | **Overestimation only** ($\le \varepsilon N$ w.p. $1-\delta$), zero underestimation | Fixed `100 KB - 1 MB` independent of key count | Yes (element-wise matrix addition `+`) |
| **HyperLogLog (HLL)** | **Cardinality** | $m = 2^b$ registers; 1 item updates 1 register with max leading-zero run $\rho$ | Bias-corrected **harmonic mean** across all $m$ registers (not `max`!) | Symmetric relative error ($\approx 1.04 / \sqrt{m}$) | Fixed `1.5 KB - 12 KB` for billions of items | Yes (element-wise register `max`) |
| **`t-digest`** | **Distribution** | Ordered adaptive centroids $C_i = (\text{mean}_i, \text{count}_i)$, tiny at tails | Accumulate counts to target rank $q N$ and **interpolate between centroid means** | High precision at tails (`q -> 0` or `1`), coarser near median | Fixed `2 KB - 10 KB` per metric stream | Yes (centroid merge) |

---

## 4. Probabilistic structures in the Atlas platform

In **Atlas**, all four sketches protect the hot path from memory exhaustion and unnecessary I/O:
- **Bloom Filters for SSTables and Cache Penetration Shielding**: Every immutable telemetry SSTable on disk has a 10-bit-per-key Bloom filter (`~1%` FP rate) pinned in RAM. In addition, the public Device Provisioning API maintains a regional Bloom filter of all valid registered `DeviceSerialNumber` values in memory at the API Gateway. When a misconfigured or malicious device floods the gateway with requests for non-existent serial numbers (a **cache penetration attack**, Module 13), the gateway's Bloom filter rejects 99% of non-existent IDs in 50 nanoseconds without touching Redis or PostgreSQL.
- **Count-Min Sketch + Min-Heap for Hot-Tenant Detection**: Every regional ingestion router feeds incoming `(TenantId, DeviceId)` keys into a rotating 1-minute Count-Min Sketch ($d = 5, w = 4096$). Whenever a key's estimated rate crosses the single-shard safe threshold, it is promoted into the **Hot-Key Registry**, triggering automatic key salting (Module 09) and per-tenant rate throttling (Module 14).
- **HyperLogLog for Real-Time Fleet Rollout Dashboards**: To display "Unique Devices Updated in the Last Hour" across 10,000 tenant rollouts without executing `SELECT COUNT(DISTINCT DeviceId)` over billions of rows, stream processors update one 12 KB HyperLogLog register array per rollout and merge them across regions in milliseconds.
- **`t-digest` for Hierarchical Tail-Latency Aggregation**: Each gateway and storage node aggregates per-minute request latencies into a compact `t-digest` (`~4 KB`). Regional and global observability pipelines merge those centroid sketches (`server -> rack -> region -> global`) to compute accurate fleet-wide `p50`, `p95`, `p99`, and `p99.9` latencies without shipping billions of raw latency events or committing the statistical error of averaging percentiles across nodes.

---

## Before you move on

When exact state requires gigabytes of RAM or cross-cluster data shuffling, probabilistic data structures trade a small, bounded error for massive memory savings:
- **Bloom Filter (`membership`)**: 1 bit array of $m$ bits and $k$ hashes (~10 bits/key and $k = 7$ for `1%` FP); any `0` means *definitely absent* (**zero false negatives**), all `1`s means *probably present* (false positives).
- **Count-Min Sketch (`frequency`)**: $d \times w$ counter matrix (`~150 KB` fixed memory); increments 1 counter per row and returns the **minimum** across all $d$ rows (**zero underestimation**, overestimation only).
- **HyperLogLog (`cardinality`)**: uses the first $b$ hash bits to select **one** of $m = 2^b$ registers, records the max leading-zero run $\rho$ of the remaining bits in that register, and combines **all $m$ registers** (harmonic mean, not `max`) to estimate `COUNT(DISTINCT)` in 12 KB.
- **`t-digest` (`distribution`)**: compresses numeric streams into sorted `(mean, count)` centroids (moving average, large near `p50`, tiny near `p99`), walking cumulative counts to $q N$ and interpolating between neighboring centroid means.

Before moving to Part III (Cloud Architecture, Networking, Caching, and Resiliency), test your understanding on this changed case: suppose an engineer suggests using a standard Bloom filter as a **deduplication filter** in an Atlas billing pipeline ("Before charging a customer for an event ID, check `if (bloomFilter.MightContain(eventId))`; if `true`, skip billing as a duplicate; if `false`, bill the customer and add `eventId` to the Bloom filter").
Why is using a Bloom filter in *that* direction a serious bug that will silently under-bill customers on 1% of valid unique events, whereas using a Bloom filter to check *"Should we query the exact deduplication database table to see if `eventId` was already billed?"* is 100% safe and saves 99% of database lookups?
If you cannot explain how the asymmetry between **False Positives** and **False Negatives** flips the correctness of those two designs, revisit **Section 1** before continuing.

---

### Sources

[^bigtable-2006]: **Tier 1: Fay Chang et al., "Bigtable: A Distributed Storage System for Structured Data" (*ACM OSDI*, 2006, pp. 205–218)**: Use of in-memory Bloom filters on Tablet Servers to avoid disk seeks on SSTables for non-existent rows or columns.
[^bloom-1970]: **Tier 1: Burton H. Bloom, "Space/Time Trade-offs in Hash Coding with Allowable Errors" (*Communications of the ACM*, Vol. 13, No. 7, 1970, pp. 422–426)**: Original paper introducing the Bloom filter and deriving its space and false-positive equations.
[^kirsch-mitzenmacher-2006]: **Tier 1: Adam Kirsch and Michael Mitzenmacher, "Less Hashing, Same Performance: Building a Better Bloom Filter" (*ESA*, 2006, pp. 456–467)**: Proof that two hash functions $g_1(x) + i \cdot g_2(x) \bmod m$ suffice to simulate $k$ hash functions without increasing asymptotic false-positive probability.
[^cms-2005]: **Tier 1: Graham Cormode and S. Muthukrishnan, "An Improved Data Stream Summary: The Count-Min Sketch and Its Applications" (*Journal of Algorithms*, Vol. 55, No. 1, 2005, pp. 58–75)**: Formal definition of Count-Min Sketch, `(epsilon, delta)` error bound proofs, and heavy-hitter algorithms.
[^hll-2007]: **Tier 1: Philippe Flajolet, Éric Fusy, Olivier Gandouet, and Frédéric Meunier, "HyperLogLog: The Analysis of a Near-Optimal Cardinality Estimation Algorithm" (*AofA*, 2007, pp. 127–146)**: Harmonic-mean register cardinality estimator with $1.04/\sqrt{m}$ relative error.
[^tdigest-2019]: **Tier 1: Ted Dunning and Otmar Ertl, "Computing Extremely Accurate Quantiles Using t-Digests" (arXiv:1902.04023 / *Software Impacts*, 2019)**: Adaptive `(mean, weight)` centroid clustering with non-linear scale functions for accurate tail quantile estimation and distributed mergeability.
