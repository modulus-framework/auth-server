using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Lifecycle;
using Synvro.Modules.OrganizationTenancy.Domain;
using Synvro.Modules.OrganizationTenancy.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>FR-RLM-010 and FR-RLM-011 on a real database: what is stored, that restore, hold and the start of erasure cannot overtake each other, and what the erasing role may do.</summary>
[Collection("postgres")]
[Trait("FR", "FR-RLM-010")]
public class ErasureStoreTests(PostgresFixture pg)
{
    private sealed class AllowAll : IPermissionAuthorizer, IStepUpVerifier, IPlatformCaller
    {
        public Task<bool> IsPlatformCallerAsync(CancellationToken ct) => Task.FromResult(true);

        public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> IsSatisfiedAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class TestActor : ICurrentActor
    {
        public EventActor Actor { get; } = new("platform_admin", Guid.CreateVersion7());
    }

    private sealed class TestCorrelation : ICorrelationContext
    {
        public string Id => "it-erasure";
    }

    private sealed class TestClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private ServiceProvider Services()
    {
        var s = new ServiceCollection();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddOrganizationTenancy();
        s.AddTenantSignOutForTests();
        var allow = new AllowAll();
        s.AddSingleton<IPermissionAuthorizer>(allow);
        s.AddSingleton<IStepUpVerifier>(allow);
        s.AddSingleton<IPlatformCaller>(allow);
        s.AddSingleton<ICurrentActor, TestActor>();
        s.AddSingleton<ICorrelationContext, TestCorrelation>();
        s.AddSingleton<IClock, TestClock>();
        s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
        return s.BuildServiceProvider();
    }

    private sealed class Unit(AsyncServiceScope scope) : IAsyncDisposable
    {
        public IOrganizationRepository Repository { get; } = scope.ServiceProvider.GetRequiredService<IOrganizationRepository>();

        private readonly IUnitOfWork _work = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        public static async Task<Unit> BeginAsync(ServiceProvider sp)
        {
            var unit = new Unit(sp.CreateAsyncScope());
            await unit._work.BeginAsync(default);
            return unit;
        }

        public Task CommitAsync() => _work.CommitAsync(default);

        public ValueTask DisposeAsync() => scope.DisposeAsync();
    }

    private static async Task<T> InTransactionAsync<T>(ServiceProvider sp, Func<IOrganizationRepository, Task<T>> work)
    {
        await using var unit = await Unit.BeginAsync(sp);
        var result = await work(unit.Repository);
        await unit.CommitAsync();
        return result;
    }

    private async Task<int> SqlAsync(string sql, Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("o", organization);
        return await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string?> ScalarAsync(string sql, Guid? organization = null)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        if (organization is { } id)
        {
            cmd.Parameters.AddWithValue("o", id);
        }

        return (await cmd.ExecuteScalarAsync())?.ToString();
    }

    /// <summary>An organization in <c>PendingDeletion</c> whose grace period ended a minute ago.</summary>
    private async Task<OrganizationId> DueAsync(ServiceProvider sp, string status = "PendingDeletion", string deleteAfter = "now() - interval '1 minute'")
    {
        var slug = "erase-" + Guid.NewGuid().ToString("N")[..10];
        var id = new OrganizationId(Guid.CreateVersion7());
        var organization = Organization.Create(id, "Erasable", slug, $"{slug}.auth.localhost", _ => false, DateTimeOffset.UtcNow, null).Value;
        await InTransactionAsync(sp, async r =>
        {
            await r.AddAsync(organization, default);
            return true;
        });
        await SqlAsync($"UPDATE organizations.organizations SET status = '{status}', pending_deletion_at = now(), delete_after = {deleteAfter} WHERE id = @o", id.Value);
        return id;
    }

    /// <summary>A transaction of the erasing role, in which the Worker's start can be held open (FR-RLM-013).</summary>
    private sealed class EraserTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public static async Task<EraserTransaction> BeginAsync(PostgresFixture pg)
        {
            var connection = await pg.Migrator.OpenConnectionAsync();
            var transaction = await connection.BeginTransactionAsync();
            await using var role = new NpgsqlCommand("SET LOCAL ROLE synvro_eraser", connection, transaction);
            await role.ExecuteNonQueryAsync();
            return new EraserTransaction(connection, transaction);
        }

        public async Task<bool> StartAsync(OrganizationId id)
        {
            await using var command = new NpgsqlCommand("SELECT organizations.start_erasure(@o) IS NOT NULL", connection, transaction);
            command.Parameters.AddWithValue("o", id.Value);
            return (bool)(await command.ExecuteScalarAsync())!;
        }

