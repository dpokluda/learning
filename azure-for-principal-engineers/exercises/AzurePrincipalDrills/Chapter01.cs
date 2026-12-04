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
