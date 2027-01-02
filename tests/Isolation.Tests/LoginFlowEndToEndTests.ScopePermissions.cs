using System.Text.Json;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Authorization.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>Scopes that name required permissions (FR-APP-005; AS-APP-38).</summary>
public sealed partial class LoginFlowEndToEndTests
{
    /// <summary>Stands in for module 013: <c>orders.view</c> is registered, and only the people listed here hold it.</summary>
    private sealed class ScopeHolders : IScopePermissionCheck
    {
        public HashSet<Guid> Holding { get; } = [];

        public Task<IReadOnlyList<string>> UnregisteredAsync(Guid organizationId, IReadOnlyCollection<string> keys, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([.. keys.Where(k => k != "orders.view")]);

        public Task<IReadOnlySet<string>> HeldAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(Holding.Contains(userId) ? ["orders.view"] : []));
    }

    private readonly ScopeHolders _scopeHolders = new();

    [Fact]
    [Trait("FR", "FR-APP-005")]
    [Trait("AS", "AS-APP-38")]
    public async Task A_scope_that_requires_a_permission_is_granted_only_while_the_person_holds_one()
    {
        var (browser, userId) = await NewConsentUserAsync();
        var scope = "orders." + Guid.NewGuid().ToString("N");
        // Consent required as well: nobody is asked about a scope they would not get.
        var made = await InOrgAAsync(bus => bus.SendAsync(new CreateScopeCommand(scope, null, null) { ConsentRequired = true, RequiredPermissions = ["orders.view"] }));
        Assert.True(made.IsSuccess, made.IsFailure ? made.Error.Code : null);
        var (clientId, _) = await CreateAppWithScopesAsync(firstParty: true, scope);
        string[] asked = ["openid", "offline_access", scope];

        var (verifier, challenge) = Pkce();
        var without = await ExchangeAsync(browser, await browser.GetAsync(Url(clientId, challenge, asked)), clientId, verifier);
        Assert.Equal(["offline_access", "openid"], ScopesOf(without));

        _scopeHolders.Holding.Add(userId);
        var (verifier2, challenge2) = Pkce();
        var (html, returnUrl, offered) = await ScreenAsync(browser, await browser.GetAsync(Url(clientId, challenge2, asked)));
        Assert.Equal([scope], offered);
        var decided = await DecideAsync(browser, html, returnUrl, "allow", scope);
        var with = await ExchangeAsync(browser, await browser.GetAsync(decided.Headers.Location!.OriginalString), clientId, verifier2);
        Assert.Equal(["offline_access", "openid", scope], ScopesOf(with));

        // The permission is taken away: the next refresh gives tokens without the scope.
        _scopeHolders.Holding.Remove(userId);
        var refresh = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = with.GetProperty("refresh_token").GetString()!, ["client_id"] = clientId });
        var body = await refresh.Content.ReadAsStringAsync();
        Assert.True(refresh.IsSuccessStatusCode, body);
        Assert.Equal(["offline_access", "openid"], ScopesOf(JsonDocument.Parse(body).RootElement.Clone()));
    }
}
