using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>An administrator requires a user to choose a new password (FR-USR-003, AS-USR-41; owner decisions 2026-12-01): the HTTP operation.</summary>
public sealed partial class UsersApiTests
{
    /// <summary>Records what the handlers asked to end, and whether the mark was committed by then.</summary>
    private sealed class EndedAccess : ISessionService, IUserTokenRevoker
    {
        public List<(Guid Organization, Guid User)> Sessions { get; } = [];

        public List<(Guid Organization, Guid User)> Tokens { get; } = [];

        public Func<Guid, Task<bool>>? CommittedMark { get; set; }

        public List<bool> MarkSeen { get; } = [];

        public async Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, CancellationToken ct)
        {
            Sessions.Add((organizationId, userId));
            if (CommittedMark is not null)
            {
                MarkSeen.Add(await CommittedMark(userId));
            }

            return 1;
        }

        public Task<int> RevokeForUserAsync(Guid organizationId, Guid userId, CancellationToken ct)
        {
            Tokens.Add((organizationId, userId));
            return Task.FromResult(1);
        }

        public Task<CreatedSession> CreateAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> IsWithinLifetimeAsync(Guid organizationId, Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<SessionInfo?> ValidateAsync(Guid organizationId, string? token, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> RevokeAsync(Guid organizationId, string? token, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> RevokeByIdAsync(Guid organizationId, Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    }

    private static string RequireUrl(Guid org, Guid user) => $"/admin/v1/organizations/{org}/users/{user}:require-password-change";

    private static async Task<Guid> CreateAsync(HttpClient client, string name, string? initialPassword)
    {
        var created = await client.PostAsJsonAsync(Url(OrgA), new { username = name, initialPassword });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
    }

    private async Task<bool> MarkedInDatabaseAsync(Guid user)
    {
        await using var command = pg.Migrator.CreateCommand("SELECT COALESCE((SELECT must_change FROM users.password_credentials WHERE user_id = @u), false)");
        command.Parameters.AddWithValue("u", user);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private async Task<long> RequireRecordsAsync(Guid user, string outcome = "success")
    {
        await using var command = pg.Migrator.CreateCommand("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'user.password.require_change' AND target_id = @t AND outcome = @r");
        command.Parameters.AddWithValue("o", OrgA);
        command.Parameters.AddWithValue("t", user.ToString());
        command.Parameters.AddWithValue("r", outcome);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<bool> ShownAsMarkedAsync(HttpClient client, Guid user) =>
        JsonDocument.Parse(await client.GetStringAsync($"{Url(OrgA)}/{user}")).RootElement.GetProperty("mustChangePassword").GetBoolean();

    private async Task ChooseOwnAsync(Guid user)
    {
        await using var command = pg.Migrator.CreateCommand("UPDATE users.password_credentials SET must_change = false WHERE user_id = @u");
        command.Parameters.AddWithValue("u", user);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-41")]
    public async Task Requiring_a_change_marks_the_password_ends_access_before_and_after_the_commit_and_is_audited()
    {
        using var client = Client("a");
        var user = await CreateAsync(client, "req-" + Guid.NewGuid().ToString("N")[..8], "correct horse battery 9");
        Assert.True(await ShownAsMarkedAsync(client, user)); // the initial password
        await ChooseOwnAsync(user);
        Assert.False(await ShownAsMarkedAsync(client, user));
        _ended.CommittedMark = MarkedInDatabaseAsync;

        var done = await client.PostAsync(RequireUrl(OrgA, user), null);

        Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        Assert.True(await ShownAsMarkedAsync(client, user));
        Assert.Equal([(OrgA, user), (OrgA, user)], _ended.Sessions);
        Assert.Equal([(OrgA, user), (OrgA, user)], _ended.Tokens);
        // Once before the mark is saved, and again once everyone can see it.
        Assert.Equal([false, true], _ended.MarkSeen);
        Assert.Equal(1, await RequireRecordsAsync(user));

        // Again, with the mark already there: access ends again, and it is recorded again.
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync(RequireUrl(OrgA, user), null)).StatusCode);
        Assert.Equal(4, _ended.Sessions.Count);
        Assert.Equal(2, await RequireRecordsAsync(user));
    }

    [Theory]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-41")]
    [InlineData(false, true, "authz.denied")]
    [InlineData(true, false, "auth.step_up_required")]
    public async Task Without_the_permission_or_a_step_up_nothing_changes(bool permitted, bool steppedUp, string code)
    {
        using var client = Client("a");
        var user = await CreateAsync(client, "ref-" + Guid.NewGuid().ToString("N")[..8], "correct horse battery 9");
        await ChooseOwnAsync(user);
        if (!permitted)
        {
            _access.Denied.Add("user.require_password_change");
        }

        _access.SteppedUp = steppedUp;

        var refused = await client.PostAsync(RequireUrl(OrgA, user), null);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains(code, await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.False(await MarkedInDatabaseAsync(user));
        Assert.Empty(_ended.Sessions);
        Assert.Empty(_ended.Tokens);
        Assert.Equal(0, await RequireRecordsAsync(user));
    }

    [Fact]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-41")]
    public async Task A_user_without_a_password_or_of_another_organization_is_refused_and_nothing_changes()
    {
        using var client = Client("a");
        var pending = await CreateAsync(client, "nop-" + Guid.NewGuid().ToString("N")[..8], null);
        var mine = await CreateAsync(client, "own-" + Guid.NewGuid().ToString("N")[..8], "correct horse battery 9");
        await ChooseOwnAsync(mine);

        var without = await client.PostAsync(RequireUrl(OrgA, pending), null);
        using var other = Client("b");
        var foreignUser = await other.PostAsync(RequireUrl(OrgB, mine), null);
        var foreignRoute = await other.PostAsync(RequireUrl(OrgA, mine), null);
        var unknown = await client.PostAsync(RequireUrl(OrgA, Guid.CreateVersion7()), null);

        Assert.Equal(HttpStatusCode.Conflict, without.StatusCode);
        Assert.Contains("user.no_password", await without.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, foreignUser.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreignRoute.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.False(await MarkedInDatabaseAsync(mine));
        Assert.Empty(_ended.Sessions);
        Assert.Equal(0, await RequireRecordsAsync(mine));
        Assert.Equal(0, await RequireRecordsAsync(pending));
    }
}
