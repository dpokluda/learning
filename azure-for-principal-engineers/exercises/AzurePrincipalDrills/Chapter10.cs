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
