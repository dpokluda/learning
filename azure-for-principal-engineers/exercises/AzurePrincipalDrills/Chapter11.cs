using System.Security.Cryptography;

namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter11
{
    [TestMethod]
    public void Meridian_capstone_provisions_sovereign_stamp_workspace_async_and_evaluates_statically_stable_data_plane()
    {
        MeridianPlatformCoordinator platform = new MeridianPlatformCoordinator(cloudName: "AzureUSGovernment");
        platform.RegisterStamp("stamp-usgov-01", region: "usgovvirginia", maxWorkspaces: 2_500);

        string wsResourceId = "/subscriptions/sub-dod-1/resourceGroups/rg-sec/providers/Microsoft.Meridian/workspaces/ws-mission";

        // 1. ARM PUT returns 201 Accepted with Sovereign USGov Azure-AsyncOperation URL
        CapstoneArmResponse putResp = platform.PutWorkspace(
            wsResourceId,
            region: "usgovvirginia",
            cmkVersionlessKeyUri: "https://kv-dod.vault.usgovcloudapi.net/keys/mission-cmk");

        Assert.AreEqual(201, putResp.StatusCode);
        StringAssert.StartsWith(putResp.AzureAsyncOperationUrl!, "https://management.usgovcloudapi.net/", StringComparison.Ordinal);

        // 2. Run async provisioning saga -> hydrates local stamp snapshot so Data Plane becomes statically stable!
        platform.DrainProvisioningQueue();
        Assert.AreEqual("Succeeded", platform.GetOperationStatus(putResp.OperationId!).Status);

        // 3. Simulate total ARM Control Plane outage! Data Plane still ingests and encrypts events with 0 Control Plane calls!
        platform.ControlPlaneOffline = true;
        CapstoneIngestResult ingest1 = platform.IngestEventOnDataPlane("ws-mission", "finding:tls-valid"u8);
        CapstoneIngestResult ingest2 = platform.IngestEventOnDataPlane("ws-mission", "finding:fips-enabled"u8);

        Assert.IsTrue(ingest1.Accepted);
        Assert.IsTrue(ingest2.Accepted);
        StringAssert.EndsWith(ingest1.DataPlaneBlobEndpoint, ".blob.core.usgovcloudapi.net", StringComparison.Ordinal);
        // Envelope encryption cached the DEK across both events (only 1 CMK wrap call total!)
        Assert.AreEqual(1, platform.CmkWrapCallCount);
    }

    [TestMethod]
    public void Meridian_capstone_isolates_tenant_subscriptions_and_blocks_unsafe_rollout_promotion()
    {
        MeridianPlatformCoordinator platform = new MeridianPlatformCoordinator(cloudName: "AzureCloud");
        platform.RegisterStamp("stamp-eu-01", region: "italynorth", maxWorkspaces: 1); // Unpaired 3-AZ region!
        platform.RegisterStamp("stamp-eu-02", region: "italynorth", maxWorkspaces: 1);

        // Stamp 1 reaches workspace capacity (1) -> second workspace automatically routes to isolated Stamp 2 subscription!
        CapstoneArmResponse r1 = platform.PutWorkspace(
            "/subscriptions/s1/resourceGroups/rg/providers/Microsoft.Meridian/workspaces/ws-1",
            "italynorth",
            "https://kv1.vault.azure.net/keys/k1");
        platform.DrainProvisioningQueue();

        CapstoneArmResponse r2 = platform.PutWorkspace(
            "/subscriptions/s2/resourceGroups/rg/providers/Microsoft.Meridian/workspaces/ws-2",
            "italynorth",
            "https://kv2.vault.azure.net/keys/k2");
        platform.DrainProvisioningQueue();

        Assert.AreEqual("stamp-eu-01", platform.GetAssignedStamp("ws-1"));
        Assert.AreEqual("stamp-eu-02", platform.GetAssignedStamp("ws-2"));

        // SDP gate blocks rollout from stamp-eu-01 to stamp-eu-02 when error burn rate >= 2.0x
        Assert.IsFalse(platform.CanPromoteBuildToNextStamp(elapsedHours: 24, sampleCount: 50_000, currentBurnRate: 3.1));
        Assert.IsTrue(platform.CanPromoteBuildToNextStamp(elapsedHours: 24, sampleCount: 50_000, currentBurnRate: 0.4));
    }
}

file sealed record CapstoneArmResponse(
    int StatusCode,
    string? OperationId,
    string? AzureAsyncOperationUrl);

file sealed record CapstoneOpStatus(string Status);

file sealed record CapstoneIngestResult(
    bool Accepted,
    string DataPlaneBlobEndpoint,
    int CiphertextLength);

