# Azure foundations, chapter 3: what can fail together?

Bookshelf has survived its first release. Now the team wants the API to keep serving books if a machine fails.
Someone proposes putting everything in a second resource group. Before changing the drawing, ask what the box on that drawing represents.
Does it separate ownership, electricity, or copies of data? Those are three different promises.

## Give the drawing a physical meaning

An Azure **region** is a geographic area with datacenter infrastructure. In regions that support **availability zones**, a zone is a physically separate group of datacenters
with independent power, cooling, and networking. A VM placed in one zone does not pick itself up and move if that zone loses power.
A second VM in the same zone can help with one failed machine but is a poor answer to loss of that zone.
Putting the second VM in another resource group tells you nothing about its physical placement.

Trace this design: a reader connects to one entry point; it can send traffic to API machines in zones A and B. Both machines depend on the same Blob service.
Now cover zone A with your hand. For a *new* request to succeed, the entry point must still work, it must stop choosing the failed backend,
B must have capacity to serve the traffic, and B must be able to read the book.
Two well-placed VMs solve only one link in the chain. For example, configure the storage account with **zone-redundant storage** in a supported region
if the data must remain available through one zone's loss. The adjective *redundant* on one component does not transfer to its neighbors.

## Recovery is not the same as redundancy

Consider another failure: the publisher overwrites `42.json` with an empty file. Both healthy API machines can now read the wrong bytes very reliably.
A replica copies the current data, including an unwanted change. To recover the old description you need history, such as blob versioning or a separate backup,
and a way to restore a known good version. A backup may help you recover tomorrow; it is not itself a live endpoint for today's reader.

There is a useful stopping point here. If Bookshelf is a development service that can be unavailable for an afternoon, a single host and a repeatable rebuild may suffice.
If it serves a library during opening hours, the team might pay to have a second host running before a failure.
Write down the failure you intend to tolerate, how long readers can wait, and what data can be recreated. Only then choose the extra infrastructure.

**Try it.** Two VMs in different zones are healthy. A reader gets a successful response for book 17 but the wrong title for book 42 from either VM.
An operator suggests switching all traffic to the other zone. Which failure would that help with? What experiment better fits the evidence?

<details><summary>Reason it through</summary>

A zone switch could bypass a broken machine or network path in one zone. It wouldn't change the object both VMs read.
Compare the stored `42.json` with the publisher's known good version. If the stored object is wrong, investigate the publication and recovery path.
If it is right, compare the code or cached value used by both machines. The observations narrow the fault; they do not prove which of those two explanations is true.

</details>

**Next:** [Read a regional deployment stamp](./04-read-a-regional-stamp.md).
For the Azure details, see [availability zones](https://learn.microsoft.com/azure/reliability/availability-zones-overview)
and [Azure Essentials: hierarchy and regions](../../azure-essentials/01-azure-hierarchy-regions-and-arm-fundamentals.md). [Book contents](./README.md).
