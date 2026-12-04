namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter02
{
    [TestMethod]
    public void Put_is_goal_state_idempotent_blocks_conflicting_in_flight_mutations_and_tracks_async_status()
    {
        MeridianResourceProvider rp = new MeridianResourceProvider();
        string wsId = "/subscriptions/s1/resourceGroups/rg1/providers/Microsoft.Meridian/workspaces/ws-eu";
        Dictionary<string, string> tags = new Dictionary<string, string> { ["env"] = "prod" };

        RpHttpResponse createResp = rp.PutWorkspace(wsId, "westeurope", "Enterprise", tags);
        Assert.AreEqual(201, createResp.StatusCode);
        Assert.IsNotNull(createResp.AzureAsyncOperationUrl);
        Assert.AreEqual("Accepted", createResp.ResourceBody?.ProvisioningState);

        // Identical PUT retry while provisioning is still in flight succeeds idempotently (200)
        RpHttpResponse identicalRetry = rp.PutWorkspace(wsId, "westeurope", "Enterprise", tags);
        Assert.AreEqual(200, identicalRetry.StatusCode);

        // Conflicting SKU change while provisioning is still in flight returns 409 Conflict
        RpHttpResponse conflictingPut = rp.PutWorkspace(wsId, "westeurope", "Standard", tags);
        Assert.AreEqual(409, conflictingPut.StatusCode);

        // Poll Azure-AsyncOperation before and after completion
        string opId = createResp.AzureAsyncOperationUrl.Split('/')[^1];
        Assert.AreEqual("InProgress", rp.GetOperationStatus(opId).OperationBody?.Status);

        rp.CompleteBackgroundProvisioning(opId, succeeded: true);
        Assert.AreEqual("Succeeded", rp.GetOperationStatus(opId).OperationBody?.Status);

        // Re-running the exact same Bicep PUT after convergence returns 200 OK with Succeeded immediately
        RpHttpResponse steadyStatePut = rp.PutWorkspace(wsId, "westeurope", "Enterprise", tags);
        Assert.AreEqual(200, steadyStatePut.StatusCode);
        Assert.AreEqual("Succeeded", steadyStatePut.ResourceBody?.ProvisioningState);
    }

    [TestMethod]
    public void Etag_optimistic_concurrency_and_idempotent_delete_honor_arm_rpc_contract()
    {
        MeridianResourceProvider rp = new MeridianResourceProvider();
        string wsId = "/subscriptions/s1/resourceGroups/rg1/providers/Microsoft.Meridian/workspaces/ws-02";
        Dictionary<string, string> tags = new Dictionary<string, string>();

        RpHttpResponse created = rp.PutWorkspace(wsId, "eastus2", "Standard", tags);
        string opId = created.AzureAsyncOperationUrl!.Split('/')[^1];
        rp.CompleteBackgroundProvisioning(opId, succeeded: true);

        // Stale ETag on If-Match must be rejected with 412 Precondition Failed
        RpHttpResponse staleUpdate = rp.PutWorkspace(wsId, "eastus2", "Enterprise", tags, ifMatchHeader: "\"0xDEADBEEF\"");
        Assert.AreEqual(412, staleUpdate.StatusCode);

        // Mutating immutable location returns 400 BadRequest
        RpHttpResponse badLocation = rp.PutWorkspace(wsId, "westus2", "Standard", tags);
        Assert.AreEqual(400, badLocation.StatusCode);

        // First DELETE returns 200; second DELETE on already-removed resource returns 204 No Content (never 404!)
        Assert.AreEqual(200, rp.DeleteWorkspace(wsId).StatusCode);
        Assert.AreEqual(204, rp.DeleteWorkspace(wsId).StatusCode);
    }
}

file sealed record ArmErrorBody(string Code, string Message, string? Target = null);

file sealed record WorkspaceResourceEnvelope(
    string Id,
    string Location,
    string Sku,
    string ETag,
    string ProvisioningState,
    Dictionary<string, string> Tags);

file sealed record AsyncOperationDocument(
    string OperationId,
    string Status,
    ArmErrorBody? Error = null);

file sealed record RpHttpResponse(
    int StatusCode,
    string? ETag = null,
    string? AzureAsyncOperationUrl = null,
    int? RetryAfterSeconds = null,
    WorkspaceResourceEnvelope? ResourceBody = null,
    AsyncOperationDocument? OperationBody = null,
    ArmErrorBody? Error = null);

file sealed class MeridianResourceProvider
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

            if (existing.ProvisioningState == "Succeeded" &&
                string.Equals(existing.Sku, sku, StringComparison.OrdinalIgnoreCase) &&
                TagsEqual(existing.Tags, tags))
            {
                return new RpHttpResponse(200, ETag: existing.ETag, ResourceBody: existing);
            }

            if (!IsTerminalState(existing.ProvisioningState))
            {
                if (string.Equals(existing.Sku, sku, StringComparison.OrdinalIgnoreCase) &&
                    TagsEqual(existing.Tags, tags))
                {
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
            return new RpHttpResponse(204);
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
