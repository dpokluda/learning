# Running services, chapter 1: what it means to start another copy

The Bookshelf .NET API needs a second copy, both to handle traffic and to survive maintenance.
That sounds like one requirement until you ask which failure the second copy is supposed to survive.
Another process on the same host can survive an application crash. It cannot survive that host being taken offline.
An Azure scale setting only makes sense once you know *what* it counts, what starts a replacement, and where the durable state lives.

## Two processes are not one bigger process

Run Bookshelf once on port 8080 and again on 8081. Each **process** has its own memory. If the first caches the title for book 42,
the second doesn't magically gain a cache entry. Both can still return the same answer because they read the authoritative `42.json` from Blob Storage.
That's what *stateless* means here. The processes have plenty of state, including caches and open connections; none is the only durable record of a book.

This distinction becomes visible with a small experiment. Imagine changing the code to keep "books borrowed today" only in an in-memory list.
Borrow a book through port 8080; then ask port 8081 about it. You've built a service that can disagree with itself even though neither process crashed.
If both copies must know a fact, decide where that fact lives and how a new copy obtains it. More processes are not a storage design.

## What do you deliver to the other machine?

Copying the executable works only if the other machine has a compatible runtime, the right files, and the right startup settings.
A **container image** packages the application and its runtime files into a repeatable unit. A **container** is an instance created from the image to run a process in isolation.
In the common Linux model, containers share the host operating-system kernel; a **virtual machine** runs a guest operating system.
These are not competing labels for the same box. A VM can be the host for several containers.

An image is not a snapshot of a running Bookshelf. It doesn't contain B's current connections, its cached copy of book 42, or the managed identity of the production host.
Giving A and B the same image helps them start the same code. Giving them suitable configuration, network access, and an identity that can read storage
is what lets both copies *do the same job*. You can also run a packaged executable without containers; the distinction between code and live state still applies.

## Give the service one address

Readers should not choose port 8080 or 8081 based on a guess about which process is healthy. Put an entry point in front of the copies that can route new connections to either.
It gives callers one address while the backend list changes. Two copies on one host now help if one process crashes.
They still disappear together if the host loses power. Moving the second copy to another machine changes the failure the design can tolerate.

**Try it.** You start the same image on B and stop A. Which should survive: a cached title, an open reader connection to A, the authoritative book in Blob Storage,
or an unpublished loan held only in A's memory?

<details><summary>Reason it through</summary>

Only the stored book is independent of A by design. B can recreate the cached title by reading it; it cannot continue the existing connection or reconstruct the loan.
The reader can start a new connection. Recovering a fact nobody persisted is a different problem.

</details>

**Next:** [Lose a node](./02-lose-a-node.md). [Book contents](./README.md).
