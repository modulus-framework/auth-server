using System.Globalization;
using System.Text;
using System.Text.Json;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.Authorization.Domain;

public enum PolicyEffect
{
    Allow,
    Deny,
}

/// <summary>
/// A validated ABAC policy (FR-AZ-003; ADR-008: a typed condition tree with a closed set of operators, no code). Only <see cref="Parse"/> makes one, so an instance is within the limits.
/// </summary>
public sealed class PolicyDefinition
{
    public const int MaxDepth = 8;
    public const int MaxNodes = 100;
    public const int MaxValues = 100;
    public const int MaxBytes = 16 * 1024;

    private static readonly string[] Namespaces = ["subject.", "resource.", "context."];

    private PolicyDefinition(string id, PolicyEffect effect, IReadOnlySet<string> permissions, IReadOnlySet<string> resources, Condition condition) =>
        (Id, Effect, Permissions, Resources, Root) = (id, effect, permissions, resources, condition);

    public string Id { get; }

    public PolicyEffect Effect { get; }

    public IReadOnlySet<string> Permissions { get; }

    public IReadOnlySet<string> Resources { get; }

    internal Condition Root { get; }

    public bool Targets(string permission, string resourceType) => Permissions.Contains(permission) && Resources.Contains(resourceType);

    /// <summary>Reads a definition of the organization; <c>policy.invalid</c> with what is wrong otherwise. A policy cannot name another organization (FR-AZ-005).</summary>
    public static Result<PolicyDefinition> Parse(string json, Guid organization)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes)
        {
            return Invalid($"A definition is at most {MaxBytes} bytes.");
        }

        try
        {
            // The reader's own depth limit leaves room for the operand arrays around the deepest condition.
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = (MaxDepth * 2) + 8 });
            var reader = new Reader(organization);
            var root = Properties(document.RootElement, "schema", "id", "effect", "target", "condition");
            if (root["schema"].ValueKind != JsonValueKind.Number || !root["schema"].TryGetInt32(out var schema) || schema != 1)
            {
                throw new FormatException("'schema' is 1.");
            }

            var effect = Text(root["effect"], "effect") switch
            {
                "allow" => PolicyEffect.Allow,
                "deny" => PolicyEffect.Deny,
                _ => throw new FormatException("'effect' is allow or deny."),
            };
            var target = Properties(root["target"], "permissions", "resources");
            return Result.Success(new PolicyDefinition(
                Text(root["id"], "id"), effect, Names(target["permissions"], "target.permissions"), Names(target["resources"], "target.resources"), reader.Condition(root["condition"], 1)));
        }
        catch (JsonException)
        {
            return Invalid("The definition is not valid JSON, repeats a name, or is nested too deeply.");
        }
        catch (FormatException problem)
        {
            return Invalid(problem.Message);
        }
    }

    private static Result<PolicyDefinition> Invalid(string message) => Result.Failure<PolicyDefinition>(Error.Validation("policy.invalid", message));

    private static Dictionary<string, JsonElement> Properties(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object || element.EnumerateObject().Count() != names.Length || !names.All(n => element.TryGetProperty(n, out _)))
        {
            throw new FormatException($"Expected an object with exactly: {string.Join(", ", names)}.");
        }

        return element.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.String && element.GetString() is { Length: > 0 and <= 100 } text && !text.Any(char.IsControl)
            ? text
            : throw new FormatException($"'{name}' is a text of 1 to 100 characters.");

    /// <summary>No wildcards: each permission and resource type is named.</summary>
    private static HashSet<string> Names(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() is 0 or > MaxValues)
        {
            throw new FormatException($"'{name}' lists 1 to {MaxValues} names.");
        }

        var names = element.EnumerateArray().Select(e => Text(e, name)).ToHashSet(StringComparer.Ordinal);
        return names.Any(n => n.Contains('*', StringComparison.Ordinal)) ? throw new FormatException($"'{name}' has no wildcards.") : names;
    }

    private sealed class Reader(Guid organization)
    {
        private int _nodes;

        public Condition Condition(JsonElement element, int depth)
        {
            if (depth > MaxDepth || ++_nodes > MaxNodes)
            {
                throw new FormatException($"A condition is at most {MaxDepth} deep and has at most {MaxNodes} parts.");
            }

            if (element.ValueKind != JsonValueKind.Object || element.EnumerateObject().Count() != 1)
            {
                throw new FormatException("A condition is an object with one operator.");
            }

            var (op, body) = element.EnumerateObject().Select(p => (p.Name, p.Value)).Single();
            switch (op)
            {
                case "all" or "any":
                    if (body.ValueKind != JsonValueKind.Array || body.GetArrayLength() == 0)
                    {
                        throw new FormatException($"'{op}' takes a list of conditions.");
                    }

                    return new Group(op == "all", [.. body.EnumerateArray().Select(c => Condition(c, depth + 1))]);
                case "not":
                    return new Negation(Condition(body, depth + 1));
                case "exists":
                    return Operand(body) is { Attribute: { } name } ? new Exists(name) : throw new FormatException("'exists' takes an attribute.");
                case "within":
                    return Window(body);
                case "eq" or "ne" or "in" or "contains" or "gt" or "gte" or "lt" or "lte":
                    if (body.ValueKind != JsonValueKind.Array || body.GetArrayLength() != 2)
                    {
                        throw new FormatException($"'{op}' takes two values.");
                    }

                    var (left, right) = (Operand(body[0]), Operand(body[1]));
                    OwnOrganizationOnly(left, right);
                    OwnOrganizationOnly(right, left);
                    if (op is "gt" or "gte" or "lt" or "lte" && !(Orderable(left) && Orderable(right)))
                    {
                        throw new FormatException($"'{op}' compares numbers or ISO-8601 times. Named levels have no order; test a method with 'contains' on context.amr.");
                    }

                    return new Comparison(op, left, right);
                default:
                    throw new FormatException($"'{op}' is not an operator.");
            }
        }

        private static bool Orderable(Operand operand) =>
            operand.Literal is not { } literal || literal.ValueKind == JsonValueKind.Number || PolicyEngine.Instant(literal) is not null;

        private void OwnOrganizationOnly(Operand attribute, Operand other)
        {
            if (attribute.Attribute?.EndsWith("organization_id", StringComparison.Ordinal) != true || other.Literal is not { } literal)
            {
                return;
            }

            var values = literal.ValueKind == JsonValueKind.Array ? literal.EnumerateArray().ToArray() : [literal];
            if (!values.All(v => v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out var id) && id == organization))
            {
                throw new FormatException("A policy can name no organization but its own.");
            }
        }

        private static Operand Operand(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                var name = Text(Properties(element, "attr")["attr"], "attr");
                return Namespaces.Any(n => name.StartsWith(n, StringComparison.Ordinal) && name.Length > n.Length)
                    ? new Operand(name, null)
                    : throw new FormatException("An attribute starts with subject., resource. or context.");
            }

            var valid = IsScalar(element)
                || (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() <= MaxValues && element.EnumerateArray().All(IsScalar));
            return valid ? new Operand(null, element.Clone()) : throw new FormatException($"A value is a text, a number, true, false or a list of at most {MaxValues} of them.");
        }

        private static bool IsScalar(JsonElement element) => element.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False;

        private static Within Window(JsonElement body)
        {
            if (body.ValueKind == JsonValueKind.Array && body.GetArrayLength() == 4 && Operand(body[0]) is { Attribute: { } attribute }
                && Time(body[1]) is { } from && Time(body[2]) is { } to && from != to
                && TimeZoneInfo.TryFindSystemTimeZoneById(Text(body[3], "within time zone"), out var zone))
            {
                return new Within(attribute, from, to, zone);
            }

            throw new FormatException("'within' takes an attribute, two different times as HH:mm and a time zone.");
        }

        private static TimeOnly? Time(JsonElement element) =>
            element.ValueKind == JsonValueKind.String && TimeOnly.TryParseExact(element.GetString(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;
    }
}

