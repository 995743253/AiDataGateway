using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiDataGateway.Application.Platform;

/// <summary>
/// Shapes platform answers for AI clients. The gateway accepts up to 16 MB from the platform, but a client receives at
/// most <see cref="MaxClientCharacters"/> of JSON: the whole envelope, or the part chosen with a <c>select</c> path and
/// array paging. Anything larger is described by an outline (member sizes, array lengths) so the client can ask for the
/// slice it actually needs instead of choking on the full document.
/// </summary>
public static class PlatformResponseProjector
{
    public const int MaxClientCharacters = 262_144;
    public const int MaxOutlineCharacters = 100_000;
    public const int MaxPageItems = 500;
    public const int DefaultPageItems = 100;

    private const int OutlineDepth = 3;
    private const int ShapeThreshold = 1_024;
    private const int PreviewCharacters = 120;

    public static PlatformReadView Project(PlatformCallResult result, string? select, int? from, int? count)
    {
        if (result.Body is not { } body)
        {
            // Not JSON (an HTML error page, say) or over the platform limit: hand over the raw text, bounded.
            var raw = result.RawBody;
            var rawOversized = raw is { Length: > MaxClientCharacters };
            return new PlatformReadView(result.HttpStatusCode, result.Success, result.PlatformCode, result.ErrorMessage,
                null, null, select, result.Characters, rawOversized ? MaxClientCharacters : raw?.Length ?? 0,
                rawOversized, result.Truncated, result.DurationMs);
        }

        // Failure envelopes are small and the client needs all of them; selection only applies to successful answers.
        var projected = result.Success ? ApplyPage(ApplySelect(body, select), from, count) : body;
        var text = projected.GetRawText();
        if (text.Length <= MaxClientCharacters)
        {
            return new PlatformReadView(result.HttpStatusCode, result.Success, result.PlatformCode, result.ErrorMessage,
                projected, null, select, result.Characters, text.Length, false, result.Truncated, result.DurationMs);
        }

        var outline = BuildOutline(projected);
        return new PlatformReadView(result.HttpStatusCode, result.Success, result.PlatformCode, result.ErrorMessage,
            null, outline, select, result.Characters, outline.GetRawText().Length, true, result.Truncated, result.DurationMs);
    }

    /// <summary>
    /// Evaluates a dotted path such as <c>result.records[3].columns</c> or <c>result.records[*].name</c>. A <c>[*]</c>
    /// step collects every match into an array; a missing member or a bad index is an error that names what exists.
    /// </summary>
    public static JsonElement Select(JsonElement root, string select)
    {
        var steps = ParsePath(select);
        var current = new List<JsonElement> { root };
        var expands = false;
        foreach (var step in steps)
        {
            var next = new List<JsonElement>();
            if (step.All)
            {
                expands = true;
                foreach (var item in current)
                {
                    if (item.ValueKind != JsonValueKind.Array)
                    {
                        throw new ArgumentException($"select: '[*]' needs an array, but '{select}' reaches {Describe(item)}.", nameof(select));
                    }

                    next.AddRange(item.EnumerateArray());
                }
            }
            else if (step.Property is { } property)
            {
                foreach (var item in current)
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(property, out var value))
                    {
                        throw new ArgumentException($"select: there is no '{property}' where '{select}' looks; found {Describe(item)}.", nameof(select));
                    }

                    next.Add(value);
                }
            }
            else
            {
                foreach (var item in current)
                {
                    if (item.ValueKind != JsonValueKind.Array || step.Index >= item.GetArrayLength())
                    {
                        throw new ArgumentException($"select: index {step.Index} is out of range where '{select}' looks; found {Describe(item)}.", nameof(select));
                    }

                    next.Add(item[step.Index]);
                }
            }

