# 06: Azure Storage Architecture and Consistency Physics

Underneath virtually every stateful workload in Azure sits **Azure Storage**: storing petabytes of Parquet files, container images, VM disks, stamp snapshots, and large Claim-Check payloads.
Because Blob Storage looks like a simple HTTP `PUT` / `GET` object store, teams frequently make dangerous assumptions about how it replicates across regions, how concurrent writers overwrite blobs, and how delegated upload URLs (`SAS`) are signed.
In an architecture review, claiming *"We chose `GRS` so we have zero data loss if `East US` goes down"* or minting Account-Key Shared Access Signatures (`SAS`) in a multi-tenant service will draw immediate Principal pushback.
This module explains Azure Storage's strong primary-region consistency model, the exact `RPO` and failover trade-offs between `LRS`, `ZRS`, `GRS`, and `GZRS`, atomic multi-gigabyte uploads via **`Put Block` + `Put Block List`**, optimistic `ETag` concurrency and **Blob Leases**, and **User Delegation SAS** tokens backed by Entra ID.

> **Prerequisite:** [Module 01: Azure Fabric Hierarchy and ARM Architecture](./01-azure-fabric-hierarchy-and-arm-architecture.md) and [Module 03: Entra ID, Managed Identities, and Zero-Secret Auth](./03-entra-id-managed-identities-and-zero-secret-auth.md).

---

## 1. Replication physics: `LRS`, `ZRS`, `GRS`, and `GZRS` (`Strong Consistency` vs `RPO > 0`)

Inside the primary region, Azure Storage is a **strongly consistent (`CP` / linearizable) storage engine**[^storage-red].
Whenever a `PutBlob`, `PutBlockList`, or `DeleteBlob` call returns `HTTP 200 / 201`, the write has been **synchronously committed across all required primary-region replicas**, and every subsequent primary-region read is guaranteed to see that exact version immediately with zero eventual-consistency lag[^storage-red].

Where architects get burned is confusing **durability nines** with **zone availability** and **cross-region Recovery Point Objective (`RPO`)**[^storage-red]:

| Redundancy SKU | Primary Region Write Quorum | Secondary Paired Region | Annual Durability | Survives Full AZ Power/Fire Loss with `RPO = 0`? | Unplanned Regional Failover `RPO` |
| --- | --- | --- | --- | --- | --- |
| **`LRS`** | Sync across `3` replicas in **1 datacenter**. | None. | `11` nines | **No** (thermal/fire event in that DC halts or loses account). | N/A |
| **`ZRS`** | Sync across replicas in **3 Availability Zones**. | None (works in **unpaired** AZ regions!). | `12` nines | **Yes (`RPO = 0`, automatic transparent DNS/fabric routing)**. | N/A |
| **`GRS` / `RA-GRS`** | `LRS` in primary (`1` DC!). | **Async** copy (`LRS` in paired region). | `16` nines | **No!** Single-AZ fire requires full regional DNS failover! | **`RPO > 0` (`Data Loss!`)** (`<= 15m` only with Geo Priority). |
| **`GZRS` / `RA-GZRS`** | `ZRS` in primary (`3` AZs). | **Async** copy (`LRS` in paired region; requires region pair!). | `16` nines | **Yes (`RPO = 0` for single-AZ outages)**. | **`RPO > 0` on full region loss**; `-secondary` readable on `RA-GZRS`. |

Read the **`GRS` vs `ZRS`** contrast carefully, because it is one of the sharpest questions in an Azure Principal review[^storage-red]:
- Why is **`ZRS`** superior to plain **`GRS`** for surviving a single datacenter outage? Because under plain `GRS`, your primary copy is only `LRS` (inside one datacenter); if that datacenter loses cooling, you cannot read or write unless you trigger a disruptive **Account Failover** to the paired secondary region, which **loses all asynchronous writes still in flight (`RPO > 0`)**! Under `ZRS` (or `GZRS`), writes commit synchronously across three independent Availability Zones (`RPO = 0`) and survive a datacenter loss with zero data loss and zero account failover[^storage-red].
- Furthermore, remember from Module 01 that **newer Azure regions have 3 Availability Zones and NO paired region**, meaning `GRS` and `GZRS` do not exist in those regions[^storage-red]! If a workload requires cross-region protection in an unpaired region, use **`ZRS`** in both regions paired with **Object Replication** (or dual-stamp ingestion).
- Also note when to enable **Azure Data Lake Storage Gen2 (`ADLS Gen2`, Hierarchical Namespace `isHnsEnabled: true`)**: standard flat Blob Storage fakes directories using `/` string prefixes, so renaming `/staging/batch-01/` containing 10,000 Parquet files requires copying and deleting 10,000 blobs one by one (`O(N)`!). Enabling `ADLS Gen2` stores a true POSIX-style directory metadata tree so directory `Rename` and `Delete` execute as **`O(1)` atomic metadata operations**.

---

## 2. Atomic multi-part uploads (`Put Block` + `Put Block List`), `ETag` guards, and Blob Leases

