# 01 — Microsoft Entra ID as a Directory and as a Token Issuer

> *Prereq: none beyond working Azure literacy. This is the substrate module: it establishes the two
> jobs Entra does, the tenant as a boundary, and the endpoint vocabulary the rest of the book uses
> without re-explaining.*
>
> *Scope note: this module is about the issuer and the directory as **infrastructure**. The objects
> inside the directory — applications, service principals, managed identities — get their own module
> next.*

---

## Two jobs wearing one name

Almost every confusing thing about Azure identity becomes clear the moment you separate the two
completely different jobs Microsoft Entra ID performs.

The first job is that Entra is a **directory**. It stores objects — users, groups, devices,
applications, service principals — with properties and relationships between them, and it exposes
them through Microsoft Graph. When you run `az ad sp show --id <appId>` you are querying a database.
Nothing about that call involves cryptography or protocol; you are reading rows.

The second job is that Entra is a **security token service** (STS). It receives authentication
requests over the OAuth 2.0 and OpenID Connect protocols, decides whether the caller is who they claim
to be, consults the directory for what should go in the answer, and mints a **signed JWT**. When your
service calls `https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token` you are talking to that
service, and the directory only appears indirectly, as the source of truth behind the claims.

These two jobs have different endpoints (`graph.microsoft.com` versus `login.microsoftonline.com`),
different failure modes (a Graph `403 Forbidden` about `Application.Read.All` versus an
`AADSTS7000215` about a client secret), different permission systems, and different mental models. The
single most common source of muddled thinking in identity discussions is a sentence that silently
switches between them — "the app doesn't have permission" can mean *the directory object has no
`appRoleAssignment`* or *the token contained no matching `roles` claim* or *ARM found no role
assignment for the principal ID*, and those are three separate systems with three separate fixes.
Train yourself to ask, every time: **directory statement, or token statement?**

The rest of the book leans on that split constantly. Modules 02 and 05 are directory modules; modules
03, 04 and 06 are token modules; module 09 is about a third thing entirely — the *resource-side*
authorization systems that consume tokens. Keeping the three apart is most of the skill.

---

## The tenant is the boundary for both jobs

A **tenant** is a single instance of Entra ID. Every tenant has an immutable GUID — the tenant ID —
and one or more domain names. A company can add a second verified domain without creating a second directory.
In Parcel Desk, Blue's tenant is `11111111-1111-4111-8111-111111111111`. Green's is `22222222-2222-4222-8222-222222222222`.
These are deliberately invented IDs. In the discovery exercise, use the actual tenant returned by your CLI.
Consumer Microsoft accounts use the special tenant `9188040d-6c67-4c5b-b112-36a304b66dad`.

The tenant is the boundary of the *directory*: a user object exists in exactly one tenant as a member,
and appears in others only as a guest. It is equally the boundary of the *issuer*: a token issued by
tenant A carries tenant A's issuer value and is signed by tenant A's keys, and a resource that trusts
tenant A must make a deliberate decision to also trust tenant B. This is why "which tenant?" is the
first question in any cross-organisation identity design, and why module 11 exists.

Here is the single most valuable sentence in this module. **The
tenant in an authority URL is not "where the app is registered." It is "which directory should issue
this token."** An application registered in tenant A, if it is multi-tenant and has a service
principal in tenant B, authenticates against tenant B's authority to get a tenant-B token — and the
token's `tid` will say B, not A. Getting this backwards produces
`InvalidAuthenticationTokenTenant`-class failures where the token is perfectly valid, correctly
signed, and simply issued by the wrong directory for the resource you are calling. When you debug an
authority, ask *whose directory owns the resource I am about to call*, not *whose portal did I create
this app in*.

---

## The endpoints, and what each one commits you to

Every authentication request goes to an **authority**: a host plus a tenant segment. On the global
cloud the host is `login.microsoftonline.com`, and the tenant segment is one of five things.

