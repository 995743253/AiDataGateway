namespace AiDataGateway.Domain.Platform;

/// <summary>One operation of a platform's imported OpenAPI document, with the gateway's read/write classification.</summary>
public sealed class PlatformApiOperation
{
    public PlatformApiOperation(
        Guid connectionId,
        string method,
        string path,
        string operationId,
        string summary,
        string tag,
        PlatformApiKind kind,
        bool requiresAuth,
        string parametersJson,
        string requestBodyJson,
        string responsesJson)
    {
        if (string.IsNullOrWhiteSpace(method)) throw new ArgumentException("Value is required.", nameof(method));
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Value is required.", nameof(path));
        if (string.IsNullOrWhiteSpace(operationId)) throw new ArgumentException("Value is required.", nameof(operationId));

        ConnectionId = connectionId;
        Method = method.ToUpperInvariant();
        Path = path;
        OperationId = operationId;
        Summary = summary ?? string.Empty;
        Tag = tag ?? string.Empty;
        Kind = kind;
        RequiresAuth = requiresAuth;
        ParametersJson = parametersJson;
        RequestBodyJson = requestBodyJson;
        ResponsesJson = responsesJson;
    }

    public long Id { get; private set; }
    public Guid ConnectionId { get; private set; }

    /// <summary>HTTP verb in upper case.</summary>
    public string Method { get; private set; }

    /// <summary>Path template relative to the connection base URL, e.g. <c>/meta/Table/{name}</c>.</summary>
    public string Path { get; private set; }

    public string OperationId { get; private set; }
    public string Summary { get; private set; }
    public string Tag { get; private set; }
    public PlatformApiKind Kind { get; private set; }
    public bool RequiresAuth { get; private set; }

    /// <summary>JSON array of <c>{name, in, required, description, type}</c>.</summary>
    public string ParametersJson { get; private set; }

    /// <summary>JSON object <c>{contentType, schema, required}</c> or <c>{}</c> when the operation takes no body.</summary>
    public string RequestBodyJson { get; private set; }

    /// <summary>Withdraws the operation from AI use, e.g. when its operationId is shared with another path.</summary>
    public void Block() => Kind = PlatformApiKind.Blocked;

    /// <summary>JSON object keyed by HTTP status with <c>{contentType, schema}</c>.</summary>
    public string ResponsesJson { get; private set; }

    public override string ToString() => $"{Method} {Path}";
}
