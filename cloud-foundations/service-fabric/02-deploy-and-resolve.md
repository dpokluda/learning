# Service Fabric foundations, chapter 2: deploy a version, then call it

Our target is the [healthy cluster from chapter 1](./01-read-a-healthy-cluster.md): two stateless `Api` instances and a stateful `Loans` service.
How do we get there starting with a build? There are three distinct accomplishments: the cluster knows a version exists, it has been asked to run a named service,
and that service has a reachable endpoint. A green check at the first boundary says little about the other two.

## Follow the package until something is running

Suppose the release produces this application package. The second service package for `Loans` is omitted here.

```text
Bookshelf/
  ApplicationManifest.xml       BookshelfType version 1; imports the catalog service package
  CatalogPkg/
    ServiceManifest.xml         declares CatalogType, its packages, entry point, and endpoints
    Code/                       the executable and its supporting files
    Config/                     versioned configuration supplied with the package
    Data/                       optional static files shipped with this version
```

`Data/` can contain a bundled lookup table. It is **not** where the cluster puts today's loan transactions.
These are *types* and *versions*: a reproducible description of what can be run. Uploading the package to the **Image Store** makes the artifacts available to the cluster.
The name predates the usual association with container images; this .NET executable need not be a container.
Registering the application type provisions the version. Neither uploading nor registering is a request to create a production application instance.

Now create the **named application** `fabric:/Bookshelf` from `BookshelfType` version 1.
Its services can be declared as defaults in the application manifest or created explicitly. Either way, the runtime needs a named service description:
`fabric:/Bookshelf/Api`, of `CatalogType`, one partition, two stateless instances, and any placement constraints.
A staging application can use the same type version with another name and configuration without sharing the production instances.

The **Cluster Manager (CM)** is responsible for that application lifecycle. The **Failover Manager (FM)** tracks the service's requested and actual instance or replica configuration.
The CRM's placement logic considers which nodes satisfy the constraints and have room. Suppose A and B are chosen for the two API instances.
The **Hosting** subsystem on each node obtains the required package and activates its code. In a Reliable Service the service host registers the service type,
and the runtime creates the service object and opens its communication listener. A listener might host ASP.NET Core over HTTP; Service Fabric does not prescribe the application's wire format.

These are responsibility boundaries, not a synchronous call stack. Imagine that the image is present and the named service exists, but its placement rule requires a node type the cluster doesn't have.
You can have a valid package and a valid name indefinitely without a single serving instance. Conversely, if the instances are placed but the listener fails to open,
adding nodes is unlikely to repair a bad certificate or port configuration.

## Follow a read without retracing the deployment

Take a catalog request once A and B are ready. The team has configured an HTTP gateway that understands Service Fabric service resolution.
The gateway receives the reader's URL. It resolves `fabric:/Bookshelf/Api` using the cluster's naming and service-resolution facilities, selects an endpoint, and calls the listener.
For this stateless singleton partition either instance can answer. In .NET, `ServicePartitionResolver` is one way to obtain this information;
a Service Fabric-aware proxy can perform resolution on behalf of a client instead. A `fabric:/` name is not a DNS hostname the browser automatically understands.

```text
Release path:   release -> Image Store / CM -> service configuration -> placement -> Hosting on A and B
Discovery:      gateway -> resolve fabric:/Bookshelf/Api -> endpoint for A or B
Request path:   reader -> gateway -> API listener on A -> Blob Storage
```

The gateway can cache the resolved endpoint. Neither CM, FM, CRM, nor the Image Store is a proxy for the book bytes.
A client with a usable cached address can sometimes continue calling a running instance during a discovery problem; a cold client that must resolve the name may fail.
Caching trades lookup work for the possibility of a stale address. The client must be able to re-resolve after an appropriate failure, with bounded retries.
Whether it's safe to repeat the *operation* is a separate application question. A catalog read and an unconfirmed loan are not interchangeable.

## In Azure: a provisioned cluster that cannot return a book

Imagine taking over this release. The cluster deployment is green, but the library's acceptance check fails. Start with one failing request, not the cluster's overall health color.
The following are illustrative, correlated observations from **three different views** of the same deployment, not output captured from a live subscription.

| Where you look | What you find | What remains unknown |
| --- | --- | --- |
| Azure portal, managed cluster and node types | The `Microsoft.ServiceFabric/managedClusters` resource finished provisioning. The expected workload node type exists. | Whether `BookshelfType` was registered, has running instances, or has ever received a reader's request. |
| Service Fabric Explorer, `fabric:/Bookshelf` | The intended application version is deployed. The API partition has ready instances on A and B. Service resolution returns their listener addresses. | Whether this gateway uses those addresses, or either instance can read the catalog. |
| Gateway, API, and Blob request diagnostics | The gateway chose B for request R17. B logged `GET /books/42` and the storage request ID. The corresponding Blob read returned `403 AuthorizationPermissionMismatch` for the expected account. | Which permission was missing and why. A generic 403 on its own would not prove an RBAC problem. |

The last row changes the investigation. R17 reached B's code; the failure was on **B's outbound call**, not on the reader's connection to the gateway.
In this deployment Bookshelf has an *application* managed identity bound to its service package. The runtime can request a Storage token for that identity.
Compare the requester identity recorded for the Blob operation with that binding, then inspect its **Storage Blob Data Reader** assignment and effective scope on `books`.
Suppose the assignment still belongs to the identity of the retired staging application. That explains all three views without contradicting any of them.
A third API instance with the same binding would fail the same way. Giving the gateway or the human reader more rights changes the wrong caller.

Change one observation to check your model: if SFX showed the same ready instances but **neither logged R17**, the blob grant would no longer be the first place to look.
Compare the endpoint actually selected by the gateway with fresh resolution, then check reachability to that listener.
The point isn't a rule that says "check storage for a 403." It's knowing what one request has already proved before changing the system.
See [application managed identity on Service Fabric managed clusters](https://learn.microsoft.com/azure/service-fabric/how-to-managed-cluster-managed-identity-service-fabric-app-code) for the identity boundary.

## Where the programming model fits

A **Reliable Service** integrates the code with the runtime's instance or replica lifecycle; the *stateless* model doesn't by itself replicate your application data.
A **stateful Reliable Service** can also use platform-managed replicated state, as we'll do next.
**Reliable Actors** layer an actor ID, activation, state management, and turn-based concurrency on that stateful foundation; an actor is not a dedicated node or replica.
An existing executable or container can also be hosted without rewriting it as a Reliable Service. Hosting gives it placement and lifecycle management, not automatic transactional storage for its files.
When an architecture says "runs on Service Fabric," the useful follow-up is *which programming model, and who owns the durable state?*

**Try it.** The application type is registered, `fabric:/Bookshelf/Api` exists, and the gateway's fresh resolution returns no usable endpoint.
What two observations would distinguish a placement problem from an application startup problem?

<details><summary>Reason it through</summary>

Inspect the service partition's instance inventory and placement health first. With zero placed instances and an unsatisfied constraint, no node has a listener to publish.
If A and B have assigned instances, inspect their deployed service packages and activation/listener health. That is a different boundary from selecting the nodes.
If fresh resolution works but just one gateway uses an old endpoint, compare the gateway's cached result and re-resolution behavior before changing the service.

</details>

**Next:** [Record a loan](./03-record-a-loan.md).
References: [application model](https://learn.microsoft.com/azure/service-fabric/service-fabric-application-model) and
[Reliable Services communication](https://learn.microsoft.com/azure/service-fabric/service-fabric-reliable-services-communication). [Book contents](./README.md).