Suppose a `Microsoft.Meridian` worker uploads a `400 MB` stamp snapshot (`snapshot-latest.parquet`) while Data Plane pods periodically download `snapshot-latest.parquet`.
What happens if one writer streams `400 MB` slowly over 8 seconds while a reader calls `DownloadStreamingAsync`, or two workers race to overwrite `snapshot-latest.parquet`?

Azure Block Blobs guarantee **two-phase atomic replacement** through **`Put Block` (`StageBlockAsync`)** followed by **`Put Block List` (`CommitBlockListAsync`)**[^put-block-list]:

```
1. Parallel Uncommitted Staging (Invisible to Readers! Up to 50,000 blocks x 4,000 MiB = ~190.7 TiB max blob):
   Worker --StageBlock(blockId="0001", bytes[0..100MB])---> [ Uncommitted Block Staging Area ]
   Worker --StageBlock(blockId="0002", bytes[100..200MB])-> [ (Readers of snapshot.parquet still see 100% of v1!) ]

2. Single Atomic Pointer Commit + Optimistic ETag Precondition:
   Worker --CommitBlockList(["0001","0002",...], If-Match: etagOfV1)--> [ Atomically swaps blob to v2 + new ETag! ]
                                                                        (Or returns 412 Precondition Failed if raced!)
```

Three concurrency primitives built directly into Azure Blob Storage save you from deploying external lock clusters (`ZooKeeper` / `Redis`) for storage-centric coordination:
1. **Atomic `CommitBlockListAsync` Visibility**: Uncommitted staged blocks are completely invisible to readers until `CommitBlockListAsync` succeeds (and uncommitted blocks are garbage-collected automatically after 7 days if a crashed writer never commits)[^put-block-list]. Readers either read 100% of old `v1` or 100% of new `v2`, never a half-written torn file!
2. **Conditional `ETag` Headers (`BlobRequestConditions`)**:
   - **`IfNoneMatch = new ETag("*")`**: Guarantees **create-once exclusivity** (`409 / 412` if the blob already exists, ideal for idempotent deduplication markers or lock files).
   - **`IfMatch = currentETag`**: Guarantees **Compare-And-Swap (`CAS`)** read-modify-write updates on JSON state blobs; if a concurrent worker committed first, Storage rejects the stale write with `HTTP 412 Precondition Failed` (`RequestFailedException` with `ErrorCode == "ConditionNotMet"`).
3. **Blob Leases (`BlobLeaseClient`)**: Acquires an exclusive server-enforced write lock on a blob or container for a **bounded duration (`15 to 60 seconds`**, renewable via heartbeats; never use `-1` infinite leases in automated fleets without break-lease recovery!). While leased, any mutating call missing the active `LeaseId` fails with `412 LeaseIdMissing / LeaseIdMismatch`. *(Note from [`../principal-software-engineer/Module 05`](../principal-software-engineer/05-consensus-leases-and-split-brain.md): a Blob Lease protects **that specific blob** at the storage server, whereas using a Blob Lease to coordinate writes to a *different* external database still requires passing a monotonic epoch/ETag check on the target store!)*

---

## 3. Eliminating Storage Account Keys: User Delegation SAS (`Valet Key` Done Right)

When a Meridian customer agent needs to upload a `250 MB` diagnostic bundle directly to Blob Storage (the **Valet Key** pattern), your control plane mints a time-limited, blob-scoped **Shared Access Signature (`SAS`)** URL[^put-block-list].
Azure Storage supports three kinds of SAS tokens, and **two of them are banned in modern security-hardened Microsoft services**:
- **Account SAS & Service SAS (Signed with the Shared Storage Account Master Key)**: Require your application to hold the omnipotent 512-bit Storage Account Access Key (`SharedKey`)! Worse, if that Account Key leaks or rotates, you cannot revoke an individual Account/Service SAS without rotating the entire storage account key (or configuring at most `5` stored access policies per container). In hardened Azure environments, **`allowSharedKeyAccess: false` is enforced via Azure Policy**, disabling Account and Service SAS completely!
- **User Delegation SAS (Signed by an Entra ID User Delegation Key, the Required Standard)**:
  1. Your service authenticates to Azure Storage using its **Managed Identity** (`Storage Blob Delegator` role) and requests a short-lived **`UserDelegationKey`** (`GetUserDelegationKeyAsync(startsOn, expiresOn)`, valid up to 7 days).
  2. Your service signs the narrow `BlobSasBuilder` (`BlobContainerName`, `BlobName`, `Permissions = Write | Create`, `Protocol = Https`, `ExpiresOn = utcNow + 15 minutes`) locally in CPU using that `UserDelegationKey`!
  3. Zero shared storage keys exist anywhere (`allowSharedKeyAccess: false` stays enforced!), and revoking the Managed Identity's RBAC role or calling `RevokeUserDelegationKeys` invalidates every outstanding User Delegation SAS immediately!

