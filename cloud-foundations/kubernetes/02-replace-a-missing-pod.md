# Kubernetes foundations, chapter 2: replace a missing Pod

You want two copies of Bookshelf, not a promise about a particular Pod on A. Instead of asking for two individually named Pods,
create a **Deployment**. Its job is to manage versions of a Pod template and the number of copies you want.
Below is a worked example to read, not a lab to run. The image name is illustrative; the application is assumed to listen on port 8080.

```yaml
apiVersion: apps/v1
kind: Deployment
metadata:
  name: bookshelf
spec:
  replicas: 2
  selector:
    matchLabels:
      app: bookshelf
  template:
    metadata:
      labels:
        app: bookshelf
    spec:
      containers:
        - name: api
          image: registry.example/bookshelf:1
          ports:
            - containerPort: 8080
```

Read this from the inside out. The innermost section says how to run one container.
The `template` describes a whole Pod, including a key-value **label**, `app: bookshelf`.
The outer section says how many Pods are wanted and which labels identify the Pods this Deployment manages.
`replicas: 2` means two Pods made from the template, not two copies of the JSON file. The file is in Blob Storage and not in this document at all.

## Who does the work?

The Deployment controller arranges for a **ReplicaSet**, another cluster object whose controller maintains the desired count for this version.
If there are no Pods yet, the ReplicaSet controller creates two Pod records. The scheduler chooses workers and their kubelets run the containers.
The controllers communicate through recorded cluster state; the person submitting the file doesn't keep a terminal open to supervise the process.
The extra object pays off at release time: the Deployment can manage an old ReplicaSet and a new one while changing the mix of versions.

Suppose one Pod is on A and the other on B. B fails. The cluster detects that B is unreachable; after the relevant failure-detection and eviction delays,
the missing copy can be replaced. The ReplicaSet controller creates a **new** Pod record from the template. The scheduler may choose C.
The new Pod has its own identity and generally a different IP address. Nothing needs to recover B's old IP for Bookshelf to regain its second copy.
Contrast this with a single container crash on a healthy node: the kubelet can restart that container without creating a replacement Pod.

The file does not require distinct nodes. It is possible for both Pods to land on A.
If losing one machine must leave a serving copy, teams use placement rules and supply enough eligible nodes. A desired count is not a physical layout.

Read `.spec` as the requested state and `.status` as the most recently reported observations, not a simultaneous snapshot of the physical world.
Controllers can **list** objects and **watch** for changes through the API server. A `resourceVersion` identifies a version of that API data;
it helps a watcher continue from an observation or a client detect a conflicting update. It isn't the application's release version.
An event tells a controller to look again. Its action depends on what is true now: if two Pods are wanted and two matching Pods already exist,
an old "Pod deleted" notification shouldn't cause it to create a third. That is what the detailed guide means by *level-triggered reconciliation*.

**Try it.** The Deployment requests two Pods. One is ready on A. The replacement is `Pending`; its scheduling event says there is insufficient memory on eligible nodes.
A colleague suggests deleting the pending Pod to make Kubernetes try again. Predict what happens if nothing else changes.

<details><summary>Reason it through</summary>

The ReplicaSet still wants two, so another Pod can be created from the same template, with the same requirements and the same capacity problem.
No application process is stuck on that replacement: it hasn't been placed yet. Compare the Pod's requested memory with eligible node capacity or revisit placement constraints.
If instead the Pod had a node and repeatedly failed to start its image, scheduling would already have succeeded and the next investigation would be different.

</details>

**Next:** [Connect through a Service](./03-connect-through-a-service.md) · [Book contents](./README.md).
