# Azure Identity — a self-paced study book for senior Azure developers

A book-length, narrative course on **Microsoft Entra ID and the Microsoft identity platform**, written
for an engineer who already builds on Azure and now needs to design and implement identity properly:
choosing flows, issuing and validating tokens, picking credentials, modelling authorization, and
debugging the whole thing when it fails at four in the afternoon.

Read the modules in order. Each teaching module ends with a practical exercise or a short case to work through.

---

## What this is

Fifteen numbered modules of connected prose — not a bullet-point reference, not a link farm, and not a
transcript of Microsoft Learn. Every module explains *why* the platform is shaped the way it is, works
through concrete examples (decoded tokens, real command output, sequence diagrams), names the things
that will bite you, and closes by tying itself back to the arc.

The running example is **Parcel Desk**, a fictional service that keeps an inventory of the Azure resources used by a delivery company.
Operators sign in to refresh the inventory. A scheduler does the same thing unattended at night.
The service checks group membership in Microsoft Graph and reads resource groups through Azure Resource Manager (ARM).
Then a second company asks to use it without handing over a password or moving its subscriptions.

That is a small enough service to keep in your head and a surprisingly demanding identity problem.
Who is calling the API, who is the API when it calls Graph, and whose directory issues the token when the customer owns the resource?
Keep those three questions separate and a great deal of the platform starts to make sense.

## What this is not

