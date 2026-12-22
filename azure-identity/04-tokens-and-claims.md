# 04 — Tokens as Artifacts: Claims, Versions, Lifetimes

> *Prereq: modules 02 and 03. You know which objects exist and which flow produced the token; this
> module is about the token itself.*
>
> *This is the other load-bearing module. If you internalise one thing from this book, make it the
> claim table and the version rule below — they are the difference between debugging identity by
> reasoning and debugging it by guessing.*

---

## Three tokens, three jobs, three audiences

Entra issues three kinds of token and they are not interchangeable. Most identity bugs that survive
past the first hour involve someone using one where another belongs.

An **access token** is authorization to call a specific API. Its audience is that API, its contents are
*for that API only*, and the client must treat it as an opaque string — the documentation says so
explicitly, and it is not a stylistic preference: Microsoft reserves the right to change the format,
and some Microsoft-issued access tokens are not decodable JWTs at all.[^tokens] A client that parses
an access token to decide what to display has built a dependency it does not own.

An **ID token** is a statement *to the client* about who signed in. Its audience is the client, it is
an OIDC construct, and it is the only one of the three the client is *supposed* to read. It is not an
authorization artifact: presenting an ID token to an API proves nothing to that API, because the API
is not its audience.

A **refresh token** is a long-lived, opaque, Entra-only artifact used to obtain new access tokens
without user interaction. It is encrypted; you cannot read it, and you should not try. It only exists
for flows with a user, and only if you asked for `offline_access`.

The rule to carry: **the client reads ID tokens, the resource validates access tokens, and nobody but
Entra understands refresh tokens.**

---

## Anatomy of a JWT

A JWT is three base64url-encoded segments separated by dots: `header.payload.signature`. The header
names the algorithm and the key; the payload carries the claims; the signature covers the first two
segments.

```text
eyJhbGciOiJSUzI1NiIsImtpZCI6Ii1LSTNROW5OUjdiUm9meG1lWm9YcWJIWkdldyIsInR5cCI6IkpXVCJ9   ← header
.eyJhdWQiOiJodHRwczovL21hbmFnZW1lbnQuYXp1cmUuY29tIiwiaXNzIjoiaHR0cHM6Ly9zdHMud2luZG93 …  ← payload
.KJ7bHu2Wl9zH3sJ7cJhE1c…                                                                  ← signature
```

The header is the part people forget to read, and it answers a question you will ask often:

```json
{ "typ": "JWT", "alg": "RS256", "kid": "-KI3Q9nNR7bRofxmeZoXqbHZGew", "x5t": "-KI3Q9nNR7bRofxmeZoXqbHZGew" }
```

`alg` is the signing algorithm — for Entra, `RS256`, RSA with SHA-256. `kid` is the **key ID**, and it
is how a resource server picks the right public key out of the JWKS document. That indirection is the
whole reason key rollover is possible without coordination: Microsoft publishes several keys, signs
with whichever it likes, and names the one it used. Any validation implementation that ignores `kid`
and pins a single key is a scheduled outage.

Base64url decoding is not decryption. **A JWT is signed, not encrypted** — anyone holding one can read
every claim in it. That has two consequences worth stating plainly: never put a secret in a custom
claim, and never log a token, because a logged token is a usable credential until it expires.

---

## An access token, read out loud

Here is an illustrative v1.0 app-only payload for ARM. Imagine the inventory application running with a certificate in Blue
before the migration to federation in module 07. The values are synthetic and the payload is not a usable token.

```json
{
  "aud": "https://management.azure.com",
  "iss": "https://sts.windows.net/11111111-1111-4111-8111-111111111111/",
  "iat": 1786652000,
  "nbf": 1786652000,
  "exp": 1786656100,
  "appid": "33333333-3333-4333-8333-333333333333",
  "appidacr": "2",
  "idp": "https://sts.windows.net/11111111-1111-4111-8111-111111111111/",
  "idtyp": "app",
  "oid": "55555555-5555-4555-8555-555555555555",
  "sub": "55555555-5555-4555-8555-555555555555",
  "tid": "11111111-1111-4111-8111-111111111111",
  "ver": "1.0"
}
```

Read it as a sentence: *the Entra tenant `11111111-…` (`iss`, `tid`) asserts that application
`33333333-…` (`appid`), authenticating with a certificate (`appidacr: 2`), acting as itself and not on
behalf of a user (`idtyp: app`), whose service principal object ID in this tenant is `55555555-…`
(`oid`, and here also `sub`), may present this token to `https://management.azure.com` (`aud`) between
`nbf` and `exp`.*

