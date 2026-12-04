# 02: Building Resource Providers and Async LRO Contracts

Once ARM authenticates, authorizes, and policy-checks a management request (Module 01), it forwards that HTTP call over mutual TLS to your **Resource Provider (`RP`)**.
At first glance, implementing an RP sounds like writing an ordinary CRUD web API: handle `PUT`, `PATCH`, `GET`, and `DELETE` on JSON documents.
In reality, distributed provisioning is full of partial failures.
Provisioning a `Microsoft.Meridian` workspace requires allocating a dedicated Cosmos DB logical partition, minting encryption metadata, registering DNS routes, and warming regional stamp caches, a sequence that takes forty-five seconds and can fail halfway through if a downstream quota check rejects the call or if the caller's network connection drops and retries the exact same `PUT` three seconds later.
If your RP handles `PUT` non-idempotently, blocks the ARM HTTP socket for forty-five seconds, or forgets to emit a terminal `provisioningState`, deployments hang in Bicep and Terraform, retries leak duplicate billing resources, and ARM eventually times out your request with `504 Gateway Timeout`.
This module details the exact HTTP wire contracts, idempotency invariants, concurrency headers, and **Asynchronous Long-Running Operation (`LRO`)** state machines that every Principal service builder on Azure must get right.

> **Prerequisite:** [Module 01: Azure Fabric Hierarchy and ARM Architecture](./01-azure-fabric-hierarchy-and-arm-architecture.md).

---

## 1. Goal-state idempotency: `PUT` vs `PATCH`, `ETag` guards, and `provisioningState`

ARM is a **declarative, goal-state orchestration engine** (used by Bicep, ARM templates, Terraform `azapi`/`azurerm`, and Kubernetes `ASO` controllers).
When a customer deploys a Bicep template ten times in CI/CD, ARM sends `PUT` for every declared resource on every single run.
That operational reality imposes strict behavioral contracts on each HTTP verb:

| Verb & Status Codes | Normative ARM Resource Provider Contract | Common Implementation Bug to Avoid |
| --- | --- | --- |
| **`PUT` (`200 OK` or `201 Created`)** | **Create or Replace Goal State (Must be Idempotent)**. Repeating the identical `PUT` payload when the resource already matches goal state must succeed (`200 OK`) without duplicating backend resources or dropping traffic. | Generating a brand-new internal backend cluster UUID on every `PUT` instead of keying by canonical normalized ARM Resource ID! |
| **`PATCH` (`200 OK` or `202 Accepted`)** | **Partial Merge Update** (`tags`, `sku`, or mutable subset of `properties`). Must **not** wipe omitted properties, and must reject (`400 BadRequest`) attempts to mutate immutable creation-time properties (such as `location`). | Treating `PATCH` as full replacement and accidentally nulling out `properties.customerManagedKey` because the caller only patched `tags`! |
| **`DELETE` (`200 OK`, `202 Accepted`, or `204 No Content`)** | **Idempotent Teardown**. Deleting an existing resource returns `200` or `202` (if async); **deleting a resource that is already deleted or never existed must return `204 No Content` (NOT `404 Not Found`!)** so retried cleanups succeed cleanly. | Returning `404 Not Found` on a retried `DELETE`, breaking idempotent template/script retries after a dropped ACK. |
| **`GET` (`200 OK` or `404 Not Found`)** | Returns the current persisted ARM envelope (`id`, `name`, `type`, `location`, `etag`, `systemData`, `properties.provisioningState`). Never mutates state. | Returning `200 OK` before a `DELETE` finishes without showing `"provisioningState": "Deleting"`. |

Two concurrency guards protect RP state from lost updates when two administrators or automation pipelines modify the same workspace simultaneously[^arm-lro][^arm-rel]:
1. **Active Operation Exclusivity (`HTTP 409 Conflict`)**: While an asynchronous operation (`Creating`, `Updating`, `Deleting`) is actively in flight on `ws-finance`, if a second conflicting `PUT` or `PATCH` with a *different* goal state arrives, reject the conflicting mutation with **`409 Conflict`** (and a structured ARM error code) rather than racing two background sagas against the same infrastructure[^arm-rel].
2. **Optimistic Concurrency via `ETag` (`If-Match` / `If-None-Match`)**: Every resource version persisted in your RP database carries a monotonically updated `etag` string returned in both the `ETag` HTTP response header and the resource body.
   - When a client sends `PUT` or `PATCH` with **`If-Match: "0x8DC1..."`**, your RP atomically checks that the stored `etag` matches; if another writer updated the workspace in between, return **`412 Precondition Failed`** immediately (preventing lost updates!).
   - When a client wants "create only if this workspace does not already exist," sending **`If-None-Match: "*"`** instructs your RP to fail with `412 Precondition Failed` if the resource already exists.