It is **not an ARM course.** We follow the request far enough into ARM to see which principal is being authorized,
which operation it is attempting and at what scope. For the evaluation rules themselves, start with
[Azure role-based access control](https://learn.microsoft.com/azure/role-based-access-control/overview).

It is **not a Microsoft Learn substitute.** Where Learn is authoritative — exact CLI flags, the complete
claims reference, the full error catalogue — this book cites it rather than paraphrasing it, and every
non-obvious claim carries a footnote you can open.

It is **not about SAML, WS-Federation, Entra External ID / B2C, or Active Directory Domain Services.**
Those are real and adjacent, and including them would double the length without helping the target
reader, who is building services on OAuth 2.0 and OpenID Connect.

It is **not a portal walkthrough.** The portal examples connect a setting to the object it changes.
The CLI and SDK examples show how to inspect that object or use it from code.

---

## What you will be able to do at the end

Read any Entra token out loud and say which claims are safe to authorize on. Choose a flow from the
shape of an application in a single step, and write the exact token request for it. Design a consent
story an administrator will actually approve. Implement or review a resource server's token validation
without leaving a hole — including the authorization step no library performs for you. Choose a
credential on blast radius and rotation cost rather than convenience, and explain to a reviewer why the
answer is usually "no credential at all." Predict managed-identity failures from first principles.
Choose correctly between Azure RBAC, ABAC, directory roles and app roles. Ship an outbound client that
behaves under caching, throttling, multi-tenancy and claims challenges. Run an identity design review
that finds the confused deputy and the standing access nobody owns. And take any identity failure from
symptom to root cause with a fixed procedure instead of guesswork.

---

## Prerequisites

You should be comfortable with Azure at a working level — subscriptions, resource groups, the CLI — and
with HTTP, JSON and the general idea of a bearer token. You do **not** need prior Entra knowledge; the
book builds the object model from scratch in modules 01 and 02.

For the labs you need an Azure subscription and a tenant where you may create app registrations, plus
the tooling in [`SETUP.md`](SETUP.md). Several labs need elevated permissions (Application
Administrator, or Owner on a scratch resource group); each of those says so and offers a read-only
alternative.

For a shorter introduction to Azure's management and data planes, see
[Entra ID, managed identities and Key Vault](https://github.com/dpokluda/learning/blob/main/azure-essentials/04-entra-id-managed-identities-and-key-vault.md).
You can also start directly with module 01.

---

## The modules

Time estimates assume **active** study — running the commands, opening the cited source, doing the
module's lab — not skimming. Halve them if you only read.

### Part I — The substrate

| # | Module | What it does | Time |
|---|--------|--------------|------|
| **00** | [Start Here](00-START-HERE.md) | The plan, the vocabulary, the source tiers, and the spine of the whole book. | 15 min |
| **01** | [Entra ID as a directory and as a token issuer](01-entra-as-directory-and-issuer.md) | Two jobs, one service; tenants as boundaries; every endpoint variant and what it means; why the legacy names still leak. | 1.25 h |
| **02** | [The object model](02-the-object-model.md) | Application vs service principal vs managed identity vs user; the four GUIDs; `signInAudience`; the objects that exist without their partner. | 1.5 h |

*Part I subtotal: 3 h.*

### Part II — Protocol, tokens, permissions

| # | Module | What it does | Time |
|---|--------|--------------|------|
| **03** | [OAuth 2.0 and OpenID Connect, properly](03-oauth-and-oidc-flows.md) | The flow taxonomy as a decision tree: auth code + PKCE, client credentials, on-behalf-of, device code, and why ROPC and implicit are dead. | 1.75 h |
| **04** | [Tokens as artifacts](04-tokens-and-claims.md) | Access vs ID vs refresh; JWT anatomy; two fully decoded payloads; the claims that matter; versions, lifetimes, JWKS and key rollover. | 2 h |
| **05** | [Permissions, scopes, roles and consent](05-permissions-scopes-and-consent.md) | Trace grants to `scp` and `roles`, explain `.default`, and design least-privilege access for the portal, scheduler and worker. | 1.75 h |
| **06** | [Being called: validating a token](06-validating-tokens-inbound-auth.md) | Distinguish what a validator proves from what the API must decide. Use the checklist during implementation. | 2 h |

*Part II subtotal: 7.5 h.*

### Part III — Proving who you are

| # | Module | What it does | Time |
|---|--------|--------------|------|
| **07** | [Credentials and the road to secretless](07-credentials-and-secretless.md) | Change credentials without changing the caller. Follow a GitHub assertion into an Azure API call. | 2 h |
| **08** | [Managed identities in depth](08-managed-identities.md) | Attach an identity, grant it access and select it in code. Distinguish a missing attachment from a missing grant. | 2 h |

*Part III subtotal: 4 h.*

### Part IV — Authorization and application

| # | Module | What it does | Time |
|---|--------|--------------|------|
| **09** | [Authorization models](09-authorization-models.md) | Four systems that all get called "permissions": Azure RBAC, Entra directory roles, app roles, delegated scopes — and how to choose. | 2 h |
| **10** | [Calling Azure: outbound client engineering](10-calling-azure-outbound.md) | Use the same SDK read locally and on Azure, choose the credential and diagnose a refusal. | 1.75 h |
| **11** | [Cross-tenant and multi-tenant patterns](11-cross-tenant-and-multitenant.md) | Use a managed identity to authenticate a multi-tenant application and trace the grant in the customer's directory. | 1.5 h |

*Part IV subtotal: 5.25 h.*

### Part V — Security and operations

| # | Module | What it does | Time |
|---|--------|--------------|------|
| **12** | [Conditional Access, MFA and CAE](12-conditional-access-and-cae.md) | The fourth party in every exchange; recoverable vs terminal failures; claims challenges end to end; why CAE tokens live a day. | 1.25 h |
| **13** | [The identity threat model](13-identity-threat-model.md) | Credential leakage, token replay, the confused deputy, over-privilege and phantom permissions, auditing, and a design-review checklist. | 1.5 h |
| **14** | [Diagnostics](14-diagnostics-and-error-codes.md) | The four questions, decoding tokens locally, the `AADSTS` catalogue grouped by what is missing, and sign-in logs. | 1.5 h |

*Part V subtotal: 4.25 h.*

### Reference

| # | Module | What it does | Time |
|---|--------|--------------|------|
| **15** | [Reference](15-reference.md) | Disambiguation table, claims cheat sheet, endpoints, `AADSTS` catalogue, command cheat sheet, glossary, curated links. | — |

Allow **roughly 24–28 hours** of active study, including the capstone. The chapter estimates are for reading and working through the companion.
At four hours a week that is six to seven weeks; at an hour most weeknights, about five.

---

## The exercise companion

The [`exercises/`](exercises/) folder combines Azure CLI and SDK labs with supplied records.
You can work through the cross-tenant, Conditional Access, access review and diagnostic cases without changing a customer's directory or policies.

- [`00-HOW-TO-USE.md`](exercises/00-HOW-TO-USE.md) — the loop, the environment, safety rules, and how to
  clean up.
- [`EXERCISE-COMPANION.md`](exercises/EXERCISE-COMPANION.md) — explain the concept in **Part A**, then use it in **Part B**.
- [`ANSWER-BOOK.md`](exercises/ANSWER-BOOK.md) — worked answers, expected observations and how to interpret them.

Read the permissions and cost notes in [SETUP](SETUP.md) before creating anything.
The companion marks elevated steps and gives a **read-only
alternative** where one exists. If you cannot run a step, predict its result first and follow the worked output in the answer book.

The optional GitHub Actions exercise in chapter 7 requires an approved test repository and a scoped Azure grant.
The capstone's optional build configures only the home side of the cross-tenant trust.

---

## Pacing routes

**The thorough route** — all fifteen modules in order, every lab, roughly 24–28 hours over five to seven
weeks. Take the extra time in modules 04, 06 and 07; they carry the most load and everything later
leans on them.

**The intensive route** — a focused fortnight at ten to twelve hours a week. Read every module but do
the labs only for 02, 04, 05, 07, 08 and 14, which are the ones whose muscle memory you will actually
use. Skim module 15 rather than reading it.

**The design-review route** — about six hours, when you need to be credible about identity in a review
on Thursday. Read [00](00-START-HERE.md), [02](02-the-object-model.md),
[04](04-tokens-and-claims.md), [06](06-validating-tokens-inbound-auth.md),
[07](07-credentials-and-secretless.md) and [13](13-identity-threat-model.md), then keep
[15](15-reference.md) open. You will not be able to debug an outage, but you will spot the confused
deputy and the standing secret.

---

## Sources and how much to trust them

The book uses four tiers, and says which one it is relying on whenever the answer is not obvious.

**Tier 0 — protocol and product reference**: Microsoft Learn's identity platform, Graph and CLI
references, plus the RFCs. Authoritative, and footnoted throughout.

**Tier 1 — observed behaviour**: things reproducible from a live tenant, such as the exact error a
misconfigured certificate produces. Trustworthy, and stated as observation.

**Tier 2: design choices.** Parcel Desk is an example, not a platform contract.
The scheduler's application role, the operator's delegated scope and the decision to approve each customer separately are choices you will defend in the capstone.
When a token contains an additional field, distinguish what you observed from what the resource has documented.
The distinction matters most when you are about to write an authorization check.

---

## Using the examples

The Parcel Desk names and identifiers are fictional. Well-known service identifiers, such as Microsoft Graph's application ID,
are labelled separately. Use the identifiers returned by your own lab, not the values printed in a worked example.
Run write operations only in a disposable environment you are authorized to administer.
Keep live tokens, command transcripts, tenant data and generated credentials out of repositories and shared notes.

---

## Where to start

Read [`SETUP.md`](SETUP.md) first and get `az account get-access-token` working, then open
[`00-START-HERE.md`](00-START-HERE.md).
