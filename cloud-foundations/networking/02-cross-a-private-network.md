# Networking foundations, chapter 2: cross a private network

The library decides that only employees should use Bookshelf. One proposal is to give the front end a private IP address.
That changes *which networks* can reach it. It doesn't tell Bookshelf *which employee* is calling.
To see why, put addresses on a drawing and try to get a packet from one side to the other.

```text
Employee laptop -- company VPN -- Azure virtual network 10.2.0.0/16
                                  |
                                  +-- front-end subnet: 10.2.1.0/24
                                  |     internal load balancer: 10.2.1.10
                                  +-- app subnet:       10.2.2.0/24
                                  |     API machine: 10.2.2.20
                                  +-- endpoint subnet:  10.2.3.0/24
                                        storage private endpoint: 10.2.3.7
```

## What has to happen from home?

A **virtual network** (VNet) gives your Azure resources an address space and network connectivity. A **subnet** is a slice of that address space.
The `/24` here means addresses in that subnet share the first 24 bits; in this example the first three numbers match.
The subnets give us places to attach routing and filtering rules. They are not walls by themselves.

At home, the laptop needs DNS that resolves the Bookshelf name to `10.2.1.10`, and a **route** to the network containing that address.
Private ranges are reused by organizations all over the world; the public internet doesn't deliver a packet to your company's private `10.2.1.10`.
The VPN supplies a path into the connected company network. A route tells the laptop to use that path for the Azure address range.
If a firewall or an Azure network security group filters the traffic, its rules must also permit the connection and the return traffic must have a path.
Changing DNS alone gives you an address, not those other conditions.

The load balancer now forwards a connection to `10.2.2.20`. Nothing says "employee" in that packet merely because it arrived over a VPN.
If Alice may see unpublished books and Ben may not, Bookshelf still needs identities and an application-level permission decision.

## What about the storage connection?

The API, not the laptop, needs to read storage. A **private endpoint** gives the Blob service a private IP in the VNet.
The bytes remain in Azure Storage; they haven't moved into a file server on the endpoint subnet.
With private DNS configured, the API can still call the usual storage hostname, but from its network that name resolves to `10.2.3.7`.
Keeping the hostname matters: it is the name the client uses for TLS. Replacing it in application settings with a raw IP isn't equivalent.

Creating the private endpoint doesn't automatically turn off access at storage's public endpoint.
If "private only" is a requirement, configure public network access separately and check the result from both an intended client and an outside location.
Even on the private path, storage still checks whether this API is allowed to read the blob.

## Three ways of connecting that look similar on a diagram

**VNet peering** connects address spaces so resources in two VNets can route to each other, subject to address planning, routes, and filtering.
It is useful when your application needs network connectivity to a collection of resources on the other side. Peering A to B and B to C doesn't automatically make A and C transitively connected.
**VNet integration** is product-specific: for example, an App Service web app can use integration to send *outbound* traffic into a VNet.
That doesn't make the app's *incoming* web endpoint private. A **private endpoint** exposes a particular service privately to consumers; it doesn't join their entire networks.
For a service your team publishes behind a supported load balancer, **Private Link Service** is the provider side of that last arrangement.
For Blob Storage, Azure supplies the service side. You don't deploy a Private Link Service of your own just to read a private blob.

When a diagram says "the app is on the VNet," replace that sentence with a direction and a destination. Does a reader need to reach a private app,
or does a publicly reachable app need a private route to storage? Those requirements lead to different configurations.

**Try it.** The employee connects the VPN. Bookshelf receives the request, but the API's log shows that the storage hostname resolved to a **public** IP.
The account allows only private network access. Which DNS view should the team investigate: the employee's or the API machine's?

<details><summary>Reason it through</summary>

Investigate resolution from the API machine. The employee's lookup found Bookshelf; it was not used for the storage call.
Check how the app network's resolver learns the private endpoint record. A developer seeing the correct address from another subnet is useful comparison evidence,
not proof that the failing machine used the same answer.

</details>

**Next:** [Find the broken hop](./03-find-the-broken-hop.md) · [Book contents](./README.md).