### The Three Terminal `provisioningState` Values

ARM tracks whether a resource mutation has settled by inspecting `properties.provisioningState` in the resource JSON[^arm-lro].
Regardless of how many internal steps your provisioning workflow executes (`Accepted -> ValidatingQuota -> AllocatingStamp -> WarmingCache`), **ARM recognizes exactly three terminal values**[^arm-lro]:
- **`Succeeded`**: The resource has converged completely to the requested goal state and is ready for use.
- **`Failed`**: The last operation failed permanently (and any partial side effects have been safely rolled back or quarantined).
- **`Canceled`**: The in-flight operation was explicitly canceled before completion.

**Every other string value** (`Accepted`, `Provisioning`, `Updating`, `Deleting`) tells ARM and Bicep deployments that the operation is **still running**!
If your RP returns `HTTP 200 OK` on a `GET` with `"provisioningState": "Provisioning"` forever because a background queue worker died without transitioning the state to `Failed`, every Bicep deployment waiting on that resource will hang until ARM's multi-hour deployment timeout kills it.

---

## 2. Asynchronous Long-Running Operations (`LRO`): `Azure-AsyncOperation` vs `Location`

ARM imposes a strict synchronous request timeout (~`60 seconds`) on inbound HTTP calls from ARM to your RP.
Any `PUT`, `PATCH`, `DELETE`, or `POST` action that can take more than a couple of seconds under p99 load (including cross-service calls, database creation, or customer Key Vault validation) **must** execute asynchronously using the Azure LRO protocol[^arm-lro]:

```
Client / ARM                                         Microsoft.Meridian RP Control Plane
     |                                                                |
     |--- 1. PUT .../workspaces/ws-01?api-version=2026-10-01 -------->|
     |                                                                | [Validate synchronously, persist
     |                                                                |  provisioningState="Accepted" + Outbox]
     |<-- 2. HTTP 201 Created (or 202 Accepted for PATCH/DELETE/POST) |
     |       Azure-AsyncOperation: https://management.azure.com/      |
     |         subscriptions/{sub}/providers/Microsoft.Meridian/      |
     |         locations/westeurope/operationStatuses/{opId}?api-...  |
     |       Retry-After: 10                                          |
     |       Body: { ..., "properties": { "provisioningState": "Accepted" } }
     |                                                                |
     |    ... (Waits 10 seconds per Retry-After) ...                  | [Background Saga Worker provisions
     |                                                                |  stamp shard & sets Succeeded]
     |--- 3. GET {Azure-AsyncOperation URL} ------------------------->|
     |<-- 4. HTTP 200 OK                                              |
     |       Body: { "id": "...", "name": "{opId}",                   |
     |               "status": "Succeeded", "startTime": "..." }      |
     |                                                                |
     |--- 5. Final GET .../workspaces/ws-01?api-version=2026-10-01 -->| (For PUT/PATCH, fetches final resource!)
     |<-- 6. HTTP 200 OK                                              |
     |       Body: { ..., "properties": { "provisioningState": "Succeeded", "endpointUri": "..." } }
```

Look closely at the **two distinct polling headers** documented in the Azure LRO contract, because confusing their response shapes is a classic RP bug[^arm-lro]:

1. **`Azure-AsyncOperation` Header (Preferred Standard for Modern RPs / `Operation-Location` in Data-Plane REST)**:
   - When your initial `201 Created` or `202 Accepted` response includes the `Azure-AsyncOperation` header, compliant clients and ARM **always prefer `Azure-AsyncOperation` over `Location`**[^arm-lro].
   - Polling `GET` on the `Azure-AsyncOperation` URL **always returns `HTTP 200 OK`** (both while running and when finished!) with an **Operation Status JSON body** whose mandatory `"status"` field transitions from `"InProgress"` / `"Running"` to one of the three terminal values (`"Succeeded"`, `"Failed"`, or `"Canceled"`).
   - When `"status"` reaches `"Failed"` or `"Canceled"`, the JSON body **must** include the standard `"error": { "code": "...", "message": "..." }` object explaining why it failed[^arm-lro].
   - Once `PUT` or `PATCH` sees `"status": "Succeeded"` on `Azure-AsyncOperation`, ARM/SDK automatically performs one final `GET` on the **original resource URI** to return the completed resource representation.
