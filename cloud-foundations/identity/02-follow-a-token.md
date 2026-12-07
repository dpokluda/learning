# Identity foundations, chapter 2: how a program proves who it is

Giving Bookshelf a record in a directory doesn't prove that a particular running process is Bookshelf.
A program could authenticate with a long-lived application secret. But then somebody has to deliver the secret to the right host, keep it out of source control,
rotate it, and handle a leak. For supported Azure hosts there is another way: give the host a **managed identity**.
Azure manages its credentials. The application still presents evidence to storage; the difference is how it obtains that evidence.

## Watch one read on an Azure VM

For this example the team enables a *system-assigned* managed identity on the Bookshelf virtual machine.
It is tied to that resource's lifetime. Azure creates its identity in Entra; no human chooses a password for the VM.
Here's what happens when the application's storage client needs credentials:

1. The client library asks the Azure-provided identity endpoint on the VM for an **access token** intended for Azure Storage.
2. With the host's Azure identity established, the endpoint returns a short-lived token issued by Entra. The application doesn't get the credential Azure uses to establish the VM's identity.
3. Bookshelf sends the token in its HTTPS request to storage. Storage validates the token: it must trust the issuer, recognize itself as the intended recipient, and accept the validity period.
4. Storage now knows which principal is calling. It checks whether that principal may read the blob. Only then does it return the book.

The **audience** of a token is the service it is for. A token intended for the Bookshelf API is not the token the API should send to Storage.
Why does Storage believe the token rather than trusting a caller who writes "I am Bookshelf" in a header?
Entra signs the token with a key it controls. Storage can verify that signature using the issuer's public keys.
Changing the identity or the audience in the token would invalidate the signature. The identity endpoint lets the app obtain evidence, not manufacture its own.
Even a correctly signed token with the right audience can identify an app that has no data permissions at all.
In normal use the client library caches a usable token and obtains another before it expires. Entra need not participate in every book lookup.
Treat the token as a credential while it's valid; don't paste it into a log to troubleshoot a request.

## Why "works on my machine" is so common

On a laptop there isn't a VM identity endpoint for the production VM. A development client may use the developer's sign-in instead.
Exactly the same storage call can therefore work locally and be denied in Azure. The method name in the code didn't change; the principal did.
Compare the configured credential and the caller's identity identifier, not just the executable.

The VM example has another consequence. Code running on that host with access to the identity endpoint can use the host's identity.
It isn't a private identity for one arbitrary process. If separate programs must have different privileges, design their hosting and identity boundaries accordingly.
A *user-assigned* managed identity is a separate Azure resource that can be attached to a supported host. It is useful when the identity must outlive a replaceable host;
sharing one identity across hosts also means those hosts are indistinguishable to storage when they use it.

**Try it.** A VM is deleted and recreated with the same name. The new VM has its own system-assigned identity and successfully gets a token for Storage,
but a read that worked yesterday now fails. Which part survived, and which might have changed?

<details><summary>Reason it through</summary>

The storage endpoint and blob can be unchanged. The *new* system-assigned identity is a different principal, even if the VM's display name is identical.
A role granted to the old principal is not a grant to the new one. Compare identity identifiers and check the new principal's grants.
For recurring host replacement, ensure deployment assigns the required role, or deliberately use a longer-lived user-assigned identity.
Neither choice requires embedding a password in Bookshelf.

</details>

**Next:** [Decide who may read](./03-decide-who-may-read.md) · [Book contents](./README.md).
