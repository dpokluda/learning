# 03 — OAuth 2.0 and OpenID Connect, Properly

> *Prereq: module 02. You know what an application, a service principal and a tenant are; now you
> learn the protocol that turns one of them into a token.*
>
> *This module is about **choosing** and **writing** flows. What comes back — the token, its claims,
> its version, its lifetime — is module 04's subject, and validation on the receiving end is module
> 06's.*

---

## The four roles, and why the protocol has the shape it does

OAuth 2.0 exists to solve one problem: letting software act on a resource without handing that
software the resource owner's password. Everything in the protocol follows from that goal, and the
whole design becomes readable once you can name the four roles.

The **resource owner** is whoever owns the data — usually a human, sometimes an organisation. The
**client** is the application that wants access. The **resource server** is the API holding the data.
The **authorization server** — Entra ID, in our world — is the trusted third party that authenticates
somebody and issues the client a token the resource server will accept. The genius of the arrangement
is that the client never sees the resource owner's credentials, and the resource server never has to
know how authentication was performed. Both talk only to the authorization server, and only about
tokens.

OpenID Connect is a thin layer on top: it reuses the same endpoints and adds a defined way to answer
"who is the user?" via an **ID token**, plus the discovery document you met in module 01. When people
say "we use OAuth for sign-in" they almost always mean OIDC, because OAuth alone authorizes access and
says nothing normative about identity.

The reason there is a *taxonomy* of flows rather than one flow is that clients differ in one crucial
respect: **can this client keep a secret?** A daemon on a server can; a JavaScript application running
in a browser cannot, because everything it holds is visible to the user and to anything else on the
page. OAuth calls these **confidential** and **public** clients respectively, and the distinction
drives which flows are safe. Entra reflects it in the app registration as the platform configuration
and the `isFallbackPublicClient` flag.

---

## Choosing a flow in one step

Almost every real choice collapses to two questions: *is a human present?* and *can the client hold a
credential?*

```mermaid
flowchart TD
  A{"Is a signed-in user<br/>part of the request?"} -->|No| B["Client credentials<br/>(daemon / service-to-service)"]
  A -->|Yes| C{"Is this a middle tier that<br/>already received the user's token?"}
  C -->|Yes| D["On-behalf-of (OBO)"]
  C -->|No| E{"Can the client render<br/>a browser?"}
  E -->|Yes| F["Authorization code + PKCE"]
  E -->|No, input-constrained device| G["Device code"]
  F --> H{"Confidential client?"}
  H -->|Yes: web app, backend| I["Auth code + PKCE + client credential"]
  H -->|No: SPA, desktop, mobile| J["Auth code + PKCE, public client"]
```

Two flows are missing from that diagram on purpose. **Resource owner password credentials (ROPC)** and
**implicit** both exist, both still work in some configurations, and neither should appear in a design
you sign off. The section near the end of this module explains why, because "we chose not to use it,
and here is the reason" is a much stronger position than "I've never heard of it."

---

## Authorization code with PKCE — the default for anything with a user

The authorization code flow is the workhorse. The client sends the user's browser to the
authorization endpoint; Entra authenticates the user (and applies Conditional Access, and asks for
consent if needed); the browser comes back to the client's registered redirect URI carrying a
short-lived **authorization code**; the client redeems that code at the token endpoint for tokens.
The code round-trips through the browser, but the tokens never do.

**PKCE** (Proof Key for Code Exchange, pronounced "pixie") closes the one remaining hole: an attacker
who intercepts the code cannot redeem it, because redemption requires proof of a secret the client
generated before the request began. The client picks a random `code_verifier`, sends its SHA-256 hash
as `code_challenge` on the authorize request, and presents the original verifier when redeeming. PKCE
is **required** for single-page applications on the Microsoft identity platform and is recommended for
every client type, confidential ones included.[^authcode]

```mermaid
sequenceDiagram
  participant U as User's browser
  participant C as Client app
  participant E as Entra (authorize + token)
  participant R as Resource API

  C->>U: redirect to /oauth2/v2.0/authorize<br/>client_id, redirect_uri, scope,<br/>code_challenge, state, nonce
  U->>E: GET /authorize
  E->>U: sign-in, MFA, Conditional Access, consent
  E->>U: 302 to redirect_uri?code=…&state=…
  U->>C: GET redirect_uri with code
  C->>E: POST /oauth2/v2.0/token<br/>code, code_verifier, client_id (+ credential if confidential)
  E->>C: access_token, id_token, refresh_token
  C->>R: Authorization: Bearer <access_token>
```