2. **`Location` Header (Legacy / Completion-Redirect Poll)**:
   - Used by clients *only* when `Azure-AsyncOperation` is absent[^arm-lro].
   - Unlike `Azure-AsyncOperation`, polling `GET` on a `Location` URL signals progress via **HTTP status codes**: it returns **`HTTP 202 Accepted`** (with `Location` and `Retry-After` headers repeated) while still running, and returns **`HTTP 200 OK`** (with the final resource body) or **`HTTP 204 No Content`** (for `DELETE`) once complete[^arm-lro].

**Subtle RBAC Gotcha on Async Status URLs (`Why Resource-Only RBAC Fails Polling`)**:
Look at the `Azure-AsyncOperation` URL path in Step 2 above:
`/subscriptions/{sub}/providers/Microsoft.Meridian/locations/westeurope/operationStatuses/{opId}`.
Notice that **`/resourceGroups/{rg}/.../workspaces/ws-01` is NOT in that URL path**[^arm-lro]!
As Microsoft's ARM specification explicitly warns, if a caller is granted RBAC permission *only* on the leaf resource (`workspaces/ws-01`) and lacks read permission on `Microsoft.Meridian/locations/operationStatuses/read` at the subscription or resource-group scope, **the caller can start the async operation (`202 Accepted`) but will fail with `403 Forbidden` when polling its status**[^arm-lro]!
Always include `Microsoft.Meridian/locations/operationStatuses/read` inside every built-in Contributor/Operator role definition for your RP, and keep status URLs well under the `4 KB` client URL buffer guarantee[^arm-lro].

---

## 3. Structured ARM error contracts and subscription lifecycle hygiene

When an operation fails synchronously (`400`, `409`, `422`) or asynchronously (`status: "Failed"`), returning a plain string or a raw C# stack trace violates the ARM contract and breaks customer automation.
Every error must follow the canonical **ARM Error Response envelope** so CLI, Portal, Bicep, and `Azure.Core.RequestFailedException` parse it cleanly:

```json
{
  "error": {
    "code": "CustomerKeyVaultUnreachable",
    "message": "The workspace could not unwrap key 'https://kv-contoso.vault.azure.net/keys/cmk-1' because Soft Delete or Purge Protection is disabled on the vault.",
    "target": "properties.encryption.keyVaultProperties.keyUri",
    "details": [
      {
        "code": "PurgeProtectionRequired",
        "message": "Enable Purge Protection on Key Vault 'kv-contoso' and retry the workspace update."
      }
    ]
  }
}
```

Finally, a production RP must handle **Subscription Lifecycle Notifications** from ARM (`Registered`, `Unregistered`, `Warned`, `Suspended`, `Deleted`).
When an enterprise or trial Azure subscription transitions to `Suspended` (for example, due to past-due billing or security quarantine), your RP must disable Data Plane ingress without destroying customer data yet; only when ARM notifies your RP that the subscription has entered `Deleted` (after the retention grace period) do you permanently purge and crypto-shred all remaining tenant resources across your stamps!

Let us implement a deterministic, state-based **ARM Resource Provider State Machine** in C# demonstrating idempotent `PUT`, `If-Match` `ETag` optimistic concurrency, `409 Conflict` protection during in-flight async provisioning, `Azure-AsyncOperation` polling, and idempotent `204` `DELETE`:

