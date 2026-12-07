# Running services, chapter 2: lose a node and watch two recovery loops

Bookshelf is running on machines A and B. C is powered on but idle. A load balancer sends new connections to healthy copies.
The team wants two copies on different machines even after B fails. Nobody wants a pager alert whose only instruction is "start Bookshelf on C."
This is the job of an **orchestrator**, software that keeps workloads running on a group of machines, called a *cluster*. A machine in it is a *node*.

## Desired state isn't an instruction you execute once

Compare "start a copy on B now" with "keep two healthy copies on separate nodes."
The first is a command that can complete yesterday and be irrelevant today. The second is a condition the team still wants tomorrow.
The orchestrator records that **desired state**, observes what's actually running, and acts when the two don't match.
That repeated comparison is called **reconciliation**. It needs both a source of observations and authority to start a workload.
A load balancer can observe failures too, but usually can't create a process. It solves a different part of recovery.

Here is one possible timeline, not a set of timing guarantees:

```text
1  B loses power. A reader connected to B may see an error.
2  The entry point stops choosing B after failed health checks. New connections go to A.
3  The orchestrator concludes B is unavailable. It chooses C to restore the missing copy.
4  C starts Bookshelf. Configuration is loading; its process exists but is not ready.
5  C reports ready. The routing layer includes it. New connections can use A or C.
```

Steps 2 and 3 need not happen in that order. Routing and placement use different observations and may detect the failure at different times.
Nor does a missed heartbeat prove that B has been destroyed: it could be isolated by a network fault.
For a stateless read service, temporarily running an extra copy needn't corrupt the books. For a service that owns the only right to record a loan,
starting a new writer while an old writer still believes it is in charge would be dangerous.
That is one reason the [Service Fabric book](../service-fabric/README.md) spends a chapter on stateful replicas.

## A recovery can be correct and still not finish

Suppose C has room for only 1 GB of reserved memory and Bookshelf needs 2 GB. The orchestrator may report that a copy is missing but cannot be placed.
Restarting the platform would not manufacture capacity. Likewise, a third machine in the wrong location may not meet the placement rule.
"Keep two copies" describes a goal; it isn't a guarantee independent of resources, failure detection, or startup time.

There's also a capacity question from the reader's point of view. If each copy can handle 60 reads per second and traffic is 90,
the two healthy copies have room to spare together. During the gap before C is ready, A alone does not.
A system can keep accepting connections throughout an incident and still fail its readers by making them wait too long.

**Try it.** One incident has two running processes but one ready backend. Another has two ready backends on the same machine.
Which evidence would convince you the service can withstand that machine's loss?

<details><summary>Reason it through</summary>

Neither snapshot is sufficient. For the first, check why the other process isn't ready and where the ready one lives.
For the second, both backends share the failed component. Look for ready copies on independent machines, a routing path to a survivor,
and enough surviving capacity for the expected traffic. A raw process count answers none of those questions by itself.

</details>

**Next:** [Release a new version](./03-release-a-new-version.md) · [Book contents](./README.md).