The request itself is unremarkable once you have seen it, and the parameters are worth knowing by
name because error messages reference them:

```http
GET /11111111-1111-4111-8111-111111111111/oauth2/v2.0/authorize?
    client_id=88888888-8888-4888-8888-888888888888
   &response_type=code
   &redirect_uri=https%3A%2F%2Flocalhost%3A5001%2Fsignin-oidc
   &response_mode=query
   &scope=openid%20profile%20offline_access%20https%3A%2F%2Fgraph.microsoft.com%2FUser.Read
   &state=<opaque, echoed back — your CSRF defence>
   &code_challenge=<base64url(SHA256(verifier))>
   &code_challenge_method=S256
   &nonce=<opaque — bound into the ID token>
```

Three details repay attention. `state` is yours, not the protocol's: Entra echoes it back untouched
and you compare it, which is how you detect a response that did not originate from your own request.
`nonce` goes into the ID token as a claim, and comparing it prevents replay of a captured ID token.
And `offline_access` is the scope that asks for a **refresh token**; omit it and you will get an
access token that simply expires with no way to renew silently.

Authorization codes are short-lived — on the order of a minute — and single-use. If you see
"code expired" errors, the usual cause is not clock skew but a redemption path that involves a human
or a queue between receiving the code and redeeming it. Redeem immediately.

For SPAs specifically, register the redirect URI under the **`spa`** platform type rather than `web`.
That flag does two things: it enables the CORS-enabled token endpoint that a browser can call, and it
caps refresh token lifetime at **24 hours** rather than the usual sliding 90 days — a deliberate
mitigation for tokens living in a browser.[^refresh]

---

## Client credentials — the flow your services will actually use

When there is no user, there is nothing to delegate, and the application acts as itself. The client
presents its credential to the token endpoint and receives an **app-only** access token.

```http
POST /11111111-1111-4111-8111-111111111111/oauth2/v2.0/token
Content-Type: application/x-www-form-urlencoded

client_id=33333333-3333-4333-8333-333333333333
&scope=https%3A%2F%2Fgraph.microsoft.com%2F.default
&client_assertion_type=urn%3Aietf%3Aparams%3Aoauth%3Aclient-assertion-type%3Ajwt-bearer
&client_assertion=<a JWT signed by the app's private key>
&grant_type=client_credentials
```

Four things about this flow are non-negotiable and worth committing to memory.[^ccflow]

**The scope must be `{resource}/.default`.** You cannot request individual permissions in the client
credentials flow. `.default` means "everything already granted to this application for this resource,"
and what has been granted is decided by an administrator through app role assignments, not by the
request. Ask for `https://graph.microsoft.com/Directory.Read.All` in a client-credentials request and
you get an error, not a scoped-down token.

**There is never a refresh token.** There is nothing to refresh — the client can always mint a new
token from its credential. Any library or design that tries to cache and refresh app-only tokens with
a refresh token is confused.

**The credential can be a secret or an assertion.** The shape above uses `client_assertion`, which is
the certificate/federated form: a JWT the client signs with its private key, or one obtained from a
trusted external issuer. The simpler `client_secret=<value>` form exists and is what most tutorials
show; module 07 explains why you should be moving away from it.

**The permissions that apply are application permissions**, which land in the token's `roles` claim,
never in `scp`. A resource server that only checks `scp` will reject every daemon call, and a resource
server that only checks `roles` will reject every user call. Module 06 has the correct check.

This is how the Parcel Desk scheduler calls the API at two in the morning, and how an inventory worker
can call a downstream API without a signed-in operator. It is also the flow with
the largest blast radius when its credential leaks, because an app-only token carries the
application's full standing access with no user to constrain it — a theme module 13 develops.

---

## On-behalf-of — the middle-tier flow

A middle tier that received a user's token and needs to call a downstream API *as that user* cannot
simply forward the token: the token's audience is the middle tier, and the downstream API must reject
it (module 06 explains why forwarding is a confused-deputy vulnerability, not a shortcut). Instead it
exchanges the incoming token for a new one, using **on-behalf-of**.

