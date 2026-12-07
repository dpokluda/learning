# Kubernetes foundations, chapter 3: give callers a stable destination

Bookshelf now has two Pods and a Deployment to replace them. The reading-room app still has a problem: yesterday it wrote down B's Pod IP and today B is gone.
Asking every caller to watch Pods and handle placement changes would spread cluster-management logic through every client.
Instead, give callers a **Service**, Kubernetes' stable network identity for a changing set of backends.

## Read the selector as a question

Here is the Service for the Deployment from chapter 2. Compare the *labels on the Pods* with the selector below.
The Deployment and Service can have the same name because they are different kinds of object; matching their names is not what connects them.

```yaml
apiVersion: v1
kind: Service
metadata:
  name: bookshelf
spec:
  selector:
    app: bookshelf
  ports:
    - port: 80
      targetPort: 8080
```

The selector asks, "Which Pods in this namespace have `app: bookshelf`?" A **namespace** is a named grouping of objects inside the cluster.
In this ordinary, cluster-internal Service, Kubernetes assigns a virtual IP. A caller in the same namespace can use the DNS name `bookshelf`.
The caller opens a connection on port 80. Cluster networking forwards it to port 8080 at a selected ready Pod.
The application has to actually listen on 8080; putting `targetPort` in the Service does not reconfigure .NET.

Kubernetes records backend addresses and readiness in objects called **EndpointSlices**. You don't need to write one for this selector-based Service,
but knowing it exists lets you look between "the name resolved" and "the app saw a request."
When B is replaced by C, the backend information changes. Callers still use `bookshelf`; they do not need a new address for the Service.
Existing connections to a failed B cannot be moved to C just because the next connection can go there.

## Trace the other half of the request

```text
Inside caller -> DNS lookup for bookshelf -> Service IP, port 80
              -> selected Pod, port 8080 -> Bookshelf handler
Bookshelf Pod -> storage hostname over HTTPS -> books/42.json
```

An employee's browser on the public internet doesn't normally resolve or route to a cluster-internal Service.
To serve that reader, the team configures an external entry point, for example an HTTP gateway that routes to Bookshelf.
Likewise, the `bookshelf` Service does not provide the Pod's outbound connection to storage or its permission to read the file.
If you see the handler start and then see a storage denial, you have already passed the Service-to-Pod boundary on that request.

**Try it.** Two Pods are ready. DNS resolves `bookshelf`, but its EndpointSlices contain no backend addresses. Both Pods are labeled `app: catalog`;
the Service still selects `app: bookshelf`. Would changing `targetPort` or granting storage permissions fix this evidence?
What would change your diagnosis?

<details><summary>Reason it through</summary>

Neither change makes a Pod match the selector. Align the Service's selection with the intended Pod labels in the same namespace.
If the backend addresses were present and ready but connections were refused, compare `targetPort` with the actual listener.
If a Pod logged the request and a denied storage read, investigate the outbound identity and access policy instead.
This sequence separates failure to *find* a backend, failure to *connect* to one, and failure *inside* the handler.

</details>

**Next:** [Read a rollout](./04-read-a-rollout.md) · [Book contents](./README.md).
