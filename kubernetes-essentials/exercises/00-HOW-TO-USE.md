# Exercise Companion: How To Use It

This folder is the **architecture-review and live-site readiness companion** to the ten narrative teaching modules in [`../00-START-HERE.md`](../00-START-HERE.md).
Reading a Kubernetes YAML manifest or `.NET` runtime explanation builds passive familiarity; diagnosing *why* a pod throttles, drops connections during rollout, deadlocks a node upgrade, or starves `SNAT` ports without peeking at the chapter is what prepares you for Principal design reviews and 2 AM production incidents.

## Contents of `exercises/`

| Path | What it is |
| --- | --- |
| [`00-HOW-TO-USE.md`](./00-HOW-TO-USE.md) | This guide: how to complete each section in 20 to 25 minutes per module with zero cluster or SDK setup. |
| [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) | Ten exercise sections (`Section 01` through `Section 10`). Each section contains **Part A (Active Recall)** with five sharp conceptual questions (`50` total) and **Part B (Design, Review & Troubleshooting Scenarios)** with two realistic Principal-grade scenarios (`20` total). |
| [`ANSWER-BOOK.md`](./ANSWER-BOOK.md) | Complete worked model answers for all `50` Part A recall prompts and all `20` Part B scenarios, explaining the underlying Linux/Kubernetes/`.NET`/Azure mechanism, why tempting wrong fixes fail, and the exact manifest or C# remediation. |

## Zero-setup environment

Matching [`../SETUP.md`](../SETUP.md), these exercises require **no local Kubernetes cluster, Docker runtime, `.csproj` test harness, or Azure subscription**.
Open [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) alongside a blank scratchpad in your editor or notebook.

## How the exercises are structured

Each section trains three Principal engineering muscles:
1. **First-Principles Mechanism Recall (Part A)**: Explaining how `etcd` `resourceVersion`, `cgroups v2` `cpu.max`/`memory.max`, `.NET` `DATAS`, native sidecars, `Gateway API`, Entra Workload Identity, `NAP`/Karpenter, and `Lease` election actually work under the hood.
2. **Architecture & PR/Manifest Review (Part B, Scenario 1)**: Choosing the simplest resilient `AKS` + `.NET` design under concrete scale, security, and team constraints, or catching ticking time bombs inside a proposed Deployment, CRD, or C# snippet before it merges.
3. **2 AM Production Incident Triage (Part B, Scenario 2)**: Connecting seemingly contradictory telemetry (`OOMKilled` at `60%` GC heap, `18` idle gRPC pods behind `ClusterIP`, stuck `Terminating` namespaces, or `HTTP 429` Entra storms) to both an immediate live-site mitigation and a durable structural fix.

## The four-step practice loop (20-25 minutes per module)

1. **Close the module chapter** immediately after reading its `Before you move on` section.
2. **Answer all five Part A questions from memory** in two to four direct sentences each, either spoken aloud or typed into your scratchpad.
3. **Write a structured response to both Part B scenarios**: state (a) the exact root cause or architectural choice, (b) why the naive/tempting alternative fails, and (c) the concrete Kubernetes YAML, C#, or Azure infrastructure guardrails required.
4. **Grade yourself honestly against [`ANSWER-BOOK.md`](./ANSWER-BOOK.md)**: if you missed a subtle interaction (such as Chiseled containers lacking `/bin/sh` for `preStop`, `LRS` disks failing cross-AZ pod rescheduling, or `subPath` breaking `ConfigMap` symlink reloads), re-read that section of the chapter before advancing.
