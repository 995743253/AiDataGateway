using System.Text.Json;
using AiDataGateway.Application.Abstractions;
using AiDataGateway.Domain.Approvals;
using AiDataGateway.Domain.Platform;

namespace AiDataGateway.Application.Platform;

/// <summary>
/// The AI-facing surface for platform connections: discover operations, execute reads, submit writes for approval.
/// Every call is re-checked against the catalog classification and the connection's write switch.
/// </summary>
public sealed class PlatformAccessService(
    IPlatformConnectionRepository connections,
    IPlatformApiOperationRepository operations,
    IPlatformChangeRequestRepository changes,
    PlatformApiClient client,
    IMaintenanceSettingsRepository settings,
    IAuditWriter auditWriter)
{
    public async Task<IReadOnlyList<PlatformConnectionView>> ListConnectionsAsync(CancellationToken cancellationToken = default)
    {
        var items = await connections.ListAsync(cancellationToken);
        var views = new List<PlatformConnectionView>();
        foreach (var connection in items.Where(item => item.Enabled))
        {
            views.Add(await PlatformViews.ToViewAsync(connection, operations, cancellationToken));
        }

        return views;
    }

    public async Task<IReadOnlyList<PlatformApiSummary>> SearchApisAsync(
        Guid connectionId,
        string? keyword,
        PlatformApiKind? kind,
        CancellationToken cancellationToken = default)
    {
        var items = await operations.ListAsync(connectionId, cancellationToken);
        IEnumerable<PlatformApiOperation> filtered = items;
        if (kind is not null)
        {
            filtered = filtered.Where(item => item.Kind == kind.Value);
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var search = keyword.Trim();
            filtered = filtered.Where(item =>
                item.OperationId.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                item.Path.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                item.Summary.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                item.Tag.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        return filtered
            .OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Method, StringComparer.Ordinal)
            .Select(PlatformViews.ToSummary)
            .ToArray();
    }

    public async Task<PlatformApiDetail> DescribeApiAsync(Guid connectionId, string operationId, CancellationToken cancellationToken = default)
    {
        var (connection, operation) = await ResolveAsync(connectionId, operationId, cancellationToken);
        using var body = JsonDocument.Parse(operation.RequestBodyJson);
        using var responses = JsonDocument.Parse(operation.ResponsesJson);
        using var schemas = JsonDocument.Parse(string.IsNullOrWhiteSpace(connection.SchemasJson) ? "{}" : connection.SchemasJson);
        var catalog = schemas.RootElement;

        var requestBody = body.RootElement;
        if (requestBody.ValueKind == JsonValueKind.Object && requestBody.TryGetProperty("schema", out var bodySchema))
        {
            requestBody = new JsonObjectBuilder(requestBody).With("schema", PlatformRequestBuilder.ExpandSchemas(bodySchema, catalog)).Build();
        }

        var expandedResponses = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var response in responses.RootElement.EnumerateObject())
        {
            var value = response.Value;
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("schema", out var responseSchema))
            {
                value = new JsonObjectBuilder(value).With("schema", PlatformRequestBuilder.ExpandSchemas(responseSchema, catalog)).Build();
            }

            expandedResponses[response.Name] = value.Clone();
        }

        using var parameters = JsonDocument.Parse(operation.ParametersJson);
        return new PlatformApiDetail(
            PlatformViews.ToSummary(operation),
            operation.RequiresAuth,
            parameters.RootElement.Clone(),
            requestBody.Clone(),
            JsonSerializer.SerializeToElement(expandedResponses));
    }

    /// <summary>
    /// Calls a read operation and shapes the answer for the client: the full envelope when it fits, otherwise the
    /// selected slice, otherwise an outline telling the client what to select next.
    /// </summary>
    public async Task<PlatformReadView> CallReadAsync(
        Guid connectionId,
        string operationId,
        JsonElement? pathParams,
        JsonElement? query,
        JsonElement? body,
        string? select,
        int? from,
        int? count,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var (connection, operation) = await ResolveAsync(connectionId, operationId, cancellationToken);
        if (operation.Kind != PlatformApiKind.Read)
        {
            throw new InvalidOperationException(operation.Kind == PlatformApiKind.Write
                ? $"'{operation.OperationId}' is a write operation. Submit it with submit_platform_change for human approval."
                : $"'{operation.OperationId}' is not available through the gateway.");
        }

        var request = PlatformRequestBuilder.Build(operation, connection, pathParams, query, body);
        var result = await SendAsync(connection, operation, request, cancellationToken);
        var view = PlatformResponseProjector.Project(result, select, from, count);
        await auditWriter.WriteAsync(actor, "platform.read", result.Success ? "success" : "failure", null,
            JsonSerializer.Serialize(new
            {
                connectionId,
                operation.OperationId,
                operation.Method,
                path = request.Path,
                select,
                from,
                count,
                result.HttpStatusCode,
                result.PlatformCode,
                result.Characters,
                view.Oversized
            }),
            cancellationToken);
        return view;
    }

    public async Task<PlatformChangeSubmissionResult> SubmitChangeAsync(
        Guid connectionId,
        string operationId,
        JsonElement? pathParams,
        JsonElement? query,
        JsonElement? body,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var (connection, operation) = await ResolveAsync(connectionId, operationId, cancellationToken);
        if (operation.Kind != PlatformApiKind.Write)
        {
            throw new InvalidOperationException(operation.Kind == PlatformApiKind.Read
                ? $"'{operation.OperationId}' is a read operation. Call it with call_platform_read instead."
                : $"'{operation.OperationId}' is not available through the gateway.");
        }

        if (!connection.AllowWriteSubmissions)
        {
            await auditWriter.WriteAsync(actor, "platform.change.blocked", "failure", null,
                JsonSerializer.Serialize(new { connectionId, operation.OperationId }), cancellationToken);
            throw new InvalidOperationException(
                $"Platform connection '{connection.Key}' does not accept write submissions. An administrator must switch on '允许提交写操作' for it first.");
        }

        var request = PlatformRequestBuilder.Build(operation, connection, pathParams, query, body);
        var systemSettings = await settings.GetAsync(cancellationToken);
        var change = new PlatformChangeRequest(
            connection.Id,
            operation.OperationId,
            operation.Method,
            request.Path,
            request.Query,
            request.JsonBody,
            PlatformApiOperationClassifier.IsDestructive(operation.Method, operation.OperationId),
            actor,
            systemSettings.ApprovalExpirationMinutes);
        await changes.AddAsync(change, cancellationToken);
        await changes.SaveChangesAsync(cancellationToken);
        await auditWriter.WriteAsync(actor, "platform.change.submit", "pending", null,
            JsonSerializer.Serialize(new { changeId = change.Id, connectionId, operation.OperationId, operation.Method, path = request.Path, change.ExpiresAtUtc }),
            cancellationToken);

        return new PlatformChangeSubmissionResult(change.Id, change.Status.ToString(), change.Method, request.RelativeUrl, change.ExpiresAtUtc);
    }

    public async Task<PlatformChangeView> GetChangeStatusAsync(Guid changeId, CancellationToken cancellationToken = default)
    {
        var change = await changes.FindAsync(changeId, cancellationToken) ?? throw new KeyNotFoundException("Platform change request was not found.");
        var connection = await connections.FindAsync(change.ConnectionId, cancellationToken);
        return PlatformViews.ToView(change, connection?.Name);
    }

    /// <summary>Executes an approved ticket exactly as it was submitted. Only the review service calls this.</summary>
    internal async Task<PlatformCallResult> ExecuteChangeAsync(
        PlatformConnection connection,
        PlatformApiOperation operation,
        PlatformChangeRequest change,
        CancellationToken cancellationToken)
    {
        var request = new PlatformRequestBuilder.Request(
            change.Path,
            change.Query,
            change.Body,
            PlatformRequestBuilder.DeclaredContentType(operation.RequestBodyJson));
        return await SendAsync(connection, operation, request, cancellationToken);
    }

    private async Task<PlatformCallResult> SendAsync(
        PlatformConnection connection,
        PlatformApiOperation operation,
        PlatformRequestBuilder.Request request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await client.SendAsync(
                connection, operation.Method, request.RelativeUrl, request.JsonBody, request.BodyContentType, operation.RequestBodyJson, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            throw new InvalidOperationException($"Platform request failed: {exception.Message}", exception);
        }
    }

    private async Task<(PlatformConnection Connection, PlatformApiOperation Operation)> ResolveAsync(
        Guid connectionId,
        string operationId,
        CancellationToken cancellationToken)
    {
        var connection = await connections.FindAsync(connectionId, cancellationToken)
            ?? throw new KeyNotFoundException("Platform connection was not found.");
        if (!connection.Enabled)
        {
            throw new KeyNotFoundException("Platform connection was not found.");
        }

        var operation = await operations.FindAsync(connectionId, operationId, cancellationToken)
            ?? throw new KeyNotFoundException($"Operation '{operationId}' is not in the catalog of '{connection.Key}'. Import the API catalog first.");
        return (connection, operation);
    }
}

