# Kubernetes foundations, chapter 5: from a green AKS resource to a book request

The portal says the AKS cluster finished provisioning. The rollout says two Pods are ready. A reader still can't open Bookshelf.
Those reports come from different systems and can all be true. Follow the reader through one concrete deployment before deciding which report to distrust.

## Put the Azure and Kubernetes objects on the same drawing

In this example Azure Load Balancer supplies a public TCP entry point to an HTTP gateway running on the cluster.
The gateway accepts the website's TLS connection and calls the internal `bookshelf` Service on port 80. The Service's `targetPort` should reach Bookshelf on 8080.
The API reads Blob Storage using its workload identity. This is one valid arrangement, not a claim that every AKS ingress implementation sends packets through a Service IP.

```text
Reader -> Azure Load Balancer -> HTTP gateway -> bookshelf Service -> selected Pod -> Blob Storage
                                                     ^
                             backend addresses and readiness from EndpointSlices
Control: release -> Kubernetes API -> Deployment / ReplicaSet -> scheduled Pods -> kubelet
```

This drawing has two kinds of networking component. The **Container Network Interface (CNI)** implementation gives Pods their connectivity;
the exact addressing and routing depend on the AKS networking model. Service forwarding uses backend information programmed into the cluster's data plane,
for example by `kube-proxy` or a Cilium data plane, depending on configuration. **CoreDNS** supplies cluster name resolution.
DNS can return the Service address even if there are no usable backends. Neither CNI nor CoreDNS can configure the TCP port that the .NET process actually opens.
If you see **CSI** in a node diagram, that's the *Container Storage Interface* for volume provisioning or mounting, not another step in every network request.
An SDK call to Blob Storage over HTTPS in this design doesn't go through a CSI-mounted volume.

## Read three views of one deployment

Here are simplified observations from a hypothetical release. The commands illustrate **read-only** views; no cluster is necessary to work the case.

| View | Observation |
| --- | --- |
| Azure portal, AKS and node pools | Provisioning succeeded and the expected worker pool exists. This is evidence about capacity, not the Bookshelf listener. |
| Kubernetes API, workload and Service | `kubectl get pods -n library -o wide` shows two ready Pods. `kubectl get endpointslices -n library -l kubernetes.io/service-name=bookshelf -o yaml` shows both Pod IPs as ready **on port 8081**. |
| HTTP gateway and application | The gateway accepts request R27 but records a backend connection refusal and returns `502`. Neither API Pod logs R27. Both log that the app is listening on `8080`; their direct readiness probes also use `8080`. |

Why could readiness pass? A Pod probe can reach the container directly on its configured port. It does not have to exercise the Service's port mapping.
Inspect `kubectl get service bookshelf -n library -o yaml`. Suppose the release accidentally changed `targetPort` from 8080 to 8081.
The selector is correct, the addresses are correct, and cluster DNS can resolve the name. The cluster is faithfully forwarding connections to the wrong port.
The `502` comes from the **HTTP gateway**, not from the layer-4 Azure Load Balancer. Granting the workload more storage privileges would not fix a request that never reached either handler.

After correcting the desired Service configuration, don't stop at "the manifest applied." Look for the intended backend port in the EndpointSlices,
then correlate a book request across the gateway, the selected Pod, and its dependency read. These checks cover progressively more of the user's path.
A different observation calls for a different diagnosis: if the handler logged a denied storage read, this inbound chain worked for that request.

**Try it.** A second cluster runs the same image and has the same Service mapping. This time there are **no** backend addresses, and a direct request to a ready Pod succeeds.
What would you compare before changing the port again?

<details><summary>Reason it through</summary>

Check the namespace and Service selector against the Pod labels, then the EndpointSlice controller's observed state.
The direct request confirms the Pod can answer; it bypassed Service selection. In the first incident there were two selected addresses with the wrong port.
In this one there is no selected address to which a port change could send traffic. A matching symptom at the gateway isn't evidence of the same cause.

</details>

**Next:** [Read the Essentials diagram](./06-read-the-essentials-diagram.md).
References: [AKS core concepts](https://learn.microsoft.com/azure/aks/core-aks-concepts) and
[Kubernetes Services](https://kubernetes.io/docs/concepts/services-networking/service/). [Book contents](./README.md).
