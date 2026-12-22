# 07 — Credentials and the Road to Secretless

> *Prerequisites: modules 03 and 05. You have seen a client request a token and an administrator grant the client a role.
> Now change how the client authenticates without changing the role.*

---

## What a credential actually proves

Blue wants to retire the client secret used by `parcel-scheduler`.
The scheduler already has `Inventory.Refresh.All` on `parcel-ops`.
If Blue replaces the secret with a certificate, does an administrator need to grant that permission again?

No. The role assignment names the scheduler's service principal, not the credential.
The certificate changes how the scheduler proves its identity to Entra.
It does not change which service principal is calling or what that principal has been granted.

Keep the token request from module 05 in mind. When Blue switches from a secret to a certificate, these fields stay the same:

```text
POST https://login.microsoftonline.com/{blue-tenant-id}/oauth2/v2.0/token
client_id  = {scheduler-client-id}
grant_type = client_credentials
scope      = api://{operations-api-id}/.default
```

What is missing is proof that the caller may act as the scheduler.
The client ID alone is public information. What does the scheduler add to the request?

---

## Client secrets

With a client secret the scheduler adds `client_secret=<secret value>` to the form it sends to Entra over HTTPS.
Use the **value**, not the secret ID. The ID identifies the credential when you manage it.
The value is shown only at creation. Listing credentials later returns metadata, not the value.[^cli]

There are two requests here. The scheduler sends the secret to **Entra** to obtain an access token.
It sends the access token to **`parcel-ops`** to start a refresh.
The API never needs a copy of the scheduler's secret.

The operational problem is that every copy of the value can be used to authenticate as the same application while the credential is valid and policy permits.
If a second job uses the same registration with a different secret, it still gets the same application permissions on that API.
Separate secrets can be retired separately. They do not separate the jobs' permissions.

---

## Certificates and client assertions

Instead of sharing a secret with Entra, Blue registers a public certificate on `parcel-scheduler`.
The scheduler needs access to the corresponding private key for signing. It does not send that key to Entra.

The authentication library creates a short-lived, signed statement called a **client assertion**.
It identifies the client and is addressed to the token endpoint.
The library adds these fields to the token request in place of `client_secret`:[^cert]

```text
client_assertion_type = urn:ietf:params:oauth:client-assertion-type:jwt-bearer
client_assertion      = <JWT signed with the scheduler's private key>
```

Entra checks the assertion against the registered public key.
If the request succeeds, Entra issues its own access token addressed to `parcel-ops`.
The API validates Entra's signature, not the scheduler's certificate.
This is why switching the scheduler to a certificate requires no change to the API's token validator.

