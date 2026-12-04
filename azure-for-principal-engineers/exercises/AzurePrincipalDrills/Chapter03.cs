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
