using Synvro.Modules.ManagementApi.Domain;

namespace Synvro.ManagementApi.Tests;

/// <summary>FR-API-005: a webhook goes to an https address without credentials, and subscribes to named events only (deny by default, no wildcard).</summary>
[Trait("FR", "FR-API-005")]
public sealed class WebhookRulesTests
{
    private static readonly string[] Events = ["user.created"];

    [Theory]
    [InlineData("https://hooks.example.com/synvro?tenant=a", true)]
    [InlineData("https://hooks.example.com:8443/in", true)]
    [InlineData("http://hooks.example.com/in", false)]
    [InlineData("https://user:password@hooks.example.com/in", false)]
    [InlineData("https://hooks.example.com/in#part", false)]
    [InlineData("https://localhost/in", false)]
    [InlineData("https://app.localhost/in", false)]
    [InlineData("/in", false)]
    [InlineData("not an address", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void The_address_is_https_without_credentials_fragment_or_localhost(string? url, bool accepted) =>
        Assert.Equal(accepted, WebhookRules.Check(url, Events).IsSuccess);

    [Fact]
    public void An_address_longer_than_2000_characters_is_refused() =>
        Assert.True(WebhookRules.Check("https://hooks.example.com/" + new string('a', 2000), Events).IsFailure);

    [Fact]
    public void Events_are_known_names_kept_once_in_order()
    {
        var checkedRules = WebhookRules.Check("https://hooks.example.com/in", ["user.updated", "user.created", "user.updated"]);

        Assert.Equal(["user.created", "user.updated"], checkedRules.Value.Events);
    }

    [Theory]
    [InlineData("user.*")]
    [InlineData("*")]
    [InlineData("organization.provisioning_requested")]
    [InlineData("organization.owner_recovery_requested")]
    [InlineData("User.Created")]
    [InlineData("")]
    public void An_unknown_internal_or_wildcard_event_is_refused(string name) =>
        Assert.Equal("webhook.event_unknown", WebhookRules.Check("https://hooks.example.com/in", ["user.created", name]).Error.Code);

    [Fact]
    public void At_least_one_event_is_required()
    {
        Assert.Equal("webhook.events_required", WebhookRules.Check("https://hooks.example.com/in", []).Error.Code);
        Assert.Equal("webhook.events_required", WebhookRules.Check("https://hooks.example.com/in", null).Error.Code);
    }
}
