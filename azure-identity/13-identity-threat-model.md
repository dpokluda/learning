# 13 — The Identity Threat Model

> *Prereq: modules 04, 05, 07 and 09. You now know how tokens, consent, credentials and authorization
> work; this module asks how each of them is attacked and what the defence actually is.*

---

## Why identity is the perimeter

The network perimeter stopped being the security boundary somewhere around the time your service
started calling three SaaS APIs and running in someone else's datacentre. What replaced it is identity:
almost every control that matters is now a decision about which principal is making a request and what
that principal is entitled to do. That makes the identity system the highest-value target in the
architecture, and it means the failure modes below are not exotic — they are the ordinary way modern
breaches happen.

The organising idea for the rest of this module: **a bearer token is a bearer instrument.** Whoever
holds it can spend it, exactly like cash, until it expires. Every mitigation in identity is ultimately
about limiting what a stolen token can buy, how long it can be spent, or how easily it can be stolen in
the first place.

---

## Credential leakage: still number one

The most common identity compromise is not clever. Someone commits a client secret. It reaches a public
repository, a CI log, a shared wiki page, a screenshot in a bug report, or an SDK-auth JSON blob pasted
into a chat. Automated scanners find committed secrets within minutes.

Recall the credential comparison from module 07. Two different credentials can authenticate the same application.
A leaked secret can therefore expose the application's existing access wherever authentication succeeds.
It does not automatically confer tenant-wide privileges. Start with the service principal's actual grants in each affected tenant.
Compare unexpected sign-ins with the deployment history and credential changes.

The defences, in the order that actually reduces risk:

**Avoid a stored secret where possible.** A managed identity or federated credential can remove a long-lived application key.
You still need to protect the host, the trust configuration and any tokens issued.

**If you must have one, keep it out of source and configuration.** Key Vault with managed-identity
access, injected at runtime. Note the recursion module 07 warned about: this is only a gain if the
identity used to *reach* Key Vault is itself secretless.

**Rotate on a schedule you actually execute**, and — more importantly — **be able to rotate in an
hour**. The measure of credential hygiene is not the rotation period; it is the time from "we believe
this is compromised" to "it no longer works." If that number is a week because the secret is baked into
an image, the rotation policy is decorative.

**Scan and enforce.** Pre-commit hooks, push protection, and application management policies (module
07) that make long-lived credentials impossible to create rather than merely discouraged.

---

## Token replay and theft

A bearer token may be usable until expiry unless the resource rejects it earlier, as in module 12.
It can be stolen from browser storage by cross-site scripting, from
disk if a process persists it, from logs if someone logs the `Authorization` header, from an
intercepting proxy if TLS validation is disabled, or from memory on a compromised host.

Refresh tokens are worse, because they last far longer — up to 90 days of inactivity for many client
types, and they can be redeemed repeatedly. A stolen refresh token is a durable foothold.

The mitigations worth building:

**Never log tokens.** Obvious, universally violated. Redact `Authorization` headers at the logging
layer rather than trusting every call site. If a token does reach a log, treat it as compromised and
revoke the session.

**Do not store tokens where an attacker can read them.** Browser `localStorage` is readable by any
script on the page; a service that writes tokens to a shared temp directory has created a lateral
movement path.

**Keep lifetimes short unless CAE is available.** Where CAE is available, prefer it: near-real-time
revocation is a strictly better property than a shorter window (module 12).

**Prefer proof-of-possession where it exists.** Bearer tokens are the weakness; token binding removes
it. Support is uneven, so this is aspiration rather than a checklist item today — but it is the
direction the platform is moving.

**Watch for impossible travel and unfamiliar IPs on service principals.** Sign-in logs include
service-principal and managed-identity categories (module 14). A daemon that has called from three IP
ranges for a year and suddenly calls from a fourth is worth an alert.

---

## The confused deputy

This is the attack that most often survives a design review, because every individual component is
behaving correctly.

Your API validates tokens properly. It then calls a downstream service *with its own privileged
identity*, on behalf of whoever asked. An attacker who can reach your API — with any valid token, even
one for a completely different purpose — now has your API's privileges applied to their input. Your
service has been deputised.

Module 06 gave the primary defence: **validate the audience.** A token whose `aud` is not you was
issued for someone else, and accepting it means accepting a token the user granted to a different
application. The classic form of this bug is a service that forwards a received token to a downstream
service — which cannot work if audiences are validated, and which is exactly why some people disable
audience validation to "make it work." That is not a workaround; it is the vulnerability.

