using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiDataGateway.Domain.Platform;

namespace AiDataGateway.Application.Platform;

/// <summary>
/// Sends one request to a platform on behalf of the gateway. Only relative paths are accepted: callers always
/// build them from catalog rows, so an AI client can never steer the gateway to an arbitrary URL.
/// </summary>
public sealed partial class PlatformApiClient(IHttpClientFactory httpClientFactory, PlatformAuthTokenProvider tokens)
{
    public const string HttpClientName = "AiDataGateway.Platform";

    /// <summary>Hard limit on what the gateway reads from one platform answer; reads stop there instead of buffering more.</summary>
    public const int MaxResponseCharacters = 16 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"^(GET|POST|PUT|DELETE|PATCH)$", RegexOptions.CultureInvariant)]
    private static partial Regex SupportedMethod();

    public async Task<PlatformCallResult> SendAsync(
        PlatformConnection connection,
        string method,
        string relativeUrl,
        string? jsonBody,
        string? bodyContentType,
        string? requestBodyJson,
        CancellationToken cancellationToken = default)
    {
        method = method.ToUpperInvariant();
        if (!SupportedMethod().IsMatch(method)) throw new ArgumentException($"Unsupported HTTP method '{method}'.", nameof(method));
        if (!IsSafeRelativeUrl(relativeUrl)) throw new ArgumentException("Only relative platform paths can be requested.", nameof(relativeUrl));

        using var client = httpClientFactory.CreateClient(HttpClientName);
        var token = await tokens.GetAccessTokenAsync(connection, forceRefresh: false, cancellationToken);
        var stopwatch = Stopwatch.StartNew();
        var response = await SendCoreAsync(client, connection, token, method, relativeUrl, jsonBody, bodyContentType, requestBodyJson, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized && connection.AuthMode != PlatformAuthMode.Bearer)
        {
            // The cached token expired server-side: fetch a fresh one and retry once.
            token = await tokens.GetAccessTokenAsync(connection, forceRefresh: true, cancellationToken);
            response = await SendCoreAsync(client, connection, token, method, relativeUrl, jsonBody, bodyContentType, requestBodyJson, cancellationToken);
        }

        using (response)
        {
            var (raw, truncated) = await PlatformResponseReader.ReadAsync(response.Content, MaxResponseCharacters, cancellationToken);

            JsonElement? body = null;
            if (raw.Length > 0 &&
                (IsJson(response.Content.Headers.ContentType?.MediaType) || LooksLikeJson(raw)))
            {
                try
                {
                    using var document = JsonDocument.Parse(raw);
                    body = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    // Truncated or non-JSON body: keep the raw text only.
                }
            }

            PlatformEnvelope.Read(body, out var platformCode, out var errorMessage);
            var success = response.IsSuccessStatusCode && errorMessage is null;
            return new PlatformCallResult(
                (int)response.StatusCode,
                success,
                platformCode,
                errorMessage ?? (response.IsSuccessStatusCode ? null : Reason(response)),
                body,
                body is null && raw.Length > 0 ? raw : null,
                truncated,
                truncated ? MaxResponseCharacters + 1L : raw.Length,
                stopwatch.ElapsedMilliseconds);
        }
    }

    private static async Task<HttpResponseMessage> SendCoreAsync(
        HttpClient client,
        PlatformConnection connection,
        string token,
        string method,
        string relativeUrl,
        string? jsonBody,
        string? bodyContentType,
        string? requestBodyJson,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), connection.BaseUrl + relativeUrl);
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrWhiteSpace(token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (jsonBody is not null)
        {
            request.Content = PlatformRequestBuilder.BuildContent(jsonBody, bodyContentType, requestBodyJson);
        }

        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    internal static bool IsSafeRelativeUrl(string relativeUrl) =>
        relativeUrl.StartsWith('/') && !relativeUrl.StartsWith("//") && !relativeUrl.Contains("://") &&
        !relativeUrl.Contains('#');

    private static bool IsJson(string? mediaType) =>
        mediaType is not null && (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

    private static bool LooksLikeJson(string raw)
    {
        var trimmed = raw.AsSpan().TrimStart();
        return trimmed.Length > 0 && trimmed[0] is '[' or '{';
    }

    private static string Reason(HttpResponseMessage response) =>
        string.IsNullOrWhiteSpace(response.ReasonPhrase) ? $"HTTP {(int)response.StatusCode}" : response.ReasonPhrase;
}

/// <summary>
/// Reads the platform's generic envelope <c>{ code, serverTime, result, exception }</c>. A successful envelope carries
/// <c>code = 0</c>; endpoints that return bare arrays or page results have no envelope and are judged by HTTP status.
/// </summary>
public static class PlatformEnvelope
{
    public static void Read(JsonElement? body, out int? code, out string? errorMessage)
    {
        code = null;
        errorMessage = null;
        if (body is not { ValueKind: JsonValueKind.Object } root) return;

        if (root.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.Number && codeElement.TryGetInt32(out var parsed))
        {
            code = parsed;
        }

        if (root.TryGetProperty("exception", out var exception) && exception.ValueKind == JsonValueKind.Object &&
            exception.TryGetProperty("errorMessage", out var message) && message.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(message.GetString()))
        {
            errorMessage = message.GetString();
            return;
        }

        // A non-zero code without a result is the platform's other way of saying "rejected".
        if (code is not null && code != 0 &&
            (!root.TryGetProperty("result", out var result) || result.ValueKind is JsonValueKind.Null))
        {
            errorMessage = $"Platform returned code {code}.";
        }
    }
}
