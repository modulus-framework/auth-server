using Synvro.Modules.OidcFederation.Domain;

namespace Synvro.Modules.OidcFederation.Tests;

/// <summary>FR-FED-001: what a provider registration may say (spec 014 section 9).</summary>
[Trait("FR", "FR-FED-001")]
[Trait("AS", "AS-FED-01")]
public sealed class IdentityProviderTests
{
    private static ProviderDefinition Valid => new("corp", "Corp sign-in", "oidc", "https://login.corp.example", "client-1", null, null);

    [Fact]
    public void A_provider_gets_openid_and_the_safest_first_login_policy_by_default()
    {
        var provider = IdentityProvider.Create(Guid.CreateVersion7(), Valid).Value;

        Assert.Equal(["openid", "email", "profile"], provider.Scopes);
        Assert.Equal(FirstLoginPolicy.Deny, provider.FirstLoginPolicy);
        Assert.True(provider.Enabled);
        Assert.Equal("https://login.corp.example/.well-known/openid-configuration", provider.DiscoveryUrl);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Corp")]
    [InlineData("a/b")]
    [InlineData("-a")]
    public void An_alias_is_a_short_lower_case_name(string alias) =>
        Assert.Equal("idp.alias_invalid", IdentityProvider.Create(Guid.CreateVersion7(), Valid with { Alias = alias }).Error.Code);

    [Theory]
    [InlineData("http://login.corp.example")]
    [InlineData("https://user@login.corp.example")]
    [InlineData("https://login.corp.example/?a=b")]
    [InlineData("https://login.corp.example/#x")]
    [InlineData("login.corp.example")]
    [InlineData(null)]
    public void The_issuer_is_a_plain_https_address(string? issuer) =>
        Assert.Equal("idp.issuer_invalid", IdentityProvider.Create(Guid.CreateVersion7(), Valid with { Issuer = issuer }).Error.Code);

    [Fact]
    public void Google_has_its_own_issuer_and_no_other()
    {
        Assert.Equal("https://accounts.google.com", IdentityProvider.Create(Guid.CreateVersion7(), Valid with { Type = "google", Issuer = null }).Value.Issuer);
        Assert.Equal("idp.issuer_invalid", IdentityProvider.Create(Guid.CreateVersion7(), Valid with { Type = "google" }).Error.Code);
    }

    [Theory]
    [InlineData("https://login.microsoftonline.com/common/v2.0")]
    [InlineData("https://login.microsoftonline.com/organizations/v2.0")]
    [InlineData("https://login.microsoftonline.com/consumers/v2.0")]
    public void Entra_needs_the_issuer_of_one_tenant(string issuer) =>
        Assert.Equal("idp.issuer_invalid", IdentityProvider.Create(Guid.CreateVersion7(), Valid with { Type = "entra", Issuer = issuer }).Error.Code);

    [Fact]
    public void Openid_is_always_asked_for()
    {
        var provider = IdentityProvider.Create(Guid.CreateVersion7(), Valid with { Scopes = ["email"] }).Value;
        Assert.Equal(["openid", "email"], provider.Scopes);
    }

    [Theory]
    [InlineData("saml", null, "idp.type_invalid")]
    [InlineData("oidc", "trust-email", "idp.first_login_policy_invalid")]
    public void Unknown_types_and_policies_are_refused(string type, string? policy, string code) =>
        Assert.Equal(code, IdentityProvider.Create(Guid.CreateVersion7(), Valid with { Type = type, FirstLoginPolicy = policy }).Error.Code);

    [Fact]
    public void Discovery_must_name_the_same_issuer_and_https_endpoints_and_support_the_code_flow()
    {
        var provider = IdentityProvider.Create(Guid.CreateVersion7(), Valid).Value;
        var good = new ProviderMetadata("https://login.corp.example", "https://login.corp.example/a", "https://login.corp.example/t", "https://login.corp.example/k", null,
            ["code"], ["S256"], ["RS256"], null);

        Assert.True(provider.Check(good).IsSuccess);
        Assert.Equal("idp.discovery_issuer_mismatch", provider.Check(good with { Issuer = "https://evil.example" }).Error.Code);
        Assert.Equal("idp.discovery_invalid", provider.Check(good with { TokenEndpoint = "http://login.corp.example/t" }).Error.Code);
        Assert.Equal("idp.discovery_invalid", provider.Check(good with { JwksUri = null }).Error.Code);
        Assert.Equal("idp.discovery_unsupported", provider.Check(good with { ResponseTypes = ["id_token"] }).Error.Code);
        Assert.Equal("idp.discovery_unsupported", provider.Check(good with { CodeChallengeMethods = ["plain"] }).Error.Code);
        Assert.Equal("idp.discovery_unsupported", provider.Check(good with { IdTokenAlgorithms = ["HS256", "none"] }).Error.Code);
    }
}