A certificate file containing only the public certificate is safe to register but cannot sign.
A PEM or PFX that also contains the private key is sensitive. Where available, a protected key store can sign without exporting the key.
The [chapter 7 lab](exercises/EXERCISE-COMPANION.md#chapter-7--credentials-and-secretless) uses a temporary PEM so you can try both methods locally.

---

## Rotating credentials without an outage

At 08:59 a worker obtains a token using certificate A. At 09:10 Blue deploys certificate B.
At 09:15 the worker successfully reads a resource group. Can Blue remove A?

Not on that evidence. The worker might still be using the token from 08:59.
**A successful API call proves the API accepted a token. It does not prove the worker can obtain the next one.**

1. Register B's public certificate alongside A. With `az ad app credential reset`, use `--append` to preserve existing credentials.[^cli]
2. Move each active deployment to B. Verify that the running identity can sign with B and obtain a fresh token using that key.
3. Once no active deployment or rollback plan needs A, remove A's registration and retire its private key.

Renewing a certificate in Key Vault does not register its replacement on the application.
A tenant policy can also block adding a credential or limit its lifetime without invalidating the one already in use.
If renewal fails while the service still works, check the policy governing the proposed change.[^policy]

---

## Federated identity credentials

Now consider a GitHub Actions job that reads the location of Blue's test resource group.
GitHub already knows which repository and job are running. Can that identity replace a password stored in the repository?

Yes. Blue registers a dedicated application for the job and adds a **federated identity credential** (FIC).
This is a trust rule on the application, not a token and not a grant to read Azure resources.
For example, a repository using GitHub's environment-based subject format might have this rule:[^github]

```json
{
  "name": "parcel-lab",
  "issuer": "https://token.actions.githubusercontent.com",
  "subject": "repo:contoso/parcel-inventory:environment:Lab",
  "audiences": ["api://AzureADTokenExchange"]
}
```

Read it from Entra's point of view.
The **issuer** says who must have signed the assertion, the **subject** says which workload that issuer identified,
and the **audience** says the assertion was intended for token exchange in Azure's public cloud.
`name` identifies the rule for administration. It is not a claim the job must present.

For this exact-match rule, use the actual `iss`, `sub` and `aud` values your issuer supplies.[^fic]
The example is not a value to copy. Repository settings and subject formats can differ.
If a GitHub environment is the subject, its protection rules determine which jobs can use that trust.
Review who can change those rules and who can change the workflow.

---

## How federation works at runtime

The job needs to call Azure Resource Manager (ARM). There are **two tokens with different recipients**.

1. The job requests an OIDC token from GitHub. GitHub identifies the running job and issues a short-lived token for `api://AzureADTokenExchange`.
2. The job's Azure login action presents that token to Entra as `client_assertion`, along with the application's client ID and the requested resource.
3. Entra verifies the issuer's signature and checks the trust rule. It issues an access token for ARM identifying the application's service principal.
4. The job sends the **Entra access token** to ARM. ARM checks the principal's Azure role assignments at the requested scope.

With a certificate, the client signs the assertion. With federation, GitHub signs it.
In neither case does ARM receive the assertion. And in neither case does successful authentication give the caller permission to read a resource group.

If the job runs under a different subject, the exchange can fail before ARM hears about the request.
If the exchange succeeds but the group read returns 403, check which principal received access to which group.
Changing the trust rule is unlikely to fix a missing Reader assignment.

The optional lab runs this exchange using a repository you control.
For a workload already running on Azure, there is often a simpler option: let Azure provide the workload's identity directly.

---

## Why storing a secret in Key Vault is not secretless

Suppose the inventory worker uses a managed identity to read a client secret from Key Vault.
It uses that secret to authenticate as another application and read Azure Storage.
What does the second identity contribute?

If Storage can grant the worker the required access directly and no separate identity is needed, grant that access to the managed identity.
The worker no longer needs to read the secret, and nobody needs to rotate it.
If the target is a third-party service that accepts only an API key, the answer changes.
Key Vault can control and audit access to that key. The key still exists and still needs an owner and a rotation procedure.

**Secretless** means the workload does not have to store and rotate a long-lived application secret or private key.
The workload still handles short-lived tokens. Keep them out of logs and source control.

---

## Choosing an authentication mechanism

Start with where the code runs and which identity the target can authorise.

| Situation | First choice | What to verify |
|---|---|---|
| An Azure host can use its own identity to call the target | Managed identity | The right identity is attached and has the required grant. |
| A trusted platform such as GitHub or Kubernetes can identify the workload | Workload identity federation | The trust matches only the intended jobs or workloads. |
| Neither option is available and the client can sign | Certificate | The private key is protected and rollover has been tested. |
| The integration requires a shared secret | Short-lived client secret | Its storage, consumers, owner and replacement procedure are known. |

Sometimes the target must see a particular application rather than the host's identity.
In [module 11](11-cross-tenant-and-multitenant.md), Green authorises an application in its own directory.
You will see how an Azure managed identity can authenticate that application without a stored application key.

---

## Things that will bite you

**Changing credentials to fix a 403.** Check the failing call first. A new certificate for the same application does not add a missing role.

**Changing the API to trust GitHub.** In this example Entra trusts GitHub for client authentication. The API continues to trust Entra.

**Testing a rollover through a warm cache.** Test a new acquisition using the replacement credential explicitly.
Do not let the test fall back to a developer login or another credential.

**Treating a trust rule as harmless metadata.** Reading the rule is not proof of identity. Editing it can change who can act as the application.

---

## Before you move on

Imagine the scheduler loses its client secret, but its certificate still works.
Explain why its role assignment is unchanged, which endpoint receives the signed assertion and which endpoint receives the access token.
Then replace the certificate with GitHub federation. Who signs each token now?

In [module 08](08-managed-identities.md) the worker runs on Azure. You will see how to attach an identity, grant it access and select it in code.

---

### Sources

[^cli]: [Azure CLI application credential commands](https://learn.microsoft.com/cli/azure/ad/app/credential) covers listing, appending and removing credentials.
[^cert]: [Certificate credentials](https://learn.microsoft.com/entra/identity-platform/certificate-credentials) describes the signed assertion and certificate registration.
[^policy]: [Application authentication method policies](https://learn.microsoft.com/graph/api/resources/applicationauthenticationmethodpolicy) describes restrictions on new credentials.
[^github]: [Azure login with GitHub OIDC](https://learn.microsoft.com/azure/developer/github/connect-from-azure-openid-connect) and [GitHub OIDC claims](https://docs.github.com/actions/reference/security/oidc) describe the exchange and subject formats.
[^fic]: [Federated identity credentials](https://learn.microsoft.com/graph/api/resources/federatedidentitycredential) defines the trust fields.