/// <summary>Small helper to replace one property of a JSON object without mutating the source element.</summary>
internal sealed class JsonObjectBuilder(JsonElement source)
{
    private readonly Dictionary<string, JsonElement> _properties = source.ValueKind == JsonValueKind.Object
        ? source.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal)
        : [];

    public JsonObjectBuilder With(string name, JsonElement value)
    {
        _properties[name] = value.Clone();
        return this;
    }

    public JsonElement Build() => JsonSerializer.SerializeToElement(_properties);
}

internal static class PlatformViews
{
    public static PlatformApiSummary ToSummary(PlatformApiOperation operation) => new(
        operation.OperationId,
        operation.Method,
        operation.Path,
        operation.Summary,
        operation.Tag,
        operation.Kind.ToString(),
        PlatformApiOperationClassifier.IsDestructive(operation.Method, operation.OperationId));

    public static PlatformConnectionView ToView(PlatformConnection connection, PlatformConnectionCounts? counts = null) => new(
        connection.Id,
        connection.Key,
        connection.Name,
        connection.BaseUrl,
        connection.AuthMode.ToString(),
        connection.Account,
        connection.AppId,
        connection.Language,
        connection.SwaggerUrl,
        connection.AllowWriteSubmissions,
        connection.Enabled,
        !string.IsNullOrWhiteSpace(connection.ProtectedSecret),
        !string.IsNullOrWhiteSpace(connection.ProtectedAccessToken),
        connection.TokenExpiresAtUtc,
        connection.ImportedAtUtc,
        counts,
        connection.UpdatedAtUtc,
        connection.UploadDirectories);

