# Identity foundations, chapter 3: decide who may read, and where

Bookshelf can obtain a token that Azure Storage accepts. Now we need a policy. Suppose the account has two blob containers: `books`, holding descriptions,
and `payroll`, owned by another team. Bookshelf must read descriptions, not update them or read payroll. A separate publisher must add and replace descriptions.
How would you express this without enumerating every file?

## Build one grant from three parts

Azure **role-based access control** (RBAC) describes a grant as a *role assignment*.
The **principal** tells you who benefits, the **role** names a set of allowed actions, and the **scope** tells you where the grant applies.
Say the actual policy in one sentence before choosing a portal option:

> Give the Bookshelf runtime identity the **Storage Blob Data Reader** role on the **books container**.

The role includes blob data reads, not writes. The container scope covers book 42 and descriptions added next week, but not another container.
A role assigned at a broader, enclosing scope can also apply to its children. The same role at the storage account would cover `payroll` too.
Adding a narrower assignment does not cancel a broader one, so you need to inspect inherited grants as well when reasoning about actual access.
The publisher has a different identity and needs a role with write actions. There's no reason to lend those actions to every API process.

Now consider the Azure **Reader** role. It lets an operator inspect resource settings through the management interface.
It does not by itself grant the data action needed to read the contents of `42.json` using Entra. This explains how someone can see a healthy account in a portal
and still be unable to display a particular blob. Reading the inventory and reading the stored book are not the same operation.

## Work a case from the evidence

```text
Observation from the API host              What it establishes in this case
Expected private address and TLS peer      The app reached the expected storage service
Storage accepted the app's token           Issuer, recipient, time, and caller were acceptable
Denied operation: read books/42.json       There is a decision about this data action to explain
Grant found: Blob Data Reader on "drafts"  The role has the right action on a different container
```

It's tempting to fix the symptom by granting the runtime a broad administrator role. Instead, compare the policy sentence with the last line.
The missing part is the intended scope, not the ability to manage the account. Also note what this case does *not* prove:
a generic HTTP `403` alone wouldn't establish all four observations. Storage network restrictions can also produce a denial.
Identify the responding service and error details before concluding that permissions are wrong.

**Try it.** On paper, predict three operations after the intended grant is in place: the runtime reads `books/17.json`, the runtime replaces `books/17.json`,
and the runtime reads `payroll/17.json`. Now suppose a second assignment gives it Blob Data Reader on the whole account. Which prediction changes?

<details><summary>Reason it through</summary>

Assuming these are the only grants, and valid authentication and connectivity, only the first operation is initially allowed.
The broader assignment adds read access to `payroll`; it still does not add a write action.
Removing the broad assignment restores the intended separation without changing the app code, the token's audience, or the network path.
That is why an access review must check *effective* permissions rather than finding one correct-looking grant.

</details>

**Next:** [Follow a workload identity across two systems](./04-follow-a-workload-identity.md).
For more depth, see [Entra authorization for blob data](https://learn.microsoft.com/azure/storage/blobs/authorize-access-azure-active-directory)
and [Azure Essentials: managed identities](../../azure-essentials/04-entra-id-managed-identities-and-key-vault.md). [Book contents](./README.md).
