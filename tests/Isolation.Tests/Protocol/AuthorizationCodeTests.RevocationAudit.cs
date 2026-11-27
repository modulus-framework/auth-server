using System.Text.Json;
using Npgsql;

namespace Synvro.Isolation.Tests.Protocol;

/// <summary>
/// A token revoked by a client at <c>/connect/revoke</c> is audited, and the revocation and its record are saved together or not at all (FR-AUD-001, AS-AUD-02, Constitution V).
/// </summary>
public sealed partial class AuthorizationCodeTests
{
    private sealed record Revocation(string Action, string ActorType, Guid? ActorId, string? TargetType, string? TargetId, string Outcome);

    private async Task<long> LastSequenceAsync()
    {
        await using var command = pg.Migrator.CreateCommand("SELECT coalesce(max(seq), 0) FROM audit.audit_events WHERE organization_id = @o");
        command.Parameters.AddWithValue("o", OrgA);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<List<Revocation>> RevocationsAfterAsync(long sequence)
    {
        await using var command = pg.Migrator.CreateCommand(
            "SELECT action, actor_type, actor_id, target_type, target_id, outcome FROM audit.audit_events WHERE organization_id = @o AND seq > @s AND action LIKE 'token.%' ORDER BY seq");
        command.Parameters.AddWithValue("o", OrgA);
        command.Parameters.AddWithValue("s", sequence);
        await using var reader = await command.ExecuteReaderAsync();
        var records = new List<Revocation>();
        while (await reader.ReadAsync())
        {
            records.Add(new Revocation(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5)));
        }

        return records;
    }

    private async Task<bool> IsActiveAsync(string token) =>
        (await JsonAsync(await PostAsync(Client(), "/connect/introspect", token, "web-app", "web-secret"))).GetProperty("active").GetBoolean();

    private Task<HttpResponseMessage> RevokeAsync(string token, string clientId = "web-app", string? secret = "web-secret") => PostAsync(Client(), "/connect/revoke", token, clientId, secret);

