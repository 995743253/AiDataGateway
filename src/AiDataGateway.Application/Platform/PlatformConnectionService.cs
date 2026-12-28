using System.Text.Json;
using AiDataGateway.Application.Abstractions;
using AiDataGateway.Domain.Platform;

namespace AiDataGateway.Application.Platform;

/// <summary>Administrator management of platform connections: credentials, write switch, connectivity test, catalog import.</summary>
public sealed class PlatformConnectionService(
    IPlatformConnectionRepository connections,
    IPlatformApiOperationRepository operations,
    ICredentialProtector protector,
    IHttpClientFactory httpClientFactory,
    PlatformAuthTokenProvider tokens,
    PlatformApiClient client,
    IAuditWriter auditWriter)
{
    /// <summary>Swagger UI bundle shipped with the devp-2-1 platform; administrators can point at any other document.</summary>
    public const string DefaultSwaggerPath = "/devp-2-1/swagger/open-api/swagger.json";
    private const string ProbePath = "/meta/Enumeration";

    public async Task<IReadOnlyList<PlatformConnectionView>> ListAsync(CancellationToken cancellationToken = default)
    {
        var items = await connections.ListAsync(cancellationToken);
        var views = new List<PlatformConnectionView>();
        foreach (var connection in items)
        {
            views.Add(await PlatformViews.ToViewAsync(connection, operations, cancellationToken));
        }

        return views;
    }

    public async Task<PlatformConnectionView> CreateAsync(PlatformConnectionUpsertRequest request, string actor, CancellationToken cancellationToken = default)
    {
        if (await connections.FindByKeyAsync(request.Key.Trim().ToLowerInvariant(), cancellationToken) is not null)
        {
            throw new InvalidOperationException($"Platform connection key '{request.Key}' already exists.");
        }

        var authMode = ParseAuthMode(request.AuthMode);
        Validate(request, authMode, requiresSecret: true);
        var entity = new PlatformConnection(request.Key, request.Name, request.BaseUrl, authMode, request.Language);
        Apply(entity, request, authMode);
        await connections.AddAsync(entity, cancellationToken);
        await connections.SaveChangesAsync(cancellationToken);
        if (entity.AllowWriteSubmissions)
        {
            await auditWriter.WriteAsync(actor, "platformconnection.write-enable", "success", null, entity.Key, cancellationToken);
        }

        await auditWriter.WriteAsync(actor, "platformconnection.create", "success", null, entity.Key, cancellationToken);
        return await PlatformViews.ToViewAsync(entity, operations, cancellationToken);
    }

    public async Task<PlatformConnectionView> UpdateAsync(Guid id, PlatformConnectionUpsertRequest request, string actor, CancellationToken cancellationToken = default)
    {
        var entity = await connections.FindAsync(id, cancellationToken) ?? throw new KeyNotFoundException("Platform connection was not found.");
        var sameKey = await connections.FindByKeyAsync(request.Key.Trim().ToLowerInvariant(), cancellationToken);
        if (sameKey is not null && sameKey.Id != id)
        {
            throw new InvalidOperationException($"Platform connection key '{request.Key}' already exists.");
        }

        var authMode = ParseAuthMode(request.AuthMode);
        Validate(request, authMode, requiresSecret: string.IsNullOrWhiteSpace(entity.ProtectedSecret));
        var credentialsChanged = entity.AuthMode != authMode ||
                                 !string.Equals(entity.Account, (request.Account ?? string.Empty).Trim(), StringComparison.Ordinal) ||
                                 !string.Equals(entity.AppId, (request.AppId ?? string.Empty).Trim(), StringComparison.Ordinal) ||
                                 !string.Equals(entity.BaseUrl, request.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) ||
                                 !string.IsNullOrWhiteSpace(request.Secret);
        var writeWasAllowed = entity.AllowWriteSubmissions;
        Apply(entity, request, authMode);
        if (credentialsChanged)
        {
            // A cached token belongs to the old credentials.
            entity.SetToken(string.Empty, null);
        }

        await connections.SaveChangesAsync(cancellationToken);
        if (!writeWasAllowed && entity.AllowWriteSubmissions)
        {
            await auditWriter.WriteAsync(actor, "platformconnection.write-enable", "success", null, entity.Key, cancellationToken);
        }
        else if (writeWasAllowed && !entity.AllowWriteSubmissions)
        {
            await auditWriter.WriteAsync(actor, "platformconnection.write-disable", "success", null, entity.Key, cancellationToken);
        }

        await auditWriter.WriteAsync(actor, "platformconnection.update", "success", null,
            $"{entity.Key}: authMode={entity.AuthMode}, allowWrite={entity.AllowWriteSubmissions}, enabled={entity.Enabled}", cancellationToken);
        return await PlatformViews.ToViewAsync(entity, operations, cancellationToken);
    }

    public async Task DeleteAsync(Guid id, string actor, CancellationToken cancellationToken = default)
    {
        var entity = await connections.FindAsync(id, cancellationToken) ?? throw new KeyNotFoundException("Platform connection was not found.");
        await operations.ReplaceAsync(entity.Id, [], cancellationToken);
        await connections.DeleteAsync(entity, cancellationToken);
        await connections.SaveChangesAsync(cancellationToken);
        await auditWriter.WriteAsync(actor, "platformconnection.delete", "success", null, entity.Key, cancellationToken);
    }

    /// <summary>Forces a fresh token (a real credential check) and then calls one cheap read operation.</summary>
    public async Task<PlatformConnectionTestResult> TestAsync(Guid id, string actor, CancellationToken cancellationToken = default)
    {
        var entity = await connections.FindAsync(id, cancellationToken) ?? throw new KeyNotFoundException("Platform connection was not found.");
        PlatformConnectionTestResult result;
        try
        {
            _ = await tokens.GetAccessTokenAsync(entity, forceRefresh: true, cancellationToken);
            var probe = await client.SendAsync(entity, "GET", ProbePath, null, null, null, cancellationToken);
            result = probe.Success
                ? new PlatformConnectionTestResult(true, "连接成功：凭据有效，只读接口可访问。", probe.HttpStatusCode, probe.DurationMs)
                : new PlatformConnectionTestResult(false,
                    $"凭据已获取，但只读探测失败（HTTP {probe.HttpStatusCode}）{(probe.ErrorMessage is null ? "." : "：" + probe.ErrorMessage)}",
                    probe.HttpStatusCode, probe.DurationMs);
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or ArgumentException or TaskCanceledException)
        {
            result = new PlatformConnectionTestResult(false, exception.Message, null, 0);
        }

        await auditWriter.WriteAsync(actor, "platformconnection.test", result.Success ? "success" : "failure", null,
            JsonSerializer.Serialize(new { entity.Key, result.Message, result.HttpStatusCode }), cancellationToken);
        return result;
    }

    /// <summary>Downloads the OpenAPI document, classifies every operation and replaces the connection's catalog.</summary>
    public async Task<PlatformImportResult> ImportAsync(Guid id, string actor, CancellationToken cancellationToken = default)
    {
        var entity = await connections.FindAsync(id, cancellationToken) ?? throw new KeyNotFoundException("Platform connection was not found.");
        var document = await FetchDocumentAsync(entity, cancellationToken);
        var import = PlatformSwaggerImporter.Parse(document, entity.Id);
        await operations.ReplaceAsync(entity.Id, import.Operations, cancellationToken);
        entity.SetImportedSchemas(import.SchemasJson);
        await connections.SaveChangesAsync(cancellationToken);

        var counts = new PlatformImportResult(
            import.Operations.Count,
            import.Operations.Count(item => item.Kind == PlatformApiKind.Read),
            import.Operations.Count(item => item.Kind == PlatformApiKind.Write),
            import.Operations.Count(item => item.Kind == PlatformApiKind.Blocked));
        await auditWriter.WriteAsync(actor, "platformconnection.import", "success", null,
            JsonSerializer.Serialize(new { entity.Key, counts.Total, counts.Read, counts.Write, counts.Blocked }), cancellationToken);
        return counts;
    }

    private async Task<string> FetchDocumentAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient(PlatformApiClient.HttpClientName);
        var address = connection.SwaggerUrl ?? connection.BaseUrl + DefaultSwaggerPath;
        using var response = await client.GetAsync(address, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Could not download the Swagger document: HTTP {(int)response.StatusCode} ({address}).");
        }

        var text = (await response.Content.ReadAsStringAsync(cancellationToken)).TrimStart();
        if (text.StartsWith('{')) return text;

        // A Swagger UI page: try the documents it advertises and keep the largest one (the side documents are often empty).
        var candidates = PlatformSwaggerImporter.DiscoverSpecUrls(text, new Uri(address));
        if (candidates.Count == 0)
        {
            throw new InvalidOperationException("The address is neither an OpenAPI document nor a Swagger UI page.");
        }

        string? best = null;
        var bestPathCount = -1;
        foreach (var candidate in candidates.Take(5))
        {
            using var candidateResponse = await client.GetAsync(candidate, cancellationToken);
            if (!candidateResponse.IsSuccessStatusCode) continue;
            var candidateText = (await candidateResponse.Content.ReadAsStringAsync(cancellationToken)).TrimStart();
            if (!candidateText.StartsWith('{')) continue;
            var pathCount = CountPaths(candidateText);
            if (pathCount > bestPathCount)
            {
                best = candidateText;
                bestPathCount = pathCount;
            }
        }

        return best ?? throw new InvalidOperationException("None of the Swagger documents advertised by the page could be downloaded.");
    }

    private static int CountPaths(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("paths", out var paths) && paths.ValueKind == JsonValueKind.Object
                ? paths.EnumerateObject().Count()
                : -1;
        }
        catch (JsonException)
        {
            return -1;
        }
    }

    private static PlatformAuthMode ParseAuthMode(string value) =>
        Enum.TryParse<PlatformAuthMode>(value, true, out var mode) && Enum.IsDefined(mode)
            ? mode
            : throw new ArgumentException("AuthMode must be Bearer, Password or SsoApp.", nameof(value));

    private static void Validate(PlatformConnectionUpsertRequest request, PlatformAuthMode authMode, bool requiresSecret)
    {
        if (requiresSecret && string.IsNullOrWhiteSpace(request.Secret))
        {
            throw new ArgumentException("Secret is required for this authentication mode.", nameof(request));
        }

        if (PlatformConnection.NormalizeLanguage(request.Language).Length > 20)
        {
            throw new ArgumentException("Language must be a short locale code such as zh_CN.", nameof(request));
        }

        switch (authMode)
        {
            case PlatformAuthMode.Password when string.IsNullOrWhiteSpace(request.Account):
                throw new ArgumentException("Account is required for password authentication.", nameof(request));
            case PlatformAuthMode.SsoApp when string.IsNullOrWhiteSpace(request.Account) || string.IsNullOrWhiteSpace(request.AppId):
                throw new ArgumentException("User number and application id are required for SSO application authentication.", nameof(request));
        }

        // Upload directories are an allowlist: without them the gateway never reads local files for an AI client.
        string[] uploadDirectories;
        try
        {
            uploadDirectories = PlatformConnection.NormalizeUploadDirectories(request.UploadDirectories)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch (ArgumentException)
        {
            throw new ArgumentException("Upload directories must be absolute local paths, one per line.", nameof(request));
        }

        if (uploadDirectories.Length > 20 || uploadDirectories.Any(directory => directory.Length > 500))
        {
            throw new ArgumentException("At most 20 upload directories of 500 characters each are allowed.", nameof(request));
        }
    }

    private void Apply(PlatformConnection entity, PlatformConnectionUpsertRequest request, PlatformAuthMode authMode)
    {
        entity.Update(request.Key, request.Name, request.BaseUrl, authMode, request.Language, request.SwaggerUrl, request.Enabled, request.AllowWriteSubmissions);
        entity.SetUploadDirectories(request.UploadDirectories);
        entity.SetCredentials(
            request.Account ?? string.Empty,
            request.AppId ?? string.Empty,
            string.IsNullOrWhiteSpace(request.Secret)
                ? entity.ProtectedSecret
                : protector.Protect(request.Secret));
    }
}