The correct patterns are the ones from module 03. If the downstream call must carry the user's
identity, use **on-behalf-of**, which produces a *new* token with the correct audience and the user's
context, and which fails closed if the user was never entitled. If the call is genuinely the service's
own work, use client credentials with a **narrowly scoped** application identity — and accept that this
is a privilege boundary crossing, so authorize the caller carefully before making it.

The second half of the defence is the one people skip: **authorize, don't just authenticate.** Checking
that a token is valid answers "who is this," not "may they do this." Module 06's step 8 — check `roles`,
`scp`, `tid`, and your own business rules — is where the confused deputy is actually stopped.

---

## Over-privileged principals and phantom permissions

Two related failures, both invisible until an audit or an incident.

**Over-privilege** is the ordinary one. Contributor at subscription scope because it was easier than
working out which permissions were needed. `Directory.ReadWrite.All` because someone could not find the
narrower Graph permission. A service principal that could, if compromised, rewrite the directory. The
grim arithmetic: the impact of any credential compromise is exactly the privilege of the compromised
principal, so over-privilege multiplies every other risk in this module.

**Phantom permissions** are the subtle one: permissions that were granted for something that no longer
exists. The application that was decommissioned but whose service principal still holds
`Application.ReadWrite.All`. The user-assigned managed identity whose virtual machine was deleted two
years ago but whose role assignments remain (module 08). The guest account from a finished project. The
Graph permission added for a feature that shipped without it. Each is a standing grant with no owner,
no monitoring, and no reason for anyone to notice it.

Both are addressed by the same discipline, and it is more mundane than it is difficult:

- **Start from zero and add** rather than starting from Contributor and hoping to trim. Every
  permission should be traceable to a specific operation the code performs.
- **Prefer app roles over broad directory permissions** when the thing being protected is your own API
  (module 09).
- **Review periodically.** An unresolved principal is a lead, not proof of retirement.
  Match the principal ID and scope against deployment records, then check the current owner and the operation that still needs access.
- **Give every principal an owner** — a team, in a system of record — because the review is only
  actionable if someone can answer "is this still needed?"

One escalation path deserves naming on its own, because it surprises people: **an application's owners
can add credentials to it.** Owner-level access to an app registration is therefore equivalent to being
able to authenticate as it — and to inherit every permission it holds, including admin-consented
application permissions to Graph. Application ownership is a privileged assignment, and it belongs in
your review alongside role assignments.

---

## Consent phishing

The illicit consent grant attack from module 05 deserves its own mention here because it bypasses every
credential control you have. The attacker registers an application, gives it a plausible name, and
sends a user a legitimate Microsoft consent URL. The user is on the real `login.microsoftonline.com`,
authenticates genuinely, satisfies MFA genuinely, and clicks Accept. The attacker now holds delegated
access to that user's mail and files, with a refresh token, and no password was ever stolen — so
password resets and MFA do nothing.

The controls are administrative rather than architectural, and they are worth knowing so you can ask
whether your tenant has them: **restrict user consent** to applications from verified publishers
requesting low-impact permissions, enable the **admin consent request** workflow so the safe path is
also the easy one, and monitor the audit log for consent grants.[^illicit] For your own applications, the
developer-side contribution is to declare the narrowest permissions you can, so that when an
administrator does review your consent screen, it is short and reasonable.

---

## Managed-identity-specific risks

Managed identities remove credential storage; they do not remove risk, and two things move.

**Server-side request forgery is also an identity concern.** A component that retrieves customer-supplied URLs should not have
unrestricted access to host-local identity services. Validate destinations, including redirects, restrict egress where appropriate
and isolate the retrieval component from privileged workloads. Host protections such as required metadata headers are useful,
but they are not a substitute for controlling which destinations the application may contact.[^ssrf]
In Parcel Desk, the inventory worker needs a configured ARM endpoint. It has no reason to fetch a URL supplied with a refresh request.

**Anything on the host is the identity.** The token endpoint does not distinguish between your process
and any other process on the machine. A sidecar container, a compromised dependency, an SSH session —
all of them can obtain the same token. That is the argument for one identity per workload rather than
one powerful identity shared across a host, and for treating "who else runs here" as an identity
question.

---

## Auditing: what to actually watch