internal abstract record Condition;

internal sealed record Group(bool All, IReadOnlyList<Condition> Parts) : Condition;

internal sealed record Negation(Condition Part) : Condition;

internal sealed record Exists(string Attribute) : Condition;

internal sealed record Within(string Attribute, TimeOnly From, TimeOnly To, TimeZoneInfo Zone) : Condition;

internal sealed record Comparison(string Operator, Operand Left, Operand Right) : Condition;

/// <summary>An attribute of the request, or a value written in the policy.</summary>
internal sealed record Operand(string? Attribute, JsonElement? Literal);

public enum PolicyDecision
{
    /// <summary>No policy has a say: what RBAC decided stands.</summary>
    NotApplicable,
    Allow,
    Deny,
}

/// <summary>Attributes are named as policies name them, e.g. <c>resource.department_id</c>.</summary>
public sealed record PolicyRequest(Guid Organization, string Permission, string ResourceType, IReadOnlyDictionary<string, JsonElement> Attributes);

/// <summary><paramref name="Reason"/> is a stable code; <paramref name="Policies"/> are those that decided.</summary>
public sealed record PolicyVerdict(PolicyDecision Decision, string Reason, IReadOnlyList<string> Policies);

/// <summary>
/// The pure evaluation (no I/O, deterministic for its input). A condition is true, false or unknown: unknown when an attribute is missing or of another type. An allow policy applies
/// only when its condition is true, a deny policy whenever it is not false, so leaving an attribute out never helps the caller. Deny wins. When allow policies target the request and
/// none applies, the answer is deny. This does not replace the RBAC check, which comes before it.
/// </summary>
public static class PolicyEngine
{
    public static readonly TimeSpan TimeBudget = TimeSpan.FromMilliseconds(50);

