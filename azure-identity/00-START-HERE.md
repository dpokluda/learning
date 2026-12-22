# Azure Identity — Self-Paced Study Book

> **Audience:** a senior developer who already ships services on Azure and now needs to reason about
> *identity itself* the way the Entra ID and platform-security people do: tenants and token issuance,
> the object model behind an "app", OAuth and OIDC flows as engineering choices rather than trivia,
> tokens as artifacts with claims you must validate, credentials and why the industry is deleting
> them, managed identities in depth, the four different authorization systems Azure hands you, and the
> diagnostics that turn `AADSTS7000215` from a wall into a two-minute fix.
>
> **What this book is not.** It is not an Azure tutorial, an ARM control-plane course or a portal walkthrough. Every page is
> spent on the things that are hard to find, easy to get subtly wrong, and expensive when you do: why
> your API accepted a token minted for somebody else, why a *v1.0 endpoint* can hand you a *v2.0
> token*, why a managed identity can keep old group membership for hours after a change,
> why a service can still work with a certificate that its next deployment cannot use,
> and why a client secret in Key Vault is still a client secret.
>
> **The example.** It is 02:00. The Parcel Desk scheduler has just called the inventory API and received a 403.
> At 02:05 an operator presses **Refresh** in the portal. The same inventory refresh works.
> Does the scheduler need an Azure role, a Microsoft Graph permission, or something on your own API?
> Before changing a single grant, you need to know which call failed and which principal made it.
>
> **How to read the evidence.** The chapters link to the Microsoft identity platform, Microsoft Graph, Azure CLI and SDK references.
> The scenario is fictional. Sample output illustrates the relationships to look for, not a set of IDs to copy into your tenant.
> The online exercises let you compare those relationships with what your own lab actually returns.

**Found the folder first?** [`README.md`](README.md) is the front door; [`SETUP.md`](SETUP.md) is the
tooling, access and cost checklist. Do `SETUP.md` before module 01 — the exercises are **online**, and
one of the prerequisites (a tenant where you may create an app registration) can take longer to obtain
than the first three modules take to read.

---

## How to use this path

The teaching modules (**01–14**) are written to be *read*, not skimmed: connected prose that carries
you from "what is a tenant, mechanically" to "here is how I would triage this at 2am." Read them in
order. Each opens with a short framing and its one prerequisite, moves through explanation punctuated
by decoded tokens, real command output shapes, comparison tables and mermaid diagrams, and closes with
a **"Before you move on"** recap that doubles as a self-test.

The dependency spine is: module **02** (the object model) and module **04** (what is actually in a
token) are load-bearing for everything after them. If you skip one thing, do not skip those two.

A reading note. The JSON payloads and command outputs are there to show you the *shape* of a contract
— read them, understand what each field does, move on. Where the book states a number (a token
lifetime, a credential limit, a cache TTL) it is because that number is load-bearing and worth
remembering. Where behaviour differs by cloud, by token version, or by SDK version, the text says so
rather than pretending there is one answer.

**If you only have thirty minutes:** read module **04** (tokens and claims), the validation checklist
in module **06**, and the credential decision table in module **07**. That trio is the spine of nearly
every identity bug you will ever debug.

After each module, use the [exercise companion](exercises/00-HOW-TO-USE.md) to predict an outcome and explain what would prove it.
Some labs use a disposable tenant. Others give you the evidence directly.
From module 06 onward, use the checklists and reference while you work. Remember how to make the decision, not every flag or error code.

---

## The map (read in this order)

The estimates assume active reading — decoding the tokens, running the commands the module asks you to
run, and doing that module's lab. Halve them if you only read.

### Part I — The substrate

| # | Module | What you'll be able to do after it | Time |
|---|--------|------------------------------------|------|
| **00** | [Start Here](00-START-HERE.md) | Understand the plan, the vocabulary, and the source tiers. | 15 min |
| **01** | [Entra ID as a directory and as a token issuer](01-entra-as-directory-and-issuer.md) | Separate the two jobs Entra does, name every endpoint variant and what it means, and stop confusing *authority* with *audience*. | 1.25 h |
| **02** | [The object model: applications, service principals, identities](02-the-object-model.md) | Say exactly what each of the four GUIDs is for, why an app can exist with no service principal, and what `signInAudience` commits you to. | 1.5 h |

*Part I subtotal: 3 h.*

### Part II — Protocol, tokens, permissions

| # | Module | What you'll be able to do after it | Time |
|---|--------|------------------------------------|------|
| **03** | [OAuth 2.0 and OpenID Connect, properly](03-oauth-and-oidc-flows.md) | Choose the right flow from the app's shape in one step, and write the exact token request for it. | 1.75 h |
| **04** | [Tokens as artifacts: claims, versions, lifetimes](04-tokens-and-claims.md) | Read any Entra token out loud, know which claims are safe for authorization, and explain why the endpoint does not decide the token version. | 2 h |
| **05** | [Permissions, scopes, roles and consent](05-permissions-scopes-and-consent.md) | Distinguish delegated from application permissions in the object model, the token and the Graph, and design a consent story an admin will approve. | 1.75 h |
| **06** | [Being called: validating a token](06-validating-tokens-inbound-auth.md) | Implement or review a resource server's validation without leaving a hole, and configure inbound auth (including Microsoft.Identity.Web) deliberately. | 2 h |