    private async Task<string> ClientTokenAsync()
    {
        var response = await Client().PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = "ops-bot", ["client_secret"] = "bot-secret", ["scope"] = "orders.read",
        }));
        return (await JsonAsync(response)).GetProperty("access_token").GetString()!;
    }

    [Theory]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-02")]
    [InlineData(true, "token.refresh.revoke")]
    [InlineData(false, "token.access.revoke")]
    public async Task A_revocation_is_audited_once_with_the_client_the_user_and_no_token_value(bool refreshToken, string action)
    {
        var (access, refresh) = await WebTokensAsync();
        var token = refreshToken ? refresh : access;
        var before = await LastSequenceAsync();

        Assert.True((await RevokeAsync(token)).IsSuccessStatusCode);
        // A second time there is nothing to revoke: the answer is the same and nothing is recorded.
        Assert.True((await RevokeAsync(token)).IsSuccessStatusCode);

        Assert.Equal([new Revocation(action, "application", Apps.ApplicationIdOf("web-app"), "user", User.ToString(), "success")], await RevocationsAfterAsync(before));
        await using var command = pg.Migrator.CreateCommand(
            "SELECT (SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND (strpos(payload::text, @part) > 0 OR strpos(payload::text, 'web-secret') > 0)) + (SELECT count(*) FROM audit.audit_events e WHERE organization_id = @o AND strpos(e::text, @part) > 0)");
        command.Parameters.AddWithValue("o", OrgA);
        command.Parameters.AddWithValue("part", token[^24..]);
        Assert.Equal(0L, await command.ExecuteScalarAsync());
        await using var chain = pg.Migrator.CreateCommand("SELECT count(*) FROM audit.verify_chain(@o::text)");
        chain.Parameters.AddWithValue("o", OrgA);
        Assert.Equal(0L, await chain.ExecuteScalarAsync());
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-02")]
    public async Task A_client_revoking_its_own_token_is_the_actor_and_the_target()
    {
        var token = await ClientTokenAsync();
        var before = await LastSequenceAsync();

        Assert.True((await RevokeAsync(token, "ops-bot", "bot-secret")).IsSuccessStatusCode);

        Assert.Equal([new Revocation("token.access.revoke", "application", Apps.BotApplication, "application", Apps.BotApplication.ToString(), "success")], await RevocationsAfterAsync(before));
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-02")]
    public async Task A_request_that_revokes_nothing_records_no_revocation()
    {
        var (_, refresh) = await WebTokensAsync();
        var before = await LastSequenceAsync();

        await RevokeAsync(refresh, "web-app", "wrong");
        await RevokeAsync(refresh, "spa-app", null);
        await RevokeAsync("not-a-token");

        Assert.Empty(await RevocationsAfterAsync(before));
        Assert.True(await IsActiveAsync(refresh));
    }

    /// <summary>Runs <paramref name="action"/> while a trigger of the test makes one statement on OrgA's rows fail.</summary>
    private async Task WhileFailingAsync(string trigger, string table, Func<Task> action, string body = "RAISE EXCEPTION ''refused by the test'';")
    {
        var name = "test_refuse_" + Guid.NewGuid().ToString("N")[..8];
        await using (var create = pg.Migrator.CreateCommand(
            $"CREATE FUNCTION public.{name}() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN {body} END'; {trigger.Replace("{name}", name, StringComparison.Ordinal).Replace("{org}", OrgA.ToString(), StringComparison.Ordinal)}"))
        {
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            await action();
        }
        finally
        {
            await using var drop = pg.Migrator.CreateCommand($"DROP TRIGGER {name} ON {table}; DROP FUNCTION public.{name}()");
            await drop.ExecuteNonQueryAsync();
        }
    }

    /// <summary>The test server hands an unhandled failure to the caller as an exception; a real host answers 500.</summary>
    private async Task<bool> SucceedsAsync(string token)
    {
        try
        {
            return (await RevokeAsync(token)).IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-01")]
    public async Task When_the_record_cannot_be_saved_the_token_is_not_revoked()
    {
        var (_, refresh) = await WebTokensAsync();
        var before = await LastSequenceAsync();

        // Deferred, so that it fails at the commit, where the audit store appends to its chain.
        await WhileFailingAsync(
            "CREATE CONSTRAINT TRIGGER {name} AFTER INSERT ON core.outbox_messages DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.organization_id = '{org}' AND NEW.payload ->> 'action' LIKE 'token.%') EXECUTE FUNCTION public.{name}()",
            "core.outbox_messages",
            async () => Assert.False(await SucceedsAsync(refresh), "a revocation without its record must not be reported as done"));

        Assert.True(await IsActiveAsync(refresh), "the token must still be valid");
        Assert.Empty(await RevocationsAfterAsync(before));
        Assert.True(await SucceedsAsync(refresh));
        Assert.Single(await RevocationsAfterAsync(before));
    }

    /// <summary>The database refuses the change with an error, or changes no row, which OpenIddict reports as "not revoked" without one.</summary>
    [Theory]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-01")]
    [InlineData("RAISE EXCEPTION ''refused by the test'';")]
    [InlineData("RETURN NULL;")]
    public async Task When_the_token_cannot_be_revoked_nothing_is_recorded(string failure)
    {
        var (_, refresh) = await WebTokensAsync();
        var before = await LastSequenceAsync();

        await WhileFailingAsync(
            "CREATE TRIGGER {name} BEFORE UPDATE ON protocol.oidc_tokens FOR EACH ROW WHEN (OLD.organization_id = '{org}') EXECUTE FUNCTION public.{name}()",
            "protocol.oidc_tokens",
            async () => Assert.False(await SucceedsAsync(refresh)),
            failure);

        Assert.True(await IsActiveAsync(refresh));
        Assert.Empty(await RevocationsAfterAsync(before));
    }
}
