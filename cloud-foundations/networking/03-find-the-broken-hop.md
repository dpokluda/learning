# Networking foundations, chapter 3: find the broken hop

The help desk reports, "Bookshelf is down." Before interpreting a status code, ask three questions:
**Which caller? Which destination? What is the last thing we know succeeded?** A timeout on a laptop and a timeout inside the API refer to different trips.
Let's investigate an imaginary incident without changing any settings.

## Read the evidence in order

At 09:00 an employee gets a `504 Gateway Timeout` for book 42. In this installation there is an HTTP gateway in front of two Bookshelf machines.
A gateway understands HTTP: it can return a response of its own if the selected backend doesn't answer in time.
Here are simplified observations from one request, with the same request identifier passed from the gateway to the API:

```text
Gateway: request R8 accepted; selected machine B
B:       R8 handler started; resolving the configured storage hostname
B:       address 10.2.3.7; opening TCP connection to port 443
Gateway: R8 timed out waiting for B; returned 504
B:       connection to 10.2.3.7:443 timed out
```

The browser exchanged HTTP with the gateway. The gateway reached B, and B ran the handler.
B got a DNS answer matching the expected private endpoint, but there is no evidence that B established the connection, negotiated TLS, or sent an HTTP storage request.
The `504` tells us which component gave up waiting. The lines from B tell us where to look for the cause.
A DNS answer is useful evidence; it does not certify that the address is reachable.

Now compare A. At the same time A resolves the *same* hostname to the *same* address and reads the *same* blob successfully.
That makes a missing file or a storage-wide outage less convincing. One productive next step is to compare B's effective route and filtering rules with A's.
If B had instead received an HTTP response from storage saying permission was denied, that would be a different investigation.
Don't remove a firewall rule or grant a role just to see whether the symptom changes; first identify which boundary the evidence points to.

## Why a green health indicator didn't settle it

The gateway considers B healthy because its probe requests `/live`, which returns a quick local response.
That tells us B can answer a simple request. It says nothing about B's outbound connection to storage.
Making every liveness check read a book isn't a universal fix either: during a shared storage outage, restarting every functioning API process won't repair storage.
Keep the process health check, and also observe a representative book lookup if you need to know whether readers are succeeding.

**Try it.** Tomorrow a reader gets a certificate-name warning, and neither API machine logs a request. Another reader gets an HTTP `404` and Bookshelf logs
"unknown book 99." Which of today's conclusions can you reuse?

<details><summary>Reason it through</summary>

Reuse the method, not the diagnosis. For the warning, identify the requested hostname and the component presenting the certificate.
Receiving a certificate means the client reached a TLS peer, but no HTTP request needs to have reached a handler.
For book 99, the log positively identifies the handler that returned the answer. Follow its application or storage lookup rather than starting with the laptop's routes.
An HTTP code without the responder's identity is weaker evidence than the same code tied to a particular request on a particular component.

</details>

**Next:** [Read an Azure network from both ends](./04-read-an-azure-network.md).
For more depth, see [private endpoints for Azure Storage](https://learn.microsoft.com/azure/storage/common/storage-private-endpoints)
and [Azure Essentials: networking and private connectivity](../../azure-essentials/03-networking-ingress-and-private-connectivity.md). [Book contents](./README.md).