Detection is where this module becomes operational. Three log sources answer different questions.

**Sign-in logs** answer "who authenticated, from where, and did it succeed?" The categories that matter
for services are the non-interactive, **service principal** and **managed identity** sign-in
collections — most teams look only at interactive user sign-ins and are blind to their own daemons.
Retention depends on the tenant's licence. Check the available history and arrange an approved export if the review needs a longer period.[^signinlogs]

**Audit logs** answer "what changed in the directory?" The events worth alerting on are narrow and
high-signal: a credential added to an application or service principal, an application permission
granted (`Add app role assignment to service principal`), an owner added to an application, a
Conditional Access policy modified, and a new application registered.[^auditlogs]

**Azure activity logs and RBAC change history** answer "what changed in Azure?" — chiefly role
assignments created at broad scope.

The alerts worth building are the ones with almost no false positives: *a credential was added to a
first-party or production application*, *an application permission was granted outside the change
window*, and *a service principal signed in from an unfamiliar country*. Everything else generates
noise, and noisy alerts are, operationally, the same as no alerts.

---

## A design-review checklist

Use this when reviewing someone else's design — or your own, honestly.

**Identity.** Does every component have its own identity, or are several sharing one? Can you name what
each identity is for? Is anything using a client secret, and if so, why can it not use a managed
identity or a federated credential? What is the time-to-revoke for each credential?

**Authorization.** What is the *narrowest* set of permissions each identity needs, and does it hold
exactly that? Is anything Contributor or Owner at subscription scope? Are there Graph application
permissions, and was each one traced to a specific call? Who owns each application registration?

**Inbound.** Does every API validate issuer, audience, signature and lifetime — and then separately
authorize? Does it branch correctly between `scp` and `roles`? For multi-tenant, is there a tenant
allow-list? Does anything forward a received token to a downstream service?

**Operations.** Are tokens ever logged? Are sign-in logs for service principals being collected? Is
there an alert on credential additions? What happens on the day a credential is believed compromised —
and has anyone rehearsed it?

If a design answers all of those crisply, it is in better shape than most production systems.

---

## Things that will bite you

**Treating "we use managed identities" as a security conclusion.** It removes one risk class and leaves
over-privilege entirely untouched.

**Forwarding tokens between services.** The confused deputy wearing a helpful disguise.

**Turning off audience validation to make something work.** You made the vulnerability work.

**Reviewing users but not service principals.** Non-human identities outnumber humans and are reviewed
far less.

**Forgetting app owners can mint credentials.** Ownership is a privileged grant.

**Rotating on schedule but being unable to rotate on demand.** The second number is the one that
matters during an incident.

**Assuming a stolen refresh token expires with the access token.** It can persist for months.

---

## Before you move on

The scheduler has `Inventory.Refresh.All` on `parcel-ops` and application management rights on Graph.
The owner tells you the scheduler only submits a refresh. What would you check before recommending a change?

Name the principal, the operation and the evidence for each grant.
For any proposed removal, name the owner who can approve it and the operation that must still succeed afterwards.
An access review is useful when another engineer can act on the evidence without guessing.

[Module 14](14-diagnostics-and-error-codes.md) follows a failed refresh through those same identities.

---

### Sources

[^illicit]: **Illicit consent grant attacks and consent controls** (Microsoft Learn):
<https://learn.microsoft.com/defender-cloud-apps/investigate-risky-oauth> and
<https://learn.microsoft.com/entra/identity/enterprise-apps/configure-user-consent> — the attack
pattern, restricting user consent to verified publishers and low-impact permissions, and the admin
consent request workflow.

[^signinlogs]: **Sign-in logs in Microsoft Entra ID** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity/monitoring-health/concept-sign-ins> — the four sign-in
categories including service principal and managed identity sign-ins, the 30-day default retention, and
the Entra ID P1/P2 requirement for the reporting API.

[^auditlogs]: **Audit logs in Microsoft Entra ID** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity/monitoring-health/concept-audit-logs> — the directory
change events, including credential additions to applications and app role assignment grants.

[^ssrf]: **Managed identities security guidance** (Microsoft Learn):
<https://learn.microsoft.com/entra/identity/managed-identities-azure-resources/managed-identity-best-practice-recommendations>
— one identity per workload, and the role of the `Metadata: true` header and `X-IDENTITY-HEADER` in
resisting server-side request forgery against the local token endpoint.