        public Task CommitAsync() => transaction.CommitAsync();

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private async Task StartAsync(OrganizationId id)
    {
        await using var eraser = await EraserTransaction.BeginAsync(pg);
        Assert.True(await eraser.StartAsync(id));
        await eraser.CommitAsync();
    }

    private static Task<bool> ChangeAsync(ServiceProvider sp, OrganizationId id, Func<Organization, Result> change) => InTransactionAsync(sp, async r =>
    {
        var organization = (await r.LockAsync(id, default))!;
        var result = change(organization);
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        await r.UpdateLegalHoldAsync(organization, default);
        return true;
    });

    private static Task<Organization?> ReadAsync(ServiceProvider sp, OrganizationId id) => InTransactionAsync(sp, r => r.FindAsync(id, default));

    [Fact]
    [Trait("AS", "AS-RLM-41")]
    public async Task The_hold_and_the_start_are_read_back_as_written()
    {
        await using var sp = Services();
        var id = await DueAsync(sp);

        await ChangeAsync(sp, id, o => o.SetLegalHold("case 7", DateTimeOffset.UtcNow));
        Assert.Equal("case 7", (await ReadAsync(sp, id))!.LegalHoldReason);
        var listed = await InTransactionAsync(sp, r => r.ListAsync(1000, null, default));
        Assert.Equal("case 7", listed.Single(o => o.Id == id).LegalHoldReason);

        await ChangeAsync(sp, id, o => o.ReleaseLegalHold("closed", DateTimeOffset.UtcNow));
        // A release holds the start back for 7 days (FR-RLM-013); the owner of the database moves the release into the past.
        await SqlAsync("UPDATE organizations.organizations SET legal_hold_released_at = now() - interval '8 days' WHERE id = @o", id.Value);
        await StartAsync(id);

        var stored = (await ReadAsync(sp, id))!;
        Assert.Null(stored.LegalHoldReason);
        Assert.NotNull(stored.ErasureStartedAt);
        Assert.NotNull((await InTransactionAsync(sp, r => r.ListAsync(1000, null, default))).Single(o => o.Id == id).ErasureStartedAt);
    }

    [Fact]
    [Trait("AS", "AS-RLM-34")]
    public async Task The_candidates_for_erasure_say_which_are_held()
    {
        await using var sp = Services();
        var held = await DueAsync(sp);
        var free = await DueAsync(sp);
        await ChangeAsync(sp, held, o => o.SetLegalHold("case 7", DateTimeOffset.UtcNow));

        var candidates = await InTransactionAsync(sp, r => r.ErasureCandidatesAsync(DateTimeOffset.UtcNow, default));

        Assert.False(Assert.Single(candidates, c => c.Id == free.Value).Held);
        Assert.True(Assert.Single(candidates, c => c.Id == held.Value).Held);
    }

    [Fact]
    [Trait("AS", "AS-RLM-35")]
    public async Task A_start_waits_for_a_restore_that_is_under_way_and_then_finds_the_organization_restored()
    {
        await using var sp = Services();
        var id = await DueAsync(sp);
        await using var restoring = await Unit.BeginAsync(sp);
        var organization = (await restoring.Repository.LockAsync(id, default))!;
        Assert.True(organization.Restore("keep it", DateTimeOffset.UtcNow).IsSuccess);
        await restoring.Repository.UpdateStatusAsync(organization, default);

        await using var eraser = await EraserTransaction.BeginAsync(pg);
        var starting = eraser.StartAsync(id);
        Assert.NotSame(starting, await Task.WhenAny(starting, Task.Delay(TimeSpan.FromSeconds(1))));
        await restoring.CommitAsync();

        Assert.False(await starting);
    }

    [Fact]
    [Trait("AS", "AS-RLM-35")]
    public async Task A_restore_command_waits_for_a_start_that_is_under_way_and_is_then_refused()
    {
        await using var sp = Services();
        var id = await DueAsync(sp);
        await using var starting = await EraserTransaction.BeginAsync(pg);
        Assert.True(await starting.StartAsync(id));

        var restoring = Task.Run(async () =>
        {
            await using var scope = sp.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(new TransitionOrganizationCommand(id.Value, OrganizationAction.Restore, "too late"));
        });
        Assert.NotSame(restoring, await Task.WhenAny(restoring, Task.Delay(TimeSpan.FromSeconds(1))));
        await starting.CommitAsync();

        Assert.Equal("organization.erasure_started", (await restoring).Error.Code);
        Assert.Equal("PendingDeletion", await ScalarAsync("SELECT status FROM organizations.organizations WHERE id = @o", id.Value));
    }

