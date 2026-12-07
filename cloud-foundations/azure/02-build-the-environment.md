# Azure foundations, chapter 2: build the environment, then use it

You have permission to set up a development copy of Bookshelf. In the Azure portal you create a VM and a storage account.
A reader will later ask the app for book 42. Both you and the reader are "using Azure," but the two of you are talking to different systems.
Let's follow the two conversations separately.

## What goes on the inventory

A **resource** is an item you can manage through Azure: the VM, its network interface, and the storage account are examples.
Each has a resource type, a name, settings, and a place in Azure's management hierarchy.
Here is a deliberately shortened inventory. The indentation shows management ownership, not the path a request takes.

```text
Subscription: engineering-dev
  Resource group: bookshelf-dev
    Virtual machine: bookshelf-api-dev
    Network interface: bookshelf-api-dev-nic
    Storage account: bookshelfdevstore
```

A **subscription** is a boundary for billing, access, and many resource limits. A **resource group** is a collection of resources within a subscription.
Grouping these three makes sense because the team manages this development environment together.
It can also be the wrong grouping if another application starts depending on the storage account: deleting the group would delete the account, not just remove a label.
Choose the group with the lifetime of the resources in mind. Resources don't need to share a group in order to communicate.

Read the following **resource ID** from left to right. The angle-bracketed value stands for this environment's subscription ID:

```text
/subscriptions/<dev-sub>/resourceGroups/bookshelf-dev/providers/Microsoft.Storage/storageAccounts/bookshelfdevstore
```

The subscription and group give the management scope. `Microsoft.Storage` identifies the **resource provider**, the Azure service that handles management operations for this type.
`storageAccounts` is the type and `bookshelfdevstore` the instance. The ID tells you exactly which resource a deployment changed.
It is **not** the URL to read `books/42.json`, and it doesn't encode the account's region. Inspect the resource's `location` for that.

A subscription trusts a Microsoft Entra **tenant** for its directory of identities. Organizations can group subscriptions into **management groups** to apply policies and permissions across them.
These scopes explain how a centrally assigned policy can reject a storage configuration requested by a team that has permission to deploy in its own resource group.
They don't imply that packets from one resource group can reach another or that every employee in the tenant may read the stored data.

## Which path are you exercising?

When you create the VM, the portal sends a request to **Azure Resource Manager**. It checks whether you're allowed to create that kind of resource at that scope.
The Azure service responsible for compute carries out the request. This is the **control plane**: the interface used to manage resources.
If you repeat the deployment from a template instead of the portal, you're still asking the management system for resources.
The advantage of a template is that you can review and repeat the intended configuration, not that it takes a different path to the physical machine.

Now follow the reader. Their connection reaches Bookshelf's network entry point. The .NET process reads `42.json` through the storage account's **data plane**,
the interface that serves the stored bytes. The reader doesn't ask Resource Manager to look up the VM for every book.
Think about the direction too: your permission to *create* storage wasn't handed to the Bookshelf process when you started it.

There's one more job neither request performs: publishing the application and its content.
An empty VM and an empty storage account can both show a successful deployment. Someone still has to deploy the executable, configure the storage address, and upload the JSON.
In a real release an automated pipeline may do all of those tasks. They are still separate steps with different success conditions.

**Try it.** A deployment report says "VM created; storage account created." From the reader's laptop a request reaches Bookshelf.
The app's log records a response from the expected storage endpoint: `BlobNotFound` for `books/42.json`. What do you know, and what is your next observation?

<details><summary>Reason it through</summary>

For this request, the entry point and process did enough work to issue a storage read, and storage sent back a specific result.
Check the name the release uploaded (including case), the container, and the account selected by this deployment.
A valid development account with no book in it looks a lot like a broken release to a reader.
Creating another VM is a poor first experiment: both machines would ask for the same missing object.

</details>

**Next:** [What can fail together?](./03-what-can-fail-together.md) · [Book contents](./README.md).