Notice what is **not** there: no `scp`, because there is no user; no `roles`, because this application
has been granted no app roles on ARM — its access to ARM comes from Azure RBAC keyed on `oid`, which
is a completely different system that module 09 covers. This is the single most important structural
fact about Azure: **the token says who you are; RBAC says what you may do.** People spend hours looking
in tokens for the permissions that live in ARM's role assignment store.

Now compare a **delegated** (user) v2.0 example for Microsoft Graph.
The fictional lab account has a directory role so you can see the shape of `wids`. Do not request that role for an exercise.
Graph controls its own token format; these fields illustrate the comparison, not a promise that a Graph token will be readable.

```json
{
  "aud": "00000003-0000-0000-c000-000000000000",
  "iss": "https://login.microsoftonline.com/11111111-1111-4111-8111-111111111111/v2.0",
  "iat": 1786652000, "nbf": 1786652000, "exp": 1786655900,
  "azp": "04b07795-8ddb-461a-bbee-02f9e1bf7b46",
  "azpacr": "0",
  "name": "Lab Operator",
  "oid": "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
  "preferred_username": "operator@example.invalid",
  "scp": "User.Read Directory.Read.All",
  "sub": "fictional-pairwise-subject",
  "tid": "11111111-1111-4111-8111-111111111111",
  "ver": "2.0",
  "wids": ["62e90394-69f5-4237-9190-012177145e10"]
}
```

Four differences from the app-only token carry real meaning. The audience is a **GUID**, not a URI,
because that is what v2.0 always does. The client is named by `azp` rather than `appid`, because that
is the v2.0 spelling. `azpacr: 0` says the client authenticated as a *public* client with no
credential — here it is the Azure CLI (`04b07795-…`, another GUID worth recognising). And there is a
`scp` claim listing delegated permissions, which is the mark of a user token.

---

## The claims that matter, and the ones that will hurt you

| Claim | Meaning | The thing people get wrong |
|---|---|---|
| `aud` | Who the token is for. | v2.0: always the resource's client-ID GUID. v1.0: **any** identifier URI the client requested. Validate against the set you publish. |
| `iss` | Who issued it. | v1.0 `https://sts.windows.net/{tid}/`; v2.0 `https://login.microsoftonline.com/{tid}/v2.0`. Note the trailing slash on v1 and its absence on v2. |
| `tid` | Issuing tenant. | Must be part of your authorization key. A valid token from the wrong tenant is still the wrong token. |
| `oid` | Object ID of the subject *in that tenant*. | The stable identifier. For app-only tokens this is the **service principal** object ID. |
| `sub` | Subject. | **Pairwise**: unique per (user, application) pair, so the same user has different `sub` values in different apps. Never use it as a cross-app key. |
| `scp` | Delegated permissions. | Space-separated **string**, not an array. Present only in user tokens. |
| `roles` | App roles. | An **array**. Application permissions in app-only tokens; app-specific user roles in user tokens. |
| `appid` / `azp` | The client application. | `appid` is v1.0-only, `azp` is v2.0-only. Handle both or you will break on one. |
| `appidacr` / `azpacr` | How the client authenticated. | `0` = public client, `1` = client secret, `2` = certificate. A cheap way to detect a service still using secrets. |
| `idtyp` | `app` for an app-only token when configured. | Request this optional claim on the API if you require positive evidence of app-only context. Missing scopes alone do not grant application access. |
| `ver` | Token version. | `1.0` or `2.0`. Decides which spellings above apply. |
| `nbf` / `exp` | Validity window. | Enforce both, with small clock skew. Never extend. |
| `wids` | Tenant-wide directory roles by template ID. | Present for directory role holders; Global Administrator is `62e90394-69f5-4237-9190-012177145e10`. |
| `groups` | Group object IDs. | Subject to **overage**: past the limit you get a `_claim_names`/`_claim_sources` pointer to Graph instead. Handle it or your authorization silently fails for your most-privileged users. |
| `xms_cc` | Client capabilities, e.g. `cp1`. | Only emitted if the resource requests it as an optional claim; it is how you know the client can handle a claims challenge (module 12). |
| `upn`, `email`, `preferred_username`, `unique_name` | Human-readable identifiers. | **Never authorize on these.** They are mutable, reassignable, and in some configurations not verified. |

That last row deserves its own paragraph, because it is the claim mistake with the worst consequences.
The documentation is explicit that `preferred_username` and `email` are mutable and must not be used
as a unique identifier or for authorization decisions.[^claims] The correct key for "who is this,
durably" is the pair **`oid` + `tid`**. Store that pair; render `preferred_username` in the UI. A
system that keys on email inherits a security bug the day someone leaves the company and their address
is reused.

