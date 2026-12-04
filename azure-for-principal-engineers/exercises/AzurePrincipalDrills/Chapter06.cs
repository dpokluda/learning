namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter06
{
    [TestMethod]
    public void Staged_blocks_remain_invisible_until_commit_block_list_and_etag_preconditions_block_lost_updates()
    {
        SimulatedBlockBlobContainer container = new SimulatedBlockBlobContainer();

        // Stage initial v1 snapshot
        container.StageBlock("snapshot.parquet", "b1", "header-"u8);
        container.StageBlock("snapshot.parquet", "b2", "rowsV1"u8);
        Assert.IsNull(container.ReadBlob("snapshot.parquet")); // Uncommitted blocks are 100% invisible!

        (int status1, string? etag1) = container.CommitBlockList("snapshot.parquet", ["b1", "b2"], nowMs: 0, ifNoneMatchStar: true);
        Assert.AreEqual(201, status1);
        Assert.IsNotNull(etag1);
        Assert.AreEqual("header-rowsV1", System.Text.Encoding.UTF8.GetString(container.ReadBlob("snapshot.parquet")!.Content.Span));

        // Second writer trying If-None-Match:* fails with 412 because blob already exists
        container.StageBlock("snapshot.parquet", "x1", "dup"u8);
        Assert.AreEqual(412, container.CommitBlockList("snapshot.parquet", ["x1"], nowMs: 100, ifNoneMatchStar: true).StatusCode);

        // Concurrent writer staging v2 while reader still reads complete v1
        container.StageBlock("snapshot.parquet", "c1", "header-"u8);
        container.StageBlock("snapshot.parquet", "c2", "rowsV2"u8);
        Assert.AreEqual("header-rowsV1", System.Text.Encoding.UTF8.GetString(container.ReadBlob("snapshot.parquet")!.Content.Span));

        // Stale ETag fails with 412; exact ETag atomically replaces v1 with v2
        Assert.AreEqual(412, container.CommitBlockList("snapshot.parquet", ["c1", "c2"], nowMs: 200, ifMatchETag: "\"0xBAD\"").StatusCode);
        (int status2, _) = container.CommitBlockList("snapshot.parquet", ["c1", "c2"], nowMs: 200, ifMatchETag: etag1);
        Assert.AreEqual(201, status2);
        Assert.AreEqual("header-rowsV2", System.Text.Encoding.UTF8.GetString(container.ReadBlob("snapshot.parquet")!.Content.Span));
    }

    [TestMethod]
    public void Bounded_blob_lease_blocks_unleased_writes_until_lease_expires_after_worker_crash()
    {
        SimulatedBlockBlobContainer container = new SimulatedBlockBlobContainer();
        container.StageBlock("lock.json", "b1", "init"u8);
        container.CommitBlockList("lock.json", ["b1"], nowMs: 0);

        string? lease1 = container.TryAcquireLease("lock.json", durationSeconds: 15, nowMs: 1_000);
        Assert.IsNotNull(lease1);
        Assert.IsNull(container.TryAcquireLease("lock.json", durationSeconds: 15, nowMs: 5_000)); // Contending worker denied!

        // Unleased write during active 15s lease fails with 412
        container.StageBlock("lock.json", "b2", "rogue"u8);
        Assert.AreEqual(412, container.CommitBlockList("lock.json", ["b2"], nowMs: 5_000).StatusCode);

        // After lease holder crashes and 15,000ms elapses (t = 16_000ms), new worker cleanly acquires lease and commits!
        string? lease2 = container.TryAcquireLease("lock.json", durationSeconds: 15, nowMs: 16_000);
        Assert.IsNotNull(lease2);
        container.StageBlock("lock.json", "b3", "recovered"u8);
        Assert.AreEqual(201, container.CommitBlockList("lock.json", ["b3"], nowMs: 16_500, leaseId: lease2).StatusCode);
    }
}

file sealed record BlobMetadataSnapshot(string ETag, ReadOnlyMemory<byte> Content);

file sealed class SimulatedBlockBlobContainer
{
    private readonly Dictionary<string, CommittedBlobState> _committed =
        new Dictionary<string, CommittedBlobState>(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, byte[]>> _stagedBlocks =
        new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);
    private long _etagCounter;

    public void StageBlock(string blobName, string blockId, ReadOnlySpan<byte> data)
    {
        if (!_stagedBlocks.TryGetValue(blobName, out Dictionary<string, byte[]>? blocks))
        {
            blocks = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            _stagedBlocks[blobName] = blocks;
        }

        blocks[blockId] = data.ToArray();
    }

    public (int StatusCode, string? NewETag) CommitBlockList(
        string blobName,
        IReadOnlyList<string> orderedBlockIds,
        long nowMs,
        string? ifMatchETag = null,
        bool ifNoneMatchStar = false,
        string? leaseId = null)
    {
        bool exists = _committed.TryGetValue(blobName, out CommittedBlobState? current);

        if (ifNoneMatchStar && exists)
        {
            return (412, null);
        }

        if (ifMatchETag is not null && (!exists || !string.Equals(current!.ETag, ifMatchETag, StringComparison.Ordinal)))
        {
            return (412, null);
        }

        if (exists && current!.ActiveLease is { } lease && nowMs < lease.ExpiresAtMs)
        {
            if (!string.Equals(lease.LeaseId, leaseId, StringComparison.Ordinal))
            {
                return (412, null);
            }
        }

        if (!_stagedBlocks.TryGetValue(blobName, out Dictionary<string, byte[]>? pool))
        {
            return (400, null);
        }

        int totalBytes = 0;
        foreach (string id in orderedBlockIds)
        {
            if (!pool.TryGetValue(id, out byte[]? part))
            {
                return (400, null);
            }

            totalBytes += part.Length;
        }

        byte[] merged = new byte[totalBytes];
        int offset = 0;
        foreach (string id in orderedBlockIds)
        {
            byte[] part = pool[id];
            part.CopyTo(merged.AsSpan(offset));
            offset += part.Length;
        }

        _stagedBlocks.Remove(blobName);
        string nextETag = $"\"0x{++_etagCounter:X8}\"";
        _committed[blobName] = new CommittedBlobState(nextETag, merged, exists ? current!.ActiveLease : null);
        return (201, nextETag);
    }

    public string? TryAcquireLease(string blobName, int durationSeconds, long nowMs)
    {
        if (durationSeconds is < 15 or > 60 || !_committed.TryGetValue(blobName, out CommittedBlobState? state))
        {
            return null;
        }

        if (state.ActiveLease is { } active && nowMs < active.ExpiresAtMs)
        {
            return null;
        }

        string leaseId = Guid.NewGuid().ToString("N");
        _committed[blobName] = state with { ActiveLease = (leaseId, nowMs + (durationSeconds * 1_000L)) };
        return leaseId;
    }

    public BlobMetadataSnapshot? ReadBlob(string blobName)
    {
        if (!_committed.TryGetValue(blobName, out CommittedBlobState? state))
        {
            return null;
        }

        return new BlobMetadataSnapshot(state.ETag, state.Bytes);
    }

    private sealed record CommittedBlobState(
        string ETag,
        byte[] Bytes,
        (string LeaseId, long ExpiresAtMs)? ActiveLease);
}