*Part II subtotal: 7.5 h.*

### Part III — Proving who you are

| # | Module | What you'll be able to do after it | Time |
|---|--------|------------------------------------|------|
| **07** | [Credentials and the road to secretless](07-credentials-and-secretless.md) | Pick a credential on blast radius and rotation cost rather than convenience, and explain certificate rollover and federated identity credentials to a reviewer. | 2 h |
| **08** | [Managed identities in depth](08-managed-identities.md) | Match the host attachment, identity selection and role assignment, and explain why a working sign-in can still lead to a 403. | 2 h |

*Part III subtotal: 4 h.*

### Part IV — Authorization and application

| # | Module | What you'll be able to do after it | Time |
|---|--------|------------------------------------|------|
| **09** | [Authorization models: RBAC, ABAC, directory roles, app roles](09-authorization-models.md) | Choose the right authorization system for a requirement, and write a custom role or ABAC condition that says what you meant. | 2 h |
| **10** | [Calling Azure: outbound client engineering](10-calling-azure-outbound.md) | Build a service that acquires tokens correctly under caching, multi-tenancy, throttling and claims challenges. | 1.75 h |
| **11** | [Cross-tenant and multi-tenant patterns](11-cross-tenant-and-multitenant.md) | Trace the federated exchange from Blue to Green and identify which tenant controls each trust and grant. | 1.5 h |

*Part IV subtotal: 5.25 h.*

### Part V — Security and operations

| # | Module | What you'll be able to do after it | Time |
|---|--------|------------------------------------|------|
| **12** | [Conditional Access, MFA and CAE for developers](12-conditional-access-and-cae.md) | Handle a claims challenge end to end and stop treating Conditional Access errors as generic failures. | 1.25 h |
| **13** | [The identity threat model](13-identity-threat-model.md) | Run an identity design review that finds the confused deputy, the standing access and the phantom permission. | 1.5 h |
| **14** | [Diagnostics: tokens, GUIDs, AADSTS codes and logs](14-diagnostics-and-error-codes.md) | Take any identity failure from symptom to root cause with a fixed procedure instead of guesswork. | 1.5 h |

*Part V subtotal: 4.25 h.*

### Reference

| # | Module | What you'll be able to do after it | Time |
|---|--------|------------------------------------|------|
| **15** | [Reference — glossary, disambiguation, error catalog, endpoints, links](15-reference.md) | Look up any term, claim, endpoint, error code or command fast. | — |

Budget **roughly 24–28 hours** of active study, including the capstone. At four hours a week that is six to seven weeks;
at an hour most weeknights, about five.

---

## Source tiers (so you trust the right thing)

- **Tier 0 — normative reference documentation**: the Microsoft identity platform reference pages
  (access-token claims reference, app manifest reference, protocol pages), the Microsoft Graph v1.0
  resource reference, and the Azure CLI command reference. These define the contract; every
  non-obvious claim in this book cites one.
- **Tier 1 — shipping SDK behaviour**: the `Azure.Identity` credential-chain documentation and README
  for the current release. Where the SDK and a conceptual doc disagree about ordering or defaults, the
  SDK page wins and the book says which release it describes.
- **Tier 2 — conceptual and guidance docs**: overviews, best-practice pages, threat guidance. Useful,
  occasionally lagging; cited as such.