The `sub` claim deserves a similar note in the other direction: it *is* stable and it *is* immutable,
but it is pairwise — computed per (subject, application) — so it is an excellent key inside a single
application and useless for correlating a user across two of them.

---

## The version rule that catches everyone

Here is the fact that separates people who have debugged this from people who have not.

**The access token's version is determined by the resource, not by the endpoint the client called.**
The resource application's `requestedAccessTokenVersion` property decides: `null` or `1` yields a v1.0
access token, `2` yields v2.0. The client can call the v2.0 token endpoint and still receive a v1.0
access token, complete with `sts.windows.net` issuer, `appid` instead of `azp`, and a URI-shaped
audience.[^tokens] Only the **ID token's** version follows the endpoint the client used.

The practical consequences are worth spelling out. If you write a resource server that validates
`iss == https://login.microsoftonline.com/{tid}/v2.0` because "we use the v2.0 endpoint," you will
reject perfectly good tokens as soon as your app registration's `requestedAccessTokenVersion` is left
at its default. If you write a client that reads `azp` to identify the caller, it will find nothing
when the resource is v1.0. And if you are diagnosing "why does this token look different in
production," the answer is almost always that the two environments' *resource* registrations differ,
not their client code.

```powershell
# What version will this resource's access tokens be?
az ad app show --id <resource-appId> --query "api.requestedAccessTokenVersion" -o tsv
# null or 1  → v1.0 tokens ;  2 → v2.0 tokens
```

The related v1.0-only quirk: because a v1.0 `aud` can be any identifier URI the client asked for, a
resource with several identifier URIs sees several different audiences. If you want a single,
predictable audience, configure the optional `aud` claim with `additionalProperties: ["use_guid"]`,
which pins v1.0 audiences to the client-ID GUID and makes v1 and v2 validation identical.[^optional]

---

## Lifetimes: what expires, when, and what you cannot configure

| Artifact | Default lifetime | Notes |
|---|---|---|
| Access token | **Randomised 60–90 minutes** (≈75 min average) | The randomisation is deliberate — it prevents fleet-wide simultaneous refresh storms. |
| Access token, CAE-enabled session | **20–28 hours** | Long-lived on purpose; revocation is handled by claims challenges instead of expiry (module 12). |
| ID token | Same as access token | Read once at sign-in; do not cache for authorization. |
| Refresh token | 90 days sliding, **24 hours** for `spa` redirect URIs | Rolling: each use may return a new one. Revoked by password change, admin revocation, and other events. |
| Authorization code | ~1 minute, single use | Redeem immediately. |

Two operational facts matter more than the numbers themselves. First, **you can no longer configure
refresh and session token lifetimes** through Configurable Token Lifetime policy — that capability was
retired on 30 January 2021, and the supported replacement is Conditional Access sign-in frequency.
Access token lifetime remains configurable, and almost always should not be.[^lifetimes] Second,
**never build logic on a specific lifetime**. Read `exp`, refresh on failure, and let the library
handle proactive renewal; code that assumes "tokens last an hour" breaks the day a tenant enables CAE.

---

## Signing keys, JWKS and rollover

The signature is what makes a token trustworthy, and validating it correctly is mostly about key
management. Entra publishes its public keys as a JWKS document at the `jwks_uri` from the discovery
document — `/discovery/v2.0/keys` for v2.0, `/discovery/keys` for v1.0 — and each key carries a `kid`
that matches the token header.

The rules that keep this working in production are unglamorous and absolute.[^signing] Cache keys
**individually, by `kid`**, not as a document snapshot. Refresh the cached set on a schedule — the
guidance is a 24-hour cache with an hourly refresh — and additionally refresh **on demand when you see
an unknown `kid`**, rate-limited to no more than once every five minutes so an attacker cannot turn
your validator into a request amplifier. Never hardcode a key, a thumbprint, or a fixed count of keys;
Microsoft rotates continuously and the number of published keys varies.

For multi-tenant resources there is a further subtlety: each key in the JWKS document can carry its own
`issuer` value containing the `{tenantid}` placeholder, and the correct validation is to substitute the
token's `tid` and require an exact match — not to accept any issuer that "looks like" a Microsoft
one.[^claimsvalidation] Module 06 turns all of this into an ordered checklist.

---

## A claim you can see is not necessarily a contract

Look again at the first token. Suppose you want to answer this question during an incident:
*which Azure resource was using that identity?* You have an `oid`, an `appid` and a tenant, but no machine name.
It is tempting to hunt through the remaining claims for something that looks like a resource path.
There is a better way to reason about it.

