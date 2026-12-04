# Answer Book: Sections 01 to 11

> **Spoilers ahead.** Attempt both Part A and Part B in [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) from memory first.
> Every Part B C# solution below is the exact, compile-verified code in [`AzurePrincipalDrills/`](./AzurePrincipalDrills/) (`22` passing unit tests, zero warnings).

**Jump to Section:**
[01](#section-01-azure-fabric-hierarchy-and-arm-architecture) ·
[02](#section-02-building-resource-providers-and-async-lro-contracts) ·
[03](#section-03-entra-id-managed-identities-and-zero-secret-auth) ·
[04](#section-04-key-vault-managed-hsm-and-cryptography-at-scale) ·
[05](#section-05-vnets-private-link-snat-and-front-door-networking) ·
[06](#section-06-azure-storage-architecture-and-consistency-physics) ·
[07](#section-07-cosmos-db-partitioning-ru-economics-and-change-feed) ·
[08](#section-08-messaging-fabric-event-hubs-service-bus-and-event-grid) ·
[09](#section-09-safe-deployment-practices-stamps-and-sovereign-clouds) ·
[10](#section-10-azure-sdk-for-net-resiliency-and-kql-observability) ·
[11](#section-11-capstone-designing-microsoftmeridian-end-to-end)

---

## Section 01: Azure Fabric Hierarchy and ARM Architecture

### Part A: Worked Questionnaire Answers

1. **Geographies, Regions, Availability Zones, and Unpaired Regions.** A **Geography** is a legal/residency boundary containing multiple **Regions** (metropolitan latency perimeters). Many regions contain 3+ **Availability Zones (`AZs`)** with independent power, cooling, and fiber (`< 2 ms` RTT, enabling synchronous `RPO = 0` replication). While older Azure regions had fixed **Paired Regions**, **newer multi-AZ Azure regions (`italynorth`, `israelcentral`, `polandcentral`, `spaincentral`) launch without a paired region**, so modern services must rely on 3-AZ Zone Redundancy (`ZRS`) locally and explicit multi-region topology rather than assuming native pairs exist.
2. **Locally Redundant vs Zonal vs Zone-Redundant.** **Locally Redundant** places resources in one datacenter/unpinned zone with no zone-loss guarantee. **Zonal (Pinned)** pins an instance to one chosen AZ (`1`, `2`, or `3`); *your engineering team* deploys across zones, replicates state, and fails traffic over. **Zone-Redundant (`ZRS`)** spreads instances/replicas across 3+ AZs automatically; *Microsoft's service platform* handles synchronous quorum replication and transparent failover.
3. **Resource Group `location` semantics.** A Resource Group's `location` specifies the Azure region where ARM stores the Resource Group's own **control-plane metadata and deployment journal**. If `eastus` suffers a control-plane outage while `westeurope` VMs live inside an `eastus` Resource Group, the running `westeurope` VMs keep serving Data Plane traffic (Static Stability), but ARM mutations (`PUT/DELETE`) against that Resource Group can stall. Co-locate each regional stamp's Resource Group in that stamp's region.
4. **ARM's five synchronous front-door steps and mTLS.** Before calling your RP, ARM executes: (1) Entra JWT verification, (2) Regional Token-Bucket Throttling, (3) hierarchical Azure RBAC `actions` checks (`MG -> Sub -> RG -> Resource`), (4) Resource Locks (`ReadOnly` / `CanNotDelete`) and Azure Policy (`deny`, `modify`, `append`), and (5) `systemData` + caller header injection. Your RP must enforce **ARM mutual-TLS client-certificate authentication** so external callers cannot hit your RP endpoint directly and bypass Policy, Locks, and RBAC.
5. **ARM Regional Token-Bucket Limits (`2024+`).** Enforced per region, per subscription/tenant, per calling Service Principal: **Reads (`GET`)** = `250` burst / `25/sec` refill; **Writes (`PUT/PATCH/POST`)** = `200` burst / `10/sec` refill; **Deletes (`DELETE`)** = `200` burst / `10/sec` refill; plus a **$15\times$ global subscription ceiling** across all principals (`3,750` read burst / `375/s`; `3,000` write burst / `150/s`). Per-region buckets replaced inconsistent legacy per-ARM-instance hourly windows.
6. **Fleet inventory without ARM `GET` throttling.** Query **Azure Resource Graph (`ARG`)** (including `ARG GET/LIST` APIs) or subscribe to **Azure Event Grid** resource-write notifications instead of polling thousands of ARM `GET` URLs.

### Part B: Worked C# Solution (`Chapter01.cs`)

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter01
{
    [TestMethod]
    public void Arm_resource_id_parser_extracts_nested_child_and_extension_scopes_accurately()
    {
        string id = "/subscriptions/sub-01/resourceGroups/rg-eu/providers/Microsoft.Meridian/workspaces/ws-prod/policies/pol-tls/providers/Microsoft.Authorization/locks/read-only-lock";

        bool ok = ArmResourceIdParser.TryParse(id, out ParsedArmResourceId? parsed);

        Assert.IsTrue(ok);
        Assert.IsNotNull(parsed);
        Assert.AreEqual("sub-01", parsed.SubscriptionId);
        Assert.AreEqual("rg-eu", parsed.ResourceGroupName);
        Assert.AreEqual("Microsoft.Meridian", parsed.ProviderNamespace);
        Assert.AreEqual("workspaces/policies", parsed.ResourceTypePath);
        Assert.AreEqual("pol-tls", parsed.ResourceName);

        Assert.IsNotNull(parsed.ExtensionResource);
        Assert.AreEqual("Microsoft.Authorization", parsed.ExtensionResource.ProviderNamespace);
        Assert.AreEqual("locks", parsed.ExtensionResource.ResourceTypePath);
        Assert.AreEqual("read-only-lock", parsed.ExtensionResource.ResourceName);
    }

    [TestMethod]
    public void Arm_regional_token_bucket_enforces_both_per_principal_and_15x_global_subscription_ceilings()
    {
        ArmRegionalWriteThrottler throttler = new ArmRegionalWriteThrottler(
            principalBurst: 200,
            principalRefillPerSec: 10); // Global subscription burst = 15 * 200 = 3,000

        // Single principal can burst 200 writes at t=0, then gets 429 on #201
        for (int i = 0; i < 200; i++)
        {
            Assert.IsTrue(throttler.TryAcquireWrite("sub-1", "sp-0", nowMs: 0).Allowed);
        }

        (bool allowed201, int remainingAfterExhaust) = throttler.TryAcquireWrite("sub-1", "sp-0", nowMs: 0);
        Assert.IsFalse(allowed201);
        Assert.AreEqual(0, remainingAfterExhaust);

        // Advance 2 seconds -> sp-0 refills 2 * 10 = 20 tokens
        Assert.IsTrue(throttler.TryAcquireWrite("sub-1", "sp-0", nowMs: 2_000).Allowed);

        // Even if 16 distinct principals each stay under their 200-token burst (190 writes each = 3,040 > 3,000 global sub burst),
        // the 15x global subscription bucket throttles the subscription!
        ArmRegionalWriteThrottler multiSpThrottler = new ArmRegionalWriteThrottler(principalBurst: 200, principalRefillPerSec: 10);
        int accepted = 0;
        for (int sp = 0; sp < 16; sp++)
        {
            for (int w = 0; w < 190; w++)
            {
                if (multiSpThrottler.TryAcquireWrite("sub-shared", $"sp-{sp}", nowMs: 0).Allowed)
                {
                    accepted++;
                }
            }
        }

        Assert.AreEqual(3_000, accepted);
    }
}

file sealed record ParsedArmResourceId(
    string SubscriptionId,
    string ResourceGroupName,
    string ProviderNamespace,
    string ResourceTypePath,
    string ResourceName,
    ParsedArmResourceId? ExtensionResource = null);

file static class ArmResourceIdParser
{
    public static bool TryParse(string resourceId, out ParsedArmResourceId? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(resourceId))
        {
            return false;
        }

        string[] segments = resourceId.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 8 ||
            !segments[0].Equals("subscriptions", StringComparison.OrdinalIgnoreCase) ||
            !segments[2].Equals("resourceGroups", StringComparison.OrdinalIgnoreCase) ||
            !segments[4].Equals("providers", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string subId = segments[1];
        string rgName = segments[3];

        int extIdx = -1;
        for (int i = 6; i < segments.Length; i++)
        {
            if (segments[i].Equals("providers", StringComparison.OrdinalIgnoreCase))
            {
                extIdx = i;
                break;
            }
        }

        int primaryEnd = extIdx == -1 ? segments.Length : extIdx;
        if (!TryBuildTypeAndName(segments.AsSpan(5, primaryEnd - 5), out string ns, out string typePath, out string name))
        {
            return false;
        }

        ParsedArmResourceId? ext = null;
        if (extIdx != -1)
        {
            if (!TryBuildTypeAndName(
                    segments.AsSpan(extIdx + 1, segments.Length - (extIdx + 1)),
                    out string extNs,
                    out string extType,
                    out string extName))
            {
                return false;
            }

            ext = new ParsedArmResourceId(subId, rgName, extNs, extType, extName);
        }

        parsed = new ParsedArmResourceId(subId, rgName, ns, typePath, name, ext);
        return true;
    }

    private static bool TryBuildTypeAndName(
        ReadOnlySpan<string> providerSlice,
        out string providerNamespace,
        out string resourceTypePath,
        out string leafName)
    {
        providerNamespace = string.Empty;
        resourceTypePath = string.Empty;
        leafName = string.Empty;

        if (providerSlice.Length < 3 || (providerSlice.Length - 1) % 2 != 0)
        {
            return false;
        }

        providerNamespace = providerSlice[0];
        List<string> types = new List<string>((providerSlice.Length - 1) / 2);
        for (int i = 1; i < providerSlice.Length; i += 2)
        {
            types.Add(providerSlice[i]);
            leafName = providerSlice[i + 1];
        }

        resourceTypePath = string.Join('/', types);
        return true;
    }
}

file sealed class TokenBucket
{
    private readonly double _capacity;
    private readonly double _refillPerMs;
    private double _tokens;
    private long _lastRefillMs;

    public TokenBucket(int capacity, int refillPerSec)
    {
        _capacity = capacity;
        _refillPerMs = refillPerSec / 1_000.0;
        _tokens = capacity;
    }

    public void AdvanceTo(long nowMs)
    {
        if (nowMs > _lastRefillMs)
        {
            double added = (nowMs - _lastRefillMs) * _refillPerMs;
            _tokens = Math.Min(_capacity, _tokens + added);
            _lastRefillMs = nowMs;
        }
    }

    public bool CanConsumeOne()
    {
        return _tokens >= 1.0;
    }

    public int ConsumeOne()
    {
        _tokens -= 1.0;
        return (int)_tokens;
    }
}

file sealed class ArmRegionalWriteThrottler
{
    private readonly int _principalBurst;
    private readonly int _principalRefillPerSec;
    private readonly Dictionary<string, TokenBucket> _principalBuckets = new Dictionary<string, TokenBucket>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TokenBucket> _globalSubBuckets = new Dictionary<string, TokenBucket>(StringComparer.OrdinalIgnoreCase);

    public ArmRegionalWriteThrottler(int principalBurst, int principalRefillPerSec)
    {
        _principalBurst = principalBurst;
        _principalRefillPerSec = principalRefillPerSec;
    }

    public (bool Allowed, int RemainingPrincipalWrites) TryAcquireWrite(string subscriptionId, string principalId, long nowMs)
    {
        string pKey = $"{subscriptionId}:{principalId}";
        if (!_principalBuckets.TryGetValue(pKey, out TokenBucket? pBucket))
        {
            pBucket = new TokenBucket(_principalBurst, _principalRefillPerSec);
            _principalBuckets[pKey] = pBucket;
        }

        if (!_globalSubBuckets.TryGetValue(subscriptionId, out TokenBucket? subBucket))
        {
            subBucket = new TokenBucket(_principalBurst * 15, _principalRefillPerSec * 15);
            _globalSubBuckets[subscriptionId] = subBucket;
        }

        pBucket.AdvanceTo(nowMs);
        subBucket.AdvanceTo(nowMs);

        if (!pBucket.CanConsumeOne() || !subBucket.CanConsumeOne())
        {
            return (false, 0);
        }

        subBucket.ConsumeOne();
        int remaining = pBucket.ConsumeOne();
        return (true, remaining);
    }
}
```

---

## Section 02: Building Resource Providers and Async LRO Contracts

### Part A: Worked Questionnaire Answers

1. **`PUT` vs `PATCH` vs `DELETE` idempotency.** **`PUT`** creates or replaces the full goal state idempotently (`201` on create, `200` when already converged to the identical goal state). **`PATCH`** merges partial mutable fields (`tags`, `sku`) without wiping omitted properties and rejects (`400`) changes to immutable fields like `location`. **`DELETE`** removes the resource idempotently, returning `200`/`202` when deleting an existing resource and **`204 No Content` (never `404`!)** when the resource is already absent so retried cleanups succeed.
2. **Concurrent `PUT` during an active LRO.** If an identical retry of the in-flight goal state arrives, return the current `Accepted` resource (`200`/`201`) idempotently. If a *different, conflicting* goal state arrives while `provisioningState` is non-terminal, reject it immediately with **`HTTP 409 Conflict`** rather than racing two background sagas.
3. **`ETag` optimistic concurrency.** Returning an `ETag` on every version allows callers to pass **`If-Match: "<etag>"`** on updates (returning **`412 Precondition Failed`** if another writer modified the resource in between) and **`If-None-Match: "*"`** for create-only exclusivity.
4. **Terminal `provisioningState` values.** ARM recognizes **only three terminal values**: **`Succeeded`**, **`Failed`**, and **`Canceled`**. Any other value (`Accepted`, `Provisioning`, `Updating`, `Deleting`) means the operation is still running; leaving a resource stuck in `Provisioning` hangs Bicep/Terraform deployments until multi-hour timeout.
5. **`Azure-AsyncOperation` vs `Location` polling.** When both headers are present, **`Azure-AsyncOperation` always takes precedence**. Polling `Azure-AsyncOperation` always returns **`200 OK`** with a JSON status document (`{"status": "InProgress" | "Succeeded" | "Failed" | "Canceled"}` plus `"error"` on failure), followed by a final `GET` on the resource URI for `PUT/PATCH`. Polling `Location` (used only when `Azure-AsyncOperation` is absent) returns **`202 Accepted`** while running and **`200 OK`** / **`204 No Content`** upon completion.
6. **Async status RBAC scope trap.** Because `/subscriptions/{sub}/providers/{RP}/locations/{region}/operationStatuses/{opId}` does not contain the leaf resource path, a user with RBAC only on the leaf resource gets `403` when polling status! Always include `*/locations/operationStatuses/read` in built-in Contributor/Operator roles at RG/Subscription scope.

### Part B: Worked C# Solution (`Chapter02.cs`)

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter02
{
    [TestMethod]
    public void Put_is_goal_state_idempotent_blocks_conflicting_in_flight_mutations_and_tracks_async_status()
    {
        MeridianResourceProvider rp = new MeridianResourceProvider();
        string wsId = "/subscriptions/s1/resourceGroups/rg1/providers/Microsoft.Meridian/workspaces/ws-eu";
        Dictionary<string, string> tags = new Dictionary<string, string> { ["env"] = "prod" };

        RpHttpResponse createResp = rp.PutWorkspace(wsId, "westeurope", "Enterprise", tags);
        Assert.AreEqual(201, createResp.StatusCode);
        Assert.IsNotNull(createResp.AzureAsyncOperationUrl);
        Assert.AreEqual("Accepted", createResp.ResourceBody?.ProvisioningState);

        // Identical PUT retry while provisioning is still in flight succeeds idempotently (200)
        RpHttpResponse identicalRetry = rp.PutWorkspace(wsId, "westeurope", "Enterprise", tags);
        Assert.AreEqual(200, identicalRetry.StatusCode);

        // Conflicting SKU change while provisioning is still in flight returns 409 Conflict
        RpHttpResponse conflictingPut = rp.PutWorkspace(wsId, "westeurope", "Standard", tags);
        Assert.AreEqual(409, conflictingPut.StatusCode);

        // Poll Azure-AsyncOperation before and after completion
        string opId = createResp.AzureAsyncOperationUrl.Split('/')[^1];
        Assert.AreEqual("InProgress", rp.GetOperationStatus(opId).OperationBody?.Status);

        rp.CompleteBackgroundProvisioning(opId, succeeded: true);
        Assert.AreEqual("Succeeded", rp.GetOperationStatus(opId).OperationBody?.Status);

        // Re-running the exact same Bicep PUT after convergence returns 200 OK with Succeeded immediately
        RpHttpResponse steadyStatePut = rp.PutWorkspace(wsId, "westeurope", "Enterprise", tags);
        Assert.AreEqual(200, steadyStatePut.StatusCode);
        Assert.AreEqual("Succeeded", steadyStatePut.ResourceBody?.ProvisioningState);
    }

    [TestMethod]
    public void Etag_optimistic_concurrency_and_idempotent_delete_honor_arm_rpc_contract()
    {
        MeridianResourceProvider rp = new MeridianResourceProvider();
        string wsId = "/subscriptions/s1/resourceGroups/rg1/providers/Microsoft.Meridian/workspaces/ws-02";
        Dictionary<string, string> tags = new Dictionary<string, string>();

        RpHttpResponse created = rp.PutWorkspace(wsId, "eastus2", "Standard", tags);
        string opId = created.AzureAsyncOperationUrl!.Split('/')[^1];
        rp.CompleteBackgroundProvisioning(opId, succeeded: true);

        // Stale ETag on If-Match must be rejected with 412 Precondition Failed
        RpHttpResponse staleUpdate = rp.PutWorkspace(wsId, "eastus2", "Enterprise", tags, ifMatchHeader: "\"0xDEADBEEF\"");
        Assert.AreEqual(412, staleUpdate.StatusCode);

        // Mutating immutable location returns 400 BadRequest
        RpHttpResponse badLocation = rp.PutWorkspace(wsId, "westus2", "Standard", tags);
        Assert.AreEqual(400, badLocation.StatusCode);

        // First DELETE returns 200; second DELETE on already-removed resource returns 204 No Content (never 404!)
        Assert.AreEqual(200, rp.DeleteWorkspace(wsId).StatusCode);
        Assert.AreEqual(204, rp.DeleteWorkspace(wsId).StatusCode);
    }
}

file sealed record ArmErrorBody(string Code, string Message, string? Target = null);

file sealed record WorkspaceResourceEnvelope(
    string Id,
    string Location,
    string Sku,
    string ETag,
    string ProvisioningState,
    Dictionary<string, string> Tags);

file sealed record AsyncOperationDocument(
    string OperationId,
    string Status,
    ArmErrorBody? Error = null);

file sealed record RpHttpResponse(
    int StatusCode,
    string? ETag = null,
    string? AzureAsyncOperationUrl = null,
    int? RetryAfterSeconds = null,
    WorkspaceResourceEnvelope? ResourceBody = null,
    AsyncOperationDocument? OperationBody = null,
    ArmErrorBody? Error = null);

file sealed class MeridianResourceProvider
{
    private readonly Dictionary<string, WorkspaceResourceEnvelope> _resources =
        new Dictionary<string, WorkspaceResourceEnvelope>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string ResourceId, string GoalSku, AsyncOperationDocument Doc)> _operations =
        new Dictionary<string, (string, string, AsyncOperationDocument)>(StringComparer.OrdinalIgnoreCase);
    private long _versionSequence;

    public RpHttpResponse PutWorkspace(
        string resourceId,
        string location,
        string sku,
        Dictionary<string, string> tags,
        string? ifMatchHeader = null)
    {
        if (_resources.TryGetValue(resourceId, out WorkspaceResourceEnvelope? existing))
        {
            if (ifMatchHeader is not null && !string.Equals(existing.ETag, ifMatchHeader, StringComparison.Ordinal))
            {
                return new RpHttpResponse(412, Error: new ArmErrorBody("PreconditionFailed", "ETag mismatch."));
            }

            if (!string.Equals(existing.Location, location, StringComparison.OrdinalIgnoreCase))
            {
                return new RpHttpResponse(
                    400,
                    Error: new ArmErrorBody("LocationImmutable", "Resource location cannot be changed.", "location"));
            }

            if (existing.ProvisioningState == "Succeeded" &&
                string.Equals(existing.Sku, sku, StringComparison.OrdinalIgnoreCase) &&
                TagsEqual(existing.Tags, tags))
            {
                return new RpHttpResponse(200, ETag: existing.ETag, ResourceBody: existing);
            }

            if (!IsTerminalState(existing.ProvisioningState))
            {
                if (string.Equals(existing.Sku, sku, StringComparison.OrdinalIgnoreCase) &&
                    TagsEqual(existing.Tags, tags))
                {
                    return new RpHttpResponse(200, ETag: existing.ETag, ResourceBody: existing);
                }

                return new RpHttpResponse(
                    409,
                    Error: new ArmErrorBody("Conflict", "Another provisioning operation is currently in progress."));
            }
        }

        string nextETag = $"\"0x{++_versionSequence:X8}\"";
        string opId = $"op-{_versionSequence:D6}";
        WorkspaceResourceEnvelope accepted = new WorkspaceResourceEnvelope(
            resourceId,
            location,
            sku,
            nextETag,
            ProvisioningState: "Accepted",
            new Dictionary<string, string>(tags, StringComparer.Ordinal));

        _resources[resourceId] = accepted;
        _operations[opId] = (resourceId, sku, new AsyncOperationDocument(opId, Status: "InProgress"));

        string statusUrl = $"https://management.azure.com/providers/Microsoft.Meridian/locations/{location}/operationStatuses/{opId}";
        int httpCode = existing is null ? 201 : 200;
        return new RpHttpResponse(
            httpCode,
            ETag: nextETag,
            AzureAsyncOperationUrl: statusUrl,
            RetryAfterSeconds: 10,
            ResourceBody: accepted);
    }

    public void CompleteBackgroundProvisioning(string operationId, bool succeeded, ArmErrorBody? failure = null)
    {
        if (!_operations.TryGetValue(operationId, out (string ResourceId, string GoalSku, AsyncOperationDocument Doc) op))
        {
            return;
        }

        string terminalStatus = succeeded ? "Succeeded" : "Failed";
        _operations[operationId] = (op.ResourceId, op.GoalSku, new AsyncOperationDocument(operationId, terminalStatus, failure));

        if (_resources.TryGetValue(op.ResourceId, out WorkspaceResourceEnvelope? res))
        {
            string nextETag = $"\"0x{++_versionSequence:X8}\"";
            _resources[op.ResourceId] = res with { ProvisioningState = terminalStatus, ETag = nextETag };
        }
    }

    public RpHttpResponse GetOperationStatus(string operationId)
    {
        if (!_operations.TryGetValue(operationId, out (string ResourceId, string GoalSku, AsyncOperationDocument Doc) op))
        {
            return new RpHttpResponse(404, Error: new ArmErrorBody("OperationNotFound", "Operation ID not found."));
        }

        return new RpHttpResponse(200, OperationBody: op.Doc);
    }

    public RpHttpResponse DeleteWorkspace(string resourceId)
    {
        if (!_resources.Remove(resourceId))
        {
            return new RpHttpResponse(204);
        }

        return new RpHttpResponse(200);
    }

    private static bool IsTerminalState(string state)
    {
        return state is "Succeeded" or "Failed" or "Canceled";
    }

    private static bool TagsEqual(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, string> kvp in a)
        {
            if (!b.TryGetValue(kvp.Key, out string? val) || !string.Equals(kvp.Value, val, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
```

---

## Section 03: Entra ID, Managed Identities, and Zero-Secret Auth

### Part A: Worked Questionnaire Answers

1. **Application Object vs Service Principal.** The **Application Object (`appId`)** is the single global template living in the developer's home Entra tenant. A **Service Principal (`ObjectId`)** is the per-tenant instantiated identity inside each tenant using the app (same `appId`, distinct tenant-local `ObjectId`). Azure RBAC `RoleAssignment`s always bind `principalId` to the tenant-local **Service Principal `ObjectId`**.
2. **Directory Roles vs RBAC `actions` vs `dataActions`.** Directory Roles govern Entra Graph objects; RBAC `actions` govern ARM control-plane CRUD (`vaults/write`); RBAC `dataActions` govern runtime data access (`vaults/secrets/getSecret/action`, Cosmos/Blob data roles). `Contributor` grants `actions: ["*"]` and **`dataActions: []`**, so it cannot read data-plane secrets or blobs.
3. **`UAMI` vs System-Assigned and Workload Identity Federation vs `IMDS`.** **User-Assigned Managed Identities (`UAMI`)** have an independent ARM lifecycle and can be pre-authorized once and shared across blue-green stamp node pools. **`IMDS` (`169.254.169.254`)** issues tokens at the VM host boundary, whereas **Workload Identity Federation** mounts a short-lived Kubernetes ServiceAccount OIDC JWT per pod so AKS pods do not share the underlying VM node's identity.
4. **Two production hazards of `DefaultAzureCredential`.** (1) **Non-deterministic fallback**: if `ManagedIdentityCredential` fails transiently on a host where someone ran `az login`, it silently falls through to `AzureCliCredential`. (2) **Zero-retry fail-fast mode**: without `AZURE_TOKEN_CREDENTIALS=ManagedIdentityCredential`, `DefaultAzureCredential` runs MSI with **0 retries**, whereas direct **`ManagedIdentityCredential`** runs in **5-retry resilient mode** (`0.8s` exponential backoff).
5. **Singleton `TokenCredential` and proactive `RefreshOn`.** MSAL's token cache lives inside the `TokenCredential` instance; creating credentials per request bypasses the cache and causes `HTTP 429` throttling. Refreshing asynchronously in the background once `utcNow >= AccessToken.RefreshOn` (hours before `ExpiresOn`) keeps cached tokens warm so `IMDS` or Entra blips cause zero Data Plane failures.
6. **App Roles vs `OBO` and Managed Resource Groups (`MRG`).** **App Roles** authenticate the calling service *as itself* (validate both `aud` and `roles`). **`OBO` (On-Behalf-Of)** exchanges an inbound user JWT for a downstream token preserving the user's delegated permissions (preventing Confused Deputy escalation). **`MRG`s** deploy isolated data-plane resources inside a customer's subscription protected by a system `denyAssignment` while delegating scoped cross-tenant RBAC to the provider's Service Principal without secrets.

### Part B: Worked C# Solution (`Chapter03.cs`)

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter03
{
    [TestMethod]
    public async Task Proactive_refresh_on_token_cache_coalesces_cold_starts_and_survives_imds_outage_inside_refresh_window()
    {
        FakeClock clock = new FakeClock(DateTimeOffset.Parse("2026-12-04T10:00:00Z"));
        TestImdsTokenSource imds = new TestImdsTokenSource(clock);
        ResilientProactiveTokenCache cache = new ResilientProactiveTokenCache(imds, clock);

        // 20 concurrent threads on cold start coalesce into 1 single IMDS acquisition
        Task<string>[] coldTasks = new Task<string>[20];
        for (int i = 0; i < coldTasks.Length; i++)
        {
            coldTasks[i] = cache.GetTokenAsync("https://storage.azure.com/.default").AsTask();
        }

        string[] coldResults = await Task.WhenAll(coldTasks);
        Assert.AreEqual(1, imds.AcquireCount);
        Assert.AreEqual("tok-1", coldResults[0]);

        // Advance past RefreshOn (t + 4h) while still well before ExpiresOn (t + 8h), and simulate an IMDS outage!
        clock.Advance(TimeSpan.FromHours(5));
        imds.FailRequests = true;

        // Caller immediately gets still-valid "tok-1" without failing despite IMDS being down!
        string duringOutage = await cache.GetTokenAsync("https://storage.azure.com/.default");
        Assert.AreEqual("tok-1", duringOutage);
        await cache.WaitForPendingBackgroundRefreshAsync();

        // IMDS recovers at t + 5.5h -> next call triggers background refresh to "tok-2" seamlessly
        clock.Advance(TimeSpan.FromMinutes(30));
        imds.FailRequests = false;
        _ = await cache.GetTokenAsync("https://storage.azure.com/.default");
        await cache.WaitForPendingBackgroundRefreshAsync();

        string refreshed = await cache.GetTokenAsync("https://storage.azure.com/.default");
        Assert.AreEqual("tok-2", refreshed);
    }

    [TestMethod]
    public void Entra_s2s_token_validator_rejects_confused_deputy_audience_mismatch_and_missing_app_roles()
    {
        EntraAppRoleValidator validator = new EntraAppRoleValidator(
            expectedIssuer: "https://login.microsoftonline.com/tenant-a/v2.0",
            expectedAudience: "api://meridian-rollout-admin",
            requiredAppRole: "Rollout.Approve");

        EntraJwtClaims validToken = new EntraJwtClaims(
            Issuer: "https://login.microsoftonline.com/tenant-a/v2.0",
            Audience: "api://meridian-rollout-admin",
            Roles: ["Rollout.Approve"]);
        Assert.IsTrue(validator.IsAuthorized(validToken));

        // Valid token issued by same Entra tenant for low-privilege billing service -> rejected (Confused Deputy defense!)
        EntraJwtClaims wrongAudienceToken = validToken with { Audience = "api://meridian-billing" };
        Assert.IsFalse(validator.IsAuthorized(wrongAudienceToken));

        // Right audience, missing required app role -> rejected
        EntraJwtClaims missingRoleToken = validToken with { Roles = ["Rollout.Read"] };
        Assert.IsFalse(validator.IsAuthorized(missingRoleToken));
    }
}

file readonly record struct SimulatedAccessToken(
    string Token,
    DateTimeOffset RefreshOn,
    DateTimeOffset ExpiresOn);

file interface ITokenSource
{
    Task<SimulatedAccessToken> AcquireTokenAsync(string scope, CancellationToken cancellationToken);
}

file sealed class FakeClock : TimeProvider
{
    private DateTimeOffset _now;

    public FakeClock(DateTimeOffset start)
    {
        _now = start;
    }

    public override DateTimeOffset GetUtcNow()
    {
        return _now;
    }

    public void Advance(TimeSpan delta)
    {
        _now = _now.Add(delta);
    }
}

file sealed class TestImdsTokenSource : ITokenSource
{
    private readonly FakeClock _clock;
    private int _seq;

    public int AcquireCount { get; private set; }

    public bool FailRequests { get; set; }

    public TestImdsTokenSource(FakeClock clock)
    {
        _clock = clock;
    }

    public Task<SimulatedAccessToken> AcquireTokenAsync(string scope, CancellationToken cancellationToken)
    {
        AcquireCount++;
        if (FailRequests)
        {
            throw new InvalidOperationException("IMDS 503 transient failure.");
        }

        int n = ++_seq;
        DateTimeOffset now = _clock.GetUtcNow();
        return Task.FromResult(new SimulatedAccessToken(
            $"tok-{n}",
            RefreshOn: now.AddHours(4),
            ExpiresOn: now.AddHours(8)));
    }
}

file sealed class ResilientProactiveTokenCache
{
    private readonly ITokenSource _source;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _refreshGate = new SemaphoreSlim(1, 1);
    private SimulatedAccessToken? _cached;
    private Task _activeBackgroundTask = Task.CompletedTask;
    private int _backgroundRefreshInFlight;

    public ResilientProactiveTokenCache(ITokenSource source, TimeProvider timeProvider)
    {
        _source = source;
        _timeProvider = timeProvider;
    }

    public async ValueTask<string> GetTokenAsync(string scope, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        SimulatedAccessToken? snapshot = _cached;

        if (snapshot is SimulatedAccessToken current && now < current.ExpiresOn)
        {
            if (now >= current.RefreshOn && Interlocked.CompareExchange(ref _backgroundRefreshInFlight, 1, 0) == 0)
            {
                _activeBackgroundTask = RefreshInBackgroundSafeAsync(scope);
            }

            return current.Token;
        }

        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = _timeProvider.GetUtcNow();
            if (_cached is SimulatedAccessToken refreshed && now < refreshed.ExpiresOn)
            {
                return refreshed.Token;
            }

            SimulatedAccessToken acquired = await _source.AcquireTokenAsync(scope, cancellationToken).ConfigureAwait(false);
            _cached = acquired;
            return acquired.Token;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public Task WaitForPendingBackgroundRefreshAsync()
    {
        return _activeBackgroundTask;
    }

    private async Task RefreshInBackgroundSafeAsync(string scope)
    {
        await _refreshGate.WaitAsync().ConfigureAwait(false);
        try
        {
            SimulatedAccessToken next = await _source.AcquireTokenAsync(scope, CancellationToken.None).ConfigureAwait(false);
            _cached = next;
        }
        catch
        {
            // Keep serving valid cached token until ExpiresOn
        }
        finally
        {
            _refreshGate.Release();
            Interlocked.Exchange(ref _backgroundRefreshInFlight, 0);
        }
    }
}

file sealed record EntraJwtClaims(string Issuer, string Audience, IReadOnlyList<string> Roles);

file sealed class EntraAppRoleValidator
{
    private readonly string _expectedIssuer;
    private readonly string _expectedAudience;
    private readonly string _requiredAppRole;

    public EntraAppRoleValidator(string expectedIssuer, string expectedAudience, string requiredAppRole)
    {
        _expectedIssuer = expectedIssuer;
        _expectedAudience = expectedAudience;
        _requiredAppRole = requiredAppRole;
    }

    public bool IsAuthorized(EntraJwtClaims claims)
    {
        if (!string.Equals(claims.Issuer, _expectedIssuer, StringComparison.Ordinal) ||
            !string.Equals(claims.Audience, _expectedAudience, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (string role in claims.Roles)
        {
            if (string.Equals(role, _requiredAppRole, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
```

---

## Section 04: Key Vault, Managed HSM, and Cryptography at Scale

### Part A: Worked Questionnaire Answers

1. **Standard vs Premium vs Managed HSM.** **Standard** uses FIPS software keys; **Premium** uses shared multi-tenant HSMs (`RSA-HSM`, `ECC-HSM`, `oct-HSM` up to `4,096 B` input); **Managed HSM** provides a dedicated single-tenant **FIPS 140-3 Level 3** HSM cluster (`<= 5` instances/sub/region, `5,000` keys/HSM) with **independent local HSM RBAC** isolated from Azure Subscription Owners.
2. **Azure RBAC mode and Soft Delete + Purge Protection.** Legacy Vault Access Policies grant broad vault-wide access; **Azure RBAC** scopes permissions down to individual keys/secrets. **Soft Delete + Purge Protection** prevent accidental or malicious deletion from permanently crypto-shredding customer databases encrypted under a `CMK`.
3. **Weighted 10-second Key Vault limits.** Per vault per region per 10s: `4,000` `RSA-2048` SW ops, `2,000` `RSA-2048`/`ECC`/`oct` HSM ops, `500` `RSA-3072` HSM ops ($4\times$ weight), and **`250` `RSA-4096` HSM ops (`25 ops/sec`, $8\times$ weight vs `RSA-2048` HSM!)**, enforced as a weighted sum.
4. **The $5\times$ subscription-wide cap.** Key Vault enforces a regional subscription ceiling equal to **$5\times$ a single vault's limit** across all vaults in that subscription; adding 20 vaults inside one subscription still caps `RSA-4096 HSM` at `5 * 25 = 125 ops/sec`.
5. **Versionless `CMK` URI on write + versioned `KeyId` on read.** Storing a **versionless Key URI** (`.../keys/cmk`) lets `WrapKey` automatically use the newest key version after Key Vault **Autorotation**; persisting the returned **versioned `KeyId`** (`.../keys/cmk/v2`) in each ciphertext envelope lets `UnwrapKey` decrypt both old `v1` and new `v2` records seamlessly from a bounded `DEK` cache.
6. **Zero-downtime `SN+I` dual-slot certificate rotation.** Mint certificate `v2` in Key Vault days before `v1` expires, trust **Subject Name + Issuer (`SN+I`)** in Entra rather than pinned thumbprints, and hot-reload `v2` into pod memory via Event Grid / background polling before disabling `v1`.

### Part B: Worked C# Solution (`Chapter04.cs`)

```csharp
using System.Security.Cryptography;

namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter04
{
    [TestMethod]
    public void Weighted_key_vault_budget_throttles_rsa4096_hsm_eight_times_faster_than_rsa2048_hsm()
    {
        WeightedKeyVaultThrottleGate vault = new WeightedKeyVaultThrottleGate();

        // 248 RSA-4096 HSM ops (248 * 16 = 3,968 units) + 16 RSA-2048 HSM ops (16 * 2 = 32 units) = exactly 4,000 budget!
        for (int i = 0; i < 248; i++)
        {
            Assert.IsTrue(vault.TryConsumeCryptoOp(VaultKeyAlgorithm.Rsa4096Hsm, nowMs: 1_000).Allowed);
        }

        for (int i = 0; i < 16; i++)
        {
            Assert.IsTrue(vault.TryConsumeCryptoOp(VaultKeyAlgorithm.Rsa2048Hsm, nowMs: 1_000).Allowed);
        }

        // The very next operation inside the 10-second window receives 429 throttling with Retry-After!
        (bool allowedNext, int retrySec) = vault.TryConsumeCryptoOp(VaultKeyAlgorithm.Rsa2048Hsm, nowMs: 2_000);
        Assert.IsFalse(allowedNext);
        Assert.AreEqual(9, retrySec);

        // Once the 10-second window rolls over at t = 11_000ms, budget resets cleanly
        Assert.IsTrue(vault.TryConsumeCryptoOp(VaultKeyAlgorithm.Rsa4096Hsm, nowMs: 11_000).Allowed);
    }

    [TestMethod]
    public void Versionless_cmk_uri_wraps_with_latest_autorotated_version_and_unwraps_historical_versions_from_cache()
    {
        SimulatedCustomerKeyVault kv = new SimulatedCustomerKeyVault("https://kv-bank.vault.azure.net/keys/cmk");
        CmkEnvelopeEncryptor service = new CmkEnvelopeEncryptor(kv);

        byte[] p1 = "record-before-autorotation"u8.ToArray();
        CmkCipherEnvelope e1 = service.Encrypt(p1, nowMs: 0);
        Assert.EndsWith("/v1", e1.VersionedKeyId, StringComparison.Ordinal);

        // Customer Key Vault autorotates key to v2 without notifying Meridian's config!
        kv.AutorotateKey();
        CmkEnvelopeEncryptor writerAfterRotation = new CmkEnvelopeEncryptor(kv);
        byte[] p2 = "record-after-autorotation"u8.ToArray();
        CmkCipherEnvelope e2 = writerAfterRotation.Encrypt(p2, nowMs: 1_000);
        Assert.EndsWith("/v2", e2.VersionedKeyId, StringComparison.Ordinal);

        // Reader unwraps both v1 and v2 seamlessly using the versioned KeyId persisted in each envelope,
        // and fails deterministically once cached DEK TTL expires after customer revokes vault access!
        CollectionAssert.AreEqual(p1, writerAfterRotation.Decrypt(e1, nowMs: 2_000));
        CollectionAssert.AreEqual(p2, writerAfterRotation.Decrypt(e2, nowMs: 2_000));

        kv.RevokeAccess = true;
        // Within 15-minute (900_000ms) bounded cache TTL, cached DEK still decrypts; after 15m TTL, revocation severs access!
        CollectionAssert.AreEqual(p1, writerAfterRotation.Decrypt(e1, nowMs: 100_000));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => writerAfterRotation.Decrypt(e1, nowMs: 950_000));
    }
}

file enum VaultKeyAlgorithm
{
    Rsa2048Software = 1,
    Rsa2048Hsm = 2,
    Rsa3072Hsm = 8,
    Rsa4096Hsm = 16
}

file sealed class WeightedKeyVaultThrottleGate
{
    private const int TenSecondBudgetUnits = 4_000;
    private long? _windowStartMs;
    private int _consumedUnits;

    public (bool Allowed, int RetryAfterSeconds) TryConsumeCryptoOp(VaultKeyAlgorithm algorithm, long nowMs)
    {
        if (_windowStartMs is null || nowMs - _windowStartMs.Value >= 10_000)
        {
            _windowStartMs = nowMs;
            _consumedUnits = 0;
        }

        int cost = (int)algorithm;
        if (_consumedUnits + cost > TenSecondBudgetUnits)
        {
            int remainingMs = (int)Math.Max(1_000, 10_000 - (nowMs - _windowStartMs.Value));
            int retrySec = (remainingMs + 999) / 1_000;
            return (false, retrySec);
        }

        _consumedUnits += cost;
        return (true, 0);
    }
}

file sealed record CmkCipherEnvelope(
    string VersionedKeyId,
    byte[] WrappedDek,
    byte[] Nonce,
    byte[] Ciphertext,
    byte[] Tag);

file sealed class SimulatedCustomerKeyVault
{
    private readonly Dictionary<string, byte[]> _versions = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    private int _versionNum;

    public string VersionlessKeyUri { get; }

    public bool RevokeAccess { get; set; }

    public SimulatedCustomerKeyVault(string versionlessKeyUri)
    {
        VersionlessKeyUri = versionlessKeyUri.TrimEnd('/');
        AutorotateKey();
    }

    public void AutorotateKey()
    {
        _versionNum++;
        _versions[$"{VersionlessKeyUri}/v{_versionNum}"] = RandomNumberGenerator.GetBytes(32);
    }

    public (string VersionedKeyId, byte[] WrappedDek) WrapKeyWithLatest(ReadOnlySpan<byte> dek)
    {
        EnsureAccess();
        string latestId = $"{VersionlessKeyUri}/v{_versionNum}";
        byte[] kek = _versions[latestId];
        byte[] outBuf = new byte[12 + 16 + dek.Length];
        RandomNumberGenerator.Fill(outBuf.AsSpan(0, 12));
        using AesGcm aes = new AesGcm(kek, tagSizeInBytes: 16);
        aes.Encrypt(outBuf.AsSpan(0, 12), dek, outBuf.AsSpan(28), outBuf.AsSpan(12, 16));
        return (latestId, outBuf);
    }

    public byte[] UnwrapKeyByVersionedId(string versionedKeyId, ReadOnlySpan<byte> wrappedDek)
    {
        EnsureAccess();
        byte[] kek = _versions[versionedKeyId];
        byte[] dek = new byte[wrappedDek.Length - 28];
        using AesGcm aes = new AesGcm(kek, tagSizeInBytes: 16);
        aes.Decrypt(wrappedDek[..12], wrappedDek[28..], wrappedDek.Slice(12, 16), dek);
        return dek;
    }

    private void EnsureAccess()
    {
        if (RevokeAccess)
        {
            throw new UnauthorizedAccessException("Customer revoked Managed Identity RBAC on Key Vault.");
        }
    }
}

file sealed class CmkEnvelopeEncryptor
{
    private const long DekCacheTtlMs = 900_000; // 15 minutes
    private readonly SimulatedCustomerKeyVault _vault;
    private readonly Dictionary<string, (byte[] Dek, long ExpiresAtMs)> _unwrapCache =
        new Dictionary<string, (byte[], long)>(StringComparer.Ordinal);
    private (string VersionedKeyId, byte[] Dek, byte[] WrappedDek, long ExpiresAtMs)? _activeWriteDek;

    public CmkEnvelopeEncryptor(SimulatedCustomerKeyVault vault)
    {
        _vault = vault;
    }

    public CmkCipherEnvelope Encrypt(ReadOnlySpan<byte> plaintext, long nowMs)
    {
        if (_activeWriteDek is not { } active || nowMs >= active.ExpiresAtMs)
        {
            byte[] dek = RandomNumberGenerator.GetBytes(32);
            (string verId, byte[] wrapped) = _vault.WrapKeyWithLatest(dek);
            active = (verId, dek, wrapped, nowMs + DekCacheTtlMs);
            _activeWriteDek = active;
        }

        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] cipher = new byte[plaintext.Length];
        byte[] tag = new byte[16];
        using AesGcm aes = new AesGcm(active.Dek, tagSizeInBytes: 16);
        aes.Encrypt(nonce, plaintext, cipher, tag);
        return new CmkCipherEnvelope(active.VersionedKeyId, active.WrappedDek, nonce, cipher, tag);
    }

    public byte[] Decrypt(CmkCipherEnvelope env, long nowMs)
    {
        string key = $"{env.VersionedKeyId}:{Convert.ToBase64String(env.WrappedDek)}";
        if (!_unwrapCache.TryGetValue(key, out (byte[] Dek, long ExpiresAtMs) cached) || nowMs >= cached.ExpiresAtMs)
        {
            byte[] unwrapped = _vault.UnwrapKeyByVersionedId(env.VersionedKeyId, env.WrappedDek);
            cached = (unwrapped, nowMs + DekCacheTtlMs);
            _unwrapCache[key] = cached;
        }

        byte[] plain = new byte[env.Ciphertext.Length];
        using AesGcm aes = new AesGcm(cached.Dek, tagSizeInBytes: 16);
        aes.Decrypt(env.Nonce, env.Ciphertext, env.Tag, plain);
        return plain;
    }
}
```

---

## Section 05: VNets, Private Link, SNAT, and Front Door Networking

### Part A: Worked Questionnaire Answers

1. **Why Private Link beats VNet Peering and Injection.** **Private Link** maps a specific resource into a customer's VNet via a **Private Endpoint NIC** NAT-translated into your **Private Link Service**, allowing **overlapping `10.0.0.0/8` CIDRs** across thousands of customers and enforcing **strictly unidirectional** (`Customer -> Service`) TCP initiation.
2. **`privatelink.*` public `CNAME` indirection.** Public DNS maps `acct.blob.core.windows.net` via `CNAME` to `acct.privatelink.blob.core.windows.net`. External callers follow the `CNAME` to the public IP; VNet callers with a linked `privatelink.blob.core.windows.net` Private DNS Zone resolve `acct` to the private NIC IP (`10.0.2.8`) while keeping the public hostname intact for TLS SNI verification.
3. **The `privatelink` `NXDOMAIN` bug and fix.** If your VNet links `privatelink.blob.core.windows.net` and calls a partner's public storage account that *also* has a Private Endpoint in the partner's VNet, public DNS redirects to `partner.privatelink.blob.core.windows.net`, which hits your authoritative Private DNS Zone, misses, and returns **`NXDOMAIN`**. Enabling **`Fallback to Internet` (`NxDomainRedirect`)** on the Private DNS Zone's VNet Link forwards misses to public Azure DNS.
4. **Static LB SNAT vs Azure NAT Gateway.** Default Load Balancer outbound rules statically preallocate SNAT ports per VM (causing single-node exhaustion while peers sit idle). **NAT Gateway** pools **`64,512` SNAT ports per Public IP** (up to `16` IPs = **`1,032,192` ports**) dynamically across the subnet, reuses the same port simultaneously across *different* destinations, and places closed `TCP FIN` ports in a **`65-second` cooldown** before reuse to the *same* destination.
5. **Azure Front Door Premium + Private Link Origins.** `AFD` terminates TCP + TLS 1.3 at the nearest global Anycast PoP (`Split-TCP`) with WAF protection, and connects into your regional stamp's Internal Load Balancer via a managed **Private Endpoint**, requiring **zero public ingress IPs** on regional stamp VNets.
6. **Why `HttpClient` pooling still matters.** Creating `new HttpClient()` per call opens a new TCP/TLS socket on every request, burning CPU on handshakes and rapidly filling the `65-second` `TCP FIN` cooldown pool toward hot downstream IPs.

### Part B: Worked C# Solution (`Chapter05.cs`)

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter05
{
    [TestMethod]
    public void Split_horizon_privatelink_dns_causes_nxdomain_on_peer_private_endpoint_resources_until_fallback_is_enabled()
    {
        SplitHorizonPrivateDnsResolver withoutFallback = new SplitHorizonPrivateDnsResolver();
        withoutFallback.RegisterPublicService(
            "stcontoso.blob.core.windows.net",
            "stcontoso.privatelink.blob.core.windows.net",
            publicIp: "20.60.1.10");
        // Partner account ALSO has a Private Endpoint in partner's VNet (so public DNS has a privatelink CNAME!), plus public access enabled
        withoutFallback.RegisterPublicService(
            "stpartner.blob.core.windows.net",
            "stpartner.privatelink.blob.core.windows.net",
            publicIp: "20.60.9.99");

        withoutFallback.LinkPrivateDnsZone("privatelink.blob.core.windows.net", enableFallbackToInternet: false);
        withoutFallback.AddPrivateEndpointARecord("privatelink.blob.core.windows.net", "stcontoso", "10.0.2.8");

        // Own private endpoint resolves to private IP 10.0.2.8, but partner account hits NXDOMAIN (null)!
        Assert.AreEqual("10.0.2.8", withoutFallback.ResolveFromVnet("stcontoso.blob.core.windows.net"));
        Assert.IsNull(withoutFallback.ResolveFromVnet("stpartner.blob.core.windows.net"));

        // Enabling FallbackToInternet (NxDomainRedirect) on the VNet link resolves own PE privately AND partner account publicly!
        SplitHorizonPrivateDnsResolver withFallback = new SplitHorizonPrivateDnsResolver();
        withFallback.RegisterPublicService("stcontoso.blob.core.windows.net", "stcontoso.privatelink.blob.core.windows.net", "20.60.1.10");
        withFallback.RegisterPublicService("stpartner.blob.core.windows.net", "stpartner.privatelink.blob.core.windows.net", "20.60.9.99");
        withFallback.LinkPrivateDnsZone("privatelink.blob.core.windows.net", enableFallbackToInternet: true);
        withFallback.AddPrivateEndpointARecord("privatelink.blob.core.windows.net", "stcontoso", "10.0.2.8");

        Assert.AreEqual("10.0.2.8", withFallback.ResolveFromVnet("stcontoso.blob.core.windows.net"));
        Assert.AreEqual("20.60.9.99", withFallback.ResolveFromVnet("stpartner.blob.core.windows.net"));
    }

    [TestMethod]
    public void Nat_gateway_reuses_snat_ports_across_distinct_destinations_and_enforces_65s_tcp_fin_cooldown_per_destination()
    {
        SimulatedNatGateway nat = new SimulatedNatGateway(portsPerPublicIp: 2);

        // Two ports allocated toward Destination A (203.0.113.10:443) exhausts capacity for Destination A
        int? p1 = nat.TryAllocateSnatPort("203.0.113.10:443", nowMs: 0);
        int? p2 = nat.TryAllocateSnatPort("203.0.113.10:443", nowMs: 0);
        int? p3SameDest = nat.TryAllocateSnatPort("203.0.113.10:443", nowMs: 0);
        Assert.IsNotNull(p1);
        Assert.IsNotNull(p2);
        Assert.IsNull(p3SameDest);

        // Yet connecting simultaneously to a DIFFERENT Destination B (198.51.100.7:443) reuses the exact same SNAT port!
        int? pDestB = nat.TryAllocateSnatPort("198.51.100.7:443", nowMs: 0);
        Assert.IsNotNull(pDestB);

        // Closing p1 with TCP FIN places it into a 65-second (65_000ms) cooldown toward Destination A
        nat.ReleaseWithTcpFin("203.0.113.10:443", p1.Value, nowMs: 1_000);
        Assert.IsNull(nat.TryAllocateSnatPort("203.0.113.10:443", nowMs: 60_000)); // Still in 65s cooldown at +59s!
        Assert.IsNotNull(nat.TryAllocateSnatPort("203.0.113.10:443", nowMs: 66_000)); // Reusable at +65s!
    }
}

file sealed class SplitHorizonPrivateDnsResolver
{
    private readonly Dictionary<string, string> _publicCnames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _publicARecords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _linkedPrivateZones =
        new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _fallbackToInternetZones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public void RegisterPublicService(string publicFqdn, string? privatelinkFqdn, string publicIp)
    {
        if (privatelinkFqdn is not null)
        {
            _publicCnames[publicFqdn] = privatelinkFqdn;
            _publicARecords[privatelinkFqdn] = publicIp;
        }
        else
        {
            _publicARecords[publicFqdn] = publicIp;
        }
    }

    public void LinkPrivateDnsZone(string zoneName, bool enableFallbackToInternet)
    {
        _linkedPrivateZones[zoneName] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (enableFallbackToInternet)
        {
            _fallbackToInternetZones.Add(zoneName);
        }
    }

    public void AddPrivateEndpointARecord(string zoneName, string recordName, string privateIp)
    {
        _linkedPrivateZones[zoneName][recordName] = privateIp;
    }

    public string? ResolveFromVnet(string fqdn)
    {
        string target = _publicCnames.TryGetValue(fqdn, out string? cname) ? cname : fqdn;

        foreach ((string zone, Dictionary<string, string> records) in _linkedPrivateZones)
        {
            string suffix = "." + zone;
            if (target.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                string label = target[..^suffix.Length];
                if (records.TryGetValue(label, out string? privateIp))
                {
                    return privateIp;
                }

                if (!_fallbackToInternetZones.Contains(zone))
                {
                    return null;
                }
            }
        }

        return _publicARecords.GetValueOrDefault(target);
    }
}

file sealed class SimulatedNatGateway
{
    private const long TcpFinCooldownMs = 65_000;
    private readonly int _portsPerIp;
    private readonly Dictionary<string, Dictionary<int, PortState>> _destPortStates =
        new Dictionary<string, Dictionary<int, PortState>>(StringComparer.Ordinal);

    public SimulatedNatGateway(int portsPerPublicIp)
    {
        _portsPerIp = portsPerPublicIp;
    }

    public int? TryAllocateSnatPort(string destinationEndpoint, long nowMs)
    {
        if (!_destPortStates.TryGetValue(destinationEndpoint, out Dictionary<int, PortState>? states))
        {
            states = new Dictionary<int, PortState>();
            _destPortStates[destinationEndpoint] = states;
        }

        for (int port = 1024; port < 1024 + _portsPerIp; port++)
        {
            if (!states.TryGetValue(port, out PortState st) || (!st.Active && nowMs >= st.AvailableAtMs))
            {
                states[port] = new PortState(Active: true, AvailableAtMs: 0);
                return port;
            }
        }

        return null;
    }

    public void ReleaseWithTcpFin(string destinationEndpoint, int port, long nowMs)
    {
        if (_destPortStates.TryGetValue(destinationEndpoint, out Dictionary<int, PortState>? states))
        {
            states[port] = new PortState(Active: false, AvailableAtMs: nowMs + TcpFinCooldownMs);
        }
    }

    private readonly record struct PortState(bool Active, long AvailableAtMs);
}
```

---

## Section 06: Azure Storage Architecture and Consistency Physics

### Part A: Worked Questionnaire Answers

1. **Primary consistency and `LRS` vs `ZRS` vs `GRS` vs `GZRS`.** Azure Storage is **strongly consistent (linearizable)** in the primary region. `LRS` replicates synchronously inside 1 datacenter (`11` nines); **`ZRS`** replicates synchronously across **3 Availability Zones** (`12` nines, `RPO = 0` on zone failure, works in unpaired regions); **`GRS`** (`LRS` primary + async paired region) and **`GZRS`** (`ZRS` primary + async paired region, `16` nines) have **`RPO > 0` data loss** on unplanned regional failover (`<= 15m` only with Geo Priority Replication).
2. **Why `ZRS` beats plain `GRS` on datacenter loss and unpaired regions.** Under plain `GRS`, losing one datacenter takes the primary down and forces an asynchronous regional failover with data loss (`RPO > 0`); `ZRS` survives an entire datacenter/AZ loss transparently with `RPO = 0`. Newer multi-AZ regions (`italynorth`) have **no paired region**, so `GRS`/`GZRS` are unavailable there.
3. **ADLS Gen2 Hierarchical Namespace.** Flat Blob Storage simulates folders via `/` string prefixes (making directory rename $O(N)$ blob copies); `ADLS Gen2` (`isHnsEnabled: true`) maintains POSIX directory metadata for **$O(1)$ atomic directory renames** in Parquet/Delta lakehouses.
4. **`StageBlock` + `CommitBlockList` and `ETag` guards.** Uncommitted blocks uploaded via `StageBlock` are invisible to readers until `CommitBlockList` atomically swaps the committed block pointer (`<= 50,000` blocks $\times$ `4,000 MiB`). `If-Match: <etag>` enforces atomic Compare-And-Swap (`412` on concurrent write), and `If-None-Match: "*"` enforces create-once exclusivity.
5. **Blob Leases.** Bounded Blob Leases last **`15 to 60 seconds`** (avoid `-1` infinite leases so crashed workers auto-release!). A Blob Lease fences mutations *to that blob*, whereas mutating an external store still requires passing a monotonic fencing token (`ETag`/epoch) to that store.
6. **User Delegation SAS vs Account/Service SAS.** Setting `allowSharedKeyAccess: false` disables Account and Service SAS (which rely on the shared account master key). **User Delegation SAS** signs short-lived Valet Key URLs using an Entra-issued `UserDelegationKey` obtained via Managed Identity (`Storage Blob Delegator`).

### Part B: Worked C# Solution (`Chapter06.cs`)

```csharp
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
```

---

## Section 07: Cosmos DB Partitioning, RU Economics, and Change Feed

### Part A: Worked Questionnaire Answers

1. **Logical vs Physical Partitions and Permanent `RU` Dilution.** A **Logical Partition** (`<= 20 GB`) maps by key hash onto a **Physical Partition** (`<= 50 GB` and `<= 10,000 RU/s`, 4-replica set). Provisioned container throughput divides evenly: $R_{\text{phys}} = \min(10{,}000, R_{\text{total}} / P)$. Because physical partition splits **never auto-merge**, a container that once split to $P = 18$ partitions and now has `36,000 RU/s` caps every physical partition at **`2,000 RU/s`**, throttling hot keys at `2,000 RU/s`!
2. **Hierarchical Partition Keys (`HPK`).** Subpartitioning up to 3 levels (`["/tenantId", "/clusterId", "/findingId"]`) lets a single `tenantId` prefix exceed `20 GB` and `10,000 RU/s` across physical splits while routing `WHERE c.tenantId = 'X'` **only to the few physical partitions holding `'X'`** instead of all $P$ partitions. (Avoid ultra-low Level-1 cardinality like 5 enums on high-burst day-1 writes, as initial colocation caps ingest at 1 physical partition until `50 GB` splits complete.)
3. **Point Reads vs SQL Queries and Indexing Policies.** `ReadItemAsync<T>(id, pk)` costs **`1 RU`** per `1 KB` (`Session`/`Eventual`), whereas `SELECT * FROM c WHERE c.id = ...` costs `~3 RUs`. Excluding unqueried paths from the default `/*` Indexing Policy slashes write `RU` amplification.
4. **Five consistency levels and Dynamic Quorum.** `Strong -> Bounded Staleness -> Session -> Consistent Prefix -> Eventual`. On `3+`-region `Strong` accounts, **Dynamic Quorum** removes an unresponsive region from the write quorum automatically while fencing reads there. `Bounded Staleness` is an anti-pattern on multi-region write accounts because cross-region lag throttles local writes.
5. **`Session` consistency and `x-ms-session-token`.** `Session` writes to a 3-of-4 local majority and returns a partition-bound `LSN` token (`x-ms-session-token`). Stateless web tiers must round-trip `x-ms-session-token` across requests; otherwise, a pod lacking the session token falls back to `Eventual` and can read a lagging local replica.
6. **`TransactionalBatch` and Change Feed Soft-Deletes.** `TransactionalBatch` commits up to `100` operations (`<= 2 MB`) atomically inside **one logical partition**, appending automatically to the **Change Feed**. Using **Soft-Delete (`isDeleted = true` + `TTL`)** ensures standard Change Feed processors observe explicit deletion events before Cosmos DB garbage-collects expired items for free.

### Part B: Worked C# Solution (`Chapter07.cs`)

```csharp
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
```

---

## Section 08: Messaging Fabric: Event Hubs, Service Bus, and Event Grid

### Part A: Worked Questionnaire Answers

1. **Event Hubs vs Service Bus vs Event Grid.** **Event Hubs**: millions-of-events/sec partitioned append log (`AMQP/Kafka`), client-owned offset cursor, intra-partition ordering, no native DLQ/dedup. **Service Bus**: enterprise transactional broker, broker-owned `Peek-Lock` settlement, native `MessageId` dedup, `$DeadLetterQueue`, and `SessionId` FIFO ordering. **Event Grid**: reactive state-change router (`CloudEvents`), no ordering guarantee.
2. **Event Hubs leases, `OwnerLevel` epochs, and checkpointing.** `EventProcessorClient` coordinates partition ownership via Blob Leases and opens AMQP links with a monotonic **`OwnerLevel` (Epoch)** so the broker immediately disconnects zombie consumers holding lower epochs. Call `UpdateCheckpointAsync` **only after** the downstream batch write commits (and per batch, never per individual high-rate event!).
3. **Service Bus `Peek-Lock` + `MaxAutoLockRenewalDuration` trap.** `ServiceBusProcessor` renews `Peek-Lock` automatically only up to `MaxAutoLockRenewalDuration` (default **`5 minutes`**). At `5m01s`, the lock expires, a second pod starts running the duplicate message concurrently, and the first pod throws `MessageLockLost` at minute 7!
4. **Poison message isolation (`$DeadLetterQueue`).** After `MaxDeliveryCount` abandons (or explicit `DeadLetterMessageAsync`), Service Bus moves *only* the poison message into `$DeadLetterQueue` without stalling healthy messages behind it.
5. **Message Sessions (`Sequential Convoy`).** Setting `RequiresSession = true` and `SessionId = tenantId` pins all messages for `tenantId` exclusively to one worker in strict FIFO order while dozens of workers process other `SessionId`s in parallel.
6. **Event Hubs Capture.** Automatically flushes raw streaming Event Hub batches into Blob Storage / ADLS Gen2 in **Apache Parquet or Avro** by time/size window with zero custom consumer code.

### Part B: Worked C# Solution (`Chapter08.cs`)

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter08
{
    [TestMethod]
    public void Service_bus_sessions_enforce_per_tenant_fifo_convoy_dedup_and_dead_letter_without_blocking_other_tenants()
    {
        SimulatedServiceBusSessionQueue queue = new SimulatedServiceBusSessionQueue(maxDeliveryCount: 2, lockDurationMs: 10_000);

        Assert.IsTrue(queue.Send(new BrokeredCommand("msg-1", "tenant-poison", "CorruptPayload")));
        Assert.IsFalse(queue.Send(new BrokeredCommand("msg-1", "tenant-poison", "DuplicateRetry"))); // Deduped by MessageId!
        Assert.IsTrue(queue.Send(new BrokeredCommand("msg-2", "tenant-healthy", "Step1-Create")));
        Assert.IsTrue(queue.Send(new BrokeredCommand("msg-3", "tenant-healthy", "Step2-Activate")));

        // Worker-A locks "tenant-healthy" session; Worker-B is blocked from stealing "tenant-healthy" concurrently!
        Assert.IsTrue(queue.TryAcceptSessionAndReceive("tenant-healthy", "worker-A", nowMs: 0, out LockedDelivery? healthy1));
        Assert.IsFalse(queue.TryAcceptSessionAndReceive("tenant-healthy", "worker-B", nowMs: 100, out _));
        Assert.AreEqual("Step1-Create", healthy1!.Message.Payload);

        // Meanwhile Worker-B independently processes "tenant-poison", which fails twice -> moves to $DeadLetterQueue!
        Assert.IsTrue(queue.TryAcceptSessionAndReceive("tenant-poison", "worker-B", nowMs: 100, out LockedDelivery? poisonTry1));
        queue.Abandon(poisonTry1!.LockToken, nowMs: 200);
        Assert.IsTrue(queue.TryAcceptSessionAndReceive("tenant-poison", "worker-B", nowMs: 300, out LockedDelivery? poisonTry2));
        queue.Abandon(poisonTry2!.LockToken, nowMs: 400);

        Assert.HasCount(1, queue.DeadLetterQueue);
        Assert.AreEqual("msg-1", queue.DeadLetterQueue[0].Message.MessageId);

        // Worker-A completes Step1-Create and immediately receives Step2-Activate in strict FIFO order!
        Assert.IsTrue(queue.Complete(healthy1.LockToken, nowMs: 500));
        Assert.IsTrue(queue.TryAcceptSessionAndReceive("tenant-healthy", "worker-A", nowMs: 600, out LockedDelivery? healthy2));
        Assert.AreEqual("Step2-Activate", healthy2!.Message.Payload);
    }

    [TestMethod]
    public void Event_hubs_epoch_receiver_fences_stale_consumer_upon_partition_rebalance()
    {
        EventHubPartitionEpochGate partition0 = new EventHubPartitionEpochGate();

        Assert.IsTrue(partition0.TryConnectReceiver("pod-old", ownerLevelEpoch: 10));
        Assert.IsTrue(partition0.TryReadNextBatch("pod-old"));

        // Rebalance elects pod-new with higher OwnerLevel = 11 -> pod-old's AMQP link is immediately fenced!
        Assert.IsTrue(partition0.TryConnectReceiver("pod-new", ownerLevelEpoch: 11));
        Assert.IsFalse(partition0.TryReadNextBatch("pod-old"));
        Assert.IsTrue(partition0.TryReadNextBatch("pod-new"));

        // Delayed reconnect attempt from zombie pod-old with stale OwnerLevel = 10 is rejected!
        Assert.IsFalse(partition0.TryConnectReceiver("pod-old", ownerLevelEpoch: 10));
    }
}

file sealed record BrokeredCommand(string MessageId, string SessionId, string Payload);

file sealed record LockedDelivery(
    BrokeredCommand Message,
    string LockToken,
    int DeliveryCount,
    long LockedUntilMs);

file sealed class SimulatedServiceBusSessionQueue
{
    private readonly int _maxDeliveryCount;
    private readonly long _lockDurationMs;
    private readonly HashSet<string> _dedupWindow = new HashSet<string>(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<(BrokeredCommand Msg, int Attempts)>> _sessionQueues =
        new Dictionary<string, Queue<(BrokeredCommand, int)>>(StringComparer.Ordinal);
    private readonly Dictionary<string, (string WorkerId, long ExpiresAtMs)> _sessionOwners =
        new Dictionary<string, (string, long)>(StringComparer.Ordinal);
    private readonly Dictionary<string, (string SessionId, BrokeredCommand Msg, int Attempts, long LockedUntilMs)> _inFlight =
        new Dictionary<string, (string, BrokeredCommand, int, long)>(StringComparer.Ordinal);
    private readonly List<(BrokeredCommand Message, string Reason)> _deadLetterQueue =
        new List<(BrokeredCommand, string)>();

    public IReadOnlyList<(BrokeredCommand Message, string Reason)> DeadLetterQueue => _deadLetterQueue;

    public SimulatedServiceBusSessionQueue(int maxDeliveryCount = 3, long lockDurationMs = 30_000)
    {
        _maxDeliveryCount = maxDeliveryCount;
        _lockDurationMs = lockDurationMs;
    }

    public bool Send(BrokeredCommand command)
    {
        if (!_dedupWindow.Add(command.MessageId))
        {
            return false;
        }

        if (!_sessionQueues.TryGetValue(command.SessionId, out Queue<(BrokeredCommand, int)>? q))
        {
            q = new Queue<(BrokeredCommand, int)>();
            _sessionQueues[command.SessionId] = q;
        }

        q.Enqueue((command, 0));
        return true;
    }

    public bool TryAcceptSessionAndReceive(string sessionId, string workerId, long nowMs, out LockedDelivery? delivery)
    {
        ReclaimExpiredLocks(nowMs);
        delivery = null;

        if (_sessionOwners.TryGetValue(sessionId, out (string WorkerId, long ExpiresAtMs) owner) &&
            nowMs < owner.ExpiresAtMs &&
            !string.Equals(owner.WorkerId, workerId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!_sessionQueues.TryGetValue(sessionId, out Queue<(BrokeredCommand Msg, int Attempts)>? q) || q.Count == 0)
        {
            return false;
        }

        foreach ((string activeSessionId, _, _, _) in _inFlight.Values)
        {
            if (string.Equals(activeSessionId, sessionId, StringComparison.Ordinal))
            {
                return false;
            }
        }

        (BrokeredCommand msg, int prevAttempts) = q.Dequeue();
        int currentAttempt = prevAttempts + 1;
        long until = nowMs + _lockDurationMs;
        string token = Guid.NewGuid().ToString("N");

        _sessionOwners[sessionId] = (workerId, until);
        _inFlight[token] = (sessionId, msg, currentAttempt, until);
        delivery = new LockedDelivery(msg, token, currentAttempt, until);
        return true;
    }

    public bool Complete(string lockToken, long nowMs)
    {
        ReclaimExpiredLocks(nowMs);
        return _inFlight.Remove(lockToken);
    }

    public void Abandon(string lockToken, long nowMs)
    {
        if (!_inFlight.Remove(lockToken, out (string SessionId, BrokeredCommand Msg, int Attempts, long LockedUntilMs) item))
        {
            return;
        }

        RequeueOrDeadLetter(item.SessionId, item.Msg, item.Attempts, "MaxDeliveryCountExceeded");
    }

    private void ReclaimExpiredLocks(long nowMs)
    {
        List<string> expired = new List<string>();
        foreach ((string token, (_, _, _, long until)) in _inFlight)
        {
            if (nowMs >= until)
            {
                expired.Add(token);
            }
        }

        foreach (string token in expired)
        {
            if (_inFlight.Remove(token, out (string SessionId, BrokeredCommand Msg, int Attempts, long LockedUntilMs) item))
            {
                RequeueOrDeadLetter(item.SessionId, item.Msg, item.Attempts, "LockExpiredMaxDeliveryExceeded");
            }
        }
    }

    private void RequeueOrDeadLetter(string sessionId, BrokeredCommand msg, int attempts, string reason)
    {
        if (attempts >= _maxDeliveryCount)
        {
            _deadLetterQueue.Add((msg, reason));
            return;
        }

        Queue<(BrokeredCommand, int)> oldQueue = _sessionQueues[sessionId];
        Queue<(BrokeredCommand, int)> rebuilt = new Queue<(BrokeredCommand, int)>(oldQueue.Count + 1);
        rebuilt.Enqueue((msg, attempts));
        while (oldQueue.Count > 0)
        {
            rebuilt.Enqueue(oldQueue.Dequeue());
        }

        _sessionQueues[sessionId] = rebuilt;
    }
}

file sealed class EventHubPartitionEpochGate
{
    private long _highestOwnerLevel = -1;
    private string? _activeConsumerId;

    public bool TryConnectReceiver(string consumerId, long ownerLevelEpoch)
    {
        if (ownerLevelEpoch < _highestOwnerLevel)
        {
            return false;
        }

        _highestOwnerLevel = ownerLevelEpoch;
        _activeConsumerId = consumerId;
        return true;
    }

    public bool TryReadNextBatch(string consumerId)
    {
        return string.Equals(_activeConsumerId, consumerId, StringComparison.Ordinal);
    }
}
```

---

## Section 09: Safe Deployment Practices, Stamps, and Sovereign Clouds

### Part A: Worked Questionnaire Answers

1. **Why one Azure Subscription per Deployment Stamp.** ARM token buckets (`15x` cap) and Key Vault transaction budgets (`5x` cap) are enforced at the **Subscription** boundary, not the Resource Group boundary. Subscription-per-stamp scales quotas linearly and isolates RBAC/blast radius to `1 / N` of tenants.
2. **Config & feature flags under `SDP`.** Flipping a global flag across all regions simultaneously bypasses ring bake gates and causes instant global outages; config and flags must roll out stamp-by-stamp and ring-by-ring identically to binaries.
3. **AZ and Regional Serialization.** Deploy to **one Availability Zone at a time** within a stamp, and separate waves across failover/paired regions by at least **`24 hours`**.
4. **Defeating the Quiet Weekend Trap.** A time-only bake gate passes when `0` requests hit a broken endpoint overnight. Require **all three** simultaneously: `ElapsedBakeTime >= MinBake`, **`ObservedRequestCount >= MinSamples`** (backed by synthetic canary transactions), and `Short/Long SLO BurnRate < MaxBurn`.
5. **Sovereign Cloud suffixes.** Public (`management.azure.com`, `login.microsoftonline.com`, `core.windows.net`, `vault.azure.net`) vs **US Gov** (`management.usgovcloudapi.net`, `login.microsoftonline.us`, `core.usgovcloudapi.net`, `vault.usgovcloudapi.net`) vs **China 21Vianet** (`management.chinacloudapi.cn`, `login.chinacloudapi.cn`, `core.chinacloudapi.cn`, `vault.azure.cn`).
6. **Sovereign-clean C# & Bicep.** Ban literal public domain suffixes in CI; inject full endpoint URIs from Bicep (`primaryEndpoints.blob`) and bind `TokenCredentialOptions.AuthorityHost` from environment config (`AzureAuthorityHosts`).

### Part B: Worked C# Solution (`Chapter09.cs`)

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter09
{
    [TestMethod]
    public void Sdp_promotion_gate_requires_both_bake_duration_and_sample_volume_and_halts_on_burn_spike()
    {
        RingPromotionPolicy policy = new RingPromotionPolicy(
            MinimumBakeTime: TimeSpan.FromHours(12),
            MinimumSampleCount: 10_000,
            MaxAllowedBurnRate: 2.0);

        // Quiet weekend trap: 14 hours elapsed, 0 burn, but only 12 requests observed -> MUST HOLD!
        (bool quietWeekendPromote, _) = SdpPromotionGate.EvaluateRingHealth(
            new RingDeploymentMetrics(TimeSpan.FromHours(14), ObservedRequestCount: 12, ShortWindowBurnRate: 0.0, LongWindowBurnRate: 0.0),
            policy);
        Assert.IsFalse(quietWeekendPromote);

        // High traffic, 0 burn, but only 2 hours elapsed -> MUST HOLD!
        (bool tooEarlyPromote, _) = SdpPromotionGate.EvaluateRingHealth(
            new RingDeploymentMetrics(TimeSpan.FromHours(2), ObservedRequestCount: 50_000, ShortWindowBurnRate: 0.0, LongWindowBurnRate: 0.0),
            policy);
        Assert.IsFalse(tooEarlyPromote);

        // Bake time and volume met, but short-window burn spiked to 4.5x -> ROLLBACK!
        (bool burnSpikePromote, string burnReason) = SdpPromotionGate.EvaluateRingHealth(
            new RingDeploymentMetrics(TimeSpan.FromHours(14), ObservedRequestCount: 50_000, ShortWindowBurnRate: 4.5, LongWindowBurnRate: 0.5),
            policy);
        Assert.IsFalse(burnSpikePromote);
        StringAssert.StartsWith(burnReason, "RollbackRequired", StringComparison.Ordinal);

        // All three gates healthy -> PROMOTE!
        (bool healthyPromote, _) = SdpPromotionGate.EvaluateRingHealth(
            new RingDeploymentMetrics(TimeSpan.FromHours(14), ObservedRequestCount: 50_000, ShortWindowBurnRate: 0.2, LongWindowBurnRate: 0.3),
            policy);
        Assert.IsTrue(healthyPromote);
    }

    [TestMethod]
    public void Sovereign_cloud_catalog_builds_air_gapped_endpoints_without_hardcoded_public_azure_domains()
    {
        SovereignCloudEndpoints usGov = SovereignCloudCatalog.Resolve("AzureUSGovernment");
        Assert.AreEqual("https://management.usgovcloudapi.net/", usGov.ArmEndpoint.ToString());
        Assert.AreEqual("https://login.microsoftonline.us/", usGov.EntraAuthorityHost.ToString());
        Assert.AreEqual(
            "https://stmeridiangov.blob.core.usgovcloudapi.net/",
            SovereignCloudCatalog.BuildBlobServiceUri(usGov, "stmeridiangov").ToString());

        SovereignCloudEndpoints china = SovereignCloudCatalog.Resolve("AzureChinaCloud");
        Assert.AreEqual("https://management.chinacloudapi.cn/", china.ArmEndpoint.ToString());
        Assert.AreEqual("vault.azure.cn", china.KeyVaultDnsSuffix);
    }
}

file sealed record RingDeploymentMetrics(
    TimeSpan ElapsedBakeTime,
    long ObservedRequestCount,
    double ShortWindowBurnRate,
    double LongWindowBurnRate);

file sealed record RingPromotionPolicy(
    TimeSpan MinimumBakeTime,
    long MinimumSampleCount,
    double MaxAllowedBurnRate = 2.0);

file static class SdpPromotionGate
{
    public static (bool CanPromote, string Reason) EvaluateRingHealth(
        RingDeploymentMetrics metrics,
        RingPromotionPolicy policy)
    {
        if (metrics.ShortWindowBurnRate >= policy.MaxAllowedBurnRate ||
            metrics.LongWindowBurnRate >= policy.MaxAllowedBurnRate)
        {
            return (false, "RollbackRequired: SLO burn rate exceeded safe threshold.");
        }

        if (metrics.ElapsedBakeTime < policy.MinimumBakeTime)
        {
            return (false, "Hold: Minimum bake duration not yet elapsed.");
        }

        if (metrics.ObservedRequestCount < policy.MinimumSampleCount)
        {
            return (false, "Hold: Insufficient traffic sample count to validate ring health.");
        }

        return (true, "Promote: Bake time, sample volume, and SLO health verified.");
    }
}

file sealed record SovereignCloudEndpoints(
    string CloudName,
    Uri ArmEndpoint,
    Uri EntraAuthorityHost,
    string StorageEndpointSuffix,
    string KeyVaultDnsSuffix);

file static class SovereignCloudCatalog
{
    public static SovereignCloudEndpoints Resolve(string cloudName)
    {
        return cloudName.ToUpperInvariant() switch
        {
            "AZURECLOUD" => new SovereignCloudEndpoints(
                "AzureCloud",
                new Uri("https://management.azure.com"),
                new Uri("https://login.microsoftonline.com"),
                "core.windows.net",
                "vault.azure.net"),
            "AZUREUSGOVERNMENT" => new SovereignCloudEndpoints(
                "AzureUSGovernment",
                new Uri("https://management.usgovcloudapi.net"),
                new Uri("https://login.microsoftonline.us"),
                "core.usgovcloudapi.net",
                "vault.usgovcloudapi.net"),
            "AZURECHINACLOUD" => new SovereignCloudEndpoints(
                "AzureChinaCloud",
                new Uri("https://management.chinacloudapi.cn"),
                new Uri("https://login.chinacloudapi.cn"),
                "core.chinacloudapi.cn",
                "vault.azure.cn"),
            _ => throw new ArgumentOutOfRangeException(nameof(cloudName), $"Unsupported cloud environment: {cloudName}")
        };
    }

    public static Uri BuildBlobServiceUri(SovereignCloudEndpoints env, string accountName)
    {
        return new Uri($"https://{accountName}.blob.{env.StorageEndpointSuffix}");
    }
}
```

---

## Section 10: Azure SDK for .NET Resiliency and KQL Observability

### Part A: Worked Questionnaire Answers

1. **Thread-safe non-disposable clients vs non-thread-safe DTOs.** Root `Azure.Core` clients are thread-safe Singletons sharing one static `SocketsHttpHandler` pool (so disposing them would tear down shared sockets); returned **model DTOs** (`KeyVaultSecret.Properties.Tags`) have unsynchronized collections and must not be mutated concurrently across threads.
2. **`HttpPipeline` order and the `100s` `NetworkTimeout` trap.** `Tracing -> Retry -> Per-Try NetworkTimeout -> BearerTokenAuth -> Transport`. Default `NetworkTimeout = 100s` across `4` attempts stalls callers for **`> 400s`** on blackholed sockets unless tightened (`2-5s`) on Data Plane paths.
3. **Idempotency and timeout retries.** When a socket times out (`OperationCanceledException`), the server may have already executed the mutation; retrying `PUT`/`GET` (or `POST` with an `Idempotency-Key`) is safe, whereas blindly retrying an unkeyed non-idempotent `POST` double-applies side effects! Always honor server `Retry-After` headers on `429/503`.
4. **`KQL` filter selectivity order.** Filter **`datetime` (`Timestamp`) first** to prune whole columnar extents via shard metadata, then **term-indexed string operators (`==`, `in`, `has`)**, then numeric predicates. `has` uses the inverted token index (`>= 4` char terms), whereas `contains` decompresses and substring-scans every row.
5. **Pre-filtering `dynamic` JSON with `has`.** `where DynamicCol has "0x80072EE2" | where DynamicCol.ErrorCode == "0x80072EE2"` uses the shard term index to skip `99.99%` of extents before paying CPU to `parse_json` surviving rows.
6. **`KQL` joins, shuffle keys, and `arg_max` + `leftanti`.** Put the **smallest table on the left** of `join` (use `lookup` or `hint.strategy=broadcast` when `<= 100 MB`, and `hint.shufflekey=<key>` when `> 1M` keys). `summarize arg_max(Timestamp, *) by Id` deduplicates state logs to latest state, and `join kind=leftanti` isolates started operations missing a terminal completion event.

### Part B: Worked C# Solution (`Chapter10.cs`)

```csharp
namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter10
{
    [TestMethod]
    public async Task Pipeline_honors_server_retry_after_on_429_and_refuses_unsafe_retry_on_non_idempotent_timeout()
    {
        ScriptedTransport idempotentTransport = new ScriptedTransport(
        [
            _ => Task.FromResult(new SimulatedHttpResponse(429, RetryAfterSeconds: 7)),
            _ => Task.FromResult(new SimulatedHttpResponse(200))
        ]);

        ResilientHttpPipeline pipeline = new ResilientHttpPipeline(
            idempotentTransport,
            maxRetries: 3,
            baseDelay: TimeSpan.FromMilliseconds(500),
            perTryTimeout: TimeSpan.FromMilliseconds(50));

        SimulatedHttpResponse ok = await pipeline.ExecuteAsync(new SimulatedHttpRequest("PUT", "/blobs/b1", IsIdempotent: true));
        Assert.AreEqual(200, ok.StatusCode);
        Assert.HasCount(1, pipeline.RecordedBackoffDelays);
        // Server Retry-After (7s) overrides the 0.5s initial exponential delay!
        Assert.AreEqual(TimeSpan.FromSeconds(7), pipeline.RecordedBackoffDelays[0]);

        // Non-idempotent POST that hits per-try network timeout MUST NOT retry blindly (risk of double-billing/double-apply!)
        int postAttempts = 0;
        ScriptedTransport hangingTransport = new ScriptedTransport(
        [
            async ct =>
            {
                postAttempts++;
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new SimulatedHttpResponse(200);
            }
        ]);

        ResilientHttpPipeline nonIdemPipeline = new ResilientHttpPipeline(
            hangingTransport,
            maxRetries: 3,
            baseDelay: TimeSpan.FromMilliseconds(10),
            perTryTimeout: TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsExactlyAsync<TimeoutException>(
            () => nonIdemPipeline.ExecuteAsync(new SimulatedHttpRequest("POST", "/charges", IsIdempotent: false)));
        Assert.AreEqual(1, postAttempts);
    }

    [TestMethod]
    public void Kusto_shard_and_term_index_planner_skips_extents_by_time_and_token_before_parsing_json()
    {
        KustoExtent[] extents =
        [
            // Extent 0: outside time window (old shard) -> skipped by datetime min/max without touching terms or JSON!
            new KustoExtent(MinTimeHour: 1, MaxTimeHour: 2, Terms: ["0x80072EE2"], RawRows: [("0x80072EE2", 1)]),
            // Extent 1: inside time window [10..11], but lacks term "0x80072EE2" -> skipped by inverted term index!
            new KustoExtent(MinTimeHour: 10, MaxTimeHour: 11, Terms: ["HealthyOk"], RawRows: [("HealthyOk", 10)]),
            // Extent 2: inside time window AND contains term -> ONLY this extent runs JSON extraction!
            new KustoExtent(MinTimeHour: 10, MaxTimeHour: 11, Terms: ["0x80072EE2", "Other"], RawRows: [("Other", 10), ("0x80072EE2", 11)])
        ];

        (int matches, int jsonRowsParsed) = KustoSelectiveExecutor.QueryRareError(
            extents,
            minQueryHour: 10,
            targetErrorCode: "0x80072EE2");

        Assert.AreEqual(1, matches);
        Assert.AreEqual(2, jsonRowsParsed); // Parsed only the 2 rows in Extent 2!
    }
}

file readonly record struct SimulatedHttpRequest(string Method, string Path, bool IsIdempotent);

file readonly record struct SimulatedHttpResponse(int StatusCode, int? RetryAfterSeconds = null);

file interface IPipelineTransport
{
    Task<SimulatedHttpResponse> SendAsync(SimulatedHttpRequest request, CancellationToken cancellationToken);
}

file sealed class ScriptedTransport : IPipelineTransport
{
    private readonly IReadOnlyList<Func<CancellationToken, Task<SimulatedHttpResponse>>> _steps;
    private int _idx;

    public ScriptedTransport(IReadOnlyList<Func<CancellationToken, Task<SimulatedHttpResponse>>> steps)
    {
        _steps = steps;
    }

    public Task<SimulatedHttpResponse> SendAsync(SimulatedHttpRequest request, CancellationToken cancellationToken)
    {
        int current = Math.Min(_idx++, _steps.Count - 1);
        return _steps[current](cancellationToken);
    }
}

file sealed class ResilientHttpPipeline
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

file sealed record KustoExtent(
    int MinTimeHour,
    int MaxTimeHour,
    HashSet<string> Terms,
    IReadOnlyList<(string ErrorCodeJsonField, int Hour)> RawRows);

file static class KustoSelectiveExecutor
{
    public static (int MatchCount, int JsonRowsParsed) QueryRareError(
        ReadOnlySpan<KustoExtent> extents,
        int minQueryHour,
        string targetErrorCode)
    {
        int matches = 0;
        int parsed = 0;

        foreach (KustoExtent extent in extents)
        {
            // Step 1: Shard-level datetime pruning
            if (extent.MaxTimeHour < minQueryHour)
            {
                continue;
            }

            // Step 2: Inverted term-index pre-filter (`where DynamicCol has targetErrorCode`)
            if (!extent.Terms.Contains(targetErrorCode))
            {
                continue;
            }

            // Step 3: Parse JSON only on surviving candidate extents
            foreach ((string err, int hr) in extent.RawRows)
            {
                parsed++;
                if (hr >= minQueryHour && string.Equals(err, targetErrorCode, StringComparison.Ordinal))
                {
                    matches++;
                }
            }
        }

        return (matches, parsed);
    }
}
```

---

## Section 11: Capstone: Designing `Microsoft.Meridian` End to End

### Part A: Worked Questionnaire Answers

1. **Control Plane vs Statically Stable Data Plane.** ARM + Meridian RP (`99.9%`, `PC/EC`) handles workspace/policy CRUD asynchronously (`HTTP 201/202` + `Azure-AsyncOperation`) and publishes snapshots + deltas into each stamp's local `ZRS` storage. Stamp AKS gateways (`99.99%`, `PA/EL`) evaluate policies from local RAM and cached tokens/DEKs with **zero synchronous calls to the Control Plane**.
2. **Why `ZRS` + Zone-Redundant Cosmos DB in `italynorth`.** `italynorth` is a modern 3-AZ Azure region **without a paired region** (where `GRS`/`GZRS` do not exist), and `ZRS` guarantees `RPO = 0` synchronous survival across single-datacenter/AZ failures.
3. **Dark Stamp Networking (`Private Link` + `Front Door` + `NAT Gateway`).** Each stamp exposes an Internal Standard LB behind a **Private Link Service** (`0` public ingress IPs): customer VNets connect via Private Endpoints (`privatelink.*` DNS with `NxDomainRedirect` fallback), roaming agents enter via **Azure Front Door Premium**'s managed Private Endpoint, and outbound webhooks egress via **NAT Gateway** (`64,512` ports/IP).
4. **`800K/s` throughput under `RSA-4096 HSM` `CMK` (`25 ops/s` limit) + `15m` revocation.** Coalescers wrap one `AES-256-GCM` `DEK` per workspace every 5 minutes against the **versionless `CMK` URI** (`0.003 ops/sec` per workspace) and cache unwrapped `DEK`s keyed by versioned `KeyId` with a hard `15-minute` TTL.
5. **Storage & Messaging engine alignment.** **3-level HPK Cosmos DB** (`workspaceId/clusterId/findingId`) scales mega-tenants past `20 GB` while keeping tenant queries targeted; **Event Hubs + Capture** ingests `800K/s` streams and writes Parquet to `ZRS` ADLS Gen2; **Service Bus Sessions** serialize per-workspace provisioning sagas (`SessionId = workspaceId`, `MessageId = opId`) with `$DeadLetterQueue` isolation.
6. **Tier-4 `MRG` isolation & `AzureUSGovernment`.** Regulated banking/defense workspaces reconcile dedicated stamp containers/storage inside a customer-owned **Managed Resource Group** protected by a `denyAssignment` via secretless cross-tenant RBAC delegation, while `SovereignCloudCatalog` + Bicep URI injection run the identical container binary in `AzureUSGovernment`.

### Part B: Worked C# Solution (`Chapter11.cs`)

```csharp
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
```