Let us write a deterministic in-memory C# **Staged Block Blob Engine with `ETag` Compare-And-Swap, Time-Bounded Leases, and User-Delegation SAS Validation**:

```csharp
public sealed record BlobMetadataSnapshot(string ETag, ReadOnlyMemory<byte> Content);

public sealed class SimulatedBlockBlobContainer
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

    // Commits staged blocks atomically, enforcing If-Match / If-None-Match:* and active LeaseId checks.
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
            return (412, null); // ConditionNotMet: blob already exists
        }

        if (ifMatchETag is not null && (!exists || !string.Equals(current!.ETag, ifMatchETag, StringComparison.Ordinal)))
        {
            return (412, null); // ConditionNotMet: concurrent update changed ETag
        }

        if (exists && current!.ActiveLease is { } lease && nowMs < lease.ExpiresAtMs)
        {
            if (!string.Equals(lease.LeaseId, leaseId, StringComparison.Ordinal))
            {
                return (412, null); // LeaseIdMismatch / LeaseIdMissing
            }
        }

        if (!_stagedBlocks.TryGetValue(blobName, out Dictionary<string, byte[]>? pool))
        {
            return (400, null); // InvalidBlockList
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
```

---

## 4. Azure Storage in `Microsoft.Meridian`

Every **`Microsoft.Meridian`** regional stamp deploys **Zone-Redundant (`Standard_ZRS`) ADLS Gen2** storage accounts with `allowSharedKeyAccess: false`, `minimumTlsVersion: "TLS1_2"`, and `publicNetworkAccess: "Disabled"` (accessed strictly via stamp Private Endpoints).
Why `ZRS` instead of `GRS`? Because Meridian's stamp architecture must deploy cleanly into unpaired multi-AZ regions (`italynorth`, `polandcentral`) while guaranteeing `RPO = 0` survival across any single Availability Zone power or cooling failure!
Stamp snapshot compilers write new policy catalogs by staging `8 MB` blocks via `StageBlockAsync` and atomically flipping the blob pointer via `CommitBlockListAsync` guarded by `IfMatch`, while large agent diagnostic uploads use 15-minute write-only **User Delegation SAS** tokens signed via a cached `UserDelegationKey`.

---

## Before you move on

Azure Storage provides **strong linearizable consistency** inside the primary region, where **`ZRS`** commits synchronously across three Availability Zones (`12 nines`, `RPO = 0` on zone loss, works in unpaired regions), whereas **`GRS` and `GZRS`** replicate *asynchronously* to a fixed paired region (`RPO > 0` data loss on unplanned regional failover).
On the blob write path, **`StageBlock` + `CommitBlockList`** guarantees readers never observe partial uploads, **`If-Match` / `If-None-Match: "*"` `ETag` preconditions** and **`15-60s` Blob Leases** provide lockless/bounded concurrency control without external lock servers, and **User Delegation SAS** (with `allowSharedKeyAccess: false`) eliminates shared storage account keys.

Test your understanding on a changed compliance scenario before moving on: an Azure Policy rollout across your organization sets `allowSharedKeyAccess = false` on all production Storage Accounts at midnight, and suddenly your file-upload API starts throwing `AuthenticationFailed (KeyBasedAuthenticationNotPermitted)` whenever it calls `blobClient.GenerateSasUri(...)` even though your API authenticates to Blob Storage using a `ManagedIdentityCredential`!
Why did `blobClient.GenerateSasUri(...)` fail when `allowSharedKeyAccess` was disabled (`Service SAS` vs **`User Delegation SAS`** requiring `blobServiceClient.GetUserDelegationKeyAsync(...)` passed into `BlobSasBuilder.ToSasQueryParameters(userDelegationKey, accountName)`), and how should you cache that `UserDelegationKey` in C# so minting `5,000 SAS URLs/sec` makes zero hot-path RPCs?
If that distinction is not automatic, revisit **Section 3** before starting [Module 07: Cosmos DB Partitioning, RU Economics, and Change Feed](./07-cosmos-db-partitioning-ru-economics-and-change-feed.md).

---

### Sources

[^storage-red]: **Tier 1: Microsoft Learn, *Azure Storage Redundancy***: Synchronous primary replication (`LRS` 11 nines vs `ZRS` 12 nines across 3 AZs), asynchronous secondary paired-region replication (`GRS` / `GZRS` 16 nines, `RPO > 0` data-loss window vs Geo Priority Replication `<= 15m`), and `RA-GZRS` `-secondary` read endpoints ([https://learn.microsoft.com/azure/storage/common/storage-redundancy](https://learn.microsoft.com/azure/storage/common/storage-redundancy)).
[^put-block-list]: **Tier 1: Microsoft Learn, *Put Block List REST API* & *Authorize with Shared Access Signatures***: Two-phase uncommitted block staging and atomic `Put Block List` commit semantics, conditional `ETag`/Lease headers, and User Delegation SAS authorization ([https://learn.microsoft.com/rest/api/storageservices/put-block-list](https://learn.microsoft.com/rest/api/storageservices/put-block-list)).
