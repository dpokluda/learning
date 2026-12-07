# Identity foundations, chapter 1: a request has a caller

Alice can sign in to the Bookshelf application and read the description of book 42. Ben can also sign in, but this particular title isn't available to him.
Both requests arrive at the same .NET process. From there the app uses one storage account.
Where should the decision about Ben happen? To answer, draw the two requests separately instead of writing "authenticated" across the whole diagram.

```text
First request:    Alice or Ben  --->  Bookshelf API     "May I see book 42?"
Second request:   Bookshelf    --->  Azure Blob Storage "May I read books/42.json?"
```

In this design Bookshelf reads files **as itself**. Storage sees the same caller regardless of which reader caused the lookup.
It cannot enforce a library rule that distinguishes Alice from Ben if it never sees that distinction.
Bookshelf has to check the reader's entitlement before disclosing the description. Conversely, telling Bookshelf that Alice is a librarian
doesn't automatically give Alice direct access to every file in the account.

## What does signing in establish?

An **identity** is how a system represents a person or program. A display name is convenient for people but is not proof: anyone could send the string `Alice`.
**Authentication** establishes which identity made a request using evidence the receiving system trusts.
**Authorization** decides whether that identity can take this action on this object. Knowing for certain that the caller is Ben can be exactly the reason to refuse the request.

In Azure, **Microsoft Entra ID** is an identity provider. Its directory, called a **tenant**, records identities for one organization.
When Alice signs in, an application can rely on Entra to verify her sign-in rather than collecting and checking Alice's password itself.
Trusting Entra to establish *who* Alice is doesn't make Entra the owner of the library's rules for unpublished books.
Those might be rows in Bookshelf's database, maintained by the library.

A service needs an identity too. The security term **principal** means an identity that can be granted permissions.
Alice can be a principal, but the running Bookshelf service can be a different principal without being a person with a mailbox and password.
This matters the day Alice changes jobs: revoking her access should remove her ability to use Bookshelf, not prevent every reader from getting book descriptions.

## Find the identity in the directory

Two portal views answer different questions. **App registrations** shows an *application object*: the definition of an application in its home tenant, including its application (client) ID.
**Enterprise applications** shows *service principals*: local representations of applications in this tenant. It is the local principal that gets assignments.
For a multitenant application, the customer tenant can have its own service principal for the same application ID. Its object ID and grants are local to that tenant.
An identically named application in another directory is not evidence that the production caller has access.

A **managed identity** is also represented by a service principal. You typically manage its lifecycle through the Azure resource rather than maintaining an app registration and a secret yourself.
Look at the questions each identifier answers: the **tenant ID** identifies the directory; the **client ID** can select which identity a workload requests;
the **principal ID** (the local service principal's object ID) identifies the assignee in an Azure role assignment.
This is why comparing display names in the portal can give two engineers opposite answers to "does Bookshelf have the role?"

## Decide whose privileges you're using

There are designs in which a service asks another service to act **on behalf of the user**. That is a deliberate delegation design with a downstream credential.
It is not what happens merely because an HTTP handler received a signed-in request.
Here we want readers to use our application, not to browse the storage container themselves, so we keep a separate app identity and enforce reader rules in Bookshelf.
The tradeoff is that a bug in that check matters: storage cannot fill in an application rule it doesn't know.

**Try it.** Ben is mistakenly allowed to see a restricted book through Bookshelf. An operator proposes removing Ben's storage role.
What would you need to know to predict whether that would work?

<details><summary>Reason it through</summary>

Identify the caller on the storage request. In this design it was Bookshelf, so removing Ben's storage role would not change the read by the application.
Check the rule that allowed Ben's request to leave Bookshelf with the book details. If Ben had instead used a storage client directly as himself,
his own storage permissions would matter. The user-visible outcome is similar, but the two designs put the decision in different places.

</details>

**Next:** [Follow a token](./02-follow-a-token.md). [Book contents](./README.md).
