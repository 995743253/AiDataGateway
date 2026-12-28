namespace AiDataGateway.Domain.Platform;

/// <summary>A registered external platform (base address, credentials and write policy) reachable through the gateway.</summary>
public sealed class PlatformConnection
{
    /// <summary>
    /// Language sent when signing in. The platform names its locales with an underscore (zh_CN, en_US, ...) and
    /// rejects any other code before it even looks at the credentials.
    /// </summary>
    public const string DefaultLanguage = "zh_CN";

    private PlatformConnection()
    {
    }

    public PlatformConnection(string key, string name, string baseUrl, PlatformAuthMode authMode, string language = DefaultLanguage)
    {
        Id = Guid.NewGuid();
        Update(key, name, baseUrl, authMode, language, null, true, false);
        CreatedAtUtc = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }
    public string Key { get; private set; } = string.Empty;
    public string Name { get; private set; } = string.Empty;
    public string BaseUrl { get; private set; } = string.Empty;
    public PlatformAuthMode AuthMode { get; private set; }
    public string Language { get; private set; } = string.Empty;

    /// <summary>Login user name (Password mode) or user number (SsoApp mode).</summary>
    public string Account { get; private set; } = string.Empty;

    /// <summary>Third-party application identifier (SsoApp mode only).</summary>
    public string AppId { get; private set; } = string.Empty;

    /// <summary>Protected password (Password mode), app secret (SsoApp mode) or access token (Bearer mode).</summary>
    public string ProtectedSecret { get; private set; } = string.Empty;

    /// <summary>Swagger UI page or OpenAPI JSON address; null falls back to the platform default.</summary>
    public string? SwaggerUrl { get; private set; }

    /// <summary>Must be switched on explicitly by an administrator before write tickets can be submitted.</summary>
    public bool AllowWriteSubmissions { get; private set; }
    public bool Enabled { get; private set; }

    /// <summary>Cached access token (protected); empty until the first token request.</summary>
    public string ProtectedAccessToken { get; private set; } = string.Empty;
    public DateTimeOffset? TokenExpiresAtUtc { get; private set; }

    /// <summary>Component schemas of the imported OpenAPI document; empty until the first import.</summary>
    public string SchemasJson { get; private set; } = string.Empty;
    public DateTimeOffset? ImportedAtUtc { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void Update(
        string key,
        string name,
        string baseUrl,
        PlatformAuthMode authMode,
        string language,
        string? swaggerUrl,
        bool enabled,
        bool allowWriteSubmissions)
    {
        Key = Require(key, nameof(key)).ToLowerInvariant();
        Name = Require(name, nameof(name));
        BaseUrl = NormalizeBaseUrl(baseUrl);
        AuthMode = authMode;
        Language = NormalizeLanguage(language);
        SwaggerUrl = string.IsNullOrWhiteSpace(swaggerUrl) ? null : swaggerUrl.Trim();
        Enabled = enabled;
        AllowWriteSubmissions = allowWriteSubmissions;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Turns the browser-style codes administrators tend to type (zh-CN, en-US) into the platform's underscore
    /// form; blank means the platform default. Applied again when signing in, so connections saved by earlier
    /// gateway versions with "zh-CN" keep working.
    /// </summary>
    public static string NormalizeLanguage(string? language)
    {
        var normalized = (language ?? string.Empty).Trim().Replace('-', '_');
        return normalized.Length == 0 ? DefaultLanguage : normalized;
    }

    public void SetCredentials(string account, string appId, string protectedSecret)
    {
        Account = (account ?? string.Empty).Trim();
        AppId = (appId ?? string.Empty).Trim();
        ProtectedSecret = protectedSecret ?? string.Empty;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public void SetToken(string protectedAccessToken, DateTimeOffset? expiresAtUtc)
    {
        ProtectedAccessToken = protectedAccessToken ?? string.Empty;
        TokenExpiresAtUtc = expiresAtUtc;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public void SetImportedSchemas(string schemasJson)
    {
        SchemasJson = schemasJson ?? string.Empty;
        ImportedAtUtc = DateTimeOffset.UtcNow;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    private static string NormalizeBaseUrl(string value)
    {
        var trimmed = Require(value, nameof(value)).TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException("Base URL must be an absolute http(s) address without a query or fragment.", nameof(value));
        }

        return trimmed;
    }

    private static string Require(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value is required.", parameterName);
        }

        return value.Trim();
    }
}
