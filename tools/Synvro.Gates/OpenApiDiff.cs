using YamlDotNet.Serialization;

namespace Synvro.Gates;

/// <summary>Breaking-change check between two OpenAPI documents (FR-FND-007): removals, tighter requests, narrower responses.</summary>
public static class OpenApiDiff
{
    private static readonly string[] Methods = ["get", "put", "post", "delete", "patch", "head", "options"];
    private const int MaxDepth = 10;

    /// <param name="oldFiles">The text of a file a reference of the old document names, relative to that document; null when there is none.</param>
    /// <param name="newFiles">The same for the new document.</param>
    public static IReadOnlyList<string> FindBreakingChanges(string oldYaml, string newYaml, Func<string, string?>? oldFiles = null, Func<string, string?>? newFiles = null)
    {
        ArgumentNullException.ThrowIfNull(oldYaml);
        ArgumentNullException.ThrowIfNull(newYaml);

        var oldDoc = Load(oldYaml);
        var newDoc = Load(newYaml);
        var issues = new List<string>();

        var oldPaths = Dict(oldDoc, "paths");
        var newPaths = Dict(newDoc, "paths");
        foreach (var (path, oldItemObj) in oldPaths)
        {
            if (!newPaths.TryGetValue(path, out var newItemObj))
            {
                issues.Add($"Path {path} was removed.");
                continue;
            }

            var oldItem = (Dictionary<string, object?>)oldItemObj!;
            var newItem = (Dictionary<string, object?>)newItemObj!;
            foreach (var method in Methods.Where(oldItem.ContainsKey))
            {
                var label = $"{method.ToUpperInvariant()} {path}";
                if (!newItem.TryGetValue(method, out var newOp))
                {
                    issues.Add($"Operation {label} was removed.");
                    continue;
                }

                var oldOperation = (Dictionary<string, object?>)oldItem[method]!;
                var newOperation = (Dictionary<string, object?>)newOp!;
                CompareParameters(label, Parameters(label, [oldItem, oldOperation], oldDoc, oldFiles, issues), Parameters(label, [newItem, newOperation], newDoc, newFiles, issues), issues);
                CompareOperation(label, oldOperation, newOperation, oldDoc, newDoc, issues);
            }
        }

        return issues;
    }

    private static void CompareOperation(string label, Dictionary<string, object?> oldOp, Dictionary<string, object?> newOp, Dictionary<string, object?> oldDoc, Dictionary<string, object?> newDoc, List<string> issues)
    {
        var oldBody = BodySchema(Dict(oldOp, "requestBody"));
        var newBody = BodySchema(Dict(newOp, "requestBody"));
        if (oldBody is not null && newBody is not null)
        {
            CompareRequest($"{label} request", oldBody, newBody, oldDoc, newDoc, issues, 0);
        }

        var oldResponses = Dict(oldOp, "responses");
        var newResponses = Dict(newOp, "responses");
        foreach (var (status, oldResponse) in oldResponses.Where(r => r.Key.StartsWith('2')))
        {
            if (!newResponses.TryGetValue(status, out var newResponse))
            {
                issues.Add($"{label}: response {status} was removed.");
                continue;
            }

            var oldSchema = BodySchema((Dictionary<string, object?>)oldResponse!);
            var newSchema = BodySchema((Dictionary<string, object?>)newResponse!);
            if (oldSchema is not null && newSchema is not null)
            {
                CompareResponse($"{label} response {status}", oldSchema, newSchema, oldDoc, newDoc, issues, 0);
            }
        }
    }

    private static void CompareParameters(string label, Dictionary<(string Name, string In), bool> oldParams, Dictionary<(string Name, string In), bool> newParams, List<string> issues)
    {
        foreach (var (key, required) in newParams)
        {
            if (!oldParams.TryGetValue(key, out var wasRequired))
            {
                if (required)
                {
                    issues.Add($"{label}: new required parameter '{key.Name}' ({key.In}).");
                }
            }
            else if (required && !wasRequired)
            {
                issues.Add($"{label}: parameter '{key.Name}' ({key.In}) became required.");
            }
        }
    }

