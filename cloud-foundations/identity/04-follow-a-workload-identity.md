# Identity foundations, chapter 4: follow a workload identity across two systems

Bookshelf has moved from a dedicated VM to Azure Kubernetes Service (AKS). Several applications now run on the same worker node.
Giving the host's storage privileges to every program on it would destroy the separation between the catalog reader and the publisher.
Instead the team uses **Microsoft Entra Workload ID**: the application can prove *which Kubernetes workload it is* to Entra and request an Azure token without storing a secret.
The blob grant from chapter 3 still matters, but it answers a later question.

## Which system vouches for what?

A Kubernetes **ServiceAccount** is a namespaced workload identity. In this example the Bookshelf Pod uses ServiceAccount `catalog` in namespace `library`.
The cluster can issue a signed, short-lived token with subject `system:serviceaccount:library:catalog`. Its **issuer** identifies this cluster's OpenID Connect (OIDC) issuer.
This is not yet a token that Blob Storage accepts. It is evidence to present during an exchange.

The Azure side has a user-assigned managed identity called `bookshelf-reader`. A **federated identity credential** on it tells Entra which external evidence to trust:
the issuer, subject, and audience must match. For this public Azure example the exchange audience is `api://AzureADTokenExchange`.
The Pod template opts into workload identity, the ServiceAccount annotation selects the Azure client ID, and the admission webhook arranges for the token file and settings the client library uses.
The application requests a **Storage** access token using that projected ServiceAccount token as its credential. It presents the resulting Azure token, not the Kubernetes token, to Storage.

```text
Kubernetes: Pod -> ServiceAccount "library/catalog" -> signed token for exchange
Entra:      matching issuer + subject + audience -> Storage access token for bookshelf-reader
Storage:    authenticated principal + blob data role at scope "books" -> authorized read
```

The federation rule is permission to **authenticate as** the Azure identity. It grants no blob actions. The RBAC assignment is permission for **that identity to read data**;
it cannot fix an issuer mismatch. Neither grants the Pod permission to list secrets through the Kubernetes API. Three authorities are involved, not one shared role system.

## In Azure: same image, new cluster, no book

Suppose the team replaces an AKS cluster, keeping the namespace, ServiceAccount name, managed identity, and storage account. No account keys are used.
The following observations describe one failed request:

1. **AKS workload view:** The running Pod uses `library/catalog`, has the workload-identity label, and its ServiceAccount selects the expected Azure client ID.
2. **Entra token exchange:** The credential library reports that no matching federated identity record was found. The new cluster's OIDC issuer differs from the one configured on `bookshelf-reader`.
3. **Storage:** The identity still has Storage Blob Data Reader on `books`. The application failed obtaining a token *before* it sent this blob request.

The new cluster can legitimately assert the same subject string, but Entra trusted the **old issuer** to assert it. Restoring that trust for the intended issuer is the relevant configuration change.
Broadening the blob role would change a decision the request never reached. For diagnosis compare the configured IDs, issuer, subject, and error metadata; do not collect bearer tokens.

Now reverse the evidence: the exchange succeeds and Blob Storage records the intended principal requesting a read but returns `AuthorizationPermissionMismatch`.
The workload proved who it is. Inspect the role's data actions and scope, and check you are looking at the same storage account and principal as the request.
Moving the Pod again is unlikely to repair the grant. These two failures sound identical to the reader but have different owners.

## Readiness check: a new recipient changes the decision

In the [Meridian identity design](../../azure-essentials/04-entra-id-managed-identities-and-key-vault.md), workload roles have distinct identities and some operations use Azure Key Vault.
Imagine the evaluator can read its blob configuration but cannot **unwrap** an encryption key in the vault. Someone argues that because it read storage it must already have a valid Azure token and role.
Which evidence carries over, and which two checks do you need to repeat?

<details><summary>Reason it through</summary>

The blob read shows this workload could obtain a usable **Storage** token and exercise a blob data permission. It doesn't establish that the vault request used the same principal,
a token with the **Key Vault** audience, or a grant for the key operation. Verify the credential selected and the token acquisition result for this recipient;
then check the vault's data-plane authorization for that principal, key, and operation. Permission to view a vault resource or read a *secret* isn't necessarily permission to *unwrap a key*.
In envelope encryption a data-encryption key protects data; a separate key can wrap or unwrap that data key. It's a different operation and trust boundary from fetching the blob.
If the vault endpoint was never reached, diagnose token acquisition or connectivity before assuming a missing role.

</details>

**Go deeper:** [Entra ID, managed identities, and Key Vault](../../azure-essentials/04-entra-id-managed-identities-and-key-vault.md) and
[identity on AKS](../../kubernetes-essentials/06-identity-rbac-pod-security-and-workload-identity.md).
References: [application objects and service principals](https://learn.microsoft.com/entra/identity-platform/app-objects-and-service-principals) and
[AKS workload identity](https://learn.microsoft.com/azure/aks/workload-identity-overview). [Book contents](./README.md).