    public static async Task<PlatformConnectionView> ToViewAsync(PlatformConnection connection, IPlatformApiOperationRepository operations, CancellationToken cancellationToken)
    {
        var items = await operations.ListAsync(connection.Id, cancellationToken);
        return ToView(connection, new PlatformConnectionCounts(
            items.Count,
            items.Count(item => item.Kind == PlatformApiKind.Read),
            items.Count(item => item.Kind == PlatformApiKind.Write),
            items.Count(item => item.Kind == PlatformApiKind.Blocked)));
    }

    /// <summary>A pending ticket whose expiry has passed reads as expired without touching the stored row.</summary>
    public static ChangeStatus EffectiveStatus(PlatformChangeRequest change) =>
        change.Status == ChangeStatus.Pending && change.ExpiresAtUtc <= DateTimeOffset.UtcNow ? ChangeStatus.Expired : change.Status;

    public static PlatformChangeView ToView(PlatformChangeRequest change, string? connectionName) => new(
        change.Id,
        change.ConnectionId,
        connectionName,
        change.OperationId,
        change.Method,
        change.Path,
        change.Query,
        change.Body,
        change.Destructive,
        change.RequestedBy,
        change.ReviewedBy,
        change.ReviewComment,
        EffectiveStatus(change).ToString(),
        change.CreatedAtUtc,
        change.ExpiresAtUtc,
        change.ReviewedAtUtc,
        change.ExecutedAtUtc,
        change.ResponseStatusCode,
        change.ResponseBody,
        change.ExecutionError);
}
