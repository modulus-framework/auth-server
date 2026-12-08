namespace Synvro.ResourceServer.Tests;

/// <summary>FR-OID-009, AS-OID-12: the ordinary check of an access token in an organization's API.</summary>
public sealed class TokenValidationTests
{
    private const string Orders = "https://orders.example";
    private readonly TestClock _clock = new();
    private readonly FakeIssuer _a = new("https://a.auth.example/");
    private readonly FakeIssuer _b = new("https://b.auth.example/");

    private ResourceServerTokenValidator Validator(Action<ResourceServerOptions>? configure = null)
    {
        var options = new ResourceServerOptions { Audience = Orders };
        options.Issuers.Add(_a.Issuer);
        configure?.Invoke(options);
        return new ResourceServerTokenValidator(options, new HttpClient(new Issuers(_a, _b)), _clock);
    }

    [Fact]
    [Trait("FR", "FR-OID-009")]
    [Trait("AS", "AS-OID-12")]
    public async Task A_token_of_the_configured_issuer_for_this_audience_is_accepted_with_its_claims()
    {
        var result = await Validator().ValidateAsync(_a.Token(_clock));

        Assert.True(result.IsValid, result.Error?.ToString());
        Assert.Equal("user-1", result.Principal!.FindFirst("sub")!.Value);
    }

    [Fact]
    [Trait("FR", "FR-OID-009")]
    [Trait("AS", "AS-OID-12")]
    public async Task A_token_signed_for_another_organization_is_refused_without_a_call_to_it()
    {
        var result = await Validator().ValidateAsync(_b.Token(_clock));

        Assert.Equal(TokenCheckError.UnknownIssuer, result.Error);
        Assert.Empty(_b.Requests);
    }

    [Fact]
    [Trait("FR", "FR-OID-009")]
    [Trait("AS", "AS-OID-12")]
    public async Task A_token_claiming_the_configured_issuer_but_signed_by_another_organizations_key_is_refused()
    {
        var result = await Validator().ValidateAsync(_a.Token(_clock, key: _b.SigningKey));

        Assert.Equal(TokenCheckError.InvalidSignature, result.Error);
    }

    [Fact]
    [Trait("FR", "FR-OID-009")]
    [Trait("AS", "AS-OID-12")]
    public async Task A_token_for_another_audience_is_refused()
    {
        var result = await Validator().ValidateAsync(_a.Token(_clock, audience: "https://billing.example"));

        Assert.Equal(TokenCheckError.WrongAudience, result.Error);
    }

    [Fact]
    [Trait("FR", "FR-OID-009")]
    [Trait("AS", "AS-OID-12")]
    public async Task An_expired_token_is_refused_once_past_the_clock_skew()
    {
        var validator = Validator();
        var token = _a.Token(_clock, lifetime: TimeSpan.FromMinutes(10));

        _clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(20));
        Assert.True((await validator.ValidateAsync(token)).IsValid);

        _clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(TokenCheckError.Expired, (await validator.ValidateAsync(token)).Error);
    }

    [Fact]
    [Trait("FR", "FR-OID-009")]
    [Trait("AS", "AS-OID-12")]
    public async Task A_token_with_a_bad_signature_is_refused()
    {
        var token = _a.Token(_clock);
        var parts = token.Split('.');
        var tampered = parts[0] + "." + parts[1] + "." + (parts[2][0] == 'A' ? 'B' : 'A') + parts[2][1..];

        Assert.Equal(TokenCheckError.InvalidSignature, (await Validator().ValidateAsync(tampered)).Error);
    }

    [Fact]
    [Trait("FR", "FR-OID-009")]
    [Trait("AS", "AS-OID-12")]
    public async Task An_id_token_or_anything_but_an_access_token_is_refused()
    {
        Assert.Equal(TokenCheckError.WrongType, (await Validator().ValidateAsync(_a.Token(_clock, type: "JWT"))).Error);
        Assert.Equal(TokenCheckError.Malformed, (await Validator().ValidateAsync("not-a-token")).Error);
    }

    [Fact]
    [Trait("FR", "FR-OID-009")]
    [Trait("AS", "AS-OID-12")]
    public async Task An_unknown_kid_reads_the_keys_once_more_and_a_rotated_key_is_then_accepted()
    {
        var validator = Validator();
        Assert.True((await validator.ValidateAsync(_a.Token(_clock))).IsValid);
        Assert.Equal(1, _a.Count("/connect/jwks"));

        // A key nobody published: one refresh, then refused; another unknown kid soon after does not read again.
        Assert.Equal(TokenCheckError.InvalidSignature, (await validator.ValidateAsync(_a.Token(_clock, key: FakeIssuer.NewKey("ghost-1")))).Error);
        Assert.Equal(2, _a.Count("/connect/jwks"));
        Assert.Equal(TokenCheckError.InvalidSignature, (await validator.ValidateAsync(_a.Token(_clock, key: FakeIssuer.NewKey("ghost-2")))).Error);
        Assert.Equal(2, _a.Count("/connect/jwks"));

        // The issuer rotates: past the refresh interval the new kid is read and accepted.
        _clock.Advance(ResourceServerTokenValidator.KeyRefreshInterval);
        _a.Rotate("k2");
        Assert.True((await validator.ValidateAsync(_a.Token(_clock))).IsValid);
        Assert.Equal(3, _a.Count("/connect/jwks"));
    }

    [Fact]
    [Trait("FR", "FR-OID-009")]
    [Trait("AS", "AS-OID-12")]
    public async Task Keys_whose_discovery_document_names_another_issuer_are_not_used()
    {
        _a.AnnouncedIssuer = _b.Issuer;

        Assert.Equal(TokenCheckError.KeysUnavailable, (await Validator().ValidateAsync(_a.Token(_clock))).Error);
        Assert.Equal(0, _a.Count("/connect/jwks"));
    }

    [Fact]
    [Trait("FR", "FR-OID-009")]
    [Trait("AS", "AS-OID-12")]
    public void A_wrong_configuration_fails_at_start_up()
    {
        var http = new HttpClient(new Issuers());
        Assert.Throws<ArgumentException>(() => new ResourceServerTokenValidator(new ResourceServerOptions { Audience = Orders }, http));
        var noAudience = new ResourceServerOptions();
        noAudience.Issuers.Add(_a.Issuer);
        Assert.Throws<ArgumentException>(() => new ResourceServerTokenValidator(noAudience, http));
        var plainHttp = new ResourceServerOptions { Audience = Orders };
        plainHttp.Issuers.Add("http://a.auth.example/");
        Assert.Throws<ArgumentException>(() => new ResourceServerTokenValidator(plainHttp, http));
    }
}