```http
POST /{tenant}/oauth2/v2.0/token
Content-Type: application/x-www-form-urlencoded

grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Ajwt-bearer
&client_id=<middle tier's client id>
&client_assertion_type=urn%3Aietf%3Aparams%3Aoauth%3Aclient-assertion-type%3Ajwt-bearer
&client_assertion=<middle tier's signed assertion>
&assertion=<the incoming user access token>
&scope=https%3A%2F%2Fgraph.microsoft.com%2FUser.Read
&requested_token_use=on_behalf_of
```

The resulting token has the *user* as its subject and the *downstream API* as its audience, and it
carries only permissions the user actually has — the delegation chain is preserved rather than
laundered into application permissions.

The constraints are where the interesting engineering is.[^obo] The incoming assertion's `aud` **must
be the middle tier itself**; you cannot exchange a token that was minted for somebody else. The flow
works **only for user principals** — you cannot OBO an app-only token, because there is no user to act
on behalf of, and this is the single most common design mistake in service-to-service chains. Single-page
applications cannot perform OBO directly and must route through a confidential middle tier. And an
application configured with a custom signing key cannot act as a middle tier at all. Finally, when a
Conditional Access policy applies to the downstream resource, the OBO request fails with
`interaction_required` or `AADSTS50079`, and the middle tier's job is to **relay that challenge to the
client** rather than swallow it — module 12 covers exactly how.

Contrast that with a request that merely *started* with a user. An operator can ask Parcel Desk to refresh a resource inventory.
If the worker reads ARM using its own assigned role, ARM authorizes the worker. If the requirement is instead
"show this operator precisely the resources they could read themselves", the worker's own role is the wrong authority.
For a supported delegated path, OBO preserves the user context while changing the audience. A button click alone does not do that.

---

## Device code — for things without a browser

Some clients cannot host a browser: a CLI on a headless server, a smart TV, an IoT device. The device
code flow lets the user authenticate on a *different* device. The client asks the device-code endpoint
for a code, shows the user a short user code and a URL, and then polls the token endpoint until the
user has finished.[^devicecode]

```http
POST /{tenant}/oauth2/v2.0/devicecode      →  { device_code, user_code, verification_uri, expires_in, interval }
POST /{tenant}/oauth2/v2.0/token
     grant_type=urn:ietf:params:oauth:grant-type:device_code
     &client_id=…&device_code=…            →  authorization_pending  (repeat)  →  tokens
```

While polling, the documented error values are `authorization_pending` (keep going),
`authorization_declined` (the user said no), `bad_verification_code` (you sent the wrong device code)
and `expired_token` (you waited too long, start over). Respect the returned `interval`.

Device code is genuinely useful — `az login --use-device-code` is exactly this — but it is also a
known phishing vector: an attacker who can get a victim to enter *their* code on a legitimate
Microsoft page obtains tokens for the victim's account. Many tenants now restrict it via Conditional
Access, and you should not choose it for a client that could have used a browser.

---

## The two flows you should not choose, and how to say why

**Resource owner password credentials (ROPC)** has the client collect the user's username and password
and post them to the token endpoint with `grant_type=password`. It is the flow that OAuth was invented
to eliminate. It cannot use the `/common` or `/consumers` endpoints, does not work with multifactor
authentication, does not support personal accounts, breaks with any passwordless or federated sign-in,
and hands your application a liability it has no way to protect.[^ropc] The usual justification —
"our integration tests need it" — is better solved with a client-credentials service principal or a
federated test identity. Say no.

**Implicit flow** returned tokens directly on the authorization response, in the URL fragment, because
browsers once could not make cross-origin token requests. That constraint is gone: CORS on the token
endpoint plus PKCE makes authorization code strictly better for SPAs. Implicit leaks tokens into
browser history, referrer headers and logs, and gives no refresh token worth having; the current OAuth
security best-current-practice guidance recommends against it outright. Entra still issues implicit
tokens if the app registration's `oauth2AllowImplicitFlow` / `oauth2AllowIdTokenImplicitFlow` toggles
are on, which means **turning those toggles off is a real hardening action** you can take on legacy
registrations today. The related **hybrid flow** — `response_type=code id_token`, used by ASP.NET
Core's OpenID Connect middleware to get an ID token immediately alongside the code — is legitimate,
and requires `enableIdTokenIssuance` on the registration.

---

## Where each flow shows up in Parcel Desk

