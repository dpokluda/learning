namespace PrincipalEngineerDrills;

[TestClass]
public sealed class Chapter22
{
    [TestMethod]
    public void Tail_based_trace_sampler_routes_same_trace_to_same_collector_and_retains_all_errors_and_outliers()
    {
        TailBasedTraceSampler sampler = new TailBasedTraceSampler(
            slowLatencyThresholdMs: 200,
            baselineSampleProbability: 0.0); // 0% baseline proves retention is purely error/latency-driven here

        string traceId = "4bf92f3577b34da6a3ce929d0e0e4736";
        int collectorFromGateway = TailBasedTraceSampler.SelectCollectorNode(traceId, collectorCount: 16);
        int collectorFromWorker = TailBasedTraceSampler.SelectCollectorNode(traceId, collectorCount: 16);
        Assert.AreEqual(collectorFromGateway, collectorFromWorker);

        TraceSpanRecord[] healthyFastTrace =
        [
            new TraceSpanRecord(traceId, "span-1", DurationMs: 12, IsError: false),
            new TraceSpanRecord(traceId, "span-2", DurationMs: 8, IsError: false)
        ];
        Assert.IsFalse(sampler.ShouldRetainTrace(healthyFastTrace));

        TraceSpanRecord[] downstreamErrorTrace =
        [
            new TraceSpanRecord(traceId, "span-1", DurationMs: 15, IsError: false),
            new TraceSpanRecord(traceId, "span-2", DurationMs: 4, IsError: true)
        ];
        Assert.IsTrue(sampler.ShouldRetainTrace(downstreamErrorTrace));

        TraceSpanRecord[] tailLatencyTrace =
        [
            new TraceSpanRecord(traceId, "span-1", DurationMs: 245, IsError: false),
            new TraceSpanRecord(traceId, "span-2", DurationMs: 190, IsError: false)
        ];
        Assert.IsTrue(sampler.ShouldRetainTrace(tailLatencyTrace));
    }

    [TestMethod]
    public void Multi_window_slo_burn_rate_alerts_during_active_outage_and_clears_promptly_after_recovery()
    {
        const double slo = 0.999; // 0.1% monthly error budget

        // Active 5% error outage across both 1h (e.g., 6m into spike -> 0.5% 1h avg = 5x, or sustained 2% 1h avg = 20x) and 5m (5% = 50x)
        (bool pageDuringOutage, double longBurnActive, double shortBurnActive) =
            SloBurnRateEvaluator.EvaluateMultiWindowPage(
                sloTarget: slo,
                longWindowErrors: 2_000,
                longWindowTotal: 100_000,
                shortWindowErrors: 500,
                shortWindowTotal: 10_000,
                burnRateThreshold: 14.4);

        Assert.IsTrue(pageDuringOutage);
        Assert.AreEqual(20.0, longBurnActive, delta: 0.001);
        Assert.AreEqual(50.0, shortBurnActive, delta: 0.001);

        // 10 minutes after rollback: 1h window still holds the historical 2,000 errors (20x burn),
        // but 5m confirmation window has 0 errors (0x burn) -> alert stops paging immediately!
        (bool pageAfterRecovery, double longBurnRecovered, double shortBurnRecovered) =
            SloBurnRateEvaluator.EvaluateMultiWindowPage(
                sloTarget: slo,
                longWindowErrors: 2_000,
                longWindowTotal: 100_000,
                shortWindowErrors: 0,
                shortWindowTotal: 10_000,
                burnRateThreshold: 14.4);

        Assert.IsFalse(pageAfterRecovery);
        Assert.AreEqual(20.0, longBurnRecovered, delta: 0.001);
        Assert.AreEqual(0.0, shortBurnRecovered, delta: 0.001);
    }
}

file readonly record struct TraceSpanRecord(
    string TraceId,
    string SpanId,
    int DurationMs,
    bool IsError);

file sealed class TailBasedTraceSampler
{
    private readonly int _slowLatencyThresholdMs;
    private readonly uint _baselineSampleCeiling;

    public TailBasedTraceSampler(int slowLatencyThresholdMs, double baselineSampleProbability)
    {
        _slowLatencyThresholdMs = slowLatencyThresholdMs;
        _baselineSampleCeiling = (uint)(baselineSampleProbability * uint.MaxValue);
    }

    public static int SelectCollectorNode(string traceId, int collectorCount)
    {
        uint hash = HashTraceId(traceId);
        return (int)(hash % (uint)collectorCount);
    }

    public bool ShouldRetainTrace(ReadOnlySpan<TraceSpanRecord> completedTraceSpans)
    {
        if (completedTraceSpans.IsEmpty)
        {
            return false;
        }

        foreach (TraceSpanRecord span in completedTraceSpans)
        {
            if (span.IsError || span.DurationMs >= _slowLatencyThresholdMs)
            {
                return true;
            }
        }

        uint hash = HashTraceId(completedTraceSpans[0].TraceId);
        return hash < _baselineSampleCeiling;
    }

    private static uint HashTraceId(string traceId)
    {
        uint h = 2166136261u;
        foreach (char c in traceId)
        {
            h ^= c;
            h *= 16777619u;
        }

        return h;
    }
}

file static class SloBurnRateEvaluator
{
    public static (bool ShouldPage, double LongBurnRate, double ShortBurnRate) EvaluateMultiWindowPage(
        double sloTarget,
        long longWindowErrors,
        long longWindowTotal,
        long shortWindowErrors,
        long shortWindowTotal,
        double burnRateThreshold = 14.4)
    {
        double errorBudget = 1.0 - sloTarget;
        double longErrorRatio = longWindowTotal == 0 ? 0.0 : (double)longWindowErrors / longWindowTotal;
        double shortErrorRatio = shortWindowTotal == 0 ? 0.0 : (double)shortWindowErrors / shortWindowTotal;

        double longBurn = longErrorRatio / errorBudget;
        double shortBurn = shortErrorRatio / errorBudget;

        bool shouldPage = longBurn >= burnRateThreshold && shortBurn >= burnRateThreshold;
        return (shouldPage, longBurn, shortBurn);
    }
}