    public static PolicyVerdict Evaluate(IReadOnlyList<PolicyDefinition> policies, PolicyRequest request, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(policies);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(time);

        // The organization guard is outside every policy and cannot be overridden.
        foreach (var name in (string[])["subject.organization_id", "resource.organization_id"])
        {
            if (request.Attributes.TryGetValue(name, out var value)
                && !(value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id) && id == request.Organization))
            {
                return new(PolicyDecision.Deny, "organization_mismatch", []);
            }
        }

        var started = time.GetTimestamp();
        var run = new Run(request.Attributes, () => time.GetElapsedTime(started) > TimeBudget);
        var targeting = policies.Where(p => p.Targets(request.Permission, request.ResourceType)).OrderBy(p => p.Id, StringComparer.Ordinal).ToList();
        var results = targeting.Select(p => (Policy: p, Result: run.Evaluate(p.Root))).ToList();
        if (run.OutOfTime)
        {
            return new(PolicyDecision.Deny, "time_budget_exceeded", []);
        }

        var denying = results.Where(r => r.Policy.Effect == PolicyEffect.Deny && r.Result != false).Select(r => r.Policy.Id).ToList();
        if (denying.Count > 0)
        {
            return new(PolicyDecision.Deny, "denied_by_policy", denying);
        }

        var allowing = results.Where(r => r.Policy.Effect == PolicyEffect.Allow && r.Result == true).Select(r => r.Policy.Id).ToList();
        if (allowing.Count > 0)
        {
            return new(PolicyDecision.Allow, "allowed_by_policy", allowing);
        }

        return targeting.Any(p => p.Effect == PolicyEffect.Allow)
            ? new(PolicyDecision.Deny, "no_policy_allows", [])
            : new(PolicyDecision.NotApplicable, "no_policy_applies", []);
    }

    internal static DateTimeOffset? Instant(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: >= 20 } text && text[10] == 'T'
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var instant)
        && (text.EndsWith('Z') || text[^6] is '+' or '-')
            ? instant
            : null;

    private sealed class Run(IReadOnlyDictionary<string, JsonElement> attributes, Func<bool> expired)
    {
        public bool OutOfTime { get; private set; }

        /// <summary>Null is unknown.</summary>
        public bool? Evaluate(Condition condition)
        {
            if (OutOfTime || (OutOfTime = expired()))
            {
                return null;
            }

            switch (condition)
            {
                case Group group:
                    var parts = group.Parts.Select(Evaluate).ToList();
                    var decisive = !group.All; // one false settles 'all', one true settles 'any'
                    return parts.Contains(decisive) ? decisive : parts.Contains(null) ? null : !decisive;
                case Negation negation:
                    return !Evaluate(negation.Part);
                case Exists exists:
                    return Find(exists.Attribute) is not null;
                case Within window:
                    if (Find(window.Attribute) is not { } at || Instant(at) is not { } instant)
                    {
                        return null;
                    }

                    var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, window.Zone).DateTime);
                    return local.IsBetween(window.From, window.To);
                case Comparison comparison:
                    return Value(comparison.Left) is { } left && Value(comparison.Right) is { } right ? Compare(comparison.Operator, left, right) : null;
                default:
                    return null;
            }
        }

        private JsonElement? Find(string name) =>
            attributes.TryGetValue(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? value : null;

        private JsonElement? Value(Operand operand) => operand.Attribute is { } name ? Find(name) : operand.Literal;

        private static bool? Compare(string op, JsonElement left, JsonElement right) => op switch
        {
            "eq" => Same(left, right),
            "ne" => !Same(left, right),
            "in" => In(left, right),
            "contains" => In(right, left),
            _ => Order(left, right) is not { } order ? null : op switch { "gt" => order > 0, "gte" => order >= 0, "lt" => order < 0, _ => order <= 0 },
        };

        private static bool? Same(JsonElement left, JsonElement right) => (left.ValueKind, right.ValueKind) switch
        {
            (JsonValueKind.String, JsonValueKind.String) => string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal),
            (JsonValueKind.Number, JsonValueKind.Number) => left.TryGetDecimal(out var a) && right.TryGetDecimal(out var b) ? a == b : null,
            (JsonValueKind.True or JsonValueKind.False, JsonValueKind.True or JsonValueKind.False) => left.ValueKind == right.ValueKind,
            _ => null,
        };

        private static bool? In(JsonElement value, JsonElement list)
        {
            if (list.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var matches = list.EnumerateArray().Select(item => Same(value, item)).ToList();
            return matches.Contains(true) ? true : matches.Contains(null) ? null : false;
        }

        private static int? Order(JsonElement left, JsonElement right)
        {
            if (left.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number)
            {
                return left.TryGetDecimal(out var a) && right.TryGetDecimal(out var b) ? a.CompareTo(b) : null;
            }

            return Instant(left) is { } x && Instant(right) is { } y ? x.CompareTo(y) : null;
        }
    }
}
