# Networking foundations, chapter 1: follow the connection

Open `https://books.example.com/books/42`. A moment later a title appears. It looks like one action.
In fact, several things had to agree before the .NET Bookshelf API even saw the number `42`.
We'll trace the trip from an employee's laptop to Bookshelf and from Bookshelf to the file in Blob Storage. Names and addresses in this book are illustrative.

## What can each participant see?

The browser takes the hostname `books.example.com` from the URL and asks its **DNS resolver** for an address.
DNS (the Domain Name System) maps names to records; in our example the answer is the public IP address `203.0.113.10`.
The resolver never receives `/books/42`. A wrong book number and a wrong hostname fail at different stages.

The laptop now needs to reach a listener. An **IP address** identifies a network destination, and a **port** distinguishes listeners at that destination.
Suppose the browser uses TCP, the transport that establishes a connection and delivers an ordered stream of bytes. The default destination port for HTTPS is `443`.
The laptop sends packets toward the destination using its network's routing information. A router forwards packets toward the next hop; it does not fetch book 42.

Suppose a load balancer forwards the connection to API machine B. In this example it forwards TCP; it doesn't decrypt the message.
The browser and the server then negotiate **TLS**, the protocol that encrypts the connection. The browser checks that the server presents a trusted certificate
valid for `books.example.com`. Only after that does it send the HTTP request, including the path. Another design could terminate TLS at a gateway instead.
What matters is knowing which component is acting as the browser's server.

```text
Question                                  Who answers in this design?
What address goes with the hostname?      DNS resolver
Where should this packet go next?         Routing on the laptop and network
Which machine gets this connection?       Load balancer
Is this the server for that hostname?     Browser verifies server's TLS certificate
What does /books/42 mean?                 Bookshelf's HTTP handler
```

Bookshelf then becomes a **client**. It opens a separate HTTPS connection to the storage hostname to read `books/42.json`.
That connection has its own DNS lookup, route, and server identity. The browser doesn't connect to the storage account in this design.
A reader who can open the site hasn't proved anything about whether B can reach storage.

**Try it.** You change the URL from `/books/42` to `/books/17` without changing the hostname.
Which participant first needs to interpret that difference? How would your answer change if you changed the hostname instead?

<details><summary>Reason it through</summary>

With the TCP-forwarding design, Bookshelf's HTTP handler is the first server-side participant to interpret the changed path.
DNS and the load balancer do not choose a route based on the book number. Changing the hostname changes the name to resolve and the identity the browser expects in TLS.
Two names can resolve to the same IP address and still produce different results at the certificate check or the application.

</details>

**Next:** [Cross a private network](./02-cross-a-private-network.md). [Book contents](./README.md).