| Tenant segment | Meaning | When to use it |
|---|---|---|
| `{tenantId}` (GUID) | Exactly this tenant. | Single-tenant apps, daemons, anything where you know the directory. Always the safest. |
| `contoso.onmicrosoft.com` (verified domain) | Exactly this tenant, resolved by domain name. | Human-friendly configuration. Resolves to the same thing as the GUID. |
| `common` | Work/school accounts **and** personal Microsoft accounts. | Apps that genuinely accept both. Requires care in issuer validation. |
| `organizations` | Work/school accounts in any tenant, no personal accounts. | Multi-tenant business apps. |
| `consumers` | Personal Microsoft accounts only. | Rare; consumer apps. |

The `common` and `organizations` endpoints are *not* tenants. They are routers: Entra figures out
which real tenant to use from the user's sign-in or the credentials presented, and the token that
comes back is issued by that real tenant with its real `tid`. A resource server that validates the
issuer by string-comparing against a `common` URL will therefore never match anything — a classic bug
covered properly in module 06.

Two protocol generations sit under each authority. The **v1.0** endpoints
(`/oauth2/authorize`, `/oauth2/token`) came from the original Azure AD and speak in terms of a
`resource` parameter — a URI naming the API you want. The **v2.0** endpoints
(`/oauth2/v2.0/authorize`, `/oauth2/v2.0/token`) are the Microsoft identity platform generation, are
standards-aligned with OIDC, and speak in terms of `scope` values like
`https://graph.microsoft.com/.default` or `api://…/Files.Read`. New code uses v2.0. Old code, and a
surprising amount of Azure infrastructure, still uses v1.0.

```text
Authority:   https://login.microsoftonline.com/{tenant}
  v1.0:      /oauth2/authorize        /oauth2/token        ← parameter: resource=https://graph.microsoft.com
  v2.0:      /oauth2/v2.0/authorize   /oauth2/v2.0/token   ← parameter: scope=https://graph.microsoft.com/.default
  discovery: /.well-known/openid-configuration              (v1 metadata)
             /v2.0/.well-known/openid-configuration         (v2 metadata)
  keys:      /discovery/keys                                (v1 signing keys)
             /discovery/v2.0/keys                           (v2 signing keys)
```

Do not carry away the belief that "v2.0 endpoint means v2.0 token." That is the single most
consequential misconception in this whole area, and module 04 spends real time on it: the *access*
token's version is chosen by the **resource** you are asking for, through its
`requestedAccessTokenVersion` setting — not by the endpoint the client called.[^tokens] Only the *ID*
token's version follows the endpoint. Call the v2.0 endpoint for a resource configured as v1.0 and you
will get a v1.0 access token with `iss` of `https://sts.windows.net/{tid}/`, and if you wrote your
validation against v2.0 assumptions it will fail in a way that makes no sense until you know this.

---

## Discovery: never hardcode anything

Both generations publish an **OpenID Connect discovery document** at a well-known path, and everything
a resource server needs to validate tokens is in it or one hop away. Fetch one now, because seeing it
makes the abstraction concrete:

```powershell
$tenant = az account show --query tenantId -o tsv
Invoke-RestMethod "https://login.microsoftonline.com/$tenant/v2.0/.well-known/openid-configuration" |
  Select-Object issuer, jwks_uri, token_endpoint
```
For the fictional Blue tenant the shape would be:
```json
{
  "issuer": "https://login.microsoftonline.com/11111111-1111-4111-8111-111111111111/v2.0",
  "jwks_uri": "https://login.microsoftonline.com/11111111-1111-4111-8111-111111111111/discovery/v2.0/keys",
  "token_endpoint": "https://login.microsoftonline.com/11111111-1111-4111-8111-111111111111/oauth2/v2.0/token"
}
```

