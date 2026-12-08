using System.Net;

namespace Synvro.ResourceServer.Tests;

/// <summary>FR-OID-010 (owner decision 2026-12-06, option B): a sensitive operation asks introspection; 30 s positive cache capped at exp; fail closed.</summary>
public sealed class SensitiveOperationTests
{
    private const string Orders = "https://orders.example";
    private static readonly string[] Billing = ["https://billing.example"];
    private readonly TestClock _clock = new();
    private readonly FakeIssuer _a = new("https://a.auth.example/");
    private readonly FakeIssuer _b = new("https://b.auth.example/");

    private ResourceServerTokenValidator Validator(RevocationCheck check = RevocationCheck.Introspect, TimeSpan? timeout = null)
    {
        var options = new ResourceServerOptions { Audience = Orders, RevocationCheck = check, ClientId = "orders-api", ClientSecret = "s3cret" };
        options.Issuers.Add(_a.Issuer);
        if (timeout is { } t)
        {
            options.IntrospectionTimeout = t;
        }

        return new ResourceServerTokenValidator(options, new HttpClient(new Issuers(_a, _b)), _clock);
    }

    private int Introspections => _a.Count("/connect/introspect");

    [Fact]
    [Trait("FR", "FR-OID-010")]
    [Trait("AS", "AS-OID-18")]
    public async Task A_token_ended_at_the_issuer_is_refused_for_a_sensitive_operation_and_still_passes_the_ordinary_check()
    {
        var validator = Validator();
        var token = _a.Token(_clock);
        _a.Introspection = _ => Task.FromResult(FakeIssuer.Json(new { active = false }));

        Assert.Equal(TokenCheckError.Inactive, (await validator.ValidateSensitiveAsync(token)).Error);
        Assert.True((await validator.ValidateAsync(token)).IsValid);
        Assert.Equal(1, Introspections);
        Assert.Equal("Basic " + Convert.ToBase64String("orders-api:s3cret"u8.ToArray()), _a.LastIntrospectionAuthorization);
    }

    [Fact]
    [Trait("FR", "FR-OID-010")]
    [Trait("AS", "AS-OID-18")]
    public async Task An_active_answer_for_another_audience_is_refused()
    {
        _a.Introspection = _ => Task.FromResult(FakeIssuer.Json(new { active = true, aud = Billing }));

        Assert.Equal(TokenCheckError.Inactive, (await Validator().ValidateSensitiveAsync(_a.Token(_clock))).Error);
    }

    [Fact]
    [Trait("FR", "FR-OID-010")]
    [Trait("AS", "AS-OID-19")]
    public async Task A_positive_answer_is_reused_for_30_seconds_and_no_longer()
    {
        var validator = Validator();
        var token = _a.Token(_clock);

        Assert.True((await validator.ValidateSensitiveAsync(token)).IsValid);
        _clock.Advance(TimeSpan.FromSeconds(29));
        Assert.True((await validator.ValidateSensitiveAsync(token)).IsValid);
        Assert.Equal(1, Introspections);

        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True((await validator.ValidateSensitiveAsync(token)).IsValid);
        Assert.Equal(2, Introspections);
    }

    [Fact]
    [Trait("FR", "FR-OID-010")]
    [Trait("AS", "AS-OID-19")]
    public async Task A_positive_answer_is_not_reused_past_the_tokens_exp()
    {
        var validator = Validator();
        var token = _a.Token(_clock, lifetime: TimeSpan.FromSeconds(10));

        Assert.True((await validator.ValidateSensitiveAsync(token)).IsValid);
        _clock.Advance(TimeSpan.FromSeconds(11)); // past exp, still inside the clock skew of the ordinary check

        Assert.True((await validator.ValidateSensitiveAsync(token)).IsValid);
        Assert.Equal(2, Introspections);
    }

    [Fact]
    [Trait("FR", "FR-OID-010")]
    [Trait("AS", "AS-OID-19")]
    public async Task A_negative_answer_is_never_kept()
    {
        var validator = Validator();
        var token = _a.Token(_clock);
        _a.Introspection = _ => Task.FromResult(FakeIssuer.Json(new { active = false }));
        Assert.False((await validator.ValidateSensitiveAsync(token)).IsValid);

        _a.Introspection = _ => Task.FromResult(FakeIssuer.Json(new { active = true, aud = Orders }));
        Assert.True((await validator.ValidateSensitiveAsync(token)).IsValid);
        Assert.Equal(2, Introspections);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [Trait("FR", "FR-OID-010")]
    [Trait("AS", "AS-OID-20")]
    public async Task An_introspection_failure_refuses_the_sensitive_operation_only(HttpStatusCode status)
    {
        var validator = Validator();
        var token = _a.Token(_clock);
        _a.Introspection = _ => Task.FromResult(new HttpResponseMessage(status));

        Assert.Equal(TokenCheckError.IntrospectionUnavailable, (await validator.ValidateSensitiveAsync(token)).Error);
        Assert.True((await validator.ValidateAsync(token)).IsValid);
    }

    [Fact]
    [Trait("FR", "FR-OID-010")]
    [Trait("AS", "AS-OID-20")]
    public async Task An_introspection_that_does_not_answer_in_time_refuses_the_sensitive_operation()
    {
        var validator = Validator(timeout: TimeSpan.FromMilliseconds(200));
        _a.Introspection = async _ =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), _a.Aborted);
            return FakeIssuer.Json(new { active = true, aud = Orders });
        };

        var started = DateTime.UtcNow;
        Assert.Equal(TokenCheckError.IntrospectionUnavailable, (await validator.ValidateSensitiveAsync(_a.Token(_clock))).Error);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("FR", "FR-OID-010")]
    [Trait("AS", "AS-OID-20")]
    public async Task A_stale_positive_answer_is_not_used_when_introspection_fails()
    {
        var validator = Validator();
        var token = _a.Token(_clock);
        Assert.True((await validator.ValidateSensitiveAsync(token)).IsValid);

        _clock.Advance(TimeSpan.FromSeconds(31));
        _a.Introspection = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        Assert.Equal(TokenCheckError.IntrospectionUnavailable, (await validator.ValidateSensitiveAsync(token)).Error);
    }

    [Fact]
    [Trait("FR", "FR-OID-010")]
    [Trait("AS", "AS-OID-21")]
    public async Task A_token_of_another_organization_or_audience_is_refused_without_an_introspection_call()
    {
        var validator = Validator();

        Assert.Equal(TokenCheckError.UnknownIssuer, (await validator.ValidateSensitiveAsync(_b.Token(_clock))).Error);
        Assert.Equal(TokenCheckError.WrongAudience, (await validator.ValidateSensitiveAsync(_a.Token(_clock, audience: "https://billing.example"))).Error);

        Assert.Equal(0, Introspections);
        Assert.Empty(_b.Requests);
    }

    [Fact]
    [Trait("FR", "FR-OID-010")]
    [Trait("AS", "AS-OID-18")]
    public void Session_feed_is_refused_at_configuration_and_introspection_needs_the_linked_client()
    {
        var http = new HttpClient(new Issuers(_a));
        var feed = new ResourceServerOptions { Audience = Orders, RevocationCheck = RevocationCheck.SessionFeed };
        feed.Issuers.Add(_a.Issuer);
        Assert.Throws<NotSupportedException>(() => new ResourceServerTokenValidator(feed, http));

        var noClient = new ResourceServerOptions { Audience = Orders, RevocationCheck = RevocationCheck.Introspect };
        noClient.Issuers.Add(_a.Issuer);
        Assert.Throws<ArgumentException>(() => new ResourceServerTokenValidator(noClient, http));
    }
}
