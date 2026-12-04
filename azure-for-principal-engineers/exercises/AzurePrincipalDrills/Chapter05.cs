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
