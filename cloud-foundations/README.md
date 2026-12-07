# Cloud Foundations

Suppose your .NET API works on your laptop. Tomorrow a reader needs to reach it from somewhere else. Next week you must replace its machine without losing a book.
Later, two readers try to borrow the last copy at the same time. Which parts of the system have to change at each step, and which can stay as they are?

These six short books are for experienced software engineers learning a platform outside their specialty.
The aim is to recognize its components, follow a request or a failure through them, and read the corresponding Essentials guide without having to look up every other term.
They follow one application, **Bookshelf**. A catalog request reads a description from Blob Storage. A later feature records who borrowed a book.
That difference matters: you can repeat a catalog read after a failure, but you can't safely lend the same physical copy twice.
The books show alternative ways to host the same application. A VM, App Service, Container Apps, Service Fabric, and AKS are not five mandatory stops on one request.
Nothing here requires an Azure subscription, a cluster, or a local installation. The configurations and incident observations are examples to reason through on paper.

## Choose a book

Each book opens with a short contents page. Start at chapter `01`, or use the last chapter to see whether you're ready for the detailed guide.
The deployment examples use Azure resource names, runtime views, and illustrative request observations; they don't require access to a live environment.
Predict the outcome of each exercise before opening its worked answer.

| Start reading | What the chapters build toward |
| --- | --- |
| [1. Azure](./azure/README.md) | Read a resource inventory, trace both deployment and customer traffic, and work out what a regional stamp isolates. |
| [2. Networking](./networking/README.md) | Trace traffic through an Azure gateway and a private endpoint; use observations from both ends to distinguish DNS, routing, and application failures. |
| [3. Identity and access](./identity/README.md) | Identify the caller on each hop, trace an AKS workload's token exchange, and distinguish failed authentication from a refused data operation. |
| [4. Running services](./running-services/README.md) | Recover a lost copy, compare Azure hosting models, and diagnose why a ready Container Apps revision can still fail readers. |
| [5. Service Fabric](./service-fabric/README.md) | Read a cluster diagram, trace deployment and requests, then follow one node loss through membership, replica recovery, placement, and discovery. Apply the model to the Essentials quota service. |
| [6. Kubernetes](./kubernetes/README.md) | Follow a workload through the AKS control plane, node pools, and Service network; explain why serving traffic and repairing the cluster are different outcomes. |

If you're new to the cloud, read the first four in order and then choose a platform.
If you already operate distributed services, go straight to **Service Fabric** or **Kubernetes**. Use *Running services* if you want a refresher on placement and replacement.
Neither platform book assumes the other.
Each last chapter points to the existing Essentials material once you're ready for the implementation details.

## After reading: put the pieces back together

A library moves Bookshelf to new machines without changing the reader-facing name. For one failed lookup, you have these observations:

1. The reader signs in and the gateway routes the request to a newly started copy.
2. The copy logs that it received `/books/42`. It connects to the expected storage endpoint and presents a token for Storage.
3. Storage identifies the caller as the **new** runtime identity and denies the blob read. The old runtime identity still has a reader role on the `books` container.

Sketch the reader's request and the storage request as two arrows. Label the caller on each. Which parts of the move succeeded for this request?
Which policy would you inspect before changing DNS, redeploying the app, or giving the reader more privileges?

<details><summary>Compare your reasoning</summary>

The reader reached the new process: placement, discovery, and the inbound network path worked well enough to deliver this request.
The new process also reached the expected storage service, which recognized its identity. The failure is at the decision about that identity reading that container.
Check the new identity's effective blob **data** permissions at the intended scope. A grant to the old identity doesn't transfer just because the code and public hostname are unchanged.
Giving the human reader storage access changes the wrong caller. Reaching this conclusion doesn't require knowing whether Service Fabric or Kubernetes started the process.
Knowing the platform becomes important if the trace instead stops *before* a replacement starts or before a gateway discovers it.

</details>
