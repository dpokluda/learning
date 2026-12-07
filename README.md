# Learning

Self-paced study books covering software engineering, distributed systems, programming languages, and machine learning.
If cloud infrastructure is new to you, start with the [Cloud Foundations collection](./cloud-foundations/README.md).

## Study books

| Book | Topic | Time |
| --- | --- | --- |
| [`cloud-foundations/`](./cloud-foundations) | Six introductory books on Azure, networking, identity, running services, Service Fabric, and Kubernetes. Trace one .NET API through deployment, failure, recovery, and upgrades. No setup required. | One chapter at a time |
| [`azure-essentials/`](./azure-essentials) | Azure architecture essentials for backend and distributed-systems engineers: compute, ingress & Private Link, Entra identity & Key Vault, Storage/SQL/Redis/Cosmos DB, messaging, deployment stamps, safe rollouts, and observability, with design and troubleshooting scenarios. | ~10-12 h |
| [`kubernetes-essentials/`](./kubernetes-essentials) | Kubernetes essentials for Principal Azure and C#/.NET engineers: control plane & reconciliation, `cgroups v2` & `.NET` `DATAS` runtime mechanics, native sidecars & graceful shutdown, Azure CNI Overlay/Cilium & `Gateway API`, CSI storage, Entra Workload Identity, `KEDA` & `NAP`/Karpenter, GitOps, C# controllers, and multi-cluster stamps. | ~12-14 h |
| [`neural-networks/`](./neural-networks) | Neural networks, from the perceptron to the Transformer, with a PyTorch exercise companion. | ~55-60 h |
| [`principal-software-engineer/`](./principal-software-engineer) | Principal distributed systems engineering: consensus, storage engines, cloud security & observability, multi-tenant platforms, algorithms at scale, and technical leadership (language-agnostic concepts with an offline C# drill suite). | ~75-80 h |
| [`rust-for-csharp-engineers/`](./rust-for-csharp-engineers) | Rust for senior .NET engineers: language core, ecosystem crates, and a shipped CLI capstone. | ~55-60 h |
| [`service-fabric-essentials/`](./service-fabric-essentials) | Azure Service Fabric essentials for Principal Azure and C#/.NET engineers: Federation rings & Managed Clusters (`SFMC`), Reliable Services & Virtual Actors, Reliable Collections & `ITransaction` locking, `CRM` load balancing, monitored upgrades & live-site triage, and zero-downtime strangler migration to `AKS`. | ~7-8 h |

## Book structure

Courses and book collections live in top-level `kebab-case` folders:

```
learning/
├── azure-essentials/
├── cloud-foundations/
├── kubernetes-essentials/
├── neural-networks/
├── principal-software-engineer/
├── rust-for-csharp-engineers/
└── service-fabric-essentials/
```

Cloud Foundations has one folder per subject. Each book has a short README and chapters numbered from `01`; exercises and worked answers are inline.
The longer study books use this layout:

- `README.md`: Course overview, learning outcomes, prerequisites, module index with time estimates, and suggested pacing.
- `SETUP.md`: Exact toolchain, pinned versions, and local or offline setup instructions.
- `00-START-HERE.md`: Orientation, how to work through the book, and source authority tiers.
- `01-*.md` ...: Numbered narrative modules followed by a consolidated reference module.
- `exercises/`: Active-recall questionnaires, hands-on coding drills, and complete worked solutions.

Books that require tools describe their own setup. There is no shared build system at the repository root.

## License

See [LICENSE](./LICENSE).
