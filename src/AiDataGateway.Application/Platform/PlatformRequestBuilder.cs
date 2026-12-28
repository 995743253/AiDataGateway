using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AiDataGateway.Domain.Platform;

namespace AiDataGateway.Application.Platform;

/// <summary>
/// Turns an AI-supplied argument object into a concrete relative URL and JSON body for one catalog operation.
/// Path and query parameters must be declared by the operation; bodies are only sent where the operation accepts one.
/// </summary>
public static partial class PlatformRequestBuilder
{
    public const int MaxBodyCharacters = 262_144;
    private const int MaxExpandDepth = 5;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public sealed record Request(string Path, string? Query, string? JsonBody)
    {
        public string RelativeUrl => Query is null ? Path : $"{Path}?{Query}";
    }

    [GeneratedRegex(@"\{([^{}]+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex TemplateParameter();

    public static Request Build(PlatformApiOperation operation, JsonElement? pathParams, JsonElement? query, JsonElement? body)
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

        var acceptsBody = operation.RequestBodyJson != "{}" && operation.Method is not ("GET" or "DELETE");
        string? jsonBody = null;
        if (body is { ValueKind: JsonValueKind.Object or JsonValueKind.Array } bodyElement)
        {
            if (!acceptsBody)
            {
                throw new ArgumentException($"{operation.OperationId} does not accept a request body.", nameof(body));
            }

            jsonBody = bodyElement.GetRawText();
            if (jsonBody.Length > MaxBodyCharacters)
            {
                throw new ArgumentException($"The request body exceeds {MaxBodyCharacters} characters.", nameof(body));
            }
        }
        else if (body is not null)
        {
            throw new ArgumentException("body must be a JSON object or array.", nameof(body));
        }

        return new Request(path, pairs.Count == 0 ? null : string.Join('&', pairs), jsonBody);
    }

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
