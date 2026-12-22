# 06 — Being Called: Validating a Token

> *Prereq: modules 04 and 05. You can read a token and you know where its `scp` and `roles` came from;
> now you are the resource server and must decide whether to trust it.*
>
> *Remember the decision, not the middleware settings. Can this API trust the token, and may this caller perform this operation?
> Use the checklist when implementing or reviewing the code.*

---

## The asymmetry nobody tells you about first

A service that *calls* other services needs a credential, a token cache, retry logic and a story about
rotation. A service that *is called* needs none of those things. It needs public keys, some
configuration, and discipline.

That asymmetry is worth stating up front because it dissolves a persistent confusion: people assume
their API must "have credentials to accept tokens." It does not. Validating a JWT requires
only Entra's **public** signing keys, which anyone can fetch. If your API also calls something else,
it needs a credential for *that* — but the inbound path and the outbound path are separate concerns
with separate configuration, and treating them as one is how a service ends up with a client secret it
does not need.

The second thing to internalise is that validation is the *resource's* job and only the resource's
job. Clients must not validate access tokens — they are not the audience, the contents are not for
them, and Microsoft explicitly documents access tokens as opaque to clients.[^tokens] If you find
validation code in a client, it is either dead weight or a bug waiting for a token format change.

---

## A checklist for implementation and review

Use a supported validation library. Its internal order can vary.
Do not use unverified claims to grant access, and complete the application checks before acting on the request.

1. **Parse and reject the impossible.** The token must be a well-formed JWT with `alg: RS256`. Reject
   `alg: none` and any symmetric algorithm outright — the classic JWT vulnerability is a library that
   lets the token choose its own verification algorithm.
2. **Resolve the key by `kid`** from the correct JWKS endpoint (v1.0 or v2.0 to match the token), and
   **verify the signature**.
3. **Validate `iss`** against the expected issuer, with the `{tenantid}` placeholder substituted by
   the token's `tid` and compared exactly.
4. **Validate `aud`** against the identifiers your API publishes — its client ID, and any identifier
   URIs you accept.
5. **Validate `nbf` and `exp`** with a small clock skew (five minutes is the conventional allowance;
   do not make it larger).
6. **Determine the caller type.** For this API require `idtyp: app` on app-only requests and a delegated scope on user requests.
   Reject ambiguous or incomplete combinations.
7. **Authorize**: check `scp` for delegated callers, `roles` for application callers, and apply your
   own rules on `oid` + `tid`.
8. **Check the tenant is one you serve** if you are multi-tenant, from an allow-list — a valid token
   from an unknown tenant must be a 403, not a 200.

Steps 1–5 establish whether the API can accept the token. Steps 6–8 decide whether to accept the operation.
The framework can enforce a policy, but your team must supply it. For example, two operators can have the same scope and access to different sites.

---

## Signature and keys, done properly

The mechanics were introduced in module 04; here is the operational shape.

Fetch the OIDC metadata document for the authority you trust, read `jwks_uri`, fetch the key set, and
index it by `kid`. Cache **individual keys**, refresh the set on a schedule — the documented guidance
is a 24-hour cache with an hourly refresh — and refresh on demand when a token arrives with a `kid`
you do not have, rate-limited to at most once every five minutes so that a stream of garbage tokens
cannot turn your service into a load generator against `login.microsoftonline.com`.[^signing]

Two failure modes are worth naming. **Hardcoding keys** produces an outage on the next rotation, and
because rotations are routine and unannounced, the outage arrives at a time of Microsoft's choosing.
**Using the wrong metadata generation** produces a `kid` you cannot resolve: v1.0 tokens' keys live at
`/discovery/keys`, v2.0 tokens' at `/discovery/v2.0/keys`, and since the token version is chosen by
the *resource* (module 04), it is entirely possible to configure v2.0 metadata for a resource that
issues v1.0 tokens and get a signature failure that looks like an attack.

---

## Issuer validation, and the multi-tenant trap

For a single-tenant API this is easy: the issuer is
`https://login.microsoftonline.com/{yourTenantId}/v2.0` (or the `sts.windows.net` form for v1.0), and
you compare exactly.

For a multi-tenant API it is the check most often written wrong. The `common` metadata document
returns an issuer containing the literal placeholder `{tenantid}`, and the correct algorithm is:
take the token's `tid`, substitute it into the template, and require an **exact** match with the
token's `iss`.[^claimsvalidation] What you must not do is any of the tempting shortcuts — accepting
any issuer that starts with `https://login.microsoftonline.com/`, accepting any issuer that "looks
Microsoft-ish," or disabling issuer validation because "we validate the audience anyway." Each of
those turns your API into one that accepts tokens from *every tenant in the world*, including one an
attacker created ten minutes ago for free.

Accepting a token from any tenant is not automatically wrong — that is what multi-tenant means — but
it must be a *decision*, expressed as step 8: after validating the issuer, check the tenant against
your list of customers. Signature validity says "Entra issued this"; it does not say "this
organisation is your customer."