Three practical consequences follow. First, discovery is how you turn a domain into a tenant ID
without any credential at all: request
`https://login.microsoftonline.com/microsoft.com/v2.0/.well-known/openid-configuration` and read the
GUID out of the `issuer`. That is the fastest "what tenant is this domain?" tool you have, and it needs
no login. Second, the `jwks_uri` is where signing keys come from, and because Microsoft rotates those
keys continuously, **hardcoding a key or a thumbprint is a guaranteed future outage** — module 06
covers the caching rules. Third, the multi-tenant metadata document at
`https://login.microsoftonline.com/common/v2.0/.well-known/openid-configuration` returns an `issuer`
containing the literal placeholder `{tenantid}`, which is the platform telling you, in the contract
itself, that issuer validation for a multi-tenant app is a *templated* comparison rather than a string
equality check.[^issuer]

---

## Sovereign clouds: the same design, different constants

Azure's national clouds run separate Entra instances with separate hosts, and every constant changes
together. Because identity constants are the ones people hardcode most, this is a common source of
"works in prod, fails in Fairfax" bugs.

| Cloud | Login host | ARM audience | Graph audience |
|---|---|---|---|
| Global (public) | `login.microsoftonline.com` | `https://management.azure.com` | `https://graph.microsoft.com` |
| US Government | `login.microsoftonline.us` | `https://management.usgovcloudapi.net` | `https://graph.microsoft.us` |
| China (21Vianet) | `login.partner.microsoftonline.cn` | `https://management.chinacloudapi.cn` | `https://microsoftgraph.chinacloudapi.cn` |

Microsoft Cloud Germany closed on 29 October 2021 and is gone; you will still find code referencing
it. The rule that matters architecturally is that **a multi-tenant application cannot span national
clouds** — the clouds are separate directories with separate issuers, and an app registration in one
does not exist in another. If your service must operate in more than one cloud, it needs a separate
registration, separate credentials and separate configuration per cloud, and your code must take the
authority host, the ARM audience and the Graph audience from configuration rather than from a
constant. The Azure SDKs model this with an `AzureAuthorityHosts` constant set and per-cloud
`ArmEnvironment`-style configuration; use them. `az cloud show --query endpoints` prints the whole
constant set for the cloud you are currently logged into, which is the fastest way to get them right.

---

## Why the names are such a mess

You will read four generations of naming in a single afternoon, so it is worth knowing the
archaeology; it is not trivia, it is how you date a document you are reading.

**Azure Active Directory → Microsoft Entra ID.** The service was renamed in 2023. The old name
survives in the `AzureAD` PowerShell module, the `AAD` prefix on internal service names, the
`AADSTS` error prefix (which will never change), and in about half the Stack Overflow answers you will
find. "Azure AD" and "Entra ID" are the same product.

**Azure AD Graph → Microsoft Graph.** The old directory API at `graph.windows.net` is retired.
Microsoft Graph at `graph.microsoft.com` is the only directory API to write against. When you see
`resource=https://graph.windows.net` in a sample, that sample is dead.

**ADAL → MSAL.** The Azure AD Authentication Library spoke v1.0 and `resource`; the Microsoft
Authentication Library speaks v2.0 and `scope`. ADAL reached end of support in 2022. If you see
`AuthenticationContext.AcquireTokenAsync`, you are reading ADAL-era code.

**"App registration" versus "Enterprise application."** These are two portal blades over the two
halves of the object model you will meet in module 02: **App registrations** shows *application*
objects, **Enterprise applications** shows *service principal* objects. Two blades, two object types,
endless confusion. The Graph names — `/applications` and `/servicePrincipals` — are clearer than the
portal's, which is one reason this book uses them.

There is one more pair of names worth sorting out now. An **app role assignment** in Microsoft Graph
and a **role assignment** in Azure Resource Manager both connect a principal to a permission.
The first refers to a role exposed by an application. The second refers to an Azure role definition at a resource scope.
If the scheduler cannot start an inventory refresh, you might inspect the first.
If the API starts the refresh but cannot read a resource group, you inspect the second.
Looking for both in the same place is a perfectly reasonable way to lose an afternoon.

---

## Where Parcel Desk sits on this map

Start with one company. Blue runs `parcel-ops`, an HTTP API that refreshes an inventory of Azure resources.
An operator can initiate a refresh from `parcel-portal`. At night, `parcel-scheduler` initiates the same operation.
Both callers ask Blue's directory for a token addressed to `parcel-ops`. They differ in whose authority they bring to the call.

