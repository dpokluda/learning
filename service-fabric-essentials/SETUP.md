# Setup

This guide requires **no local Service Fabric SDK or runtime cluster, Windows or Linux node setup, `.csproj` project build, or Azure cloud subscription**.

## What you need to work through the guide

Every module and every exercise in [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md) is written as a self-contained, zero-setup Markdown study experience modeled after real Principal architecture reviews, C# stateful code audits, 2 AM live-site postmortems, and `AKS` migration planning sessions.
To complete the entire course offline on any operating system (`macOS`, `Linux`, or `Windows`), you only need:

1. **A Markdown reader** that renders fenced C#/XML blocks and inline `$...$` math (such as VS Code, GitHub, Obsidian, or JetBrains Rider).
2. **A plain-text scratchpad or notebook** to write down your five Part A recall answers and sketch your C# defect analyses, quorum math, and migration designs for the two Part B scenarios in each chapter before opening [`exercises/ANSWER-BOOK.md`](./exercises/ANSWER-BOOK.md).

## Optional reference context (if applying to a live cluster later)

Although nothing needs to be installed to study this book, the architecture patterns, operational settings, and C# SDK snippets target modern production baselines so they transfer directly to real workloads:

- **Cluster infrastructure baseline**: **Azure Service Fabric Managed Clusters (`SFMC`) Standard SKU** spanning three Availability Zones (`AZ 1`, `AZ 2`, `AZ 3`), using Managed Identity, Key Vault certificate auto-rotation by Common Name (`CN`), and separate `Primary` (system) and `Secondary` (application workload) VMSS node types.
- **`.NET` & Service Fabric SDK baseline**: Modern `.NET 8 LTS` / `.NET 10 LTS` services using `Microsoft.ServiceFabric.Services`, `Microsoft.ServiceFabric.Services.Remoting` (V2), `Microsoft.ServiceFabric.AspNetCore.Kestrel`, `Microsoft.ServiceFabric.Data` (`IReliableStateManager`, `IReliableDictionary`, `IReliableConcurrentQueue`), and `Microsoft.ServiceFabric.Actors`.
- **Key operational boundaries to remember**: Classic `Microsoft.ServiceFabric/clusters` cannot be converted in place to `Microsoft.ServiceFabric/managedClusters` (requiring a side-by-side cluster migration), stateful service partition counts and `HasPersistedState` flags are immutable once a service instance is created, and Service Fabric Reverse Proxy should never be exposed directly to untrusted internet traffic without an edge gateway (`Application Gateway`, `Front Door`, or `API Management`).

---

Proceed to [`00-START-HERE.md`](./00-START-HERE.md) for orientation, or jump directly to [Module 01: Cluster Architecture, Rings, and Managed Clusters](./01-cluster-architecture-rings-and-managed-clusters.md).
