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
