# 20: Hash Tables, Ring Buffers, Heaps, Sorting, and Graphs

If trees (Module 19) are the masters of ordered ranges and hierarchies, **Hash Tables**, **Ring Buffers**, **Heaps**, and **Graphs** are the masters of constant-time lookup, bounded queuing, priority scheduling, and arbitrary network relationships.
Every day in production, your C# services rely on `Dictionary<TKey, TValue>`, `FrozenDictionary<TKey, TValue>`, `ConcurrentDictionary<TKey, TValue>`, `Queue<T>`, `Channel<T>`, `PriorityQueue<TElement, TPriority>`, `Span<T>.Sort()`, and dependency graphs.
Yet under adversarial or high-scale workloads, naive assumptions about these structures break down: a poorly seeded hash table degrades from $O(1)$ to $O(N)$ per insert during a hash-flooding denial-of-service attack; using a `struct` key without `IEquatable<T>` silently boxes on every lookup; sorting a 5 TB dataset in memory crashes with `OutOfMemoryException` unless you switch to external $K$-way merge sort; and a subtle circular dependency in a deployment manifest hangs the orchestrator forever unless caught by a three-color cycle detector or Kahn's topological sort.
This module examines the internal memory layouts, invariants, .NET runtime implementations, and scale trade-offs of **Hash Tables**, **Circular Ring Buffers**, **Heaps**, **Sorting**, and **Graphs**.

> **Prerequisite:** [Module 18: Capacity Planning and Asymptotic Analysis](./18-capacity-planning-and-asymptotic-analysis.md) and [Module 19: Trees, Tries, and Spatial Indexing](./19-trees-tries-and-spatial-indexing.md).

---

## 1. Hash table internals: chaining vs open addressing, Robin Hood hashing, and SipHash

A **Hash Table (Hash Map)** maps keys to values in $O(1)$ average time by applying a deterministic **Hash Function** `h(key)` to project a large key universe onto an array of $m$ bucket slots (`index = (h(key) & 0x7FFFFFFF) % m`)[^skiena-adm][^sedgewick-alg].
Because the key universe is vastly larger than $m$, two distinct keys will inevitably map to the same slot (**a hash collision**).
Every hash table implementation resolves collisions using one of two memory architectures, governed by the **Load Factor** $\alpha = \frac{n}{m}$ (the ratio of stored entries $n$ to array slots $m$):

```
1. Separate Chaining (Linked Lists / Flat Entry Array):    2. Open Addressing (Linear Probing + Tombstones):
=======================================================    =================================================
Buckets[]        Entries[] (Contiguous in .NET Dictionary)  Slots[] (All keys/values inline in one flat array!)
+-------+        +-----+-------+-------+------+             +-------+-------+-------+-------+-------+-------+
|   0   | -----> |Idx 0| Key A | Val 1 |Next=2|             |Idx 0  |Idx 1  |Idx 2  |Idx 3  |Idx 4  |Idx 5  |
+-------+        +-----+-------+-------+------+             |EMPTY  |Key A  |[TOMB] |Key B  |Key C  |EMPTY  |
|   1   | -----> |Idx 1| Key D | Val 4 |Next=-1             |       |(h=1)  |(del!) |(h=1!) |(h=3)  |       |
+-------+        +-----+-------+-------+------+             +-------+-------+-------+-------+-------+-------+
|   2   | (nil)  |Idx 2| Key B | Val 2 |Next=-1                      \____________________/
+-------+        +-----+-------+-------+------+                 Lookup(Key B): h(Key B)=1 -> probes 1, skips
                                                                Tombstone at 2, finds Key B at 3!
```

### 1. Separate Chaining (and How .NET's `Dictionary<TKey, TValue>` Avoids Pointer Chasing)

In textbook **Separate Chaining**, each bucket in the main array points to a heap-allocated singly linked list of colliding `(Key, Value)` nodes.
Textbook linked-list chaining tolerates high load factors ($\alpha > 1$), but allocating a separate heap object per dictionary entry creates massive GC overhead and L1/L2 CPU cache misses on every collision hop!

Look at how **.NET's `Dictionary<TKey, TValue>`** fixes that brilliantly in production:
Instead of allocating `LinkedListNode` objects on the heap, `.NET Dictionary` allocates **two contiguous flat arrays**: an `int[] _buckets` array (sized to a prime number) and an `Entry[] _entries` struct array!
Each `Entry` struct holds `(uint hashCode, int next, TKey key, TValue value)`, where `next` is simply an **integer array index** (`0, 1, 2...`) into `_entries[]` rather than a heap pointer, and deleted slots are threaded onto an internal `freeList` index chain.
Even better, because integer division (`hashCode % _buckets.Length`) takes ~10–20 CPU cycles on x64/ARM64, .NET precomputes a 64-bit reciprocal multiplier (`_fastModMultiplier`) whenever `_buckets` resizes, replacing hardware division with a 2-cycle **Lemire FastMod** multiplication!
That layout gives you the collision isolation of Separate Chaining with the contiguous array allocation and zero-GC-node overhead of Open Addressing.

