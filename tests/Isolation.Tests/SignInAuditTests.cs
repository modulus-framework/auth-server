using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Synvro.Modules.MfaTotp.Application;

namespace Synvro.Isolation.Tests;

/// <summary>
/// Sign-in events in the stored audit trail (FR-AUD-001, AS-AUD-02) through the real login pages, stores and database: success, every kind of failure, the second step and the end of a
/// session, each with its outcome, and never with what the person typed or any token. Part of <see cref="LoginFlowEndToEndTests"/> for its stack.
/// </summary>
public partial class LoginFlowEndToEndTests
{
    private sealed record Audited(string Action, string Outcome, string ActorType, Guid? ActorId, string? TargetType, string? TargetId, string Data, string CorrelationId);

    private async Task<List<Audited>> AuditAsync(string correlationId)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT action, outcome, actor_type, actor_id, target_type, target_id, data_jsonb::text, correlation_id FROM audit.audit_events WHERE correlation_id = @c ORDER BY scope_key, seq", connection);
        command.Parameters.AddWithValue("c", correlationId);
        var rows = new List<Audited>();
        await using var r = await command.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            rows.Add(new Audited(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetGuid(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetString(6), r.GetString(7)));
        }

        return rows;
    }

    private static string NewCorrelation() => "audit-" + Guid.NewGuid().ToString("N");

    /// <summary>The password step with a chosen identifier and password; everything it audits carries the returned correlation id.</summary>
    private async Task<(Browser Browser, string Correlation, string Html)> TryPasswordAsync(string clientId, string identifier, string password)
    {
        var browser = new Browser(_host);
        var authorize = await browser.GetAsync(AuthorizeUrl(clientId, Pkce().Challenge));
        var page = await (await browser.GetAsync(authorize.Headers.Location!.OriginalString)).Content.ReadAsStringAsync();
        browser.CorrelationId = NewCorrelation();
        var response = await browser.PostAsync("/auth/login", new Dictionary<string, string>
        {
            ["username"] = identifier,
            ["password"] = password,
            ["return_url"] = System.Net.WebUtility.HtmlDecode(ReturnField().Match(page).Groups[1].Value),
            ["csrf"] = CsrfField().Match(page).Groups[1].Value,
        });
        return (browser, browser.CorrelationId, await response.Content.ReadAsStringAsync());
    }

    private async Task<string> SessionIdAsync(Guid user) =>
        await ScalarAsync("SELECT id FROM sessions.sessions WHERE user_id = @u ORDER BY created_at DESC LIMIT 1", ("u", user));

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-02")]
    public async Task A_successful_sign_in_and_the_logout_are_audited()
    {
        var username = "aud-" + Guid.NewGuid().ToString("N")[..8];
        var user = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);

        var (browser, signIn, _) = await TryPasswordAsync(clientId, username, Password);
        var session = await SessionIdAsync(user);

        var success = Assert.Single(await AuditAsync(signIn));
        Assert.Equal(new Audited("user.sign_in", "success", "user", user, "session", session, """{"methods": ["pwd"]}""", signIn), success);

        var page = await (await browser.GetAsync("/auth/login?return_url=" + Uri.EscapeDataString("/connect/authorize?client_id=x"))).Content.ReadAsStringAsync();
        browser.CorrelationId = NewCorrelation();
        var cookie = browser.Cookie("__Host-synvro_session")!;
        await browser.PostAsync("/auth/logout", new Dictionary<string, string> { ["csrf"] = CsrfField().Match(page).Groups[1].Value });

        Assert.Equal(new Audited("session.end", "success", "user", user, "session", session, "{}", browser.CorrelationId), Assert.Single(await AuditAsync(browser.CorrelationId)));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE position(@t in row_to_json(audit_events)::text) > 0", ("t", cookie)));
    }

    [Theory]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-02")]
    [InlineData("wrong-password", "wrong_password", true)]
    [InlineData("unknown-user", "unknown_user", false)]
    [InlineData("suspended", "not_active", true)]
    [InlineData("locked", "locked", true)]
    [InlineData("no-password", "no_password", true)]
    public async Task A_failed_sign_in_is_audited_without_anything_that_was_typed(string how, string reason, bool known)
    {
        var username = "bad-" + Guid.NewGuid().ToString("N")[..8];
        var user = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        var sql = how switch
        {
            "suspended" => "UPDATE users.users SET status = 'Suspended' WHERE id = @u",
            "locked" => "UPDATE users.users SET locked_until = now() + interval '1 hour' WHERE id = @u",
            "no-password" => "DELETE FROM users.password_credentials WHERE user_id = @u",
            _ => null,
        };
        if (sql is not null)
        {
            await ExecAsync(sql, ("u", user));
        }

        // A password typed into the username box is the reason nothing typed is kept.
        var identifier = how == "unknown-user" ? "canary-typed-" + Guid.NewGuid().ToString("N") : username;
        var password = how == "wrong-password" ? "canary-pass-" + Guid.NewGuid().ToString("N") : Password;
        var (_, correlation, _) = await TryPasswordAsync(clientId, identifier, password);

        var row = Assert.Single(await AuditAsync(correlation));
        var expected = known
            ? new Audited("user.sign_in", "failure", "anonymous", null, "user", user.ToString(), $$"""{"failure": "{{reason}}"}""", correlation)
            : new Audited("user.sign_in", "failure", "anonymous", null, null, null, $$"""{"failure": "{{reason}}"}""", correlation);
        Assert.Equal(expected, row);
        foreach (var typed in new[] { identifier, password })
        {
            Assert.Equal("0", await ScalarAsync("SELECT (SELECT count(*) FROM audit.audit_events WHERE position(@t in row_to_json(audit_events)::text) > 0) + (SELECT count(*) FROM core.outbox_messages WHERE position(@t in payload::text) > 0)", ("t", typed)));
        }
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-02")]
    public async Task A_wrong_second_step_code_is_audited_and_the_right_one_signs_in_with_its_methods()
    {
        var username = "two-" + Guid.NewGuid().ToString("N")[..8];
        var user = await SeedUserAsync(OrgA, username);
        var secret = await EnrolTotpAsync(OrgA, user);
        var clientId = await CreateSpaAsync(OrgA);
        var (browser, password, html) = await TryPasswordAsync(clientId, username, Password);
        var returnUrl = System.Net.WebUtility.HtmlDecode(ReturnField().Match(html).Groups[1].Value);
        Assert.Empty(await AuditAsync(password)); // the password alone signed nobody in and failed nothing

        browser.CorrelationId = NewCorrelation();
        var refused = await (await SubmitCodeAsync(browser, html, returnUrl, "000000")).Content.ReadAsStringAsync();

        Assert.Equal(new Audited("user.mfa.verify", "failure", "anonymous", null, "user", user.ToString(), "{}", browser.CorrelationId), Assert.Single(await AuditAsync(browser.CorrelationId)));

        browser.CorrelationId = NewCorrelation();
        await SubmitCodeAsync(browser, refused, returnUrl, Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow) + 1));

        var signedIn = Assert.Single(await AuditAsync(browser.CorrelationId));
        Assert.Equal(("user.sign_in", "success", """{"methods": ["pwd", "otp", "mfa"]}"""), (signedIn.Action, signedIn.Outcome, signedIn.Data));
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-02")]
    public async Task Sessions_ended_by_the_system_are_audited_one_by_one()
    {
        var username = "end-" + Guid.NewGuid().ToString("N")[..8];
        var user = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA);
        await TryPasswordAsync(clientId, username, Password);
        await TryPasswordAsync(clientId, username, Password);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<Synvro.Modules.Sessions.Contracts.ISessionService>().RevokeAllForUserAsync(OrgA, user, default);
            await scope.ServiceProvider.GetRequiredService<Synvro.Modules.Sessions.Contracts.ISessionService>().RevokeAllForUserAsync(OrgA, user, default); // nothing left to end
        }

        Assert.Equal("2", await ScalarAsync("SELECT count(DISTINCT target_id) FROM audit.audit_events WHERE action = 'session.revoke' AND actor_type = 'system' AND outcome = 'success' AND target_id IN (SELECT id::text FROM sessions.sessions WHERE user_id = @u)", ("u", user)));
        Assert.Equal("2", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE action = 'session.revoke' AND target_id IN (SELECT id::text FROM sessions.sessions WHERE user_id = @u)", ("u", user)));
        Assert.Empty(await ScalarAsync("SELECT string_agg(problem, ',') FROM audit.verify_chain(@s)", ("s", OrgA.ToString())));
    }
}