    private static void CompareRequest(string where, Dictionary<string, object?> oldS, Dictionary<string, object?> newS, Dictionary<string, object?> oldDoc, Dictionary<string, object?> newDoc, List<string> issues, int depth)
    {
        if (depth > MaxDepth)
        {
            return;
        }

        oldS = Resolve(oldS, oldDoc);
        newS = Resolve(newS, newDoc);
        CompareType(where, oldS, newS, issues);

        var oldRequired = StringList(oldS, "required");
        foreach (var name in StringList(newS, "required").Except(oldRequired))
        {
            issues.Add($"{where}: property '{name}' became required.");
        }

        var oldProps = Dict(oldS, "properties");
        foreach (var (name, newProp) in Dict(newS, "properties"))
        {
            if (oldProps.TryGetValue(name, out var oldProp))
            {
                CompareRequest($"{where}.{name}", (Dictionary<string, object?>)oldProp!, (Dictionary<string, object?>)newProp!, oldDoc, newDoc, issues, depth + 1);
            }
        }
    }

    private static void CompareResponse(string where, Dictionary<string, object?> oldS, Dictionary<string, object?> newS, Dictionary<string, object?> oldDoc, Dictionary<string, object?> newDoc, List<string> issues, int depth)
    {
        if (depth > MaxDepth)
        {
            return;
        }

        oldS = Resolve(oldS, oldDoc);
        newS = Resolve(newS, newDoc);
        CompareType(where, oldS, newS, issues);

        var oldEnum = StringList(oldS, "enum");
        foreach (var value in oldEnum.Except(StringList(newS, "enum")).Where(_ => StringList(newS, "enum").Count > 0))
        {
            issues.Add($"{where}: enum value '{value}' was removed.");
        }

        var newProps = Dict(newS, "properties");
        // A client may count on a required property being there. One that was removed altogether is reported below.
        foreach (var name in StringList(oldS, "required").Except(StringList(newS, "required")).Where(n => newProps.ContainsKey(n) || !Dict(oldS, "properties").ContainsKey(n)))
        {
            issues.Add($"{where}: property '{name}' is no longer required in the response.");
        }

        foreach (var (name, oldProp) in Dict(oldS, "properties"))
        {
            if (!newProps.TryGetValue(name, out var newProp))
            {
                issues.Add($"{where}: property '{name}' was removed from the response.");
                continue;
            }

            CompareResponse($"{where}.{name}", (Dictionary<string, object?>)oldProp!, (Dictionary<string, object?>)newProp!, oldDoc, newDoc, issues, depth + 1);
        }

        if (oldS.TryGetValue("items", out var oldItems) && newS.TryGetValue("items", out var newItems))
        {
            CompareResponse($"{where}[]", (Dictionary<string, object?>)oldItems!, (Dictionary<string, object?>)newItems!, oldDoc, newDoc, issues, depth + 1);
        }
    }

    private static void CompareType(string where, Dictionary<string, object?> oldS, Dictionary<string, object?> newS, List<string> issues)
    {
        if (TypeOf(oldS) is { } oldType && TypeOf(newS) is { } newType && oldType != newType)
        {
            issues.Add($"{where}: type changed from {oldType} to {newType}.");
        }
    }

    // OpenAPI 3.1 writes a value that may be null as a list of types; the order says nothing.
    private static string? TypeOf(Dictionary<string, object?> schema) => schema.GetValueOrDefault("type") switch
    {
        null => null,
        List<object?> list => string.Join('|', list.Select(t => t?.ToString()).Order(StringComparer.Ordinal)),
        var one => one.ToString(),
    };

