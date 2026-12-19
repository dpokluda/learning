namespace PrincipalEngineerDrills;

[TestClass]
public sealed class Chapter20
{
    [TestMethod]
    public void Cell_local_state_cache_hydrates_snapshot_and_reconciles_overlapping_change_stream_deltas_monotonically()
    {
        ConfigSnapshot baseline = new ConfigSnapshot(
            SnapshotVersion: 500,
            Entries:
            [
                new ConfigEntry("route-1", Version: 490, Value: "cell-a"),
                new ConfigEntry("route-2", Version: 500, Value: "cell-b")
            ]);

        ConfigDeltaEvent[] deltas =
        [
            new ConfigDeltaEvent(SequenceVersion: 498, DeltaOperation.Upsert, "route-1", "stale-before-snapshot"),
            new ConfigDeltaEvent(SequenceVersion: 502, DeltaOperation.Upsert, "route-3", "cell-c"),
            new ConfigDeltaEvent(SequenceVersion: 501, DeltaOperation.Delete, "route-2", null),
            new ConfigDeltaEvent(SequenceVersion: 501, DeltaOperation.Delete, "route-3", null) // Older than 502!
        ];

        CellLocalStateCache cellCache = new CellLocalStateCache();
        cellCache.HydrateAndApplyDeltas(baseline, deltas);

        Assert.AreEqual(502L, cellCache.CurrentVersion);
        Assert.IsTrue(cellCache.TryGet("route-1", out ConfigEntry? r1) && r1 is not null && r1.Value == "cell-a");
        Assert.IsFalse(cellCache.TryGet("route-2", out _));
        Assert.IsTrue(cellCache.TryGet("route-3", out ConfigEntry? r3) && r3 is not null && r3.Version == 502);
    }

    [TestMethod]
    public void Shuffle_sharding_allocates_distinct_endpoints_and_reduces_full_overlap_combinatorially()
    {
        long virtualShardCombinations = ShuffleShardAllocator.CountVirtualShardCombinations(totalNodes: 100, endpointsPerTenant: 4);
        Assert.AreEqual(3_921_225L, virtualShardCombinations);

        int[] shardA = ShuffleShardAllocator.AssignEndpoints("tenant-alpha", totalNodes: 100, endpointsPerTenant: 4);
        int[] shardB = ShuffleShardAllocator.AssignEndpoints("tenant-bravo", totalNodes: 100, endpointsPerTenant: 4);

        Assert.HasCount(4, shardA.Distinct().ToArray());
        Assert.HasCount(4, shardB.Distinct().ToArray());
        CollectionAssert.AreNotEqual(shardA, shardB);
    }
}

file enum DeltaOperation : byte
{
    Upsert = 1,
    Delete = 2
}

file sealed record ConfigEntry(string Key, long Version, string Value);

file sealed record ConfigSnapshot(long SnapshotVersion, IReadOnlyList<ConfigEntry> Entries);

file sealed record ConfigDeltaEvent(
    long SequenceVersion,
    DeltaOperation Operation,
    string Key,
    string? Value);

file sealed class CellLocalStateCache
{
    private Dictionary<string, ConfigEntry> _activeEntries = new Dictionary<string, ConfigEntry>(StringComparer.Ordinal);

    public long CurrentVersion { get; private set; }

    public bool TryGet(string key, out ConfigEntry? entry)
    {
        return _activeEntries.TryGetValue(key, out entry);
    }

    public void HydrateAndApplyDeltas(ConfigSnapshot baselineSnapshot, IEnumerable<ConfigDeltaEvent> deltaStream)
    {
        Dictionary<string, ConfigEntry> state = new Dictionary<string, ConfigEntry>(StringComparer.Ordinal);
        long highestVersion = baselineSnapshot.SnapshotVersion;

        foreach (ConfigEntry entry in baselineSnapshot.Entries)
        {
            state[entry.Key] = entry;
            if (entry.Version > highestVersion)
            {
                highestVersion = entry.Version;
            }
        }

        foreach (ConfigDeltaEvent delta in deltaStream.OrderBy(static d => d.SequenceVersion))
        {
            if (delta.SequenceVersion <= baselineSnapshot.SnapshotVersion)
            {
                continue;
            }

            if (state.TryGetValue(delta.Key, out ConfigEntry? existing) &&
                existing.Version >= delta.SequenceVersion)
            {
                continue;
            }

            if (delta.Operation == DeltaOperation.Delete)
            {
                state.Remove(delta.Key);
            }
            else if (delta.Operation == DeltaOperation.Upsert && delta.Value is not null)
            {
                state[delta.Key] = new ConfigEntry(delta.Key, delta.SequenceVersion, delta.Value);
            }

            if (delta.SequenceVersion > highestVersion)
            {
                highestVersion = delta.SequenceVersion;
            }
        }

        _activeEntries = state;
        CurrentVersion = highestVersion;
    }
}

file static class ShuffleShardAllocator
{
    public static long CountVirtualShardCombinations(int totalNodes, int endpointsPerTenant)
    {
        long result = 1;
        for (int i = 1; i <= endpointsPerTenant; i++)
        {
            result = result * (totalNodes - i + 1) / i;
        }

        return result;
    }

    public static int[] AssignEndpoints(string tenantId, int totalNodes, int endpointsPerTenant)
    {
        List<int> assigned = new List<int>(endpointsPerTenant);
        uint salt = 0;

        while (assigned.Count < endpointsPerTenant)
        {
            uint h = 2166136261u ^ salt;
            foreach (char c in tenantId)
            {
                h ^= c;
                h *= 16777619u;
            }

            int candidate = (int)(h % (uint)totalNodes);
            if (!assigned.Contains(candidate))
            {
                assigned.Add(candidate);
            }

            salt += 0x9E3779B9u;
        }

        assigned.Sort();
        return assigned.ToArray();
    }
}
