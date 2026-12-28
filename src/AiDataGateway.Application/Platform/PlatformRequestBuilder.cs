using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AiDataGateway.Domain.Platform;

namespace AiDataGateway.Application.Platform;

/// <summary>
/// Turns an AI-supplied argument object into a concrete relative URL and body for one catalog operation.
/// Path and query parameters must be declared by the operation; bodies are only sent where the operation accepts one.
/// File uploads (<c>multipart/form-data</c>) are referenced by local path: the gateway resolves them against the
/// connection's upload directories, records path, size and SHA-256 on the ticket, and reads the bytes only when an
/// approved ticket is executed.
/// </summary>
public static partial class PlatformRequestBuilder
{
    public const int MaxBodyCharacters = 262_144;

    /// <summary>Largest total size of the files one upload ticket may reference; file bytes are never stored in the gateway.</summary>
    public const long MaxUploadBytes = 20L * 1024 * 1024;

    public const string MultipartContentType = "multipart/form-data";

    private const int MaxExpandDepth = 5;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly Dictionary<string, string> ContentTypesByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".zip"] = "application/x-zip-compressed",
        [".json"] = "application/json",
        [".xml"] = "application/xml",
        [".txt"] = "text/plain",
        [".csv"] = "text/csv",
        [".pdf"] = "application/pdf",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
    };

    public sealed record Request(string Path, string? Query, string? JsonBody, string? BodyContentType = null)
    {
        public string RelativeUrl => Query is null ? Path : $"{Path}?{Query}";
    }

    [GeneratedRegex(@"\{([^{}]+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex TemplateParameter();

    /// <summary>Content type declared by the operation's request body; null means a plain JSON body.</summary>
    public static string? DeclaredContentType(string? requestBodyJson)
    {
        if (string.IsNullOrEmpty(requestBodyJson) || requestBodyJson == "{}") return null;
        try
        {
            using var document = JsonDocument.Parse(requestBodyJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("contentType", out var contentType) &&
                   contentType.ValueKind == JsonValueKind.String
                ? contentType.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool IsMultipart(string? contentType) =>
        string.Equals(contentType, MultipartContentType, StringComparison.OrdinalIgnoreCase);

    public static Request Build(
        PlatformApiOperation operation,
        PlatformConnection connection,
        JsonElement? pathParams,
        JsonElement? query,
        JsonElement? body,
        long maxUploadBytes = MaxUploadBytes)
    {
        var parameters = JsonSerializer.Deserialize<List<ParameterDefinition>>(operation.ParametersJson, JsonOptions) ?? [];
        var path = operation.Path;
        var names = TemplateParameter().Matches(operation.Path).Select(match => match.Groups[1].Value).ToArray();

        var pathValues = ReadObject(pathParams, nameof(pathParams));
        var unresolved = names.Where(name => !pathValues.TryGetValue(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined).ToArray();
        if (unresolved.Length > 0)
        {
            throw new ArgumentException($"pathParams must provide values for: {string.Join(", ", unresolved)}.", nameof(pathParams));
        }

        foreach (var entry in pathValues)
        {
            if (!names.Contains(entry.Key, StringComparer.Ordinal) &&
                !parameters.Any(parameter => parameter.In == "path" && string.Equals(parameter.Name, entry.Key, StringComparison.Ordinal)))
            {
                throw new ArgumentException($"'{entry.Key}' is not a path parameter of {operation.OperationId}.", nameof(pathParams));
            }

            path = path.Replace("{" + entry.Key + "}", Uri.EscapeDataString(Scalar(entry.Value, $"pathParams.{entry.Key}")!), StringComparison.Ordinal);
        }

        var queryValues = ReadObject(query, nameof(query));
        var declaredQuery = parameters.Where(parameter => parameter.In == "query").Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
        var pairs = new List<string>();
        foreach (var entry in queryValues)
        {
            if (!declaredQuery.Contains(entry.Key))
            {
                throw new ArgumentException($"'{entry.Key}' is not a query parameter of {operation.OperationId}. Allowed: {(declaredQuery.Count == 0 ? "none" : string.Join(", ", declaredQuery))}.", nameof(query));
            }

            if (entry.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            pairs.Add($"{Uri.EscapeDataString(entry.Key)}={Uri.EscapeDataString(Scalar(entry.Value, $"query.{entry.Key}")!)}");
        }

        var multipart = IsMultipart(DeclaredContentType(operation.RequestBodyJson));
        var acceptsBody = operation.RequestBodyJson != "{}" && operation.Method is not ("GET" or "DELETE");
        string? jsonBody = null;
        if (body is { ValueKind: JsonValueKind.Object or JsonValueKind.Array } bodyElement)
        {
            if (!acceptsBody)
            {
                throw new ArgumentException($"{operation.OperationId} does not accept a request body.", nameof(body));
            }

            if (multipart && bodyElement.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("body must be an object for multipart/form-data operations, one entry per form field.", nameof(body));
            }

            jsonBody = multipart ? BuildUploadBody(operation.RequestBodyJson, connection, bodyElement, maxUploadBytes) : bodyElement.GetRawText();
            if (jsonBody.Length > MaxBodyCharacters)
            {
                throw new ArgumentException($"The request body exceeds {MaxBodyCharacters} characters.", nameof(body));
            }
        }
        else if (body is not null)
        {
            throw new ArgumentException("body must be a JSON object or array.", nameof(body));
        }

        if (multipart && jsonBody is null)
        {
            throw new ArgumentException($"{operation.OperationId} uploads a file: body must name the file fields as local paths.", nameof(body));
        }

        return new Request(path, pairs.Count == 0 ? null : string.Join('&', pairs), jsonBody, multipart ? MultipartContentType : null);
    }

    /// <summary>
    /// Materializes the body for sending. Upload files are read from disk here, and only here, and are refused when
    /// they no longer match the snapshot recorded on the ticket.
    /// </summary>
    public static HttpContent? BuildContent(string? jsonBody, string? bodyContentType, string? requestBodyJson)
    {
        if (jsonBody is null) return null;
        if (!IsMultipart(bodyContentType)) return new StringContent(jsonBody, Encoding.UTF8, "application/json");

        using var document = JsonDocument.Parse(jsonBody);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("The upload body must be an object.");
        }

        var schema = JsonNode.Parse(requestBodyJson ?? "{}")?["schema"] as JsonObject;
        var content = new MultipartFormDataContent();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            var isFile = IsBinary(DeclaredProperty(schema, property.Name)) || LooksLikeFileSpec(property.Value) || LooksLikeFileArray(property.Value);
            if (!isFile)
            {
                AddTextField(content, property.Name, property.Value);
            }
            else if (property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in property.Value.EnumerateArray()) AddFile(content, property.Name, item);
            }
            else
            {
                AddFile(content, property.Name, property.Value);
            }
        }

        return content;
    }

    /// <summary>
    /// Replaces every file field with a snapshot (absolute path, file name, content type, size, SHA-256) so the
    /// approver sees exactly what will be sent and execution can detect later changes. Other fields pass through.
    /// </summary>
    private static string BuildUploadBody(string requestBodyJson, PlatformConnection connection, JsonElement body, long maxUploadBytes)
    {
        var schema = JsonNode.Parse(requestBodyJson)?["schema"] as JsonObject;
        var result = new JsonObject();
        long total = 0;
        foreach (var property in body.EnumerateObject())
        {
            var isFile = IsBinary(DeclaredProperty(schema, property.Name)) || LooksLikeFileSpec(property.Value) || LooksLikeFileArray(property.Value);
            if (!isFile)
            {
                result[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            }
            else if (property.Value.ValueKind == JsonValueKind.Array)
            {
                var items = new JsonArray();
                foreach (var item in property.Value.EnumerateArray()) items.Add(SnapshotFile(connection, property.Name, item, ref total, maxUploadBytes));
                result[property.Name] = items;
            }
            else
            {
                result[property.Name] = SnapshotFile(connection, property.Name, property.Value, ref total, maxUploadBytes);
            }
        }

        return result.ToJsonString(JsonOptions);
    }

    private static JsonObject SnapshotFile(PlatformConnection connection, string name, JsonElement value, ref long totalBytes, long maxUploadBytes)
    {
        string path;
        string? fileName;
        string? contentType;
        if (value.ValueKind == JsonValueKind.String)
        {
            path = value.GetString() ?? string.Empty;
            fileName = null;
            contentType = null;
        }
        else if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("path", out var pathElement) && pathElement.ValueKind == JsonValueKind.String)
        {
            path = pathElement.GetString() ?? string.Empty;
            fileName = OptionalString(value, "fileName");
            contentType = OptionalString(value, "contentType");
        }
        else
        {
            throw new ArgumentException($"'{name}' must be a local file path or an object {{ path, fileName?, contentType? }}.", "body");
        }

        if (!Path.IsPathRooted(path))
        {
            throw new ArgumentException($"'{name}': '{path}' is not an absolute local path.", "body");
        }

        if (contentType is not null && !MediaTypeHeaderValue.TryParse(contentType, out _))
        {
            throw new ArgumentException($"'{name}': '{contentType}' is not a valid content type.", "body");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or PathTooLongException or NotSupportedException)
        {
            throw new ArgumentException($"'{name}': '{path}' is not a usable file path.", "body");
        }

        if (!connection.AllowsUploadFrom(fullPath))
        {
            var directories = connection.UploadDirectoryList;
            throw new ArgumentException(
                directories.Count == 0
                    ? $"'{name}': connection '{connection.Key}' has no upload directories, so local files cannot be uploaded. Ask an administrator to open one."
                    : $"'{name}': '{fullPath}' is outside the upload directories of connection '{connection.Key}': {string.Join("; ", directories)}.",
                "body");
        }

        var info = new FileInfo(fullPath);
        long length;
        try
        {
            length = info.Length;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            length = -1;
        }

        if (length < 0)
        {
            throw new ArgumentException($"'{name}': file not found: {fullPath}", "body");
        }

        totalBytes += length;
        if (length > maxUploadBytes || totalBytes > maxUploadBytes)
        {
            throw new ArgumentException($"'{name}': the files exceed the upload limit of {maxUploadBytes / (1024 * 1024)} MB per request.", "body");
        }

        string hash;
        try
        {
            hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fullPath)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException($"'{name}': '{fullPath}' cannot be read: {exception.Message}", "body");
        }

        fileName = string.IsNullOrWhiteSpace(fileName) ? Path.GetFileName(fullPath) : Path.GetFileName(fileName);
        return new JsonObject
        {
            ["path"] = fullPath,
            ["fileName"] = fileName,
            ["contentType"] = contentType ?? ContentTypeFor(fileName),
            ["size"] = length,
            ["sha256"] = hash
        };
    }

    private static void AddFile(MultipartFormDataContent content, string name, JsonElement spec)
    {
        var path = spec.ValueKind == JsonValueKind.Object && spec.TryGetProperty("path", out var pathElement) && pathElement.ValueKind == JsonValueKind.String
            ? pathElement.GetString()!
            : throw new InvalidOperationException($"Upload field '{name}' has no file path.");
        var fileName = OptionalString(spec, "fileName") ?? Path.GetFileName(path);
        var contentType = OptionalString(spec, "contentType") ?? "application/octet-stream";
        var expectedHash = OptionalString(spec, "sha256");

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Upload file can no longer be read and was not sent: {path} ({exception.Message})", exception);
        }

        if (expectedHash is not null && !Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Upload file '{path}' changed after the ticket was submitted; nothing was sent.");
        }

        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        content.Add(part, name, fileName);
    }

    private static void AddTextField(MultipartFormDataContent content, string name, JsonElement value)
    {
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            _ => value.GetRawText()
        };
        content.Add(new StringContent(text ?? string.Empty, Encoding.UTF8), name);
    }

    private static string ContentTypeFor(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        return extension.Length > 0 && ContentTypesByExtension.TryGetValue(extension, out var contentType)
            ? contentType
            : "application/octet-stream";
    }

    private static bool IsBinary(JsonObject? propertySchema) =>
        propertySchema is not null &&
        propertySchema["format"] is JsonValue format &&
        format.TryGetValue<string>(out var value) &&
        string.Equals(value, "binary", StringComparison.OrdinalIgnoreCase);

    /// <summary>The declared schema of one form field, i.e. <c>schema.properties[name]</c>.</summary>
    private static JsonObject? DeclaredProperty(JsonObject? schema, string name) =>
        (schema?["properties"] as JsonObject)?[name] as JsonObject;

    private static bool LooksLikeFileSpec(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String;

    private static bool LooksLikeFileArray(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(LooksLikeFileSpec);

    private static string? OptionalString(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    /// <summary>
    /// Expands local <c>$ref</c> links against the imported component schemas so an AI client sees full request and
    /// response shapes. Recursion stops at <see cref="MaxExpandDepth"/>; deeper references stay as links.
    /// </summary>
    public static JsonElement ExpandSchemas(JsonElement schema, JsonElement schemas)
    {
        var node = JsonNode.Parse(schema.GetRawText());
        var expanded = Expand(node, schemas, 0);
        return expanded is null ? JsonSerializer.SerializeToElement(new { }) : JsonSerializer.SerializeToElement(expanded);
    }

    private static JsonNode? Expand(JsonNode? node, JsonElement schemas, int depth)
    {
        switch (node)
        {
            case JsonObject objet:
                if (objet.TryGetPropertyValue("$ref", out var reference) && reference is JsonValue value &&
                    value.TryGetValue<string>(out var name) && name.StartsWith("#/components/schemas/", StringComparison.Ordinal))
                {
                    var schemaName = name["#/components/schemas/".Length..];
                    if (depth >= MaxExpandDepth || schemas.ValueKind != JsonValueKind.Object || !schemas.TryGetProperty(schemaName, out var target))
                    {
                        return node.DeepClone();
                    }

                    return Expand(JsonNode.Parse(target.GetRawText()), schemas, depth + 1);
                }

                var result = new JsonObject();
                foreach (var property in objet)
                {
                    result[property.Key] = Expand(property.Value, schemas, depth + 1);
                }

                return result.DeepClone();
            case JsonArray array:
                var items = new JsonArray();
                foreach (var item in array) items.Add(Expand(item, schemas, depth + 1));
                return items.DeepClone();
            default:
                return node?.DeepClone();
        }
    }

    private static Dictionary<string, JsonElement> ReadObject(JsonElement? element, string parameterName)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return [];
        if (element.Value.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException($"'{parameterName}' must be an object.", parameterName);
        }

        return element.Value.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal);
    }

    private static string? Scalar(JsonElement value, string name) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => throw new ArgumentException($"'{name}' must be a string, number or boolean.", name)
    };

    private sealed record ParameterDefinition(string Name, string In, bool Required, string Description, string Type);
}
