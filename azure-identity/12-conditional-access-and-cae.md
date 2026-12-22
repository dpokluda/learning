# 12 — Conditional Access, MFA and Continuous Access Evaluation

> *Prerequisites: modules 03, 04 and 06. The exercise uses supplied responses. You do not need to change a tenant policy.*

An operator can view inventory but receives a 401 when requesting a refresh.
The token has not expired. Should the portal sign the operator in again, request more permissions or stop?
Read the response before choosing. A request for stronger authentication is different from a missing site assignment.

---

## The layer nobody told the developer about

Everything so far has been a negotiation between three parties: a client with a credential, an issuer
that trusts it, and a resource that validates the result. Conditional Access inserts a fourth — the
tenant's security administrator — with the power to say "not from there, not on that device, not
without a second factor, not right now."

That is a genuinely different kind of failure from anything in the previous modules, and it needs a
different mental model. A misconfigured audience is *your bug*. A missing consent grant is *a
provisioning gap*. A Conditional Access block is **the system working correctly and refusing you
anyway**, and no amount of fixing your code will change it — but a great deal depends on your code
handling it gracefully instead of showing the user a 500.

Conditional Access is an if-then engine evaluated at token issuance. The **if** is a set of signals:
which user or group, which application, which platform and client app, the network location, the device
state (compliant, hybrid-joined), and the sign-in risk level computed by Identity Protection. The
**then** is a set of controls: block outright, require multifactor authentication, require a compliant
device, require an approved client app, force a shorter session, or require terms of use. Policies are
additive, all matching ones apply, and a block anywhere wins.[^ca]

The most important structural fact for a developer: **Conditional Access is applied by the issuer, not
by your resource.** Your API cannot see the policy, cannot enumerate it, and cannot tell a caller which
control they failed. All you get is a token that does or does not exist, and — if you do the work in
this module — a way to tell the client to go back and try harder.

---

## What it looks like from the client

When a policy is not satisfied, the token request fails with an error whose sub-code names the control.
The ones worth knowing on sight:

| Code | Meaning | Right response |
|---|---|---|
| `AADSTS50076` | MFA required for this resource; a strong-auth claim is missing. | Retry **interactively**. |
| `AADSTS50079` | MFA required and the user has no method registered — they must enrol. | Send them to enrolment; silent retry will never work. |
| `AADSTS50158` | An external security challenge (a custom control) was not satisfied. | Retry interactively. |
| `AADSTS53000`/`53001` | Device is not compliant / not domain-joined. | No client-side fix; surface a clear message. |
| `AADSTS53003` | Blocked by Conditional Access. | Terminal for this attempt. Tell the user which app and account. |
| `interaction_required` | The generic OAuth signal that silent acquisition cannot proceed. | Fall back to an interactive flow. |

**Some failures are recoverable by user interaction, and some are not.**
Use the library's typed result or the OAuth `error` field to decide what to do.
The numeric codes above and `error_description` help a person diagnose a failure. Do not build control flow around them.[^errors]

For a confidential client using client credentials there is a separate wrinkle: **Conditional Access
for workload identities is a licensed feature** (Microsoft Entra Workload ID Premium) and it can target
service principals by location or risk. If a daemon that has worked for a year suddenly fails from a
new datacentre region, a workload-identity CA policy scoped to named locations is the first thing to
check — and it is a policy your team may not even know exists, because it was authored by the security
organisation.

---

## Claims challenges: the protocol for "go get a better token"

The interesting case is not the client being refused at the token endpoint. It is the **resource**
deciding, after validating a perfectly good token, that this particular operation needs more assurance
than the token carries — a step-up. The mechanism is a **claims challenge**, and it is the one piece of
Conditional Access machinery a developer genuinely has to implement.

The resource returns `401 Unauthorized` with a `WWW-Authenticate` header:

```http
HTTP/1.1 401 Unauthorized
WWW-Authenticate: Bearer realm="", authorization_uri="https://login.microsoftonline.com/common/oauth2/authorize",
   error="insufficient_claims",
   claims="eyJhY2Nlc3NfdG9rZW4iOnsiYWNycyI6eyJlc3NlbnRpYWwiOnRydWUsInZhbHVlIjoiYzEifX19"
```

The `claims` parameter is a **base64-encoded JSON claims request** — in this example, "the access token
must contain an `acrs` claim with value `c1`," which is the authentication-context reference that the
tenant administrator bound to a Conditional Access policy. The client decodes it, passes it to MSAL as
the claims parameter on a fresh token request, and MSAL replays it to Entra, which now knows exactly
which control to enforce and prompts accordingly.

Sequenced out, the whole exchange looks like this:

