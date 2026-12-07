# Kubernetes foundations, chapter 1: a container needs somewhere to live

Bookshelf is a small .NET API. Send `GET /books/42` and it reads `42.json` from Blob Storage and returns a book description.
Your team has packaged it as a container image. You could run that image on a machine yourself. What changes if you ask Kubernetes to run it instead?
Let's follow the first copy from a description on paper to a process that can answer a request. You don't need a cluster or Service Fabric experience.

## What exists before the process starts?

An **image** is a package containing the app and its runtime files. A **registry** holds images for machines to retrieve.
Neither is the app running. A Kubernetes **cluster** consists of a *control plane* that coordinates work and *worker nodes*, the machines that run the workloads.
On Azure Kubernetes Service (**AKS**), Azure operates the Kubernetes control plane. You still supply the image, describe how to run it, and decide how to tell if it works.

The smallest unit Kubernetes places on a node is a **Pod**. Read this simplified description as a promise about *one* Pod, not a series of shell commands:

```text
Pod name:           bookshelf-demo
Container name:     api
Image to start:     registry.example/bookshelf:1
Application listens on: 8080
Application reads:  books/42.json in external Blob Storage
```

In practice the team submits a document describing the Pod to the Kubernetes API. The API server records it.
A **scheduler** finds a worker with enough resources and suitable placement, say A, and assigns the Pod to it.
An agent on A, the **kubelet**, sees the assignment and asks the local container runtime to obtain the image and start the container.
Only when the .NET process starts listening does a connection have an application at the other end.
Declaring a port does not cause the program to listen; the app's configuration has to agree.

## What belongs to Azure, Kubernetes, and the node?

In an ordinary AKS cluster with VM scale set node pools, the Azure resource is `Microsoft.ContainerService/managedClusters`.
Azure manages the Kubernetes control plane. A **node pool** supplies workers with a common configuration and VM size.
Those worker VMs and supporting resources appear in the cluster's *node resource group* in your subscription; the managed API server isn't a VM you sign in to there.
Manage a pool through AKS rather than treating its backing scale set as an independent fleet.
The deployment tool that adds a node pool calls the **Azure management API**. The client that submits a Pod calls the **Kubernetes API**.
The browser that requests a book normally calls neither.

```text
Azure management API   -> AKS resource and node pools        "supply machines"
Kubernetes API server  -> desired state in etcd              "run these workloads"
Controllers/scheduler  -> update objects via the API server  "make or assign missing Pods"
Node's kubelet         -> container runtime (containerd)     "run the assigned containers"
```

`etcd` is the control plane's consistent key-value store for Kubernetes objects. It is not the database for Bookshelf's catalog.
Controllers and kubelets communicate through the API server rather than updating `etcd` directly.
Under ordinary operation the kubelet asks the runtime to pull the image and run the container; network setup gives the Pod its network attachment.
The container can then make its own storage request. A healthy API server alone cannot make an unavailable image appear in the node's registry cache.

## Why a Pod rather than just a container?

A Pod gives one or more tightly coupled containers a shared network context. They run on the same node, share the Pod IP, and can reach each other's listeners on `localhost`.
For example, a small helper that needs to live and die with Bookshelf could run in the same Pod.
Two independent copies intended to survive a machine failure belong in *different* Pods, with placement that separates their nodes.
Two containers in one Pod are two processes sharing the fate of the same machine.

The Pod has an identity independent of the container process. If the process crashes, the kubelet can restart its container within the existing Pod according to its restart policy.
If A disappears, the kubelet on A cannot help. This particular Pod doesn't move to B, and an individually created Pod has no controller promising to create a successor.
Also, neither a container restart nor a new Pod reconstructs an in-memory book cache. That's fine because the book is stored elsewhere.

**Try it.** A teammate says, "The image exists, so Bookshelf is deployed." Give two observations that would distinguish an image in a registry from an API that can serve book 42.

<details><summary>Reason it through</summary>

First look for a Pod assigned to a node with its container actually started. A missing image permission or insufficient node capacity can prevent even that.
Then observe a book lookup through the intended call path. The process might be running but listening on the wrong port, or unable to read the blob.
An image is evidence of packaging, a running container of execution, and a successful lookup of the behavior a reader needs.

</details>

**Next:** [Replace a missing Pod](./02-replace-a-missing-pod.md). [Book contents](./README.md).