---

## Audience validation, and the confused deputy

The audience check is what stops the **confused deputy** attack, and it is worth understanding the
attack rather than just the rule.

Suppose your API accepts any token signed by Entra with valid times, without checking `aud`. An
attacker registers their own application, obtains a legitimate token for *their* API from a user (or
from their own service principal), and presents it to yours. Every cryptographic check passes; the
token is genuine. But it was never meant for you, the user never consented to *your* API, and you are
now acting on a stranger's instructions with the authority of whoever the token names. That is the
confused deputy: a trusted component tricked into misusing its own authority.

So: check that `aud` is one of the identifiers your API publishes. For v2.0 tokens that is always your
client-ID GUID. For v1.0 tokens it may be any of your identifier URIs, which means you validate against
a *set* — or, better, you set the optional `aud` claim with `use_guid` so v1.0 tokens also carry the
GUID and the two versions validate identically.[^optional]

The same reasoning forbids **token forwarding**. A middle tier that receives a token with `aud = itself`
and forwards it to a downstream API is asking that API to accept a token minted for somebody else. If
the downstream API validates properly, it will refuse; if it accepts, it has the vulnerability. The
correct move is the on-behalf-of exchange from module 03 — or, if user context is not needed, an
app-only token of the middle tier's own.

---

## The step libraries do not take: authorization

Assume signature, issuer, audience and lifetime all pass. You now know the token is genuine and meant
for you. You still know nothing about whether this caller may perform this operation.

Start by establishing **what kind of caller** you have, because the rest of the logic diverges.
Parcel Desk requests the optional `idtyp` claim on the API and requires `app` on the unattended path.[^claims]
A delegated request must carry the required scope. If neither test succeeds, refuse the request rather than guessing.
In particular, do not infer the caller type from the presence of `appid`/`azp`.
Those appear in both kinds of token, and code that reads "there is an
`appid`, so this is a daemon" is the seed of a real vulnerability where a user token gets treated as an
application token and skips the user-level authorization checks entirely.

Then branch:

```csharp
// Conceptual shape, not framework-specific.
var isAppOnly = principal.FindFirst("idtyp")?.Value == "app";

if (isAppOnly)
{
    RejectIfPresent(principal, "scp");
    RequireRole(principal, "Inventory.Refresh.All");
    RequireAllowedCaller(principal.FindFirst("appid")?.Value
                         ?? principal.FindFirst("azp")?.Value);
}
else
{
    RequireScope(principal, "Inventory.Refresh");
    var subjectKey = (RequireClaim(principal, "oid"), RequireClaim(principal, "tid"));
    RequireSiteAccess(subjectKey, siteId);
}
```

Two small things in that snippet are load-bearing. `scp` is a **string** that you must split on
spaces; treating it as an array yields a silent no-match. And the subject key is the **pair**
`(oid, tid)`, never `oid` alone — object IDs are unique within a tenant, and a multi-tenant API keyed
on `oid` alone has discarded the directory context in which it authorized the operation.

---

## What this looks like in ASP.NET Core

The framework does the authentication half well, provided you configure it rather than accept
defaults.

```csharp
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        // Metadata is fetched from here; keys, issuer and rollover come for free.
        options.Authority = "https://login.microsoftonline.com/11111111-1111-4111-8111-111111111111/v2.0";

        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer   = true,
            ValidateAudience = true,
            ValidAudience    = "77777777-7777-4777-8777-777777777777",
            ValidateLifetime = true,
            ClockSkew        = TimeSpan.FromMinutes(5),
            ValidAlgorithms = new[] { SecurityAlgorithms.RsaSha256 }
        };
    });
```

`Microsoft.Identity.Web` provides `AddMicrosoftIdentityWebApi(...)` and helpers for checking permissions.
A helper that accepts either a scope or a role does not by itself establish the caller type or check site access.
Keep the separate branches above when the business rules differ.

Two framework-specific hazards deserve naming. If you set `Authority` to the v2.0 form but your API's
`requestedAccessTokenVersion` is null, the incoming tokens will be v1.0 and issuer validation will
fail; align the two deliberately. And ASP.NET Core's default inbound claim mapping renames some claims
to legacy WS-Fed URIs — `oid` becomes
`http://schemas.microsoft.com/identity/claims/objectidentifier`, for example — which makes
`FindFirst("oid")` return null unexpectedly. Setting `options.MapInboundClaims = false` gives you the
raw claim names and matches every document you will read, including this one.

---

## From validation settings to a working endpoint

Give the configuration above a name: it is for `parcel-ops`, the inventory API in Blue.
`11111111-…` is the directory the API trusts. `77777777-…` is the API's client ID, the audience of its v2 access tokens.
The scheduler has a third ID, `99999999-…`. Which of those values should change when Blue replaces the scheduler?

