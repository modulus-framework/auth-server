using System.Text.Json;
using Synvro.Modules.Authorization.Domain;

namespace Synvro.Authorization.Tests;

/// <summary>FR-AZ-003 and FR-AZ-005: the pure policy engine (ADR-008, authorization-model.md).</summary>
[Trait("FR", "FR-AZ-003")]
public class PolicyEngineTests
{
    private static readonly Guid Org = Guid.Parse("0192f000-0000-7000-8000-00000000000a");
    private static readonly Guid Other = Guid.Parse("0192f000-0000-7000-8000-00000000000b");

    private static string Json(string condition, string effect = "allow", string id = "p1") =>
        $$"""{"schema":1,"id":"{{id}}","effect":"{{effect}}","target":{"permissions":["orders.read"],"resources":["orders"]},"condition":{{condition}}}""";

    private const string SameDepartment = """{"eq":[{"attr":"subject.department_id"},{"attr":"resource.department_id"}]}""";

    private static PolicyDefinition Policy(string condition, string effect = "allow", string id = "p1")
    {
        var parsed = PolicyDefinition.Parse(Json(condition, effect, id), Org);
        Assert.True(parsed.IsSuccess, parsed.IsFailure ? parsed.Error.Message : null);
        return parsed.Value;
    }

    private static Dictionary<string, JsonElement> Attributes(params (string Name, object Value)[] values) =>
        values.ToDictionary(v => v.Name, v => JsonSerializer.SerializeToElement(v.Value), StringComparer.Ordinal);

    private static PolicyVerdict Evaluate(IReadOnlyList<PolicyDefinition> policies, params (string Name, object Value)[] attributes) =>
        PolicyEngine.Evaluate(policies, new PolicyRequest(Org, "orders.read", "orders", Attributes(attributes)), TimeProvider.System);

    [Theory]
    [Trait("AS", "AS-AZ-05")]
    [InlineData("sales", "sales", PolicyDecision.Allow)]
    [InlineData("sales", "hr", PolicyDecision.Deny)]
    [InlineData("sales", null, PolicyDecision.Deny)]
    [InlineData(null, null, PolicyDecision.Deny)]
    public void The_same_department_is_allowed_and_anything_else_denied(string? subject, string? resource, PolicyDecision expected)
    {
        var attributes = new List<(string, object)>();
        if (subject is not null)
        {
            attributes.Add(("subject.department_id", subject));
        }

        if (resource is not null)
        {
            attributes.Add(("resource.department_id", resource));
        }

        Assert.Equal(expected, Evaluate([Policy(SameDepartment)], [.. attributes]).Decision);
    }

    [Fact]
    [Trait("AS", "AS-AZ-06")]
    public void A_deny_that_matches_wins_over_an_allow()
    {
        var verdict = Evaluate(
            [Policy(SameDepartment), Policy("""{"eq":[{"attr":"resource.locked"},true]}""", "deny", "locked")],
            ("subject.department_id", "a"), ("resource.department_id", "a"), ("resource.locked", true));

        Assert.Equal(PolicyDecision.Deny, verdict.Decision);
        Assert.Equal(["locked"], verdict.Policies);
    }

    /// <summary>A caller must not get past a deny policy by leaving out the attribute it reads, also through <c>not</c> or <c>ne</c>.</summary>
    [Theory]
    [Trait("AS", "AS-AZ-05")]
    [InlineData("""{"eq":[{"attr":"resource.locked"},true]}""", "deny", PolicyDecision.Deny)]
    [InlineData("""{"not":{"eq":[{"attr":"resource.locked"},true]}}""", "allow", PolicyDecision.Deny)]
    [InlineData("""{"ne":[{"attr":"resource.locked"},true]}""", "allow", PolicyDecision.Deny)]
    [InlineData("""{"not":{"exists":{"attr":"resource.locked"}}}""", "allow", PolicyDecision.Allow)]
    [InlineData("""{"any":[{"eq":[{"attr":"resource.locked"},true]},{"eq":[1,1]}]}""", "allow", PolicyDecision.Allow)]
    public void A_missing_attribute_never_helps_the_caller(string condition, string effect, PolicyDecision expected) =>
        Assert.Equal(expected, Evaluate([Policy(condition, effect)]).Decision);

    private static readonly string[] Amr = ["pwd", "mfa"];

    [Theory]
    [InlineData("""{"in":[{"attr":"subject.level"},[1,2,3]]}""", true)]
    [InlineData("""{"contains":[{"attr":"context.amr"},"mfa"]}""", true)]
    [InlineData("""{"gt":[{"attr":"subject.level"},1]}""", true)]
    [InlineData("""{"gte":[{"attr":"subject.level"},2]}""", true)]
    [InlineData("""{"lt":[{"attr":"subject.level"},2]}""", false)]
    [InlineData("""{"lte":[{"attr":"context.time"},"2027-01-15T12:00:00Z"]}""", true)]
    [InlineData("""{"eq":[{"attr":"subject.level"},"2"]}""", false)]
    [InlineData("""{"within":[{"attr":"context.time"},"15:00","17:00","Asia/Dhaka"]}""", true)]
    [InlineData("""{"within":[{"attr":"context.time"},"17:00","15:00","Asia/Dhaka"]}""", false)]
    [InlineData("""{"within":[{"attr":"context.time"},"22:00","11:00","UTC"]}""", true)]
    public void Each_operator_compares_values_of_one_type(string condition, bool allowed)
    {
        var verdict = Evaluate([Policy(condition)], ("subject.level", 2), ("context.amr", Amr), ("context.time", "2027-01-15T10:00:00Z"));

        Assert.Equal(allowed ? PolicyDecision.Allow : PolicyDecision.Deny, verdict.Decision);
    }

