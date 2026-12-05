# Exercise Companion: How To Use It

This folder is the **interview-readiness companion** to the nine narrative modules in [`../00-START-HERE.md`](../00-START-HERE.md).
Reading a comparison table builds passive recognition; articulating *why* one Azure service or configuration beats its alternatives without looking at the page is what prepares you for live Principal system-design and architecture-review loops.

## Contents of `exercises/`

| Path | What it is |
| --- | --- |
| [`00-HOW-TO-USE.md`](./00-HOW-TO-USE.md) | This guide: how to practice each section in 15 to 20 minutes per module. |
| [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) | Nine exercise sections (`Section 01` through `Section 09`). Each section has **Part A (Active Recall)** of five concise conceptual questions and **Part B (Principal Design & Troubleshooting Scenarios)** presenting two realistic interview prompts. |
| [`ANSWER-BOOK.md`](./ANSWER-BOOK.md) | Complete model answers for all `45` Part A recall prompts and all `18` Part B interview scenarios, calling out both the recommended architecture and the tradeoffs worth naming out loud. |

## How the exercises are structured

Each section pairs rapid conceptual recall with realistic interview problem-solving across two core skills:
1. **Deliberate Service Selection & Tradeoffs**: Given throughput, latency, networking, consistency, and team-size constraints, can you pick the right Azure building blocks (`ACA` vs `AKS` vs `Functions`, `ZRS` vs `GRS`, `PostgreSQL` vs `Cosmos DB`, `Event Hubs` vs `Service Bus`) and explain when you would switch?
2. **Operational & Failure-Mode Diagnosis**: When presented with a realistic cloud bottleneck (outbound `SNAT` timeouts on one node, Cosmos DB `429`s at `15%` utilization, duplicate Service Bus job executions, or a weekend canary promotion that broke Monday traffic), can you pinpoint the mechanism and propose a clean fix?

## The three-step practice loop (15–20 minutes per module)

1. **Close the chapter and answer Part A out loud or in bullet notes**: Open [`EXERCISE-COMPANION.md`](./EXERCISE-COMPANION.md) to the matching section. Keep each answer to two or three direct sentences, just as you would speak in an interview.
2. **Sketch and defend both Part B scenarios**: For Scenario 1 (Architecture Choice), list the chosen Azure services, one key configuration guardrail, and the main tradeoff you are accepting. For Scenario 2 (Production Diagnosis), name the root cause, the immediate mitigation, and the structural fix.
3. **Compare with [`ANSWER-BOOK.md`](./ANSWER-BOOK.md)**: Check whether you caught the subtle traps (such as unpaired Azure regions, `R_total / P` partition dilution, or `Session` token propagation across stateless pods) before moving to the next module.