    [Theory]
    [Trait("AS", "AS-RLM-34")]
    [InlineData("Archived", "now() - interval '1 minute'", null)]
    [InlineData("PendingDeletion", "now() + interval '1 day'", null)]
    [InlineData("PendingDeletion", "now() - interval '1 minute'", "held")]
    public async Task The_database_itself_refuses_a_start_that_is_not_allowed(string status, string deleteAfter, string? hold)
    {
        await using var sp = Services();
        var id = await DueAsync(sp, status, deleteAfter);
        if (hold is not null)
        {
            await SqlAsync("UPDATE organizations.organizations SET legal_hold_reason = 'held' WHERE id = @o", id.Value);
        }

        var refused = await Assert.ThrowsAsync<PostgresException>(() => SqlAsync("UPDATE organizations.organizations SET erasure_started_at = now() WHERE id = @o", id.Value));

        Assert.Equal(PostgresErrorCodes.RaiseException, refused.SqlState);
    }

    [Theory]
    [Trait("AS", "AS-RLM-35")]
    [InlineData("erasure_started_at = NULL")]
    [InlineData("erasure_started_at = now() + interval '1 hour'")]
    [InlineData("status = 'Archived'")]
    [InlineData("legal_hold_reason = 'late'")]
    public async Task The_database_itself_keeps_a_started_erasure_started(string change)
    {
        await using var sp = Services();
        var id = await DueAsync(sp);
        await StartAsync(id);

        var refused = await Assert.ThrowsAsync<PostgresException>(() => SqlAsync($"UPDATE organizations.organizations SET {change} WHERE id = @o", id.Value));

        Assert.Equal(PostgresErrorCodes.RaiseException, refused.SqlState);
    }

    [Fact]
    public async Task The_erasing_role_cannot_sign_in_bypass_row_security_or_touch_the_audit_trail()
    {
        Assert.Equal("False|False|False", await ScalarAsync("SELECT format('%s|%s|%s', initcap(rolcanlogin::text), initcap(rolbypassrls::text), initcap(rolsuper::text)) FROM pg_roles WHERE rolname = 'synvro_eraser'"));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM pg_auth_members m JOIN pg_roles r ON r.oid = m.member WHERE r.rolname = 'synvro_eraser'"));
        Assert.Equal("0", await ScalarAsync(
            """
            SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'audit' AND c.relkind IN ('r', 'p')
              AND has_table_privilege('synvro_eraser', c.oid, 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')
            """));
        Assert.Equal("False", await ScalarAsync("SELECT initcap(has_table_privilege('synvro_eraser', 'organizations.organizations', 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE')::text)"));
    }

    /// <summary>Runs as <c>synvro_eraser</c> with the given organization context, and rolls back.</summary>
    private async Task AsEraserAsync(Guid? context, string sql, Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @c, true)", c, tx))
        {
            set.Parameters.AddWithValue("c", context?.ToString() ?? string.Empty);
            await set.ExecuteNonQueryAsync();
        }

        await using (var role = new NpgsqlCommand("SET LOCAL ROLE synvro_eraser", c, tx))
        {
            await role.ExecuteNonQueryAsync();
        }

        await using var command = new NpgsqlCommand(sql, c, tx);
        command.Parameters.AddWithValue("o", organization);
        await command.ExecuteNonQueryAsync();
    }

    private const string RecordStep = "INSERT INTO organizations.erasure_steps (organization_id, step, items, completed_at) VALUES (@o, 'users', 3, now())";

    [Fact]
    [Trait("AS", "AS-RLM-32")]
    public async Task The_erasing_role_acts_only_for_the_organization_in_context_and_only_once_its_erasure_has_started()
    {
        await using var sp = Services();
        var started = await DueAsync(sp);
        var waiting = await DueAsync(sp);
        await StartAsync(started);

        await AsEraserAsync(started.Value, RecordStep, started.Value);

        foreach (var (context, organization) in new (Guid?, Guid)[] { (waiting.Value, waiting.Value), (waiting.Value, started.Value), (started.Value, waiting.Value), (null, started.Value) })
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => AsEraserAsync(context, RecordStep, organization));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        }
    }

    [Fact]
    public async Task The_application_role_cannot_read_or_write_the_erasure_steps_by_itself()
    {
        await using var c = await pg.App.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM organizations.erasure_steps", c);

        var refused = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteScalarAsync());

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
    }
}
