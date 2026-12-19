# Setup

This guide requires **no local Kubernetes cluster (`kind`/`minikube`), Docker engine, `.NET` SDK build, or Azure cloud subscription**.

## What you need to work through the book

Every chapter and every exercise in [`exercises/EXERCISE-COMPANION.md`](./exercises/EXERCISE-COMPANION.md) is designed as a self-contained, zero-setup Markdown study experience modeled after real Principal architecture reviews, manifest/code audits, and live-site postmortems.
To complete the full course offline or on any machine (`macOS`, `Linux`, or `Windows`), you only need:

1. **A Markdown reader** that renders fenced YAML/C# blocks and inline `$...$` math (such as VS Code, GitHub, Obsidian, or JetBrains Rider).
2. **A plain-text scratchpad or notebook** to write down your five Part A recall answers and sketch your architecture, manifest corrections, and root-cause diagnoses for the two Part B scenarios in each chapter before opening [`exercises/ANSWER-BOOK.md`](./exercises/ANSWER-BOOK.md).

## Optional reference context (if applying to a live cluster later)

Although nothing needs to be installed to study this book, the YAML manifests, CLI examples, and C# listings target current production baselines so you can transfer them directly to real Azure environments:

- **Kubernetes & AKS baseline**: Kubernetes `1.30` through `1.33+` on `AKS Standard` or `AKS Automatic` (where native sidecar containers `restartPolicy: Always`, `Gateway API v1`, CRD CEL validation rules, and `ValidatingAdmissionPolicy v1` are generally available).
- **`.NET` runtime baseline**: `.NET 8 LTS`, `.NET 9`, and `.NET 10 LTS` (`DATAS` GC enabled by default starting in `.NET 9`, `ASPNETCORE_HTTP_PORTS=8080`, and rootless Ubuntu Chiseled images `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled`).
- **Version-drift watchouts**: Community `ingress-nginx` reached end-of-maintenance retirement in March 2026, legacy `aad-pod-identity` and `Kubenet` are retired on `AKS`, and `Azure CNI Overlay` with Cilium plus Entra Workload Identity Federation are the modern production defaults.

---

Proceed to [`00-START-HERE.md`](./00-START-HERE.md) for orientation, or jump directly to [Module 01: Architecture, Control Plane, and Reconciliation](./01-architecture-control-plane-and-reconciliation.md).
