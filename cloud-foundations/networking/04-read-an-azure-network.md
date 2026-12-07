# Networking foundations, chapter 4: read an Azure network from both ends

An Azure review often names several things that "route traffic." They aren't interchangeable. Before choosing one, identify the connection being accepted,
whether the component understands HTTP, and where the next connection starts. In this deployment a regional **Application Gateway** fronts two Bookshelf VMs.
Storage has a private endpoint. The app also calls a public partner webhook. These are three paths, not one network policy.

```text
Reader -> Application Gateway HTTPS listener -> rule / backend pool -> API VM
API VM -> Blob hostname resolved privately -> private endpoint -> Blob service
API VM -> public partner hostname -> subnet's NAT Gateway -> partner
```

## Walk the inbound path

The Application Gateway listener accepts the site's hostname and port. A request-routing rule associates the listener with a backend pool and backend settings.
Those settings specify how the gateway connects onward, including the protocol and port. In this design the gateway terminates client TLS and opens a separate HTTPS
connection to the selected backend. A valid certificate presented to the browser doesn't prove the gateway trusts the certificate presented by a backend.
A probe assesses the backend from the gateway's perspective; its host, path, and expected status must match what the backend actually serves.

A regional **Azure Load Balancer** can distribute TCP connections without understanding `/books/42`; it's appropriate when decisions don't need HTTP semantics.
**Azure Front Door** can accept HTTP traffic at Microsoft's global edge and select a regional origin. **API Management** can apply API-specific policies such as token validation or quotas.
You don't need all four for one API. An architecture that has both Front Door and a regional gateway should have a reason for each selection:
for example, *which region* at the edge, then *which application* within the region.

## Walk the outbound paths

The VM resolves the normal blob hostname to the private endpoint's address through the DNS configuration visible to the app subnet.
A network security group (NSG) filters permitted flows; routing chooses a path. An NSG rule can allow port 443 without supplying a route or granting a blob data role.
For the partner webhook the destination instead resolves publicly. In this design a **NAT Gateway** supplies outbound source network address translation (**SNAT**):
the partner sees a public source address rather than the VM's private address. It doesn't act as the site's incoming application gateway.
The paths differ even though both clients happen to make HTTPS requests on port 443.

## In Azure: backend health looks worse than application health

After a configuration release the gateway returns `502` and no new book requests reach either VM.
In the gateway's **Backend health** view both targets are *Unhealthy*. Details show that the configured probe `GET /ready` received `404` from both.
Application logs on both VMs record that probe, while an internal caller reaching the intended listener directly still gets book 42.
These are illustrative observations, not evidence from a live gateway.

The probe completed an HTTP exchange. A total break in the gateway-to-VM route is a poor explanation for that `404`.
Compare the probe path and host with the released API and backend settings. A mismatched probe can exclude otherwise capable VMs, leaving no eligible target.
The internal success isn't proof that reader traffic works; it bypassed the very component that refused to forward it.
If the probe instead reported a TLS name mismatch, investigate the backend hostname and certificate before changing a path the gateway hasn't yet sent.

## Readiness check: interpret a private origin and a public webhook

The [Meridian networking diagram](../../azure-essentials/03-networking-ingress-and-private-connectivity.md) uses Front Door with a private origin path,
private endpoints for dependencies, and a NAT Gateway for outbound partner traffic. An engineer proposes adding the NAT public IP to Blob Storage's public firewall
because a worker cannot read storage. The same worker successfully delivers webhooks. Which observation would support or contradict that fix?

<details><summary>Reason it through</summary>

First resolve the **blob hostname from the failing worker** and compare it with the approved private endpoint IP. Verify the destination actually used by that connection.
On the intended private path the public NAT address isn't the source identity to allow on storage's public endpoint.
Webhook success supports the separate public-egress path; it says nothing about private DNS, the private endpoint connection, or permission to read blobs.
If the worker is actually using a public destination, that is evidence of a design/configuration mismatch, not a reason to silently reopen public access.
Check the private DNS zone link or forwarding path first. If it reaches storage privately and receives a data authorization error, switch to the [identity model](../identity/README.md).

</details>

**Go deeper:** [Ingress, private connectivity, and SNAT](../../azure-essentials/03-networking-ingress-and-private-connectivity.md).
References: [Application Gateway configuration](https://learn.microsoft.com/azure/application-gateway/configuration-overview) and
[Storage private endpoints and DNS](https://learn.microsoft.com/azure/storage/common/storage-private-endpoints). [Book contents](./README.md).
