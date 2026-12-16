using Microsoft.AspNetCore.TestHost;
using Synvro.ResourceServer;

namespace Synvro.Isolation.Tests.Protocol;

/// <summary>FR-OID-010, AS-OID-18 end to end: <c>Synvro.ResourceServer</c> against the real discovery, keys and introspection of organization A, with resource <c>https://orders.example</c> and its linked client <c>ops-bot</c>.</summary>
public sealed partial class AuthorizationCodeTests
{
    private ResourceServerTokenValidator OrdersApi()
    {
        var options = new ResourceServerOptions { Audience = Orders, RevocationCheck = RevocationCheck.Introspect, ClientId = "ops-bot", ClientSecret = "bot-secret" };
        options.Issuers.Add("https://a.auth.localhost/");
        return new ResourceServerTokenValidator(options, new HttpClient(_host.GetTestServer().CreateHandler()), _clock);
    }

    [Fact]
    [Trait("FR", "FR-OID-009")]
    [Trait("FR", "FR-OID-010")]
    [Trait("AS", "AS-OID-18")]
    public async Task A_token_whose_session_was_ended_is_refused_for_a_sensitive_operation_and_passes_the_ordinary_check()
    {
        var (access, _) = await OrdersTokensAsync();
        var check = await OrdersApi().ValidateSensitiveAsync(access);
        Assert.True(check.IsValid, check.Error?.ToString());
        Assert.Equal(User.ToString(), check.Principal!.FindFirst("sub")!.Value);

        Assert.True((await Client().PostAsync("/test/revoke-session", null)).IsSuccessStatusCode);

        var api = OrdersApi();
        Assert.Equal(TokenCheckError.Inactive, (await api.ValidateSensitiveAsync(access)).Error);
        Assert.True((await api.ValidateAsync(access)).IsValid);
    }

    [Fact]
    [Trait("FR", "FR-OID-010")]
    [Trait("AS", "AS-OID-18")]
    public async Task A_token_issued_before_a_sign_out_of_everyone_is_refused_for_a_sensitive_operation_before_any_sweep()
    {
        var (access, _) = await OrdersTokensAsync();
        Assert.True((await OrdersApi().ValidateSensitiveAsync(access)).IsValid);

        // The organization signed everyone out after this sign-in; nothing swept yet. The gate compares whole seconds (auth_time has no more), so a sign-out in the very second of the
        // sign-in is not "after" it; two seconds on keeps the test from racing the wall clock.
        _sessions.SignedOutAt = _clock.GetUtcNow().AddSeconds(2);

        var api = OrdersApi();
        Assert.Equal(TokenCheckError.Inactive, (await api.ValidateSensitiveAsync(access)).Error);
        Assert.True((await api.ValidateAsync(access)).IsValid);
    }
}