    /// <summary>The parameters of a path item and its operation, references followed into the same or another file. A reference that cannot be followed is itself reported.</summary>
    private static Dictionary<(string Name, string In), bool> Parameters(string label, IReadOnlyList<Dictionary<string, object?>> holders, Dictionary<string, object?> doc, Func<string, string?>? files, List<string> issues)
    {
        var result = new Dictionary<(string, string), bool>();
        foreach (var holder in holders)
        {
            if (!holder.TryGetValue("parameters", out var list) || list is not List<object?> items)
            {
                continue;
            }

            foreach (var listed in items.OfType<Dictionary<string, object?>>())
            {
                var item = listed;
                if (listed.TryGetValue("$ref", out var reference))
                {
                    var target = reference?.ToString() ?? string.Empty;
                    var hash = target.IndexOf('#', StringComparison.Ordinal);
                    var holding = hash == 0 ? doc : hash > 0 && files?.Invoke(target[..hash]) is { } text ? Load(text) : null;
                    object? node = holding;
                    foreach (var part in hash >= 0 && holding is not null ? target[(hash + 1)..].Split('/', StringSplitOptions.RemoveEmptyEntries) : [])
                    {
                        node = (node as Dictionary<string, object?>)?.GetValueOrDefault(part);
                    }

                    if (node is not Dictionary<string, object?> found || !found.ContainsKey("name"))
                    {
                        issues.Add($"{label}: parameter reference '{target}' cannot be resolved.");
                        continue;
                    }

                    item = found;
                }

                if (item.TryGetValue("name", out var name))
                {
                    result[(name!.ToString()!, item.GetValueOrDefault("in")?.ToString() ?? string.Empty)] =
                        string.Equals(item.GetValueOrDefault("required")?.ToString(), "true", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        return result;
    }

    private static Dictionary<string, object?>? BodySchema(Dictionary<string, object?> holder)
    {
        var content = Dict(holder, "content");
        var first = content.Values.OfType<Dictionary<string, object?>>().FirstOrDefault();
        return first is not null && first.TryGetValue("schema", out var s) ? s as Dictionary<string, object?> : null;
    }

    // "null or this schema" is read as that schema with null among its types, so that what is behind it is compared and becoming nullable is a change.
    private static Dictionary<string, object?> Resolve(Dictionary<string, object?> schema, Dictionary<string, object?> doc)
    {
        foreach (var keyword in new[] { "oneOf", "anyOf" })
        {
            if (schema.GetValueOrDefault(keyword) is not List<object?> { Count: 2 } choices)
            {
                continue;
            }

            var others = choices.OfType<Dictionary<string, object?>>().Where(c => c.GetValueOrDefault("type")?.ToString() != "null").ToList();
            if (others.Count != 1)
            {
                continue;
            }

            var inner = new Dictionary<string, object?>(Follow(others[0], doc));
            var types = inner.GetValueOrDefault("type") as List<object?> ?? [inner.GetValueOrDefault("type") ?? "object"];
            inner["type"] = types.Contains("null") ? types : [.. types, "null"];
            return inner;
        }

        return Follow(schema, doc);
    }

    private static Dictionary<string, object?> Follow(Dictionary<string, object?> schema, Dictionary<string, object?> doc)
    {
        var current = schema;
        for (var hops = 0; hops < 8 && current.TryGetValue("$ref", out var refObj) && refObj is string reference && reference.StartsWith("#/", StringComparison.Ordinal); hops++)
        {
            object? node = doc;
            foreach (var part in reference[2..].Split('/'))
            {
                node = (node as Dictionary<string, object?>)?.GetValueOrDefault(part);
            }

            if (node is not Dictionary<string, object?> next)
            {
                break;
            }

            current = next;
        }

        return current;
    }

    private static Dictionary<string, object?> Dict(Dictionary<string, object?> parent, string key) =>
        parent.TryGetValue(key, out var v) && v is Dictionary<string, object?> d ? d : [];

    private static List<string> StringList(Dictionary<string, object?> parent, string key) =>
        parent.TryGetValue(key, out var v) && v is List<object?> l ? l.Select(x => x?.ToString() ?? string.Empty).ToList() : [];

    private static Dictionary<string, object?> Load(string yaml) =>
        Normalise(new DeserializerBuilder().Build().Deserialize<object>(yaml)) as Dictionary<string, object?> ?? [];

    // YamlDotNet yields Dictionary<object, object>; the diff works on string-keyed maps and lists.
    private static object? Normalise(object? node) => node switch
    {
        IDictionary<object, object> map => map.ToDictionary(kv => kv.Key.ToString()!, kv => Normalise(kv.Value)),
        List<object> list => list.Select(Normalise).ToList(),
        _ => node,
    };
}