            current = next;
        }

        if (!expands) return current[0];
        var array = new JsonArray(current.Select(item => (JsonNode?)JsonNode.Parse(item.GetRawText())).ToArray());
        return JsonSerializer.SerializeToElement(array);
    }

    /// <summary>Pages an array: <paramref name="from"/> is the first element, <paramref name="count"/> defaults to 100 and caps at 500.</summary>
    public static JsonElement Page(JsonElement array, int? from, int? count)
    {
        if (from is null && count is null) return array;
        if (array.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException("from/count need an array; select one first, e.g. result.records[*].", nameof(from));
        }

        var start = from ?? 0;
        var size = count ?? DefaultPageItems;
        if (start < 0) throw new ArgumentException("from must not be negative.", nameof(from));
        if (size < 1 || size > MaxPageItems)
        {
            throw new ArgumentException($"count must be between 1 and {MaxPageItems}.", nameof(count));
        }

        return JsonSerializer.SerializeToElement(array.EnumerateArray().Skip(start).Take(size).ToArray());
    }

    private static JsonElement ApplySelect(JsonElement body, string? select) =>
        string.IsNullOrWhiteSpace(select) ? body : Select(body, select.Trim());

    private static JsonElement ApplyPage(JsonElement element, int? from, int? count) =>
        from is null && count is null ? element : Page(element, from, count);

    private static List<Step> ParsePath(string select)
    {
        var steps = new List<Step>();
        var index = select.StartsWith("$.", StringComparison.Ordinal) ? 2 : 0;
        while (index < select.Length)
        {
            if (select[index] == '.')
            {
                // A separator only sits between two steps.
                if (index + 1 >= select.Length || select[index + 1] == '.')
                {
                    throw new ArgumentException($"select: empty step in '{select}'.", nameof(select));
                }

                index++;
                continue;
            }

            if (select[index] == '[')
            {
                var end = select.IndexOf(']', index);
                if (end < 0) throw new ArgumentException($"select: ']' expected in '{select}'.", nameof(select));
                var token = select[(index + 1)..end].Trim();
                if (token == "*") steps.Add(new Step(null, 0, true));
                else if (int.TryParse(token, out var position) && position >= 0) steps.Add(new Step(null, position, false));
                else throw new ArgumentException($"select: '[{token}]' must be [*] or a non-negative index.", nameof(select));
                index = end + 1;
                continue;
            }

            var stop = select.IndexOfAny(['.', '['], index);
            if (stop < 0) stop = select.Length;
            var name = select[index..stop].Trim();
            if (name.Length == 0) throw new ArgumentException($"select: empty step in '{select}'.", nameof(select));
            steps.Add(new Step(name, 0, false));
            index = stop;
        }

        return steps;
    }

    private static string Describe(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = element.EnumerateObject().Select(property => property.Name).Take(60).ToArray();
                var hidden = element.EnumerateObject().Count() - names.Length;
                return $"an object with members: {string.Join(", ", names)}{(hidden > 0 ? $", … ({hidden} more)" : string.Empty)}";
            case JsonValueKind.Array:
                return $"an array of {element.GetArrayLength()} items";
            case JsonValueKind.String:
                return "a string";
            default:
            {
                var text = element.GetRawText();
                return $"{element.ValueKind.ToString().ToLowerInvariant()} {text[..Math.Min(text.Length, 40)]}";
            }
        }
    }

    /// <summary>A size map of a document: every member with its serialized size, arrays with their length and first-item shape.</summary>
    private static JsonElement BuildOutline(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteShape(writer, element, OutlineDepth, MaxOutlineCharacters);
            writer.Flush();
        }

        var outline = JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
        return outline.GetRawText().Length <= MaxClientCharacters
            ? outline
            : JsonSerializer.SerializeToElement(new { kind = Kind(element), characters = element.GetRawText().Length });
    }

    // Writes one shape object; `budget` is the approximate number of characters still available for nested members.
    private static void WriteShape(Utf8JsonWriter writer, JsonElement element, int depth, int budget)
    {
        writer.WriteStartObject();
        writer.WriteNumber("characters", element.GetRawText().Length);
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteString("kind", "object");
                var members = element.EnumerateObject().ToArray();
                writer.WriteNumber("count", members.Length);
                if (depth > 0 && budget > 0)
                {
                    writer.WriteStartArray("members");
                    var remaining = budget;
                    foreach (var member in members)
                    {
                        var cost = member.Name.Length + PreviewCharacters + 48;
                        if (remaining - cost < 0)
                        {
                            writer.WriteBoolean("more", true);
                            break;
                        }

                        remaining -= cost;
                        writer.WriteStartObject();
                        writer.WriteString("name", member.Name);
                        WriteMember(writer, member.Value, depth, remaining);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                }

                break;
            case JsonValueKind.Array:
                writer.WriteString("kind", "array");
                writer.WriteNumber("count", element.GetArrayLength());
                if (depth > 0 && budget > 0 && element.GetArrayLength() > 0)
                {
                    writer.WritePropertyName("item");
                    WriteShape(writer, element[0], depth - 1, budget - PreviewCharacters);
                }

                break;
            default:
                writer.WriteString("kind", Kind(element));
                writer.WriteString("preview", Preview(element));
                break;
        }

        writer.WriteEndObject();
    }

    private static void WriteMember(Utf8JsonWriter writer, JsonElement value, int depth, int budget)
    {
        writer.WriteString("kind", Kind(value));
        writer.WriteNumber("characters", value.GetRawText().Length);
        if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            writer.WriteNumber("count", value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : value.EnumerateObject().Count());
            // Only sizeable containers are expanded; small ones are cheaper to fetch than to describe.
            if (depth > 1 && value.GetRawText().Length >= ShapeThreshold && budget > 0)
            {
                writer.WritePropertyName("shape");
                WriteShape(writer, value, depth - 1, budget - PreviewCharacters * 4);
            }
        }
        else
        {
            writer.WriteString("preview", Preview(value));
        }
    }

    private static string Preview(JsonElement value)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.GetRawText();
        return text.Length <= PreviewCharacters ? text : text[..PreviewCharacters] + "…";
    }

    private static string Kind(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => "null"
    };

    private readonly record struct Step(string? Property, int Index, bool All);
}