    [Fact]
    public void Policies_for_another_permission_or_resource_do_not_apply()
    {
        var verdict = PolicyEngine.Evaluate([Policy(SameDepartment)], new PolicyRequest(Org, "orders.read", "invoices", Attributes()), TimeProvider.System);

        Assert.Equal(PolicyDecision.NotApplicable, verdict.Decision);
        Assert.Equal(PolicyDecision.NotApplicable, Evaluate([Policy("""{"eq":[1,2]}""", "deny")]).Decision);
    }

    [Theory]
    [Trait("AS", "AS-AZ-08")]
    [InlineData("""{"all":[]}""")]
    [InlineData("""{"eq":[1]}""")]
    [InlineData("""{"eq":[1,1],"ne":[1,2]}""")]
    [InlineData("""{"eq":[1,1],"eq":[1,2]}""")]
    [InlineData("""{"matches":[{"attr":"subject.name"},".*"]}""")]
    [InlineData("""{"eq":[{"attr":"secret.value"},1]}""")]
    [InlineData("""{"eq":[{"attr":"subject.a","x":1},1]}""")]
    [InlineData("""{"within":[{"attr":"context.time"},"08:00","18:00","Mars/Olympus"]}""")]
    [InlineData("""{"gte":[{"attr":"context.acr"},"mfa"]}""")]
    public void A_condition_outside_the_closed_form_is_rejected(string condition) => AssertRejected(Json(condition));

    [Fact]
    [Trait("AS", "AS-AZ-08")]
    public void Too_deep_too_large_or_too_many_values_are_rejected()
    {
        var deep = "{\"eq\":[1,1]}";
        for (var i = 0; i < PolicyDefinition.MaxDepth; i++)
        {
            deep = $"{{\"not\":{deep}}}";
        }

        AssertRejected(Json(deep));
        AssertRejected(Json($"{{\"all\":[{string.Join(',', Enumerable.Repeat("{\"eq\":[1,1]}", PolicyDefinition.MaxNodes))}]}}"));
        AssertRejected(Json($"{{\"in\":[1,[{string.Join(',', Enumerable.Range(0, PolicyDefinition.MaxValues + 1))}]]}}"));
        AssertRejected(Json($"{{\"eq\":[\"{new string('a', PolicyDefinition.MaxBytes)}\",1]}}"));
    }

    private sealed class Slow : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks += TimeSpan.FromMilliseconds(30).Ticks;
    }

    [Fact]
    [Trait("AS", "AS-AZ-08")]
    public void An_evaluation_over_its_time_budget_is_denied()
    {
        var verdict = PolicyEngine.Evaluate(
            [Policy("""{"all":[{"eq":[1,1]},{"eq":[2,2]}]}""")], new PolicyRequest(Org, "orders.read", "orders", Attributes()), new Slow());

        Assert.Equal((PolicyDecision.Deny, "time_budget_exceeded"), (verdict.Decision, verdict.Reason));
    }

    [Fact]
    [Trait("FR", "FR-AZ-005")]
    [Trait("AS", "AS-AZ-10")]
    public void Another_organizations_resource_is_denied_whatever_the_policies_say_and_a_policy_cannot_name_one()
    {
        var open = Policy("""{"eq":[1,1]}""");

        var verdict = Evaluate([open], ("resource.organization_id", Other.ToString()));

        Assert.Equal((PolicyDecision.Deny, "organization_mismatch"), (verdict.Decision, verdict.Reason));
        Assert.Equal((PolicyDecision.Deny, "organization_mismatch"), (Evaluate([], ("subject.organization_id", Other.ToString())).Decision, "organization_mismatch"));
        Assert.Equal(PolicyDecision.Allow, Evaluate([open], ("resource.organization_id", Org.ToString().ToUpperInvariant())).Decision);
        AssertRejected(Json($$"""{"eq":[{"attr":"resource.organization_id"},"{{Other}}"]}"""));
        AssertRejected(Json($$"""{"in":[{"attr":"resource.owner_organization_id"},["{{Org}}","{{Other}}"]]}"""));
        Policy($$"""{"eq":[{"attr":"resource.organization_id"},"{{Org}}"]}""");
    }

    [Theory]
    [InlineData("""{"schema":2,"id":"p","effect":"allow","target":{"permissions":["a.b"],"resources":["a"]},"condition":{"eq":[1,1]}}""")]
    [InlineData("""{"schema":1,"id":"p","effect":"permit","target":{"permissions":["a.b"],"resources":["a"]},"condition":{"eq":[1,1]}}""")]
    [InlineData("""{"schema":1,"id":"p","effect":"allow","target":{"permissions":[],"resources":["a"]},"condition":{"eq":[1,1]}}""")]
    [InlineData("""{"schema":1,"id":"p","effect":"allow","target":{"permissions":["a.*"],"resources":["a"]},"condition":{"eq":[1,1]}}""")]
    [InlineData("""{"schema":1,"id":"p","effect":"allow","target":{"permissions":["a.b"],"resources":["a"]}}""")]
    [InlineData("""{"schema":1,"id":"p","effect":"allow","target":{"permissions":["a.b"],"resources":["a"]},"condition":{"eq":[1,1]},"script":"x"}""")]
    [InlineData("not json")]
    public void A_definition_outside_the_schema_is_rejected(string json) => AssertRejected(json);

    private static void AssertRejected(string json)
    {
        var parsed = PolicyDefinition.Parse(json, Org);
        Assert.True(parsed.IsFailure, json);
        Assert.Equal("policy.invalid", parsed.Error.Code);
    }
}
