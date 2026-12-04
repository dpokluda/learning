namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter07
{
    [TestMethod]
    public void Physical_partition_splits_permanently_dilute_per_partition_ru_budget_causing_hot_partition_429s()
    {
        // Start small: 10,000 RU/s and 20 GB -> 1 physical partition (10,000 RU/s max per partition)
        CosmosContainerThroughputModel container = new CosmosContainerThroughputModel(initialContainerRu: 10_000, initialDataGb: 20.0);
        Assert.AreEqual(1, container.PhysicalPartitionCount);
        Assert.IsTrue(container.TryConsumePartitionRu(8_000));

        // Dataset grows to 480 GB -> splits into ceil(480 / 50) = 10 physical partitions!
        container.UpdateScale(newContainerRu: 40_000, currentDataGb: 480.0);
        Assert.AreEqual(10, container.PhysicalPartitionCount);
        Assert.AreEqual(4_000, container.MaxRuPerSinglePartition);

        // Even after purging old data down to 30 GB and keeping 30,000 RU/s provisioned,
        // the 10 physical partitions remain: each physical partition gets only 30,000 / 10 = 3,000 RU/s!
        container.UpdateScale(newContainerRu: 30_000, currentDataGb: 30.0);
        Assert.AreEqual(10, container.PhysicalPartitionCount);
        Assert.AreEqual(3_000, container.MaxRuPerSinglePartition);
        Assert.IsFalse(container.TryConsumePartitionRu(4_500)); // Hot partition 429 despite 25,500 RU/s idle elsewhere!
    }

    [TestMethod]
    public void Session_consistency_requires_propagating_partition_lsn_token_across_stateless_callers_to_read_own_writes()
    {
        CosmosPartitionReplicaSet partition = new CosmosPartitionReplicaSet();
        string sessionTokenAfterWrite = partition.WritePrimary("doc-1", "v2-updated");

        // Replica #3 is lagging at LSN 0 ("v1-stale"): a stateless pod reading WITHOUT the session token gets stale data!
        partition.SeedLaggingReplica("doc-1", "v1-stale", replicaLsn: 0);
        Assert.AreEqual("v1-stale", partition.ReadWithSessionConsistency("doc-1", sessionToken: null));

        // Passing the caller's x-ms-session-token forces the router to skip lagging Replica #3 and read caught-up LSN >= token!
        Assert.AreEqual("v2-updated", partition.ReadWithSessionConsistency("doc-1", sessionToken: sessionTokenAfterWrite));
    }
}

file sealed class CosmosContainerThroughputModel
{
    private const int MaxRuPerPhysicalPartition = 10_000;
    private const double MaxGbPerPhysicalPartition = 50.0;

    public int PhysicalPartitionCount { get; private set; } = 1;

    public int ProvisionedContainerRu { get; private set; }

    public CosmosContainerThroughputModel(int initialContainerRu, double initialDataGb)
    {
        ProvisionedContainerRu = initialContainerRu;
        RecalculateSplits(initialContainerRu, initialDataGb);
    }

    public int MaxRuPerSinglePartition =>
        Math.Min(MaxRuPerPhysicalPartition, ProvisionedContainerRu / PhysicalPartitionCount);

    public void UpdateScale(int newContainerRu, double currentDataGb)
    {
        ProvisionedContainerRu = newContainerRu;
        RecalculateSplits(newContainerRu, currentDataGb);
    }

    public bool TryConsumePartitionRu(int requestedRu)
    {
        return requestedRu <= MaxRuPerSinglePartition;
    }

    private void RecalculateSplits(int containerRu, double dataGb)
    {
        int neededForRu = (int)Math.Ceiling((double)containerRu / MaxRuPerPhysicalPartition);
        int neededForStorage = (int)Math.Ceiling(dataGb / MaxGbPerPhysicalPartition);
        int required = Math.Max(1, Math.Max(neededForRu, neededForStorage));

        if (required > PhysicalPartitionCount)
        {
            PhysicalPartitionCount = required;
        }
    }
}

file sealed class CosmosPartitionReplicaSet
{
    private readonly Dictionary<string, string> _majorityState = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _laggingReplicaState = new Dictionary<string, string>(StringComparer.Ordinal);
    private long _majorityLsn;
    private long _laggingReplicaLsn;

    public string WritePrimary(string id, string value)
    {
        _majorityLsn++;
        _majorityState[id] = value;
        return $"0:{_majorityLsn}";
    }

    public void SeedLaggingReplica(string id, string staleValue, long replicaLsn)
    {
        _laggingReplicaState[id] = staleValue;
        _laggingReplicaLsn = replicaLsn;
    }

    public string? ReadWithSessionConsistency(string id, string? sessionToken)
    {
        long requiredLsn = 0;
        if (sessionToken is not null)
        {
            int colon = sessionToken.IndexOf(':', StringComparison.Ordinal);
            requiredLsn = long.Parse(sessionToken[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        }

        // Try cheapest local replica first; only accept if its LSN >= required session token barrier!
        if (_laggingReplicaLsn >= requiredLsn && _laggingReplicaState.TryGetValue(id, out string? replicaVal))
        {
            return replicaVal;
        }

        return _majorityState.GetValueOrDefault(id);
    }
}
