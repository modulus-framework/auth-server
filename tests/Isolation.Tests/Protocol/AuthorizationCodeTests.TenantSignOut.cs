using System.Text;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Synvro.Isolation.Tests.Protocol;

// AS-SES-27, AS-KEY-12, AS-RLM-50: a platform command (sign-out of a tenant, revocation of a tenant's key with signOutEveryone, suspension) signs out another organization while the request
// belongs to the Platform Organization. The organization's own revoker refuses that (it fails closed on any organization but the request's), so the platform's path goes through
// ITenantTokenSignOut, which acts in the target's own scope: its rows, its issuer.
public sealed partial class AuthorizationCodeTests
{
    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-27")]
    public async Task A_platform_command_queues_another_organizations_logouts_with_that_organizations_issuer()
    {
        _apps.WebAppBackchannelLogoutUri = "https://web.example.com/logout";
        try
        {
            await WebTokensAsync();
            await ExecuteAsync("DELETE FROM protocol.backchannel_logout_deliveries WHERE session_id = @s", SessionId);

            // Host b stands for the Platform Organization's request.
            var response = await Client("b").PostAsync("/test/tenant-sign-out", null);

            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            Assert.True((await JsonAsync(response)).GetInt32() >= 1, "the families still to be swept must be counted in the target organization");
            var token = await ScalarAsync("SELECT logout_token FROM protocol.backchannel_logout_deliveries WHERE session_id = @s AND client_id = 'web-app' AND organization_id = @o", SessionId, OrgA);
            Assert.NotNull(token);
            Assert.Equal("https://a.auth.localhost/", ClaimOf(token!, "iss"));
        }
        finally
        {
            _apps.WebAppBackchannelLogoutUri = null;
        }
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-SES-27")]
    public async Task The_organizations_own_revoker_still_refuses_any_organization_but_the_requests()
    {
        await WebTokensAsync();

        try
        {
            var response = await Client("b").PostAsync("/test/own-sign-out-of-a", null);
            Assert.True((int)response.StatusCode >= 500, $"status {(int)response.StatusCode}");
        }
        catch (Synvro.BuildingBlocks.Application.Commands.OrganizationContextMissingException)
        {
            // The test server rethrows an unhandled exception: refused all the same.
        }
    }

    [Fact]
    [Trait("FR", "FR-SES-013")]
    [Trait("AS", "AS-RLM-50")]
    public async Task An_organization_that_is_not_active_has_nothing_queued_and_nothing_is_read_from_it()
    {
        await WebTokensAsync();
        _issuers.Inactive = true;
        try
        {
            var response = await Client("b").PostAsync("/test/tenant-sign-out", null);

            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(0, (await JsonAsync(response)).GetInt32());
        }
        finally
        {
            _issuers.Inactive = false;
        }
    }

    private static string? ClaimOf(string jwt, string claim)
    {
        var part = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(part.PadRight(part.Length + ((4 - (part.Length % 4)) % 4), '=')));
        return JsonDocument.Parse(json).RootElement.GetProperty(claim).GetString();
    }

    private async Task ExecuteAsync(string sql, Guid session)
    {
        await using var command = pg.Migrator.CreateCommand(sql);
        command.Parameters.AddWithValue("s", session);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string?> ScalarAsync(string sql, Guid session, Guid organization)
    {
        await using var command = pg.Migrator.CreateCommand(sql);
        command.Parameters.AddWithValue("s", session);
        command.Parameters.AddWithValue("o", organization);
        return await command.ExecuteScalarAsync() as string;
    }
}