```mermaid
sequenceDiagram
    participant C as Client
    participant E as Entra ID
    participant R as Your API
    C->>E: token request (normal)
    E-->>C: access token
    C->>R: GET /sites/17/inventory (Bearer token)
    R-->>C: 401 + WWW-Authenticate: insufficient_claims, claims=<b64>
    C->>E: token request WITH claims=<decoded>
    E-->>C: interactive prompt → MFA → new token with acrs=c1
    C->>R: GET /sites/17/inventory (Bearer new token)
    R-->>C: 200
```

Two configuration steps make this work, and both are easy to miss. The **client** must declare that it
understands claims challenges by advertising the client capability `cp1` — in MSAL.NET,
`.WithClientCapabilities(new[] { "cp1" })` at application construction. Without that declaration Entra
assumes the client is not capable and will not issue challenges to it, silently degrading to the old
behaviour. And the **resource** must be configured to receive the relevant information: the `xms_cc`
optional claim tells the resource that the client advertised capabilities, and the authentication
context values (`c1`, `c2`, …) must be defined in the tenant and referenced by a Conditional Access
policy before `acrs` means anything.[^claimschallenge]

For a middle-tier API using on-behalf-of, the challenge must be **relayed**. If your API calls
downstream with OBO and the downstream returns `insufficient_claims`, your API cannot satisfy it — only
the human at the front can. So you propagate the challenge back to your caller, unchanged, as your own
401, and let the client re-acquire and re-call the whole chain. Swallowing the challenge and returning
500 is the common bug, and it makes a fully-functional step-up flow look like a downstream outage.

---

## Continuous Access Evaluation

At 09:00 an operator receives a token that expires in the evening. At 09:15 an administrator disables the account.
Must the resource keep accepting the token until evening?

With **Continuous Access Evaluation** (CAE), supported services can react to critical events before the token expires.[^cae]
A resource can reject a still-unexpired token and issue a challenge. A client may need to obtain another token, and the issuer can refuse.
Delivery is not instantaneous and support depends on the resource, client and event.
Longer token lifetimes are possible because expiry is no longer the only point at which access can be reconsidered.

Your own API does not gain an event channel just because its JWT validator checks `exp`.
If Parcel Desk removes an operator from site 17, the site access check must enforce that change.
Do not wait for CAE to discover an edit in your application database.

---

## What to do with a response

**A challenge from the expected API.** Use the authentication library's challenge support and the configured authority.
Request a new token with the required claims. If user interaction is needed, let the interactive client handle it.
Retry only when the request is safe to repeat. For a job submission, use an operation ID or another way to prevent duplicate work.
If the same challenge persists, stop and surface the failure rather than looping.

**A policy block.** If the device or location is not permitted, retrying the same request will not help.
Give the operator a useful next step and retain the correlation ID. A scheduled worker cannot satisfy a user prompt.
Do not silently switch to its application identity to complete an operation refused to the operator.

**A 403 from Parcel Desk.** If the operator lacks access to site 17, acquiring another token with the same authority will not add a site assignment.
Return the access decision. Do not treat every refusal as a sign-in problem.

---

## Before you move on

Explain what you would do with an interactive challenge, a policy block and a valid token from a caller lacking site access.
The [chapter 12 exercise](exercises/EXERCISE-COMPANION.md#chapter-12--conditional-access-and-cae) gives you one of each.
In [module 13](13-identity-threat-model.md) you will review which identities and grants the service needs in the first place.

---

### Sources

[^ca]: **Conditional Access overview and Conditional Access for workload identities** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity/conditional-access/overview> and
<https://learn.microsoft.com/entra/identity/conditional-access/workload-identity> — the signal/control
model, additive evaluation, and the Workload ID Premium licensing requirement for policies targeting
service principals.

[^claimschallenge]: **Claims challenges, claims requests and client capabilities** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/claims-challenge> — the
`WWW-Authenticate: Bearer … error="insufficient_claims", claims="<base64>"` response shape, the `cp1`
client capability, the `xms_cc` optional claim, authentication context (`acrs`), and the guidance to
relay challenges through middle-tier APIs.

[^cae]: **Continuous access evaluation** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity/conditional-access/concept-continuous-access-evaluation> —
the critical-event list, the resource providers that support CAE, IP-based enforcement, and the 20–28
hour long-lived session lifetime that CAE enables.

[^errors]: **Microsoft Entra authentication and authorization error codes** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity-platform/reference-error-codes> — `AADSTS50076`,
`AADSTS50079`, `AADSTS50158`, `AADSTS53000`, `AADSTS53003`, and the warning not to parse
`error_description`.
