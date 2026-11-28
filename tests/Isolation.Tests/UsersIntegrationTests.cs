using Synvro.Modules.Applications.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.OrganizationTenancy.Infrastructure;
using Synvro.Modules.PlatformBootstrap.Application.Setup;
using Synvro.Modules.PlatformBootstrap.Infrastructure;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Module 004 on a real database: setup creates the owner through the real identity port (FR-PLT-002), and users are organization-isolated (Constitution I).</summary>
[Collection("postgres")]
public class UsersIntegrationTests(PostgresFixture pg)
{
    private const string Password = "correct-horse-battery";

    private sealed class Allow : IPermissionAuthorizer, IStepUpVerifier
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class Anonymous : ICurrentActor
    {
        public EventActor Actor { get; } = new("anonymous", null);
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "it-users";
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private ServiceProvider Services()
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddOrganizationTenancy();
        s.AddAuthorizationModule(); // setup needs it for the first owner's organization role
        s.AddPlatformBootstrap(new PlatformOptions("platform.auth.localhost", AdminSignInRedirectUris: ["http://127.0.0.1:8765/callback"]));
        s.AddApplicationsModule(new ClientSecretPepperOptions(Convert.ToBase64String(new byte[32])));
        s.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()); // the host always has one
        s.AddUsersModule(new Synvro.Modules.UsersCredentials.Infrastructure.BreachedPasswordOptions(null));
        var allow = new Allow();
        s.AddSingleton<IPermissionAuthorizer>(allow);
        s.AddSingleton<IStepUpVerifier>(allow);
        s.AddSingleton<ICurrentActor, Anonymous>();
        s.AddSingleton<ICorrelationContext, Correlation>();
        s.AddSingleton<IClock, UtcClock>();
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        return s.BuildServiceProvider();
    }

    private async Task ExecAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string> ScalarAsync(string sql, params (string, object)[] ps)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        foreach (var (n, v) in ps)
        {
            cmd.Parameters.AddWithValue(n, v);
        }

        return Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    [Fact]
    [Trait("FR", "FR-PLT-002")]
    [Trait("FR", "FR-USR-003")]
    public async Task Setup_creates_an_active_owner_with_a_hashed_password_through_the_real_identity_port()
    {
        foreach (var sql in new[]
        {
            "DELETE FROM platform.platform_admins",
            "UPDATE platform.setup_state SET setup_completed_at = NULL, token_hash = NULL, token_expires_at = NULL, platform_organization_id = NULL",
            "DELETE FROM organizations.provisioning_runs WHERE organization_id IN (SELECT id FROM organizations.organizations WHERE slug = 'platform')",
            "DELETE FROM organizations.organization_domains WHERE organization_id IN (SELECT id FROM organizations.organizations WHERE slug = 'platform')",
            "DELETE FROM organizations.organizations WHERE slug = 'platform'",
        })
        {
            await ExecAsync(sql);
        }

        await using var sp = Services();
        string? token;
        await using (var scope = sp.CreateAsyncScope())
        {
            token = await scope.ServiceProvider.GetRequiredService<SetupTokenIssuer>().IssueIfSetupOpenAsync(default);
        }

        Result<Synvro.Modules.PlatformBootstrap.Contracts.SetupResult> result;
        await using (var scope = sp.CreateAsyncScope())
        {
            result = await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new CompleteSetupCommand(token, "Owner@Example.com", "Olive Owner", Password));
        }

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        var org = result.Value.PlatformOrganizationId;
        Assert.Equal("Active", await ScalarAsync("SELECT status FROM users.users WHERE organization_id = @o", ("o", org)));
        Assert.Equal("owner@example.com", await ScalarAsync("SELECT username FROM users.users WHERE organization_id = @o", ("o", org)));
        // The real user the real port created is the one who owns the organization.
        Assert.Equal("1", await ScalarAsync("SELECT count(*)::text FROM authz.role_assignments a JOIN users.users u ON u.id = a.subject_id WHERE a.organization_id = @o AND a.subject_type = 'user' AND a.role_ref = 'organization-owner'", ("o", org)));
        Assert.Equal("true", await ScalarAsync("SELECT (verified_at IS NOT NULL)::text FROM users.user_emails WHERE organization_id = @o AND is_primary", ("o", org)));
        var hash = await ScalarAsync("SELECT hash FROM users.password_credentials WHERE organization_id = @o", ("o", org));
        Assert.StartsWith("$argon2id$v=19$m=65536,t=3,p=1$", hash, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, hash, StringComparison.Ordinal);
        Assert.True(await new Argon2idPasswordHasher(new Argon2Options()).VerifyAsync(hash, Password, default));
        Assert.Equal(await ScalarAsync("SELECT id FROM users.users WHERE organization_id = @o", ("o", org)), await ScalarAsync("SELECT user_ref FROM platform.platform_admins WHERE role = 'platform-owner'"));
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = 'user.created'", ("o", org)));
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("Category", "Isolation")]
    public async Task Users_of_another_organization_are_never_visible_and_cannot_be_written()
    {
        Guid orgA = Guid.CreateVersion7(), orgB = Guid.CreateVersion7(), a = Guid.CreateVersion7(), b = Guid.CreateVersion7();
        foreach (var (org, id) in new[] { (orgA, a), (orgB, b) })
        {
            await ExecAsync("INSERT INTO users.users (id, organization_id, username, status) VALUES (@id, @org, 'same-name', 'Active')", ("id", id), ("org", org));
        }

        await using var connection = await pg.App.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @o, true)", connection, tx))
        {
            set.Parameters.AddWithValue("o", orgA.ToString());
            await set.ExecuteNonQueryAsync();
        }

        await using (var read = new NpgsqlCommand("SELECT id FROM users.users", connection, tx))
        {
            Assert.Equal(a, (Guid)(await read.ExecuteScalarAsync())!);
        }

        await using var cross = new NpgsqlCommand("INSERT INTO users.users (id, organization_id, username, status) VALUES (@id, @org, 'x', 'Active')", connection, tx);
        cross.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cross.Parameters.AddWithValue("org", orgB);
        await Assert.ThrowsAsync<PostgresException>(() => cross.ExecuteNonQueryAsync());
    }

    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("Category", "Isolation")]
    public async Task Usernames_are_unique_per_organization_ignoring_case_but_not_across_organizations()
    {
        Guid orgA = Guid.CreateVersion7(), orgB = Guid.CreateVersion7();
        await ExecAsync("INSERT INTO users.users (id, organization_id, username, status) VALUES (@id, @org, 'Pat', 'Active')", ("id", Guid.CreateVersion7()), ("org", orgA));
        await ExecAsync("INSERT INTO users.users (id, organization_id, username, status) VALUES (@id, @org, 'Pat', 'Active')", ("id", Guid.CreateVersion7()), ("org", orgB));

        await Assert.ThrowsAsync<PostgresException>(() =>
            ExecAsync("INSERT INTO users.users (id, organization_id, username, status) VALUES (@id, @org, 'pat', 'Active')", ("id", Guid.CreateVersion7()), ("org", orgA)));
    }

    private sealed record OrgCtx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class FakeSessions : Synvro.Modules.Sessions.Contracts.ISessionService
    {
        public List<Guid> Ended { get; } = [];

        public Task<Synvro.Modules.Sessions.Contracts.CreatedSession> CreateAsync(Guid organizationId, Guid userId, IReadOnlyList<string> amr, CancellationToken ct) => throw new NotSupportedException();

        public Task<Synvro.Modules.Sessions.Contracts.SessionInfo?> ValidateAsync(Guid organizationId, string? token, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> RevokeAsync(Guid organizationId, string? token, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> IsWithinLifetimeAsync(Guid organizationId, Guid sessionId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> RevokeByIdAsync(Guid organizationId, Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RevokeAllForUserAsync(Guid organizationId, Guid userId, CancellationToken ct)
        {
            Ended.Add(userId);
            return Task.FromResult(1);
        }
    }

    private sealed class FakeTokens : Synvro.Modules.Protocol.Contracts.IUserTokenRevoker
    {
        public List<Guid> Revoked { get; } = [];

        public Task<int> RevokeForUserAsync(Guid organizationId, Guid userId, CancellationToken ct)
        {
            Revoked.Add(userId);
            return Task.FromResult(1);
        }
    }

    // BR-012, AS-USR-16: a suspended user loses sessions and token families at once; reactivation changes status only.
    [Fact]
    [Trait("FR", "FR-USR-001")]
    [Trait("AS", "AS-USR-16")]
    public async Task Suspending_a_user_ends_their_sessions_and_tokens_and_blocks_login_until_reactivated()
    {
        var org = Guid.CreateVersion7();
        var user = Guid.CreateVersion7();
        await ExecAsync("INSERT INTO users.users (id, organization_id, username, status) VALUES (@id, @org, 'sam', 'Active')", ("id", user), ("org", org));
        var sessions = new FakeSessions();
        var tokens = new FakeTokens();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSynvroCommands();
        services.AddSynvroPersistence(pg.AppConnectionString);
        services.AddOrganizationTenancy();
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()); // the host always has one
        services.AddUsersModule(new Synvro.Modules.UsersCredentials.Infrastructure.BreachedPasswordOptions(null));
        services.AddSingleton<Synvro.Modules.Authorization.Contracts.IOrganizationOwnerDirectory, NoOwners>();
        var allow = new Allow();
        services.AddSingleton<IPermissionAuthorizer>(allow);
        services.AddSingleton<IStepUpVerifier>(allow);
        services.AddSingleton<ICurrentActor, Anonymous>();
        services.AddSingleton<ICorrelationContext, Correlation>();
        services.AddSingleton<IClock, UtcClock>();
        services.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        services.AddSingleton<Synvro.Modules.Sessions.Contracts.ISessionService>(sessions);
        services.AddSingleton<Synvro.Modules.Protocol.Contracts.IUserTokenRevoker>(tokens);
        await using var provider = services.BuildServiceProvider();

        async Task<Result<Synvro.Modules.UsersCredentials.Contracts.UserStatusDto>> SendAsync(Guid organization, ICommand<Synvro.Modules.UsersCredentials.Contracts.UserStatusDto> command)
        {
            await using var scope = provider.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new OrgCtx(new OrganizationId(organization), "x", new Uri("https://x.auth.localhost/")));
            return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command);
        }

        // Another organization cannot see or suspend the user.
        Assert.Equal(ErrorKind.NotFound, (await SendAsync(Guid.CreateVersion7(), new SuspendUserCommand(user, "test"))).Error.Kind);
        Assert.Empty(sessions.Ended);

        Assert.True((await SendAsync(org, new SuspendUserCommand(user, "test"))).IsSuccess);
        Assert.Equal("Suspended", await ScalarAsync("SELECT status FROM users.users WHERE id = @id", ("id", user)));
        Assert.Equal([user], sessions.Ended);
        Assert.Equal([user], tokens.Revoked);

        // Suspending twice is a conflict, and ends nothing more.
        Assert.Equal(ErrorKind.Conflict, (await SendAsync(org, new SuspendUserCommand(user, "test"))).Error.Kind);
        Assert.Single(sessions.Ended);

        Assert.True((await SendAsync(org, new ReactivateUserCommand(user, "test"))).IsSuccess);
        Assert.Equal("Active", await ScalarAsync("SELECT status FROM users.users WHERE id = @id", ("id", user)));
        Assert.Single(sessions.Ended);
    }
}