The `oid` tells you which service principal acted in the issuing directory.[^claims]
For a managed identity, compare that value with the **principal ID** on the identity resource.
If it is a user-assigned identity, the next question is which hosts had that identity attached at the time.
Two replicas can legitimately use the same principal. A token that identifies the principal correctly can still be insufficient to tell the replicas apart.

That is not a missing authorization claim. It is an observability requirement.
Record a deployment revision and an operation ID in your own logs, and keep a history of the identity attachments.
Do not log a bearer token to get those two facts back later.

Module 08 will give you a chance to line up the three identifiers in a real lab: the resource ID, the client ID and the principal ID.
Try to predict which value the role assignment will contain before you look. Then explain what remains unknowable from that assignment alone.

---

## Things that will bite you

**Reading an access token in the client.** Beyond being explicitly discouraged, it produces code that
breaks when the resource changes token version or when the resource is one whose tokens are not JWTs
at all.

**Assuming `roles` and `scp` are interchangeable.** They come from different permission systems
(module 05) and appear in different token types. A resource server must check the one that matches the
caller type — and must first establish which caller type it is dealing with.

**Assuming `appid`/`azp` means "the caller is authorized."** It means "this client requested the
token." Whether the *application* is allowed to do anything is a `roles` question or an RBAC question.
And in a user token, `azp` is the app the human used. Check the delegated scope and the user's own rights.
A known client ID cannot substitute for either.

**Trusting `groups` without handling overage.** When a user is in too many groups, the claim is
replaced by a pointer to Graph, and naive code sees "no groups" and denies — or worse, sees "no
restricted group" and allows.

**Logging tokens.** A token in a log file is a credential in a log file. Log the `oid`, the `appid`,
and the `uti` (the unique token identifier, useful for correlating with sign-in logs) — never the
token.

**Pasting a real token into a web page.** Use the local PowerShell example in module 14 only with disposable lab data.
Keep tokens out of transcripts and screenshots. For a downstream resource, use the authentication library's response metadata,
not the accidental shape of its access token, in your application.[^tokens]

---

## Before you move on

A token is a signed, readable, unencrypted bag of claims with a header naming the key that signed it.
Access tokens are for the resource and opaque to the client; ID tokens are for the client; refresh
tokens are for Entra alone. The claims you authorize on are `aud`, `iss`, `tid`, `oid`, and then
either `scp` (delegated) or `roles` (application) — never `upn`, `email` or `preferred_username`, which
are mutable and reassignable, and never `sub` across applications, because it is pairwise. The token's
*version* is chosen by the resource's `requestedAccessTokenVersion`, not by the endpoint the client
called, which is why `iss`, `aud` and the client claim `appid`/`azp` can all differ from what your code
expects; only the ID token follows the endpoint. Lifetimes are deliberately randomised between 60 and
90 minutes, stretch to a day under continuous access evaluation, and are not something to encode
assumptions about. Signatures are validated by fetching the JWKS, selecting the key by `kid`, caching
per key with a 24-hour TTL and hourly refresh, and refreshing on unknown keys no more than every five
minutes.

If you can look at a decoded payload and say within seconds whether it is a user or an application
token, which version it is, which tenant issued it, and which pair of claims identifies the local principal,
you are ready to see where `scp` and `roles` actually come from, in
[Module 05](05-permissions-scopes-and-consent.md).

---

### Sources

[^tokens]: **Access tokens in the Microsoft identity platform** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/access-tokens> — access tokens are opaque to
clients, may not be JWTs, and the resource controls the requested access-token version.

[^claims]: **Access token claims reference** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/access-token-claims-reference> — every claim in
the table above, including the v1.0/v2.0 differences, the pairwise nature of `sub`, `appidacr`/`azpacr`
values, `idtyp`, and the explicit warning against using mutable claims for authorization.

[^optional]: **Optional claims reference** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/optional-claims-reference> — `idtyp`, `xms_cc`,
and the `aud` optional claim with `use_guid` to pin v1.0 audiences to the client-ID GUID.

[^lifetimes]: **Configurable token lifetimes** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/configurable-token-lifetimes> — the 60–90 minute
randomised default, the 20–28 hour CAE session, and the retirement of refresh/session lifetime
configuration on 30 January 2021.

[^signing]: **Signing key rollover in the Microsoft identity platform** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/signing-key-rollover> — JWKS endpoints, caching
per `kid`, the 24-hour/hourly refresh guidance, and the on-demand refresh rate limit.

[^claimsvalidation]: **Validate token claims** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/claims-validation> — issuer validation including
the `{tenantid}` substitution rule for multi-tenant resources.
