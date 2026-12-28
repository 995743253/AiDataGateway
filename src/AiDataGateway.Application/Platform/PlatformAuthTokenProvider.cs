using System.Net.Http.Json;
using System.Text.Json;
using AiDataGateway.Application.Abstractions;
using AiDataGateway.Domain.Platform;

namespace AiDataGateway.Application.Platform;

/// <summary>
/// Obtains platform access tokens for a connection and caches them (protected) on the connection row.
/// Bearer connections hand out their stored token; Password and SsoApp connections log in and refresh on expiry.
/// </summary>
public sealed class PlatformAuthTokenProvider(
    IHttpClientFactory httpClientFactory,
    ICredentialProtector protector,
    IPlatformConnectionRepository connections)
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<string> GetAccessTokenAsync(PlatformConnection connection, bool forceRefresh, CancellationToken cancellationToken = default)
    {
        if (connection.AuthMode == PlatformAuthMode.Bearer)
        {
            if (string.IsNullOrWhiteSpace(connection.ProtectedSecret))
            {
                throw new InvalidOperationException("The platform connection has no access token.");
            }

            return protector.Unprotect(connection.ProtectedSecret);
        }

        var now = DateTimeOffset.UtcNow;
        if (!forceRefresh &&
            !string.IsNullOrWhiteSpace(connection.ProtectedAccessToken) &&
            (connection.TokenExpiresAtUtc is null || connection.TokenExpiresAtUtc - RefreshMargin > now))
        {
            return protector.Unprotect(connection.ProtectedAccessToken);
        }

        using var client = httpClientFactory.CreateClient(PlatformApiClient.HttpClientName);
        var (token, expiresAt) = connection.AuthMode switch
        {
            PlatformAuthMode.Password => await LoginWithPasswordAsync(client, connection, cancellationToken),
            PlatformAuthMode.SsoApp => await ExchangeSsoTokenAsync(client, connection, cancellationToken),
            _ => throw new NotSupportedException($"Authentication mode '{connection.AuthMode}' is not supported.")
        };
        connection.SetToken(protector.Protect(token), expiresAt);
        await connections.SaveChangesAsync(cancellationToken);
        return token;
    }

    private async Task<(string Token, DateTimeOffset? ExpiresAt)> LoginWithPasswordAsync(HttpClient client, PlatformConnection connection, CancellationToken cancellationToken)
    {
        var password = protector.Unprotect(connection.ProtectedSecret);
        if (string.IsNullOrWhiteSpace(connection.Account) || string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidOperationException("The platform connection needs an account and a password.");
        }

        // The platform's own login page encrypts the password through /account/v1/encryption before posting it,
        // so try that form first and fall back to the plain password once.
        Exception? lastError = null;
        var encrypted = await TryEncryptAsync(client, connection, password, cancellationToken);
        if (encrypted is not null)
        {
            try
            {
                return await LoginAsync(client, connection, encrypted, cancellationToken);
            }
            catch (InvalidOperationException exception)
            {
                lastError = exception;
            }
        }

        try
        {
            return await LoginAsync(client, connection, password, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            throw lastError is null ? exception : new InvalidOperationException($"{exception.Message} (encrypted form: {lastError.Message})", lastError);
        }
    }

    private static async Task<string?> TryEncryptAsync(HttpClient client, PlatformConnection connection, string password, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{connection.BaseUrl}/account/v1/encryption?text={Uri.EscapeDataString(password)}");
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        var encrypted = await response.Content.ReadAsStringAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(encrypted) ? null : encrypted.Trim().Trim('"');
    }

    private static async Task<(string Token, DateTimeOffset? ExpiresAt)> LoginAsync(HttpClient client, PlatformConnection connection, string password, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync($"{connection.BaseUrl}/account/v1/login", new
        {
            userName = connection.Account,
            password,
            language = connection.Language
        }, JsonOptions, cancellationToken);
        using var document = await ReadDocumentAsync(response, cancellationToken);
        var root = document.RootElement;
        PlatformEnvelope.Read(root, out _, out var errorMessage);
        var result = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("result", out var resultElement) &&
                     resultElement.ValueKind == JsonValueKind.Object ? resultElement : default;
        errorMessage ??= StringProperty(result, "errorMessage");

        var token = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("token", out var tokenElement) &&
                    tokenElement.ValueKind == JsonValueKind.Object ? tokenElement : default;
        var accessToken = StringProperty(token, "accessToken");
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(errorMessage)
                ? $"Platform login failed (HTTP {(int)response.StatusCode})."
                : $"Platform login failed: {errorMessage}");
        }

        DateTimeOffset? expiresAt = null;
        if (token.TryGetProperty("expiresIn", out var expiresIn) && expiresIn.TryGetInt32(out var seconds) && seconds > 0)
        {
            expiresAt = DateTimeOffset.UtcNow.AddSeconds(seconds);
        }

        return (accessToken, expiresAt);
    }

    private async Task<(string Token, DateTimeOffset? ExpiresAt)> ExchangeSsoTokenAsync(HttpClient client, PlatformConnection connection, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(connection.Account) || string.IsNullOrWhiteSpace(connection.AppId))
        {
            throw new InvalidOperationException("The platform connection needs a user number and an application id.");
        }

        using var codeResponse = await client.PostAsJsonAsync($"{connection.BaseUrl}/sso/v1/code", new
        {
            userNo = connection.Account,
            appId = connection.AppId
        }, JsonOptions, cancellationToken);
        using var codeDocument = await ReadDocumentAsync(codeResponse, cancellationToken);
        var code = codeDocument.RootElement.ValueKind == JsonValueKind.Object && codeDocument.RootElement.TryGetProperty("result", out var codeElement) &&
                   codeElement.ValueKind == JsonValueKind.String
            ? codeElement.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(code))
        {
            PlatformEnvelope.Read(codeDocument.RootElement, out _, out var codeError);
            throw new InvalidOperationException(codeError ?? $"Platform did not issue an authorization code (HTTP {(int)codeResponse.StatusCode}).");
        }

        using var tokenResponse = await client.PostAsJsonAsync($"{connection.BaseUrl}/sso/v1/token/ai", new
        {
            appId = connection.AppId,
            appSecret = protector.Unprotect(connection.ProtectedSecret),
            code,
            language = connection.Language
        }, JsonOptions, cancellationToken);
        using var tokenDocument = await ReadDocumentAsync(tokenResponse, cancellationToken);
        PlatformEnvelope.Read(tokenDocument.RootElement, out _, out var errorMessage);
        var result = tokenDocument.RootElement.ValueKind == JsonValueKind.Object && tokenDocument.RootElement.TryGetProperty("result", out var resultElement) &&
                     resultElement.ValueKind == JsonValueKind.Object ? resultElement : default;
        var accessToken = StringProperty(result, "accessToken");
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new InvalidOperationException(errorMessage ?? $"Platform did not return an access token (HTTP {(int)tokenResponse.StatusCode}).");
        }

        DateTimeOffset? expiresAt = null;
        if (result.TryGetProperty("expiresIn", out var expiresIn) && expiresIn.TryGetInt32(out var seconds) && seconds > 0)
        {
            expiresAt = DateTimeOffset.UtcNow.AddSeconds(seconds);
        }

        return (accessToken, expiresAt);
    }

    private static async Task<JsonDocument> ReadDocumentAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var raw = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            return JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"Platform returned a non-JSON response (HTTP {(int)response.StatusCode}).");
        }
    }

    private static string? StringProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
