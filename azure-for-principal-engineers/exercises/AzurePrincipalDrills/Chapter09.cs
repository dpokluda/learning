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