Take the operator and the scheduler. The operator signs into the portal through authorization code with PKCE.
The portal requests a delegated `Inventory.Refresh` scope on the operations API.
The scheduler uses client credentials for `api://{operations-api-id}/.default` and needs an application role.
From the API's point of view both requests are **inbound**. It needs the issuer's public keys to validate them, not the caller's credentials.

Now turn the diagram around. The operations API needs to read a group in Graph and a resource group in ARM.
Both calls are **outbound**. In the normal refresh path the API uses its own managed identity.
If the portal instead requests a profile from Graph on behalf of the operator, that is the point at which OBO enters the design.
The same process can be a resource server on the first hop and a confidential client on the next.

Your developer loop uses `az login` — an authorization code flow with PKCE in a browser, or a device
code flow when you are on a remote box — and this is where a specific trap lives: code that "works
locally" because `AzureCliCredential` handed it *your user's* delegated token, and then fails in
production where the service identity has different permissions. Module 10 gives that trap a name and
a fix.

---

## Things that will bite you

**Requesting individual scopes in a client-credentials request.** The error is a scope error and the
fix is `.default`; the deeper point is that application permissions are administered, not requested.

**Attempting OBO with an app-only token.** No user, no delegation. If a service chain needs to preserve
user context, the user's token must flow through every hop as an OBO exchange — or you must accept
that the downstream call is app-only and authorize accordingly.

**Forgetting `offline_access`.** Then wondering why your web app forces a re-login every hour.

**Registering an SPA redirect URI under the `web` platform.** The token endpoint call fails CORS, and
the fix is not a proxy, it is the correct platform type.

**Assuming `/common` works for everything.** ROPC cannot use it, admin consent cannot use it, and
issuer validation against it is meaningless. Prefer explicit tenants wherever you can.

**Treating the token endpoint's error body as free text.** It has structure —
`error`, `error_description`, `error_codes`, `correlation_id` — and the documentation is explicit that
you should branch on `error` and never on the prose in `error_description`.[^errors] Module 14 turns
this into a triage procedure.

---

## Before you move on

OAuth exists so that software can act on a resource without holding the resource owner's password, and
its flow taxonomy is not arbitrary: it falls out of two questions about the client, whether a user is
present and whether a credential can be kept. With a user and a browser you use **authorization code
with PKCE**, redeeming a one-minute single-use code for tokens that never touch the browser, with
`state` and `nonce` doing the anti-forgery work and `offline_access` buying you a refresh token. With
no user you use **client credentials**, where the scope must be `{resource}/.default`, the permissions
arrive as `roles` rather than `scp`, and no refresh token exists or is needed. A middle tier that must
preserve user context uses **on-behalf-of**, which only works with a user token whose audience is the
middle tier itself, and which must relay Conditional Access challenges rather than absorb them. Input-
constrained devices use **device code**, with its documented polling errors and its known phishing
risk. ROPC and implicit are the two you decline, and you can now say exactly why.

If you can pick the right flow for a headless daemon, a single-page app, and an API that calls Graph
as the signed-in user — and write the token request for each from memory, including why the daemon's
scope ends in `.default` — you are ready to look inside what comes back, in
[Module 04](04-tokens-and-claims.md).

---

### Sources

[^authcode]: **Authorization code flow** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/v2-oauth2-auth-code-flow> — parameters, PKCE
requirement for SPAs, `state`/`nonce` guidance, code lifetime.

[^ccflow]: **Client credentials flow** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/v2-oauth2-client-creds-grant-flow> — the
`.default` requirement, the assertion form, and the absence of refresh tokens.

[^obo]: **On-behalf-of flow** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/v2-oauth2-on-behalf-of-flow> — grant type,
`requested_token_use`, the audience requirement on the incoming assertion, user-principal-only
restriction, SPA and custom-signing-key limitations, and Conditional Access relay.

[^devicecode]: **Device authorization grant** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/v2-oauth2-device-code> — endpoint shapes and the
documented polling error values.

[^ropc]: **Resource owner password credentials** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/v2-oauth-ropc> — endpoint restrictions, MFA
incompatibility, and Microsoft's recommendation against it.

[^refresh]: **Refresh tokens** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/refresh-tokens> — sliding 90-day default and the
24-hour cap for `spa` redirect URIs.

[^errors]: **Authentication and authorization error codes** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/reference-error-codes> — the error response
structure and the explicit warning not to branch on `error_description`.
