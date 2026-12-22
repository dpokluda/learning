# How to use the exercise companion

Some exercises run against a disposable tenant. Others give you the records needed to make a decision without a second tenant,
a policy change or a running service. The optional extensions are not prerequisites for later chapters.

---

## The loop

For each module, in this order:

**Read the module.** All of it, including the "Things that will bite you" section, which is where most
of the questionnaire answers hide.

**Answer Part A in your own words.** Explain the decision before looking up the details.
Chapters 6–14 each have three questions. Use module 15 for command syntax, GUIDs and error codes.

**Do Part B.** Predict the outcome before running a command or reading the worked answer.
For a supplied case, name the evidence that would change your decision.

**Check against the answer book.** [`ANSWER-BOOK.md`](ANSWER-BOOK.md) explains the expected observations and the reasoning behind them.

**Clean up.** Every lab ends with a cleanup step. Do it the same day.

If you fumbled more than two questionnaire answers or the lab did not behave as described, reread the
module before moving on. The modules are strictly cumulative; a shaky module 04 makes modules 06 and 14
much harder than they need to be.

---

## Before you start

Complete [`../SETUP.md`](../SETUP.md) first. You need the Azure CLI signed in, a tenant where you can
create app registrations, and a scratch resource group. The one-line check:

```powershell
az account get-access-token --scope "https://graph.microsoft.com/.default" --query tokenType -o tsv
```

If that prints `Bearer`, you are ready.

Examples use **PowerShell on Windows** unless marked otherwise. Two syntax notes that will save you time:

- In `az rest` URLs, escape Graph's OData parameters with a backtick — `` `$filter ``, `` `$select `` —
  because PowerShell would otherwise expand `$filter` as a variable and send an empty string.
- Use `curl.exe`, not `curl`, when you want real curl rather than PowerShell's `Invoke-WebRequest`
  alias.

On bash the same commands work with `$filter` unescaped and single-quoted JSON bodies.

---

## Permissions, and what to do if you do not have them

Every lab carries one of three markers:

**🟢 Read-only** means no Azure or directory changes. Some exercises create a local project. Keep lab identifiers and tokens private.

**🟡 Directory writes.** Use a disposable tenant in which you may manage test applications.
Chapter 5 uses two test applications and requires admin consent for a role on your own test API.
Only the optional extension requires separate approval for a Microsoft Graph application permission.

**🔴 Azure writes.** Resource creation and role assignment are separate permissions. Use only the scratch scope and approved lab identities.

Where a 🟡 or 🔴 lab has a meaningful read-only version, it is given under **Read-only alternative**.
Those alternatives teach most of the same lesson by inspecting objects that already exist in your
tenant rather than creating new ones — which is often more interesting anyway, because real objects are
messier than clean ones.

If you are blocked on permissions entirely, do the labs marked 🟢, do every Part A, and read the
answer-book walkthroughs for the rest. You will lose the muscle memory but keep the understanding.

---

## Safety rules

These are not decorative. Identity mistakes in a shared tenant affect other people.

**Use recognizable, unique names.** Record the IDs of your own `identity-book-*` objects. Never use a prefix alone as a deletion criterion.

**Use a disposable environment.** A scratch resource group isolates Azure resources, not directory changes.
If you cannot create disposable test applications safely, use the worked outputs instead.

**Only change credentials on the throwaway application you created.** Use `--append` when adding credentials.
Module 07 explains why replacing an existing key can break a running deployment.

**Never paste a real token into a website.** The labs decode tokens locally, in PowerShell. That is a
habit worth forming even for throwaway tokens.

**Do not commit anything you produce here.** Secrets, tokens and certificates created during the labs
are real credentials, however short-lived.

**Clean up the same day.** An abandoned service principal with a secret is exactly the phantom
permission module 13 warns about, and you have now created one.

---

## What is in the companion

| Chapter | Module | Lab | Marker |
|---|---|---|---|
| 1 | 01 — Entra as directory and issuer | Read a tenant's discovery documents and JWKS with no credentials at all | 🟢 |
| 2 | 02 — The object model | Create an app, create its service principal, and map all four GUIDs | 🟡 |
| 3 | 03 — OAuth flows | Run the client credentials and device code flows by hand with `curl` | 🟡 |
| 4 | 04 — Tokens and claims | Decode four tokens for four resources and diff their claims | 🟢 |
| 5 | 05 — Permissions and consent | Define a Parcel Desk role, request it, grant it and compare three tokens. Optional: repeat with Microsoft Graph. | 🟡 |
| 6 | 06 — Validating tokens | Decide whether four calls to the same endpoint should succeed | 🟢 |
| 7 | 07 — Credentials | Compare secret and certificate sign-ins. Optional GitHub Actions lab requires a separate Azure grant. | 🟡 / 🔴 |
| 8 | 08 — Managed identities | Match the identity to Reader. Optionally read a group from an approved VM. | 🔴 |
| 9 | 09 — Authorization models | Explain effective permissions across two overlapping roles | 🟢 |
| 10 | 10 — Outbound | Read a resource group with the CLI and an explicit SDK credential | 🟢 |
| 11 | 11 — Cross-tenant | Trace both tokens and identify the customer principal | 🟢 |
| 12 | 12 — Conditional Access | Decide when to relay a challenge, prompt or stop | 🟢 |
| 13 | 13 — Threat model | Reconcile lab grants, owners and expiry dates with the operations the workload performs | 🟢 |
| 14 | 14 — Diagnostics | Locate the first failing operation in three incident records | 🟢 |
| **Capstone** | 02–14 | Design and review the service. Optionally build the home-tenant trust. | 🟢 / 🔴 |

---

## A note on time

Do one main exercise after each chapter. Stop once you can explain the result.
The portal and SDK labs take more setup than the short case studies. Save optional extensions for a separate session.

Start with [`EXERCISE-COMPANION.md`](EXERCISE-COMPANION.md), Chapter 1.