The API then becomes a client. It checks group membership through Microsoft Graph and reads resource groups through ARM.
Those are two audiences and two token requests, even when the same managed identity makes both calls.
It is quite possible for Graph to return 200 and ARM to return 403. Nothing about that combination implies a broken sign-in.

Now Green wants the inventory to include its subscription. Blue registers a separate outbound application, `parcel-inventory`,
and Green authorizes its local service principal. For the call to Green's subscription the application asks **Green's** directory for the token.
The application definition is still in Blue. The authority has changed. The audience, ARM, has not.
That distinction is the reason we started with two jobs rather than one product name.

---

## Things that will bite you

The confusion between **authority** and **audience** is the number one beginner-to-intermediate error,
and it survives well into seniority because the two are both URLs and both look like "the thing I am
talking to." The authority is *who issues the token*; the audience is *who the token is for*. You
authenticate against `login.microsoftonline.com/{tenant}` to get a token whose `aud` is
`https://management.azure.com`. Two different URLs, two different roles. When a token is rejected,
your first question should be "is the issuer wrong, or the audience wrong?" — they have completely
different fixes.

**Assuming the endpoint version determines the token version** will cost you an afternoon exactly
once. Read module 04 before you write validation code.

**Hardcoding `login.microsoftonline.com`** anywhere except a sample is a sovereign-cloud bug waiting
for a customer. Same for the Graph and ARM audiences.

**Treating `common` as a tenant** breaks issuer validation and, more subtly, breaks token caching:
tokens acquired via `common` are still per-tenant, and a cache keyed on the authority string rather
than the resolved `tid` will hand tenant A's token to tenant B's request.

And finally, **assuming Entra is a single global system with a single view of the world**. It is a
per-tenant system with global infrastructure, replicated asynchronously. Directory writes are not
instantly visible everywhere — the reason `az role assignment create` has an
`--assignee-object-id` / `--assignee-principal-type` pair specifically to skip a Graph lookup that may
not yet see a freshly created principal.[^rbactrouble] Every "I created it and it isn't there yet"
problem in this book comes back to that one property.

---

## Before you move on

Entra ID is two systems sharing a brand: a directory you query through Microsoft Graph, and a token
service you talk to over OAuth at `login.microsoftonline.com`. The tenant is the boundary for both —
one directory, one issuer, one set of signing keys — and the tenant in an authority URL names the
directory that will *issue* the token, not the directory where the app happens to be registered.
Underneath each authority sit two protocol generations, v1.0 with its `resource` parameter and v2.0
with its `scope` values, whose metadata and signing keys are published at well-known discovery
endpoints that you fetch rather than hardcode — and whose access-token version is chosen by the
resource, not by the endpoint. National clouds are the same design with a different set of constants,
which is why those constants belong in configuration. The tangled naming, including Azure AD, Entra, ADAL,
MSAL, app registrations versus enterprise applications, app roles versus Azure roles,
is worth sorting out because it lets you recognise stale documentation instead of
being misled by it.

If you can explain to a colleague why `https://login.microsoftonline.com/common` is not a tenant, why
you would use OIDC discovery instead of a configuration file to find a tenant's signing keys, and why
an app registered in Blue can present an ARM token issued by Green,
you are ready for the object model in
[Module 02](02-the-object-model.md).

---

### Sources

[^tokens]: **Access tokens in the Microsoft identity platform** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/access-tokens> — establishes that the access
token version is governed by the resource's `requestedAccessTokenVersion`, that clients must treat
access tokens as opaque, and the v1.0/v2.0 `iss` formats.

[^issuer]: **Validate token claims / issuer validation** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/claims-validation> — the `{tenantid}` placeholder
in multi-tenant metadata and the substitution rule for issuer validation.

[^rbactrouble]: **Troubleshoot Azure RBAC** (Microsoft Learn):
<https://learn.microsoft.com/azure/role-based-access-control/troubleshooting> — directory replication
delay, `PrincipalNotFound`, and the `principalType` workaround.