```csharp
public sealed record ArmErrorBody(string Code, string Message, string? Target = null);

public sealed record WorkspaceResourceEnvelope(
    string Id,
    string Location,
    string Sku,
    string ETag,
    string ProvisioningState,
    Dictionary<string, string> Tags);

public sealed record AsyncOperationDocument(
    string OperationId,
    string Status,
    ArmErrorBody? Error = null);

public sealed record RpHttpResponse(
    int StatusCode,
    string? ETag = null,
    string? AzureAsyncOperationUrl = null,
    int? RetryAfterSeconds = null,
    WorkspaceResourceEnvelope? ResourceBody = null,
    AsyncOperationDocument? OperationBody = null,
    ArmErrorBody? Error = null);

public sealed class MeridianResourceProvider
{
    private readonly Dictionary<string, WorkspaceResourceEnvelope> _resources =
        new Dictionary<string, WorkspaceResourceEnvelope>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string ResourceId, string GoalSku, AsyncOperationDocument Doc)> _operations =
        new Dictionary<string, (string, string, AsyncOperationDocument)>(StringComparer.OrdinalIgnoreCase);
    private long _versionSequence;

    public RpHttpResponse PutWorkspace(
        string resourceId,
        string location,
        string sku,
        Dictionary<string, string> tags,
        string? ifMatchHeader = null)
    {
        if (_resources.TryGetValue(resourceId, out WorkspaceResourceEnvelope? existing))
        {
            if (ifMatchHeader is not null && !string.Equals(existing.ETag, ifMatchHeader, StringComparison.Ordinal))
            {
                return new RpHttpResponse(412, Error: new ArmErrorBody("PreconditionFailed", "ETag mismatch."));
            }

            if (!string.Equals(existing.Location, location, StringComparison.OrdinalIgnoreCase))
            {
                return new RpHttpResponse(
                    400,
                    Error: new ArmErrorBody("LocationImmutable", "Resource location cannot be changed.", "location"));
            }

            // Idempotent goal-state replay when already Succeeded with identical spec
            if (existing.ProvisioningState == "Succeeded" &&
                string.Equals(existing.Sku, sku, StringComparison.OrdinalIgnoreCase) &&
                TagsEqual(existing.Tags, tags))
            {
                return new RpHttpResponse(200, ETag: existing.ETag, ResourceBody: existing);
            }

            // Block concurrent conflicting mutations while another LRO is in flight
            if (!IsTerminalState(existing.ProvisioningState))
            {
                if (string.Equals(existing.Sku, sku, StringComparison.OrdinalIgnoreCase) &&
                    TagsEqual(existing.Tags, tags))
                {
                    // Identical retry of the in-flight PUT returns current Accepted state idempotently
                    return new RpHttpResponse(200, ETag: existing.ETag, ResourceBody: existing);
                }

                return new RpHttpResponse(
                    409,
                    Error: new ArmErrorBody("Conflict", "Another provisioning operation is currently in progress."));
            }
        }

        string nextETag = $"\"0x{++_versionSequence:X8}\"";
        string opId = $"op-{_versionSequence:D6}";
        WorkspaceResourceEnvelope accepted = new WorkspaceResourceEnvelope(
            resourceId,
            location,
            sku,
            nextETag,
            ProvisioningState: "Accepted",
            new Dictionary<string, string>(tags, StringComparer.Ordinal));

        _resources[resourceId] = accepted;
        _operations[opId] = (resourceId, sku, new AsyncOperationDocument(opId, Status: "InProgress"));

        string statusUrl = $"https://management.azure.com/providers/Microsoft.Meridian/locations/{location}/operationStatuses/{opId}";
        int httpCode = existing is null ? 201 : 200;
        return new RpHttpResponse(
            httpCode,
            ETag: nextETag,
            AzureAsyncOperationUrl: statusUrl,
            RetryAfterSeconds: 10,
            ResourceBody: accepted);
    }

    public void CompleteBackgroundProvisioning(string operationId, bool succeeded, ArmErrorBody? failure = null)
    {
        if (!_operations.TryGetValue(operationId, out (string ResourceId, string GoalSku, AsyncOperationDocument Doc) op))
        {
            return;
        }

        string terminalStatus = succeeded ? "Succeeded" : "Failed";
        _operations[operationId] = (op.ResourceId, op.GoalSku, new AsyncOperationDocument(operationId, terminalStatus, failure));

        if (_resources.TryGetValue(op.ResourceId, out WorkspaceResourceEnvelope? res))
        {
            string nextETag = $"\"0x{++_versionSequence:X8}\"";
            _resources[op.ResourceId] = res with { ProvisioningState = terminalStatus, ETag = nextETag };
        }
    }

    public RpHttpResponse GetOperationStatus(string operationId)
    {
        if (!_operations.TryGetValue(operationId, out (string ResourceId, string GoalSku, AsyncOperationDocument Doc) op))
        {
            return new RpHttpResponse(404, Error: new ArmErrorBody("OperationNotFound", "Operation ID not found."));
        }

        return new RpHttpResponse(200, OperationBody: op.Doc);
    }

    public RpHttpResponse DeleteWorkspace(string resourceId)
    {
        if (!_resources.Remove(resourceId))
        {
            return new RpHttpResponse(204); // Idempotent delete on already-absent resource
        }

        return new RpHttpResponse(200);
    }

    private static bool IsTerminalState(string state)
    {
        return state is "Succeeded" or "Failed" or "Canceled";
    }

    private static bool TagsEqual(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, string> kvp in a)
        {
            if (!b.TryGetValue(kvp.Key, out string? val) || !string.Equals(kvp.Value, val, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
```