### 2. Open Addressing: Linear Probing, Tombstones, and Robin Hood Hashing

In **Open Addressing** (used by Python's `dict`, Rust's `HashMap / SwissTable`, C++'s `absl::flat_hash_map`), **all entries are stored directly inside the single flat slot array itself**:
- **Linear Probing**: If slot `i = h(key) % m` is occupied by a different key, probe `i + 1`, `i + 2`, `i + 3` `(mod m)` sequentially until you find the key or an `EMPTY` slot. Because `i, i+1, i+2` sit inside the **exact same 64-byte L1 CPU cache line**, short linear probes are practically free on modern hardware!
- **Why Deletion in Open Addressing Requires Tombstones**: Look at the Open Addressing diagram above. Both `Key A` and `Key B` hashed to `slot 1`. `Key A` took `slot 1`, and `Key B` probed forward to `slot 3` (because `slot 2` was also occupied at the time). Now suppose we delete whatever was at `slot 2`. **If we marked `slot 2` as `EMPTY`, a subsequent `Lookup(Key B)` starting at `slot 1` would hit `EMPTY` at `slot 2` and falsely stop, claiming `Key B` does not exist!**
  Instead, deleting a key in basic Open Addressing must write a **`TOMBSTONE` (Deleted Sentinel)**: `Lookup` treats a Tombstone as occupied and keeps probing past it, whereas `Insert` can reuse the Tombstone slot for a new key! (When Tombstones accumulate and lengthen probe chains, the table rehashes to clear them.)
- **Robin Hood Hashing**: Standard linear probing suffers from primary clustering (long runs of occupied slots). **Robin Hood Hashing** tracks each entry's **Probe Sequence Length (`PSL`)**; how many slots away it sits from its ideal home bucket. When inserting a new key `X`, if `X` has probed further from its home (`PSL(X) = 4`) than the existing occupant `Y` at the current slot (`PSL(Y) = 1`), **`X` steals the slot from the "rich" key `Y` and continues inserting `Y` further down the array ("stealing from the rich and giving to the poor")**! This dramatically compresses probe-length variance so lookups remain fast even at load factors up to $\alpha = 0.85$.

### 3. Hash-Flooding DoS Attacks and Keyed SipHash

What happens if an external attacker sends an HTTP POST containing a JSON object with `50,000 keys` that have all been carefully crafted to produce the **exact same 32-bit hash code** in your deterministic non-cryptographic hash function?
Every single one of the 50,000 keys collides into the **exact same bucket**, turning 50,000 $O(1)$ insertions into $\sum_{i=1}^{50000} i \approx 1.25 \times 10^9$ string comparisons (**$O(N^2)$ time**); freezing a CPU core for 30 seconds on a single 500 KB HTTP request (**a Hash-Flooding Denial-of-Service Attack**)!
Production runtimes defend against hash flooding in two ways:
1. **Per-Process Randomized Hash Seeds / Keyed `SipHash`**: Runtimes initialize string hashing with a cryptographic random 128-bit secret key per process startup (or use **SipHash-2-4**) so an external attacker cannot precompute colliding keys offline.
2. **Collision Threshold Treeification / Re-seeding**: If any single bucket chain in .NET `Dictionary` or Java `HashMap` exceeds a collision threshold (e.g., 100 collisions in .NET or 8 in Java), the runtime dynamically switches to a randomized cryptographic hash or converts the bucket chain into a balanced $O(\log N)$ Red-Black Tree!

### 4. High-Performance .NET Dictionary Mechanics and the Prefix-Sum Subarray Invariant

When writing high-throughput C# services, keep four .NET-specific dictionary mechanics in mind:
1. **Always Implement `IEquatable<T>` (or Use `readonly record struct`) for Custom Value-Type Keys**: If you define a custom `struct MetricKey` and use it as the key in `Dictionary<MetricKey, long>` without implementing `IEquatable<MetricKey>`, `EqualityComparer<T>.Default` falls back to `ValueType.Equals(object)` and `ValueType.GetHashCode()`, **boxing the struct onto the GC heap on every single lookup and reflection-scanning its fields**! Using `public readonly record struct MetricKey(...)` synthesizes strongly typed, zero-allocation `Equals(MetricKey)` and `GetHashCode()` automatically.
2. **Zero-Allocation Span Lookups (`GetAlternateLookup<ReadOnlySpan<char>>()` in .NET 9+)**: Historically, looking up a slice of an HTTP header or UTF-16 buffer in a `Dictionary<string, TValue>` forced you to call `.Substring(...)`, allocating a temporary `string` on the heap just to check if the key existed. In .NET 9+, creating the dictionary with `StringComparer.Ordinal` lets you call `var spanLookup = dict.GetAlternateLookup<ReadOnlySpan<char>>()` and probe `spanLookup.TryGetValue(headerLine.AsSpan(start, len), out var val)` with **zero heap allocations**.
3. **`FrozenDictionary<TKey, TValue>` and `FrozenSet<T>` (.NET 8+) for Read-Heavy Snapshots**: When a lookup catalog is built once at startup or during periodic Stamp Snapshot hydration (Module 22) and read millions of times per second without mutation, convert it via `.ToFrozenDictionary()`. `FrozenDictionary` invests extra CPU time at creation to analyze the exact static key distribution (selecting specialized length buckets, ASCII case-insensitive fast paths, or perfect-hash tables) to deliver **30% to 50% faster lookups** than `Dictionary<TKey, TValue>`.
4. **`ConcurrentDictionary<TKey, TValue>` Lock-Free Reads vs `GetOrAdd` Factory Execution**: `ConcurrentDictionary` uses volatile reads on buckets so **`TryGetValue` is 100% lock-free**, while writes acquire fine-grained **striped bucket locks**. However, remember a critical .NET gotcha: in `concurrentDict.GetOrAdd(key, k => ExpensiveFactory(k))`, **`ExpensiveFactory` executes *outside* the bucket lock**! If 10 threads miss `key` simultaneously, all 10 threads will run `ExpensiveFactory` concurrently and 9 of the results will be discarded. When the factory has side effects or high cost, use `ConcurrentDictionary<TKey, Lazy<TValue>>` (with `LazyThreadSafetyMode.ExecutionAndPublication`).

Algorithmically, $O(1)$ hash-table lookups also power the **Prefix-Sum + HashMap Subarray Invariant (`O(N)` time)**:
A contiguous subarray `arr[i..j]` sums to target $K$ (or $0$) if and only if the cumulative prefix sum at index `j` minus an earlier prefix sum at `i - 1` equals $K$ ($P_j - P_{i-1} = K \iff P_{i-1} = P_j - K$).
Walking the array once while maintaining `runningSum` and a `HashSet<long> prefixSums = { 0L }` detects whether any contiguous subarray sums to $K$ in strict **$O(N)$ time** instead of $O(N^2)$ nested loops:

```csharp
public static bool HasSubarrayWithSum(ReadOnlySpan<int> arr, long targetSum = 0)
{
    HashSet<long> prefixSums = new HashSet<long> { 0L };
    long runningSum = 0;

    foreach (int x in arr)
    {
        runningSum += x;
        if (prefixSums.Contains(runningSum - targetSum))
        {
            return true; // Slice between earlier prefix (runningSum - targetSum) and here sums to targetSum!
        }

        prefixSums.Add(runningSum);
    }

    return false;
}
```

---

## 2. Circular Ring Buffers and Binary / $d$-ary Heaps

### 1. Circular Ring Buffers (`.NET Queue<T>` and `BoundedChannel<T>`)

How should you implement an in-memory FIFO queue or sliding telemetry window?
If you use a doubly linked list (`LinkedList<T>`), every `Enqueue` allocates a 40-byte `LinkedListNode<T>` object on the GC heap and scatters nodes across RAM.
Instead, .NET's **`Queue<T>`** and **`System.Threading.Channels.Channel.CreateBounded<T>`** use a **Circular Ring Buffer** backed by a single contiguous `T[]` array:

```
Circular Ring Buffer (Capacity = 8, Power of Two -> Bitwise Wrap: index & (Capacity - 1))
Index:     0       1       2       3       4       5       6       7
        +-------+-------+-------+-------+-------+-------+-------+-------+
Array:  |  D4   |  D5   | (nil) | (nil) | (nil) |  D1   |  D2   |  D3   |
        +-------+-------+-------+-------+-------+-------+-------+-------+
                          ^                       ^
                          |                       |
                        _tail (next write = 2)  _head (next read = 5), _count = 5
```

- **State**: An array `T[] _buffer` of capacity $C$, a `_head` read index, a `_tail` write index, and `_count`.
- **`Enqueue` & `Dequeue` (`O(1)` with Zero Allocations)**: Writing advances `_tail = (_tail + 1) % C` and reading advances `_head = (_head + 1) % C`. When capacity $C = 2^k$ is a **power of two**, modulo wraparound reduces to a 1-cycle bitwise AND: **`(_tail + 1) & (C - 1)`**!
- **Producer-Consumer Backpressure in .NET**: For async multi-threaded pipelines inside a process, prefer **`Channel.CreateBounded<T>(new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait })`** over `ConcurrentQueue<T>` + polling timers; `BoundedChannel<T>` wraps a lock-efficient ring buffer in `ValueTask`-based async `WaitToReadAsync` / `WriteAsync` primitives with built-in backpressure.

### 2. Binary and $d$-ary Heaps (`.NET PriorityQueue<TElement, TPriority>`)

Whenever a system needs to repeatedly schedule the **earliest-expiring timer**, process the **highest-priority request**, merge **$K$ sorted SSTable streams**, or track the **Top-$K$ heavy hitters**, it uses a **Heap (Priority Queue)**[^skiena-adm][^sedgewick-alg].

### Complete Binary Tree in a Flat Array (Zero Pointer Overhead)

A **Binary Heap** is a **Complete Binary Tree** (every level is completely filled from left to right) that satisfies the **Heap Order Property**:
- In a **Min-Heap**, every parent key is $\le$ its children's keys (so the **global minimum** is always at the root `index 0` in $O(1)$ time).
- In a **Max-Heap**, every parent key is $\ge$ its children's keys (so the **global maximum** is always at `index 0`).

Because the tree is complete with zero gaps, a Binary Heap **never allocates tree node pointers**; it packs the entire tree into a single flat array `T[] heap`:

```
Flat Array Representation of a Min-Heap:
Index:    0    1    2    3    4    5    6
        +----+----+----+----+----+----+----+
Array:  |  2 |  5 |  4 |  9 |  7 |  8 |  6 |
        +----+----+----+----+----+----+----+
For any node at 0-based index i:
  * Parent(i)     = (i - 1) / 2
  * LeftChild(i)  = 2 * i + 1
  * RightChild(i) = 2 * i + 2
```

- **`Insert(item)` (`O(log N)`)**: Append `item` at the end of the array (`index = Count`) and **`SiftUp` (Bubble Up)**: repeatedly swap it with its parent at `(i - 1) / 2` while it is smaller than its parent.
- **`ExtractMin()` (`O(log N)`)**: Save `heap[0]` to return, move the last element `heap[Count - 1]` into `heap[0]`, shrink `Count` by 1, and **`SiftDown` (Bubble Down)**: repeatedly swap it with the *smaller* of its two children (`2i + 1` and `2i + 2`) until the heap property holds.
- **Why `Heapify` (Building a Heap from an Unsorted Array) Is $O(N)$, NOT $O(N \log N)$**:
  If you insert $N$ items one by one using `SiftUp`, the half of the nodes at the bottom leaf level travel up $\log_2 N$ levels, taking $O(N \log N)$.
  Instead, **Floyd's Bottom-Up `Heapify`** starts at the **last internal parent node (`index = N/2 - 1`)** and runs `SiftDown` backward down to `index = 0`!
  Because $N/2$ nodes are leaves (requiring `0` swaps), $N/4$ nodes are at height 1 (requiring at most `1` swap), and $N/2^{h+1}$ nodes are at height $h$, the total work is bounded by the convergent series:
  $$
  \sum_{h=0}^{\lfloor \log_2 N \rfloor} \frac{N}{2^{h+1}} \cdot h \le N \sum_{h=0}^{\infty} \frac{h}{2^{h+1}} = \mathbf{O(N)}
  $$
  This same $O(N)$ bottom-up `SiftDown` loop is how you **convert a Max-Heap array into a Min-Heap array in place in $O(N)$ time**!

*(Production note: .NET's `PriorityQueue<TElement, TPriority>` uses an **Arity-4 (`4-ary`) Heap** (`children = 4i + 1 .. 4i + 4`, `parent = (i - 1) / 4`), because 4 contiguous children fit inside a single CPU cache line and reduce tree height by $2\times$ during `SiftUp`!)*

---

## 3. Sorting algorithms, partition schemes, and External $K$-Way Merge Sort

Every Principal engineer should know not just the asymptotic bounds of `SelectionSort`, `InsertionSort`, `BubbleSort`, `MergeSort`, and `QuickSort`, but **their loop invariants, why `InsertionSort` and `QuickSort` combine inside `.NET Array.Sort`, how Hoare's and Lomuto's partition schemes differ, and how to sort multi-terabyte files that do not fit in RAM**[^skiena-adm][^sedgewick-alg]:

| Algorithm | Time: Best / Avg / Worst | Extra Space | Stable? | When to use it in production |
| --- | --- | --- | --- | --- |
| **Selection Sort** | $O(N^2)$ / $O(N^2)$ / $O(N^2)$ | $O(1)$ | No | Almost never for general sorting, though it performs **at most $N - 1$ swaps ($O(N)$ writes)** when memory writes are orders of magnitude costlier than reads. |
| **Bubble Sort** | $O(N)$ / $O(N^2)$ / $O(N^2)$ | $O(1)$ | Yes | Pedagogical baseline; with an early-exit `swapped` flag it verifies an already-sorted array in one $O(N)$ pass, but is strictly dominated by Insertion Sort. |
| **Insertion Sort** | $O(N)$ / $O(N^2)$ / $O(N^2)$ | $O(1)$ | Yes | **Tiny arrays ($N \le 16\text{--}32$)** and **nearly sorted streams** (used as the base-case leaf finisher inside `.NET Array.Sort` and `TimSort`!). |
| **QuickSort / IntroSort** | $O(N \log N)$ / $O(N \log N)$ / $O(N^2)^*$ | $O(\log N)$ stack | No | **Fastest general-purpose in-memory sort** for value types due to L1 cache locality. (*.NET `Array.Sort` uses **IntroSort**: starts with QuickSort, switches to **HeapSort** if recursion depth exceeds $2 \log_2 N$ to guarantee $O(N \log N)$ worst-case, and finishes small partitions with **Insertion Sort**!) |
| **MergeSort** | $O(N \log N)$ across all cases | $O(N)$ buffer | **Yes** | When **stability** (preserving relative order of equal keys) is required (e.g., `Enumerable.OrderBy` / TimSort) or when merging linked lists / external sequential streams. |
| **Counting / Radix Sort** | $O(N \cdot (k / d))$ linear | $O(N + 2^d)$ | Yes | Fixed-width integers (`uint64`, IP addresses, timestamps) when $N$ is large and beating the $\Omega(N \log N)$ comparison bound matters. |

### 1. Selection Sort, Bubble Sort, Insertion Sort, Merge Sort, and QuickSort in C#

Let us compare the loop invariants and C# implementations of the five classic in-memory sorting algorithms (`SelectionSort`, `BubbleSort`, `InsertionSort`, `MergeSort`, and `QuickSort`):

- **Selection Sort ($O(N^2)$ comparisons, at most $N - 1$ swaps)**: In pass `i`, scan the unsorted suffix `a[i..N-1]` to find the index `min` of the smallest element, then swap `a[i]` and `a[min]` once. While always $O(N^2)$ in comparisons, it performs the minimum possible number of array writes ($O(N)$ swaps).
- **Bubble Sort ($O(N^2)$ worst/average, $O(N)$ on already-sorted input)**: Repeatedly sweeps adjacent pairs, bubbling the smallest remaining element to index `i`. Adding a boolean `swapped` flag lets Bubble Sort terminate in a single $O(N)$ pass if the input is already sorted.
- **Insertion Sort ($O(N)$ best-case, $O(N + I)$ inversions)**: Maintains a sorted prefix `a[0..i-1]`, takes `v = a[i]`, and shifts larger elements one slot right (`a[j] = a[j - 1]`) until `v` drops into place. Because it has tiny constant overhead and zero allocations, `.NET`'s `Array.Sort` and `Span<T>.Sort()` (which implement **IntroSort**) automatically switch to Insertion Sort for all small sub-partitions ($N \le 16$).
- **Merge Sort ($\Theta(N \log N)$ worst-case, Stable)**: Splits the array in half recursively and merges the two sorted halves using a single pre-allocated auxiliary `temp[]` array (`temp[i] <= temp[j]` preserves stability—the exact guarantee needed by LINQ's `Enumerable.OrderBy`).
- **QuickSort ($O(N \log N)$ average, in-place cache-friendly)**: Selects a pivot (using the middle or **Median-of-Three** on `left, mid, right` so already-sorted inputs do not degrade to $O(N^2)$), partitions elements `< pivot` to the left and `> pivot` to the right via **Hoare's two-pointer scheme**, and recurses on both sides.

```csharp
public static class CoreSorts
{
    public static void SelectionSort(Span<int> a)
    {
        for (int i = 0; i < a.Length - 1; i++)
        {
            int min = i;
            for (int j = i + 1; j < a.Length; j++)
            {
                if (a[j] < a[min])
                {
                    min = j;
                }
            }

            (a[i], a[min]) = (a[min], a[i]);
        }
    }

    public static void BubbleSort(Span<int> a)
    {
        for (int i = 0; i < a.Length - 1; i++)
        {
            bool swapped = false;
            for (int j = a.Length - 1; j > i; j--)
            {
                if (a[j] < a[j - 1])
                {
                    (a[j - 1], a[j]) = (a[j], a[j - 1]);
                    swapped = true;
                }
            }

            if (!swapped)
            {
                break;
            }
        }
    }

    public static void InsertionSort(Span<int> a)
    {
        for (int i = 1; i < a.Length; i++)
        {
            int v = a[i];
            int j = i;
            while (j > 0 && v < a[j - 1])
            {
                a[j] = a[j - 1];
                j--;
            }

            a[j] = v;
        }
    }

    public static void MergeSort(Span<int> a)
    {
        if (a.Length <= 1)
        {
            return;
        }

        int[] temp = new int[a.Length];
        MergeSortRecursive(a, temp, 0, a.Length - 1);
    }

    private static void MergeSortRecursive(Span<int> a, int[] temp, int left, int right)
    {
        if (left >= right)
        {
            return;
        }

        int mid = left + ((right - left) / 2);
        MergeSortRecursive(a, temp, left, mid);
        MergeSortRecursive(a, temp, mid + 1, right);
        if (a[mid] <= a[mid + 1])
        {
            return; // Already ordered across boundary
        }

        for (int k = left; k <= right; k++)
        {
            temp[k] = a[k];
        }

        int i = left, j = mid + 1;
        for (int k = left; k <= right; k++)
        {
            if (i > mid) a[k] = temp[j++];
            else if (j > right) a[k] = temp[i++];
            else if (temp[i] <= temp[j]) a[k] = temp[i++]; // '<=' guarantees stability
            else a[k] = temp[j++];
        }
    }

    public static void QuickSort(Span<int> a, int left, int right)
    {
        if (left >= right)
        {
            return;
        }

        int pivot = a[left + ((right - left) / 2)];
        int i = left, j = right;
        while (i <= j)
        {
            while (a[i] < pivot) i++;
            while (a[j] > pivot) j--;
            if (i <= j)
            {
                (a[i], a[j]) = (a[j], a[i]);
                i++;
                j--;
            }
        }

        if (left < j) QuickSort(a, left, j);
        if (i < right) QuickSort(a, i, right);
    }
}
```

### 2. External $K$-Way Merge Sort (Sorting 10 TB with 4 GB of RAM)

Suppose you need to sort a **10 TB log file** on disk using a worker with only **4 GB of RAM** (or compact 10 SSTables in an LSM-Tree, Module 06).
You use **External $K$-Way Merge Sort**:
1. **Run Generation Phase**: Read `4 GB` chunks of the 10 TB file into RAM one at a time, sort each 4 GB chunk in memory using `IntroSort`, and flush it out to disk as a sorted temporary file (**a Sorted Run**), producing $K = \frac{10\text{ TB}}{4\text{ GB}} = 2{,}500$ sorted run files on disk.
2. **$K$-Way Heap Merge Phase**: Open a buffered sequential file stream reader (say `1 MB` buffer each, using `2.5 GB` of RAM total) on the head of all $K = 2{,}500$ sorted run files, and insert the first record from each stream into a **Min-Heap of size $K = 2{,}500$**:
   - Repeatedly `ExtractMin()` from the Min-Heap (in $\log_2(2500) \approx 12$ comparisons!), append that globally smallest record to the final sorted output file stream, and advance the file stream that owned that record to push its next record into the Min-Heap!

---

## 4. Graphs: representations, traversals, topological sort, and shortest paths

A **Graph** $G = (V, E)$ models entities (**Vertices** $V$) and their pairwise relationships (**Edges** $E$)[^skiena-adm].
In memory, you represent a graph in one of two ways:
- **Adjacency List (`List<Edge>[]` or `Dictionary<Vertex, List<Edge>>`)**: Takes **$O(V + E)$ space** and iterates over a vertex's actual neighbors in $O(\text{degree}(u))$ time. Because almost all real-world graphs (road networks, microservice call graphs, package dependency DAGs, social graphs) are **sparse** ($E \ll V^2$), **Adjacency Lists are the default choice 99% of the time**.
- **Adjacency Matrix (`bool[V, V]` or `Weight[V, V]`)**: Takes **$O(V^2)$ space** regardless of how few edges exist. Useful only for small, dense graphs ($V \le 2{,}000$) where $O(1)$ edge-existence matrix multiplication is needed.

### Graph Traversals, Path Counting, Cycle Detection, and Topological Sort

Every Principal engineer must be able to write and reason about the core graph traversal and ordering algorithms:

1. **Breadth-First Search (`BFS`, $O(V + E)$)**: Uses a FIFO `Queue<int>` and a `visited[]` array (or `distance[]` array initialized to `-1`) to explore vertices strictly in layers of edge distance from the source, wrapped in an outer loop over `0..V-1` if the graph is disconnected. **BFS guarantees finding the shortest path (minimum number of hops) in any unweighted graph.**
2. **Depth-First Search (`DFS`, $O(V + E)$)**: Uses recursion or an explicit LIFO `Stack<int>` to plunge to the end of a branch before backtracking. Used to enumerate **Connected Components** (incrementing a component counter each time the outer loop over `0..V-1` launches a traversal from an unvisited vertex) and test **Bipartiteness via 2-Coloring** (alternating `Color 0` and `Color 1` across neighbors; if any edge connects two vertices of the same color, the graph contains an odd-length cycle and is *not* bipartite!).
3. **Directed Cycle Detection (3-Color DFS State)**: In a **Directed Graph**, simply seeing an already-`visited` node during DFS does *not* mean there is a cycle (two diamond paths `A -> B -> D` and `A -> C -> D` both visit `D` without any cycle!). To detect a directed cycle, each vertex maintains **3 states**:
   - `0 = Unvisited (White)`
   - `1 = Visiting / Currently on Recursion Stack (Gray)`
   - `2 = Completely Explored (Black)`
   **A directed graph contains a cycle if and only if DFS encounters an edge pointing to a vertex currently in state `1 (Visiting / On Stack)` (a back-edge)!**
4. **Topological Sort and Task Scheduling (`DAG`, $O(V + E)$)**: Given $N$ tasks labeled `0 .. N-1` with prerequisite pairs `(U, V)` where directed edge $U \rightarrow V$ means *"$U$ must complete before $V$ can be scheduled,"* a **Topological Ordering** is a linear sequence of all vertices where every prerequisite appears before its dependents.
   While you can compute a topological sort on an acyclic graph by running DFS and pushing each vertex onto a stack **only after all of its descendants have finished (`post-order reversal`)**, **Kahn's In-Degree Algorithm** is far superior in production because it is iterative (never overflows the call stack on deep DAGs), naturally exposes **parallel execution waves/stages**, and **solves Task Scheduling feasibility (`TopologicalOrder.Count == N`) by detecting cycles automatically**:
   ```text
   KAHN'S TOPOLOGICAL SORT (Iterative Queue + Task Scheduling Cycle Detection):
   1. Compute InDegree[v] (number of incoming prerequisite edges) for every vertex v in V.
   2. Enqueue all vertices with InDegree[v] == 0 into Queue Q (these have zero unmet prerequisites!).
   3. While Q is not empty:
        Dequeue u from Q and append u to TopologicalOrder.
        For each neighbor v of u (edge u -> v):
          Decrement InDegree[v] by 1.
          If InDegree[v] == 0: Enqueue v into Q.
   4. If TopologicalOrder.Count < V.Count:
        Task scheduling is IMPOSSIBLE! (The remaining vertices with InDegree > 0 contain a cycle!)
   ```

### Shortest Paths (`Dijkstra`, `A*`, `Bellman-Ford`) and Union-Find (`Disjoint Set`)

When edges carry numerical weights (such as network link latency in ms, routing cost, or distance):
- **Dijkstra's Algorithm ($O((V + E) \log V)$)**: Finds the shortest path from a source vertex to all other vertices when **all edge weights are non-negative ($w(u, v) \ge 0$)**. Maintains a `dist[]` array (initialized to $\infty$, `dist[src] = 0`) and a **Min-Heap (`PriorityQueue<int, long>` in .NET)**. Repeatedly extracts the vertex $u$ with the smallest tentative distance; because `.NET`'s `PriorityQueue<TElement, TPriority>` intentionally omits an $O(\log V)$ `DecreaseKey` method (which would require maintaining an extra element-to-heap-index dictionary on every swap), you simply `Enqueue(v, candidateDist)` whenever a shorter path is found and **lazily skip stale heap entries** on dequeue with a single guard (`if (d > dist[u]) continue;`).
- **A\* Search**: Guides Dijkstra toward a specific target vertex $t$ by ordering the Min-Heap by $f(u) = g(u) + h(u)$, where $g(u) = \text{dist}[u]$ is the exact cost from the start and $h(u)$ is an **admissible heuristic** (such as straight-line Euclidean/Haversine distance to $t$ that never overestimates the true remaining cost).
- **Bellman-Ford ($O(V \cdot E)$)**: Relaxes all $E$ edges $V - 1$ times; required only when edges can have **negative weights** (such as currency arbitrage or negative cost credits) and detects negative-weight cycles on the $V$-th pass.
- **Union-Find (Disjoint Set) and Minimum Spanning Trees (`Kruskal's`)**: To track dynamic connected components across $N$ nodes (or build a Minimum Spanning Tree by sorting edges by weight in **Kruskal's Algorithm** and adding edges that connect disjoint components), **Union-Find** maintains an array `parent[i]` and `rank[i]`. Combining **Path Compression** (`parent[x] = Find(parent[x])`) with **Union by Rank** executes every `Find(x)` and `Union(x, y)` in $O(\alpha(N))$; inverse Ackermann time, which is literally $\le 4$ array lookups for any $N$ in the observable universe[^sedgewick-alg]!

---

## 5. Hash tables, heaps, and graphs in the Atlas platform

In **Atlas**, these data structures power three critical control-plane engines:
- **Kahn's Topological Sort for Multi-Package Firmware DAGs**: Modern edge devices do not install a single monolithic binary; an update consists of a DAG of 15 interdependent packages (`Bootloader v2 -> KernelPatch v5 -> ContainerRuntime v3 -> MLModel v9`). Before publishing a rollout, Atlas runs **Kahn's Algorithm** to verify the package graph is acyclic and emits the exact parallel installation waves to the device agent.
- **4-ary Min-Heap Timer Wheel for Rollout Timeout Scheduling**: Each Rollout Coordinator tracks tens of thousands of in-flight device installation timeouts in a Min-Heap ordered by `ExpirationTimestampTicks`, waking up only when the root timer expires.
- **External $K$-Way Merge Sort in Telemetry Compaction**: When compacting daily SSTable segments on storage nodes, Atlas streams sorted runs through a Min-Heap merger, merging 50 GB of telemetry records using less than 64 MB of working RAM.

---

## Before you move on

**Hash Tables** achieve $O(1)$ average lookup via **Separate Chaining** (contiguous `buckets[] + entries[]` with FastMod in .NET `Dictionary`, `FrozenDictionary` for static catalogs, and `GetAlternateLookup<ReadOnlySpan<char>>()` for zero-allocation span probes) or **Open Addressing** (Linear Probing with **Tombstones** and **Robin Hood** PSL balancing), protected against $O(N^2)$ hash-flooding DoS attacks by **randomized SipHash seeds**.
**Circular Ring Buffers** (`.NET Queue<T>` and `BoundedChannel<T>`) provide $O(1)$ zero-allocation FIFO queues, while **Binary and $d$-ary Heaps** (`.NET PriorityQueue<TElement, TPriority>`) pack a complete tree into a flat array, supporting $O(\log N)$ `SiftUp`/`SiftDown`, $O(N)$ bottom-up **Floyd's `Heapify`**, and $O(N \log K)$ Top-$K$ streaming.
For sorting, **Selection Sort**, **Bubble Sort**, and **Insertion Sort** illustrate quadratic vs nearly-sorted invariants, **IntroSort** (`QuickSort + HeapSort + InsertionSort` in `Span<T>.Sort()`) dominates in-memory sorting, and **External $K$-Way Merge Sort** sorts multi-terabyte datasets in bounded RAM.
On **Graphs**, **BFS** finds unweighted shortest paths, **3-color DFS** and **Kahn's In-Degree Queue** detect directed cycles and compute **Topological Sorts**, **Dijkstra / A\*** find non-negative weighted shortest paths, and **Union-Find** tracks dynamic connectivity in $O(\alpha(N))$ time.

To test your understanding before moving to Module 21, analyze this changed case: suppose an engineer writes a directed cycle detector using standard DFS with a **single boolean `bool[] visited` array** (marking `visited[u] = true` when entering `u`, and returning `hasCycle = true` whenever an outgoing edge from `u` points to any neighbor `v` where `visited[v] == true`).
Construct a 3-node Directed Acyclic Graph (`DAG`) where that algorithm **falsely reports a cycle**, and explain why distinguishing **`Visiting (On Current Recursion Stack)`** from **`Visited (Already Completed Backtracking)`** is mandatory for directed graphs.
If you cannot sketch that 3-node diamond/triangle DAG (`A -> B`, `A -> C`, `B -> C`) in ten seconds, review **Section 4** before continuing.

---

### Sources

[^skiena-adm]: **Tier 2: Steven S. Skiena, *The Algorithm Design Manual* (Springer, 3rd ed., 2020), Chapters 3, 4, 7, & 8**: Hash tables, heaps, mergesort/quicksort/external sorting, BFS/DFS, topological sort, Dijkstra's algorithm, and minimum spanning trees.
[^sedgewick-alg]: **Tier 2: Robert Sedgewick and Kevin Wayne, *Algorithms* (Addison-Wesley, 4th ed., 2011), Chapters 2, 3, & 4**: Separate chaining vs linear probing, Floyd's linear-time heap construction proof, Introsort, DAG cycle detection, Kahn's algorithm, and Union-Find with path compression.
