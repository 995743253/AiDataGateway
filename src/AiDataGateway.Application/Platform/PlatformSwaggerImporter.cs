using System.Text.Json;
using System.Text.RegularExpressions;
using AiDataGateway.Domain.Platform;

namespace AiDataGateway.Application.Platform;

/// <summary>Turns a platform OpenAPI document into gateway catalog rows. Pure: no HTTP, so it is trivially testable.</summary>
public static partial class PlatformSwaggerImporter
{
    private static readonly string[] Methods = ["get", "post", "put", "delete", "patch"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public sealed record ImportResult(IReadOnlyList<PlatformApiOperation> Operations, string SchemasJson);

    public static ImportResult Parse(string openApiJson, Guid connectionId)
    {
        using var document = JsonDocument.Parse(openApiJson, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("paths", out var paths) || paths.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("The document has no paths object.");
        }

        var operations = new List<PlatformApiOperation>();
        foreach (var pathEntry in paths.EnumerateObject())
        {
            var pathItem = Resolve(root, pathEntry.Value);
            if (pathItem.ValueKind != JsonValueKind.Object) continue;

            foreach (var methodEntry in pathItem.EnumerateObject())
            {
                var method = methodEntry.Name.ToLowerInvariant();
                if (!Methods.Contains(method)) continue;

                var operation = Resolve(root, methodEntry.Value);
                if (operation.ValueKind != JsonValueKind.Object) continue;

                var pathParameters = pathItem.TryGetProperty("parameters", out var itemParameters) ? itemParameters : default;
                var operationParameters = operation.TryGetProperty("parameters", out var ownParameters) ? ownParameters : default;
                var parameters = MergeParameters(root, pathParameters, operationParameters);
                var summary = StringProperty(operation, "summary") ?? StringProperty(operation, "description") ?? string.Empty;
                var operationId = StringProperty(operation, "operationId") ?? $"{method.ToUpperInvariant()}:{pathEntry.Name}";
                var kind = PlatformApiOperationClassifier.Classify(method, pathEntry.Name, operationId);

                operations.Add(new PlatformApiOperation(
                    connectionId,
                    method,
                    pathEntry.Name,
                    operationId,
                    summary,
                    operation.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array && tags.GetArrayLength() > 0
                        ? tags[0].ToString()
                        : string.Empty,
                    kind,
                    operation.TryGetProperty("security", out var security) && security.ValueKind == JsonValueKind.Array && security.GetArrayLength() > 0,
                    JsonSerializer.Serialize(parameters, JsonOptions),
                    SerializeRequestBody(root, operation),
                    SerializeResponses(root, operation)));
            }
        }

        // AI clients address operations by operationId, so one that several paths share cannot be called unambiguously:
        // none of them is reachable (the platform document has a handful of such copy-paste identifiers).
        foreach (var duplicated in operations
                     .Where(item => item.Kind != PlatformApiKind.Blocked)
                     .GroupBy(item => item.OperationId)
                     .Where(group => group.Count() > 1))
        {
            foreach (var operation in duplicated) operation.Block();
        }

        var schemas = root.TryGetProperty("components", out var components) && components.ValueKind == JsonValueKind.Object &&
                      components.TryGetProperty("schemas", out var componentSchemas) && componentSchemas.ValueKind == JsonValueKind.Object
            ? componentSchemas.GetRawText()
            : "{}";

        return new ImportResult(operations, schemas);
    }

    /// <summary>
    /// Spec addresses embedded in a Swagger UI page (the "urls" list of its initialization script),
    /// resolved against the page address. Empty when the page is not a Swagger UI page.
    /// </summary>
    public static IReadOnlyList<string> DiscoverSpecUrls(string swaggerUiHtml, Uri pageUri)
    {
        var results = new List<string>();
        foreach (Match match in SpecUrlPattern().Matches(swaggerUiHtml ?? string.Empty))
        {
            var candidate = match.Groups["url"].Value.Trim();
            if (candidate.Length == 0 || !Uri.TryCreate(pageUri, candidate, out var absolute) ||
                (absolute.Scheme != Uri.UriSchemeHttp && absolute.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }

            var address = absolute.ToString();
            if (!results.Contains(address))
            {
                results.Add(address);
            }
        }

        return results;
    }

    [GeneratedRegex("\"url\"\\s*:\\s*\"(?<url>[^\"]+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex SpecUrlPattern();

    private static List<ParameterView> MergeParameters(JsonElement root, JsonElement pathParameters, JsonElement operationParameters)
    {
        var merged = new Dictionary<string, ParameterView>(StringComparer.OrdinalIgnoreCase);
        AddParameters(root, pathParameters, merged);
        AddParameters(root, operationParameters, merged);
        return merged.Values.ToList();
    }

    private static void AddParameters(JsonElement root, JsonElement list, Dictionary<string, ParameterView> merged)
    {
        if (list.ValueKind != JsonValueKind.Array) return;
        foreach (var item in list.EnumerateArray())
        {
            var parameter = Resolve(root, item);
            if (parameter.ValueKind != JsonValueKind.Object) continue;
            var name = StringProperty(parameter, "name");
            var location = StringProperty(parameter, "in");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(location)) continue;

            merged[$"{location}:{name}"] = new ParameterView(
                name,
                location,
                parameter.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.True,
                StringProperty(parameter, "description") ?? string.Empty,
                parameter.TryGetProperty("schema", out var schema) ? SchemaType(schema) : string.Empty);
        }
    }

    private static string SerializeRequestBody(JsonElement root, JsonElement operation)
    {
        if (!operation.TryGetProperty("requestBody", out var requestBodyElement)) return "{}";
        var requestBody = Resolve(root, requestBodyElement);
        if (requestBody.ValueKind != JsonValueKind.Object || !requestBody.TryGetProperty("content", out var content) ||
            !TryPickContent(content, out var contentType, out var schema))
        {
            return "{}";
        }

        return JsonSerializer.Serialize(new RequestBodyView(
            contentType,
            requestBody.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.True,
            schema), JsonOptions);
    }

    private static string SerializeResponses(JsonElement root, JsonElement operation)
    {
        var responses = new Dictionary<string, ResponseView>(StringComparer.Ordinal);
        if (operation.TryGetProperty("responses", out var responsesElement))
        {
            foreach (var responseEntry in responsesElement.EnumerateObject())
            {
                if (!responseEntry.Name.StartsWith("2") || !responseEntry.Name.All(char.IsDigit)) continue;
                var response = Resolve(root, responseEntry.Value);
                if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("content", out var content) ||
                    !TryPickContent(content, out var contentType, out var schema))
                {
                    continue;
                }

                responses[responseEntry.Name] = new ResponseView(contentType, schema);
            }
        }

        return JsonSerializer.Serialize(responses, JsonOptions);
    }

    private static bool TryPickContent(JsonElement content, out string contentType, out JsonElement schema)
    {
        contentType = string.Empty;
        schema = default;
        if (content.ValueKind != JsonValueKind.Object) return false;

        // Prefer plain JSON over +json variants, then any JSON, then whatever the operation offers.
        foreach (var entry in content.EnumerateObject())
        {
            if (entry.Name.Equals("application/json", StringComparison.OrdinalIgnoreCase)) return TakeSchema(entry, out contentType, out schema);
        }

        foreach (var entry in content.EnumerateObject())
        {
            if (entry.Name.EndsWith("json", StringComparison.OrdinalIgnoreCase)) return TakeSchema(entry, out contentType, out schema);
        }

        foreach (var entry in content.EnumerateObject())
        {
            return TakeSchema(entry, out contentType, out schema);
        }

        return false;
    }

    private static bool TakeSchema(JsonProperty entry, out string contentType, out JsonElement schema)
    {
        contentType = entry.Name;
        schema = default;
        return entry.Value.ValueKind == JsonValueKind.Object && entry.Value.TryGetProperty("schema", out schema);
    }

    private static string SchemaType(JsonElement schema)
    {
        if (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("$ref", out var reference))
        {
            return reference.GetString()!.Split('/').Last();
        }

        var type = schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("type", out var typeElement)
            ? typeElement.ToString()
            : string.Empty;
        if (type == "array" && schema.TryGetProperty("items", out var items))
        {
            type += $"[{SchemaType(items)}]";
        }

        if (schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String)
        {
            type += $"({format.GetString()})";
        }

        return type;
    }

    private static string? StringProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Follows a local <c>$ref</c> ("#/components/..."); anything else is returned unchanged.</summary>
    private static JsonElement Resolve(JsonElement root, JsonElement element)
    {
        while (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("$ref", out var reference) &&
               reference.ValueKind == JsonValueKind.String)
        {
            var pointer = reference.GetString()!;
            if (!pointer.StartsWith("#/", StringComparison.Ordinal)) break;

            var current = root;
            foreach (var segment in pointer[2..].Split('/'))
            {
                var name = segment.Replace("~1", "/").Replace("~0", "~");
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out current)) return element;
            }

            element = current;
        }

        return element;
    }

    private sealed record ParameterView(string Name, string In, bool Required, string Description, string Type);

    private sealed record RequestBodyView(string ContentType, bool Required, JsonElement Schema);

    private sealed record ResponseView(string ContentType, JsonElement Schema);
}