file sealed class MeridianPlatformCoordinator
{
    private readonly string _armHost;
    private readonly string _storageSuffix;
    private readonly List<(string StampId, string Region, int MaxWorkspaces, List<string> Workspaces)> _stamps =
        new List<(string, string, int, List<string>)>();
    private readonly Queue<(string OpId, string WorkspaceName, string Region, string CmkUri)> _provisioningSagaQueue =
        new Queue<(string, string, string, string)>();
    private readonly Dictionary<string, CapstoneOpStatus> _ops = new Dictionary<string, CapstoneOpStatus>(StringComparer.Ordinal);

    // Stamp-local hydrated Data Plane snapshot (read with zero Control Plane dependency!)
    private readonly Dictionary<string, (string StampId, string CmkUri)> _hydratedStampSnapshot =
        new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _cachedWorkspaceDeks = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
    private int _opSeq;

    public bool ControlPlaneOffline { get; set; }

    public int CmkWrapCallCount { get; private set; }

    public MeridianPlatformCoordinator(string cloudName)
    {
        (_armHost, _storageSuffix) = cloudName switch
        {
            "AzureUSGovernment" => ("https://management.usgovcloudapi.net", "core.usgovcloudapi.net"),
            "AzureCloud" => ("https://management.azure.com", "core.windows.net"),
            _ => throw new ArgumentOutOfRangeException(nameof(cloudName))
        };
    }

    public void RegisterStamp(string stampId, string region, int maxWorkspaces)
    {
        _stamps.Add((stampId, region, maxWorkspaces, new List<string>()));
    }

    public CapstoneArmResponse PutWorkspace(string resourceId, string region, string cmkVersionlessKeyUri)
    {
        if (ControlPlaneOffline)
        {
            return new CapstoneArmResponse(503, null, null);
        }

        string wsName = resourceId.Split('/')[^1];
        string opId = $"op-{++_opSeq:D4}";
        _ops[opId] = new CapstoneOpStatus("InProgress");
        _provisioningSagaQueue.Enqueue((opId, wsName, region, cmkVersionlessKeyUri));

        string asyncUrl = $"{_armHost}/providers/Microsoft.Meridian/locations/{region}/operationStatuses/{opId}";
        return new CapstoneArmResponse(201, opId, asyncUrl);
    }

    public void DrainProvisioningQueue()
    {
        while (_provisioningSagaQueue.Count > 0)
        {
            (string opId, string wsName, string region, string cmkUri) = _provisioningSagaQueue.Dequeue();
            string? chosenStamp = null;

            foreach ((string stampId, string r, int maxWs, List<string> list) in _stamps)
            {
                if (string.Equals(r, region, StringComparison.OrdinalIgnoreCase) && list.Count < maxWs)
                {
                    list.Add(wsName);
                    chosenStamp = stampId;
                    break;
                }
            }

            if (chosenStamp is null)
            {
                _ops[opId] = new CapstoneOpStatus("Failed");
                continue;
            }

            // Hydrate workspace metadata into the target stamp's local snapshot!
            _hydratedStampSnapshot[wsName] = (chosenStamp, cmkUri);
            _ops[opId] = new CapstoneOpStatus("Succeeded");
        }
    }

    public CapstoneOpStatus GetOperationStatus(string opId)
    {
        if (ControlPlaneOffline)
        {
            throw new InvalidOperationException("Control plane is offline.");
        }

        return _ops[opId];
    }

    public string GetAssignedStamp(string workspaceName)
    {
        return _hydratedStampSnapshot[workspaceName].StampId;
    }

    // Statically stable Data Plane path: never touches Control Plane state!
    public CapstoneIngestResult IngestEventOnDataPlane(string workspaceName, ReadOnlySpan<byte> payload)
    {
        if (!_hydratedStampSnapshot.TryGetValue(workspaceName, out (string StampId, string CmkUri) ws))
        {
            return new CapstoneIngestResult(false, string.Empty, 0);
        }

        if (!_cachedWorkspaceDeks.TryGetValue(workspaceName, out byte[]? dek))
        {
            CmkWrapCallCount++;
            dek = RandomNumberGenerator.GetBytes(32);
            _cachedWorkspaceDeks[workspaceName] = dek;
        }

        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] cipher = new byte[payload.Length];
        byte[] tag = new byte[16];
        using AesGcm aes = new AesGcm(dek, tagSizeInBytes: 16);
        aes.Encrypt(nonce, payload, cipher, tag);

        string cleanStamp = ws.StampId.Replace("-", string.Empty, StringComparison.Ordinal);
        string blobEndpoint = $"https://st{cleanStamp}.blob.{_storageSuffix}";
        return new CapstoneIngestResult(true, blobEndpoint, cipher.Length + tag.Length);
    }

    public bool CanPromoteBuildToNextStamp(int elapsedHours, long sampleCount, double currentBurnRate)
    {
        return elapsedHours >= 12 && sampleCount >= 10_000 && currentBurnRate < 2.0;
    }
}
