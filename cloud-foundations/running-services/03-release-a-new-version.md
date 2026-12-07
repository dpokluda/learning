# Running services, chapter 3: release a new version without losing the service

The team needs to replace Bookshelf v1 with v2 while readers keep using it. That is partly the same problem as losing B:
traffic must leave one copy and find another. The important difference is that the team controls the order and can stop if the new copy is bad.
Think through the change before calling it a *rolling update*.

## Running, ready, and useful

Start v2 on spare node C. The process opens its port immediately but needs a few seconds to load its configuration.
A **readiness check** asks "should this copy be sent new traffic now?" Returning *not ready* during that interval is honest and doesn't mean the process is broken.
A **liveness check** asks a narrower question: "is this process stuck in a way that restarting it can repair?"
A failure of the shared storage account is a bad reason to restart every copy. It would add simultaneous restarts to an outage you already had.

When C is ready, let some traffic reach it and observe a real book lookup. Once it is serving successfully, stop sending *new* connections to A.
Give existing requests time to finish before ending A's process. That waiting period is called *draining*.
It reduces interrupted requests; it doesn't guarantee that an infinitely slow request will finish.
Repeat with B only after you know the service can carry traffic without A. If you have no spare capacity, you must choose explicitly between temporarily running fewer copies
and providing room for another. An update policy doesn't remove that tradeoff.

## An update is a period when two versions coexist

Suppose v1 stores a description as `{"title":"Orbit"}`. Version 2 wants `{"displayTitle":"Orbit"}`.
The release engineer proposes overwriting all files just before starting v2. Both versions will be healthy processes, but during the update v1 will read files it can't interpret.
The platform's ability to replace processes safely doesn't make incompatible readers and writers compatible.

A safer sequence starts with a reader that understands both shapes. Deploy it while the publisher still writes the old shape.
Only after all readers understand the new field should the publisher rely on the new shape.
Keep the old representation as long as an older reader might need to return during rollback.
The exact migration depends on the data, but the question is always practical: *can the oldest reader that might still receive traffic understand what is being written now?*

**Try it.** You have rolled v2 to C only. Its local `/live` check passes, but book lookups routed to C fail; the same books work through A.
Should you restart all nodes, continue the rollout, or hold it? What would you compare before changing the data?

<details><summary>Reason it through</summary>

Hold the rollout; don't replace the known working copies while the difference is unexplained.
Compare one failing request on C with a successful one on A: deployed version, effective configuration, caller identity, and the bytes each received.
If both fetched the same old-format JSON but only C failed while parsing it, the compatibility hypothesis fits.
Removing C from traffic can protect readers while you fix it. Rolling back the executable alone would not undo a destructive rewrite of the shared files.

</details>

**Next:** [Choose an Azure host by its unit of work](./04-choose-an-azure-host.md). [Book contents](./README.md).