- **Tier 3: worked examples.** The examples use two fictional organizations. Blue operates Parcel Desk. Green is its first customer.
  Each decides what to authorize in its own directory. The identities are listed in [module 15](15-reference.md#the-running-scenarios-identifiers).

Prefer the more specific contract when sources disagree. The field you see in a decoded token may be an implementation detail.
Before depending on it, look for a documented meaning, a statement about when it is present and a safe decision to make when it is missing.
That is the difference between using a token to diagnose a failure and using it to decide whether to release data.

---

## The one-paragraph version (so the whole thing has a spine)

Microsoft Entra ID does two separable jobs: it is a **directory** of objects (users, groups,
applications, service principals) and it is a **security token service** that mints signed JWTs. An
*application* is a blueprint that lives in one tenant; a *service principal* is the local account that
blueprint gets in each tenant where it is used, and it is the thing that holds permissions. To act as
an application you present a **credential** — a secret, a certificate, or, increasingly, no stored
credential at all but a **federated** assertion from an issuer Entra has been told to trust; a
**managed identity** is Azure holding that credential for you. You exchange the credential (plus,
sometimes, a user's sign-in) for an **access token** through one of a small number of **OAuth flows**,
and the token is a bag of **claims** whose audience, issuer, tenant, scopes and roles the *resource*
must validate — never the client. What the token lets you *do* is decided by a different system
entirely: Azure RBAC for Azure resources, Entra directory roles for the directory, app roles and
scopes for your own API. Every identity incident in Azure is one of: the wrong credential, the wrong
audience, the wrong tenant, too much standing access, or a validation check nobody wrote.

---

## Vocabulary you'll meet (full glossary in module 15)

| Term | One-liner |
|------|-----------|
| **Tenant** | An instance of Entra ID: the directory *and* the issuer boundary. Identified by a GUID. |
| **Application (app registration)** | The blueprint: `appId`, credentials, audiences, declared permissions. Holds no permissions itself. |
| **Service principal (SP)** | The local account an application gets in a tenant. The thing role assignments point at. |
| **`appId` / client ID** | The public identity of an application. Same value in every tenant. |
| **Object ID** | Two different things: the app registration's object ID (Graph handle for the blueprint) and the SP's object ID (the RBAC principal). |
| **Managed identity** | A service principal whose credential Azure creates, rotates and never shows you. No app registration. |
| **Authority** | The `https://login.microsoftonline.com/{tenant}` you authenticate *against* — the issuer. |
| **Audience (`aud`)** | The resource the token is *for*. Not the same idea as the authority. |
| **Scope (`scp`)** | A delegated permission in a user token. Space-separated. |
| **App role (`roles`)** | An application permission — or an app-specific role assigned to a user. |
| **`.default`** | "Give me everything already consented for this resource." Mandatory for client credentials and OBO. |
| **FIC / workload identity federation** | A trust relationship replacing a stored credential: an external issuer's token is exchanged for an Entra token. |
| **Certificate rollover** | Register the next public key, move the signers, verify a fresh acquisition, then retire the old key. |
| **OBO** | On-behalf-of: a middle tier exchanges the user's token for a downstream token. |
| **Azure Lighthouse** | Delegation of supported Azure management operations across tenants, not an OAuth flow. |
| **CAE** | Continuous access evaluation: near-real-time revocation, paid for with long-lived tokens and claims challenges. |
| **Microsoft.Identity.Web** | A .NET library for integrating Microsoft identity with ASP.NET Core, including web API authentication and permission checks. |
| **AADSTS** | The prefix on every Entra token-service error code. Your fastest diagnostic. |

---

## Where the source material lives

| Source | Path / URL | What it is |
|--------|-----------|-----------|
| Identity platform reference | <https://learn.microsoft.com/entra/identity-platform/> | Claims references, protocol pages, app manifest, error codes. Tier 0. |
| Microsoft Graph v1.0 reference | <https://learn.microsoft.com/graph/api/overview> | `application`, `servicePrincipal`, `federatedIdentityCredential`, `oauth2PermissionGrant`, `appRoleAssignment`. |
| Azure CLI reference | <https://learn.microsoft.com/cli/azure/> | Exact flags for every command the labs use. |
| `Azure.Identity` for .NET | <https://learn.microsoft.com/dotnet/api/overview/azure/identity-readme> | The credential chain, caching and options you actually ship. |
| Protected web APIs | <https://learn.microsoft.com/entra/identity-platform/scenario-protected-web-api-verification-scope-app-roles> | Enforcing delegated scopes and application roles. |
| Azure RBAC | <https://learn.microsoft.com/azure/role-based-access-control/overview> | Principals, role definitions, assignments and scope. |
| Workload identity federation | <https://learn.microsoft.com/entra/workload-id/workload-identity-federation> | How an external assertion can replace a stored secret. |

---

## Three scope boundaries this book deliberately respects

**Who may start the refresh?** The scheduler calls the Parcel Desk API as an application. An operator calls it through a portal.
The API owns that distinction. The scheduler's permission to ask for a refresh is not a role assignment on an Azure subscription.
Modules 03 through 06 take the two requests apart, down to the fields the API validates.

**Who reads the inventory?** The API normally reads Graph and ARM as a workload.
Graph sees an application asking about membership. ARM sees a principal trying to read a resource group.
Neither has to know which button the operator clicked. Modules 07 through 10 explain how one workload can have access to the first service and get a 403 from the second.

**Whose directory is involved?** A customer can authorize an inventory application in its own tenant without giving the publisher a user account.
That is not the only design. Green might prefer to run a worker locally, or delegate a set of management operations through Lighthouse.
Module 11 compares the choices. Modules 12 through 14 ask what happens when a grant changes, a token stops working or the system behaves differently after deployment.

---

## Authoritative starting links (full list in module 15)

- **Identity platform docs:** <https://learn.microsoft.com/entra/identity-platform/>
- **Access token claims reference:** <https://learn.microsoft.com/entra/identity-platform/access-token-claims-reference>[^claims]
- **AADSTS error code reference:** <https://learn.microsoft.com/entra/identity-platform/reference-error-codes> and the live lookup at <https://login.microsoftonline.com/error>
- **Local token inspection:** [Module 14](14-diagnostics-and-error-codes.md). Never paste live tokens into a website.
- **`Azure.Identity` credential chains:** <https://learn.microsoft.com/dotnet/azure/sdk/authentication/credential-chains>

When `SETUP.md` checks out, go to [Module 01](01-entra-as-directory-and-issuer.md).

[^claims]: *Access token claims reference*, Microsoft Learn. <https://learn.microsoft.com/entra/identity-platform/access-token-claims-reference>