Neither of the first two. The accepted issuer and the recipient are unchanged.
You change the authorized caller and its role assignment. Putting the new scheduler in `ValidAudience` would tell the handler to accept tokens
*addressed to the scheduler*. It would say nothing about who is allowed to call you.

With `Microsoft.Identity.Web`, an alternative to the raw bearer registration above looks like this:[^webapi]

```csharp
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddMicrosoftIdentityWebApi(builder.Configuration.GetSection("AzureAd"));
builder.Services.AddAuthorization();
builder.Services.AddControllers();
```

The `AzureAd` section names the instance, the tenant and the **API's** client ID.
Use the authentication and authorization middleware before mapping the controllers.
For an action that **only** an operator can call, the following attributes express the first two decisions:

```csharp
[Authorize]
[RequiredScope("Inventory.Refresh")]
[HttpPost("sites/{siteId}/operator-refresh")]
```

`[Authorize]` requires an authenticated caller. `[RequiredScope]` checks a delegated permission.
Neither asks whether the operator manages site 17. Make that check against the validated tenant and user before starting a job.
For the shared refresh endpoint, enforce the two branches above instead of putting a delegated-only attribute on the action.
Otherwise the scheduler will be turned away before your app-role check ever runs.

Test the distinction with two operators who have the **same** scope and different site assignments.
A successful call for one and a refusal for the other test something a token validator cannot know.
Then try the scheduler's normal request against the operator-only endpoint. A perfectly good token should fail there too.

---

## Answering correctly: 401 versus 403

Get the status codes right, because clients branch on them and because a wrong code sends a debugging
session in the wrong direction for hours.

**401 Unauthorized** means the token was missing, malformed, expired, or failed authentication. It must
carry a `WWW-Authenticate: Bearer` header, and that header is the channel through which you tell the
client *why* — including, in the Conditional Access case, a claims challenge the client can act on
(module 12).

**403 Forbidden** means the token was authentic but the caller lacks permission — the wrong `scp`, the
missing `roles`, an unknown tenant, a user who is not entitled. Do not return 401 for these; a client
that sees 401 will try to acquire a fresh token, get an identical one, and loop.

Error bodies should be terse. "Insufficient scope" is enough; the fact that user `oid` X is missing
role Y in your database belongs in your logs with the token's `uti` for correlation, not in the
response.

---

## Things that will bite you

**Validating tokens you were never the audience for.** The confused deputy in one sentence.

**Accepting `common` as an issuer**, or skipping issuer validation because audience validation "covers
it." It does not: audience says which API, issuer says which directory, and you need both.

**Trusting `appid` without `idtyp`.** A user token has an `appid` too. Establish the caller type first.

**Treating `scp` as an array.** It is a space-delimited string. This bug fails closed, which is lucky,
but it fails silently at 3am during a release.

**Disabling validation in tests and shipping the switch.** If your configuration has a
`ValidateIssuer: false` for the local emulator, make sure it cannot be set in any deployed
environment, and assert that at startup.

**Assuming a valid token means an authorized caller.** Steps 6–8 exist. Most real incidents are a
missing step 8.

**Very large `ClockSkew`.** A thirty-minute skew extends every token's practical life by thirty
minutes, including revoked ones.

---

## Before you move on

Two operators present valid tokens for `parcel-ops` with the same scope. Only one can refresh site 17.
Explain why the token validator should accept both and the API should refuse one.
Now replace the operator with the scheduler. Which checks stay the same and which decision changes?

Keep the [validation checklist](15-reference.md#validation-checklist-for-a-resource-server) nearby when reviewing code.
You do not need to reproduce the middleware configuration from memory.
You do need to know what your library checks, what your application must decide and how to test both.

So far the API has needed no private key to validate incoming tokens.
When it calls another service, how does it prove its own identity? That is the subject of [module 07](07-credentials-and-secretless.md).

---

### Sources

[^tokens]: **Access tokens in the Microsoft identity platform** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/access-tokens> — clients must not validate access
tokens; the resource must validate before accepting.

[^claims]: **Access token claims reference** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/access-token-claims-reference> — `scp` as a
space-separated string, `roles` as an array, `idtyp`, and the guidance against authorizing on mutable
claims.

[^optional]: **Optional claims reference** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/optional-claims-reference> — enabling `idtyp` and
pinning v1.0 audiences to the GUID with `use_guid`.

[^claimsvalidation]: **Validate token claims** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/claims-validation> — the required checks, the
`{tenantid}` substitution rule, and per-key issuer values.

[^signing]: **Signing key rollover** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/signing-key-rollover> — JWKS caching, refresh
cadence, and the on-demand refresh rate limit.

[^webapi]: **Protect an ASP.NET Core web API** and **Verify scopes and app roles** (Microsoft Learn):
<https://learn.microsoft.com/entra/msidweb/getting-started/quickstart-webapi> and
<https://learn.microsoft.com/entra/identity-platform/scenario-protected-web-api-verification-scope-app-roles>.
