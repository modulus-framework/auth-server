using Npgsql;
using Synvro.Modules.Consent.Application;
using Synvro.Modules.Consent.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>The person's consents on a real PostgreSQL (FR-CNS-001, FR-CNS-003): granted scopes, one live consent per application, isolated by organization, revoked as the person and audited.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class ConsentStoreTests(PostgresFixture pg)
{
    private ConsentService Service() => new(new PostgresConsentStore(pg.App), TimeProvider.System);

    private async Task<long> CountAsync(string sql, params (string, object)[] ps)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in ps)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    [Trait("FR", "FR-CNS-001")]
    [Trait("AS", "AS-CNS-01")]
    public async Task A_grant_stores_the_granted_scopes_once_sorted_and_a_new_grant_replaces_the_live_one()
    {
        var (org, user, app) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var service = Service();

        await service.GrantAsync(org, user, app, ["profile", "openid", "profile"], null, default);
        await service.GrantAsync(org, user, app, ["openid"], null, default);

        var live = await service.ListAsync(org, user, default);
        Assert.Equal(app, Assert.Single(live).ApplicationId);
        Assert.Equal(["openid"], live[0].Scopes);
        Assert.Equal(2, await CountAsync("SELECT count(*) FROM consent.user_consents WHERE user_id = @u", ("u", user)));
        Assert.Equal(2, await CountAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'consent.grant' AND actor_id = @u AND target_id = @t", ("o", org), ("u", user), ("t", app.ToString())));
        await Assert.ThrowsAsync<ArgumentException>(() => service.GrantAsync(org, user, app, [" "], null, default));
    }

    [Fact]
    [Trait("FR", "FR-CNS-003")]
    [Trait("AS", "AS-CNS-04")]
    public async Task A_person_sees_only_their_own_live_consents_in_their_own_organization()
    {
        var (org, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var (user, neighbour, app) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var service = Service();
        await service.GrantAsync(org, user, app, ["openid"], null, default);
        await service.GrantAsync(org, neighbour, app, ["openid"], null, default);
        await service.GrantAsync(org, user, Guid.CreateVersion7(), ["openid"], DateTimeOffset.UtcNow.AddMinutes(-1), default);

        Assert.Equal(app, Assert.Single(await service.ListAsync(org, user, default)).ApplicationId);
        Assert.Empty(await service.ListAsync(other, user, default));
    }

    [Fact]
    [Trait("FR", "FR-CNS-003")]
    [Trait("AS", "AS-CNS-04")]
    public async Task Revoking_ends_the_live_consent_audited_as_the_person_and_only_theirs()
    {
        var (org, user, neighbour, app) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var service = Service();
        await service.GrantAsync(org, user, app, ["openid"], null, default);
        await service.GrantAsync(org, neighbour, app, ["openid"], null, default);

        Assert.False(await service.RevokeAsync(org, user, Guid.CreateVersion7(), default));
        Assert.False(await service.RevokeAsync(Guid.CreateVersion7(), user, app, default));
        Assert.True(await service.RevokeAsync(org, user, app, default));
        Assert.False(await service.RevokeAsync(org, user, app, default));

        Assert.Empty(await service.ListAsync(org, user, default));
        Assert.Single(await service.ListAsync(org, neighbour, default));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'consent.revoke' AND actor_id = @u AND target_id = @t", ("o", org), ("u", user), ("t", app.ToString())));
        Assert.Equal(1, await CountAsync("SELECT count(*) FROM consent.user_consents WHERE user_id = @u AND revoked_by = @u", ("u", user)));
    }

    [Fact]
    [Trait("FR", "FR-CNS-003")]
    public async Task The_application_role_sees_no_consent_without_an_organization()
    {
        var (org, user) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await Service().GrantAsync(org, user, Guid.CreateVersion7(), ["openid"], null, default);

        await using var connection = await pg.App.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM consent.user_consents", connection);

        Assert.Equal(0L, await cmd.ExecuteScalarAsync());
    }
}