---

## 4. RP and LRO contracts in `Microsoft.Meridian`

In **`Microsoft.Meridian`**, creating a workspace (`PUT .../workspaces/ws-01`) validates the request payload and any preflight quota rules in `< 80 ms`, writes the `"Accepted"` resource row and a `ProvisionWorkspaceCommand` into a **Transactional Outbox** inside the regional Control Plane database, and returns `HTTP 201 Created` immediately with `Azure-AsyncOperation` and `Retry-After: 10`.
A background saga worker picks up the outbox command, allocates the workspace's Hierarchical Partition Key entry and stamp routing metadata idempotently, and flips both the `operationStatuses/{opId}` record and `properties.provisioningState` to `"Succeeded"` (or `"Failed"` with an actionable `CustomerKeyVaultUnreachable` error code if the customer misconfigured their Key Vault).
If a customer runs `az deployment group create` five times in a row, Meridian detects that the persisted goal state already matches and returns `200 OK` immediately without starting a superfluous provisioning saga.

---

## Before you move on

An Azure Resource Provider is a declarative goal-state state machine, not an imperative RPC server.
`PUT` must be idempotent across retries and re-deployments, `PATCH` merges partial fields without wiping omitted properties or allowing immutable `location` edits, `If-Match` `ETag` checks return `412 Precondition Failed` to prevent lost updates, conflicting concurrent mutations while an operation is non-terminal return `409 Conflict`, and `DELETE` on a non-existent resource returns `204 No Content`.
For operations exceeding a couple of seconds, return `201` or `202` with `Azure-AsyncOperation` and `Retry-After`, expose an `operationStatuses` endpoint whose JSON `"status"` converges deterministically to `"Succeeded"`, `"Failed"`, or `"Canceled"`, and ensure built-in RBAC roles permit reading `locations/operationStatuses`.

Test your command of the LRO wire contract on a changed scenario before moving on: suppose a junior engineer on your team implements asynchronous `DELETE` on `Microsoft.Meridian/workspaces/{name}` by returning `HTTP 202 Accepted` with **both** an `Azure-AsyncOperation` header *and* a `Location` header, but implements the `Azure-AsyncOperation` `GET` handler to return `HTTP 202 Accepted` with an **empty body** while deletion is running and `HTTP 204 No Content` with an empty body when deletion finishes!
Why will standard Azure SDKs (`ArmClient` in `.NET`, Python, Go, and Terraform) fail to parse or track that operation?
If you cannot immediately spot that `202 -> 204` with empty bodies is the **`Location` header protocol**, whereas **`Azure-AsyncOperation` takes precedence whenever present and MUST return `HTTP 200 OK` with a JSON `{"status": "InProgress" | "Succeeded" | "Failed" | "Canceled"}` payload**, revisit **Section 2** before starting [Module 03: Entra ID, Managed Identities, and Zero-Secret Auth](./03-entra-id-managed-identities-and-zero-secret-auth.md).

---

### Sources

[^arm-lro]: **Tier 1: Microsoft Learn, *Track Asynchronous Azure Operations***: Normative wire specification for `201`/`202` async responses, `Azure-AsyncOperation` vs `Location` precedence and response payloads, `Retry-After`, `4 KB` URL buffer requirement, Resource Group / `locations/operations` RBAC requirement, and the three terminal `provisioningState` values (`Succeeded`, `Failed`, `Canceled`) ([https://learn.microsoft.com/azure/azure-resource-manager/management/async-operations](https://learn.microsoft.com/azure/azure-resource-manager/management/async-operations)).
[^arm-rel]: **Tier 1: Microsoft Learn, *Reliability in Azure Resource Manager***: Handling interrupted asynchronous operations, idempotent retries, and `HTTP 409 Conflict` on concurrent updates to the same resource ([https://learn.microsoft.com/azure/reliability/reliability-resource-manager](https://learn.microsoft.com/azure/reliability/reliability-resource-manager)).
