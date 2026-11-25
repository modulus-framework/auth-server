using System.Globalization;
using System.Text.Json;
using YamlDotNet.Serialization;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Checks a JSON body against the schema a module's <c>openapi.yaml</c> documents for one operation (T014): local <c>$ref</c>, <c>type</c> (also a list), <c>enum</c>, <c>required</c>,
/// <c>properties</c>, <c>additionalProperties: false</c>, <c>items</c>, and the formats uuid, date-time and email. Unknown keywords are ignored, so a pass means "no violation of what is checked".
/// </summary>
public sealed class OpenApiBodyValidator
{
    private readonly Dictionary<object, object> _doc;

    public OpenApiBodyValidator(string yamlPath) =>
        _doc = new DeserializerBuilder().Build().Deserialize<Dictionary<object, object>>(File.ReadAllText(yamlPath));

    public IReadOnlyList<string> Request(string path, string method, string json)
    {
        var schema = Operation(path, method).TryGetValue("requestBody", out var rb) ? Content(Map(rb)) : null;
        return schema is null ? [$"{method} {path} documents no request body"] : Check(json, schema, "request");
    }

    public IReadOnlyList<string> Response(string path, string method, int status, string json)
    {
        var responses = Map(Operation(path, method)["responses"]);
        if (!responses.TryGetValue(status.ToString(CultureInfo.InvariantCulture), out var response))
        {
            return [$"{method} {path} documents no {status} response"];
        }

        var schema = Content(Map(response));
        return schema is null ? [$"{method} {path} {status} documents no JSON body"] : Check(json, schema, "response");
    }

    private List<string> Check(string json, Dictionary<object, object> schema, string where)
    {
        var issues = new List<string>();
        using var document = JsonDocument.Parse(json);
        Validate(document.RootElement, schema, where, issues);
        return issues;
    }

    private Dictionary<object, object> Operation(string path, string method) =>
        Map(Map(Map(_doc["paths"])[path])[method.ToLowerInvariant()]);

    private static Dictionary<object, object>? Content(Dictionary<object, object> holder) =>
        holder.TryGetValue("content", out var c) && Map(c).TryGetValue("application/json", out var json) && Map(json).TryGetValue("schema", out var s) ? Map(s) : null;

    private static Dictionary<object, object> Map(object value) => (Dictionary<object, object>)value;

    private Dictionary<object, object> Resolve(Dictionary<object, object> schema)
    {
        while (schema.TryGetValue("$ref", out var reference))
        {
            var text = (string)reference;
            if (!text.StartsWith("#/", StringComparison.Ordinal))
            {
                return [];  // a reference into another file is not checked here
            }

            object node = _doc;
            foreach (var part in text[2..].Split('/'))
            {
                node = Map(node)[part];
            }

            schema = Map(node);
        }

        return schema;
    }

    private void Validate(JsonElement value, Dictionary<object, object> raw, string at, List<string> issues)
    {
        var schema = Resolve(raw);
        if (schema.TryGetValue("type", out var type))
        {
            var allowed = type is List<object> list ? list.Select(x => (string)x).ToList() : [(string)type];
            if (!allowed.Any(t => TypeMatches(value, t)))
            {
                issues.Add($"{at}: expected {string.Join("|", allowed)}, got {value.ValueKind}");
                return;
            }
        }

        if (schema.TryGetValue("enum", out var enumValues) && value.ValueKind == JsonValueKind.String && !((List<object>)enumValues).Any(e => Equals(e?.ToString(), value.GetString())))
        {
            issues.Add($"{at}: '{value.GetString()}' is not one of the documented values");
        }

        if (value.ValueKind == JsonValueKind.String && schema.TryGetValue("format", out var format))
        {
            var text = value.GetString()!;
            var ok = (string)format switch
            {
                "uuid" => Guid.TryParse(text, out _),
                "date-time" => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
                "email" => text.Contains('@', StringComparison.Ordinal),
                _ => true,
            };
            if (!ok)
            {
                issues.Add($"{at}: '{text}' is not a valid {format}");
            }
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            var properties = schema.TryGetValue("properties", out var p) ? Map(p) : [];
            if (schema.TryGetValue("required", out var required))
            {
                foreach (var name in ((List<object>)required).Cast<string>().Where(n => !value.TryGetProperty(n, out _)))
                {
                    issues.Add($"{at}: required property '{name}' is missing");
                }
            }

            foreach (var property in value.EnumerateObject())
            {
                if (properties.TryGetValue(property.Name, out var child))
                {
                    Validate(property.Value, Map(child), $"{at}.{property.Name}", issues);
                }
                else if (schema.TryGetValue("additionalProperties", out var extra) && extra is string flag && flag == "false")
                {
                    issues.Add($"{at}: property '{property.Name}' is not documented");
                }
            }
        }

        if (value.ValueKind == JsonValueKind.Array && schema.TryGetValue("items", out var items))
        {
            var index = 0;
            foreach (var element in value.EnumerateArray())
            {
                Validate(element, Map(items), $"{at}[{index++}]", issues);
            }
        }
    }

    private static bool TypeMatches(JsonElement value, string type) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        "number" => value.ValueKind == JsonValueKind.Number,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => true,
    };
}
