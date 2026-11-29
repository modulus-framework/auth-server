using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Domain;
using Synvro.Modules.OrganizationTenancy.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>FR-RLM-009: what is stored of an owner recovery on a real database, one open recovery per organization (AS-RLM-22) and isolation between organizations.</summary>
[Collection("postgres")]
[Trait("FR", "FR-RLM-009")]
public class OwnerRecoveryStoreTests(PostgresFixture pg)
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private sealed class TestActor : ICurrentActor
    {
        public EventActor Actor { get; } = new("platform_admin", Guid.CreateVersion7());
    }

    private sealed class TestCorrelation : ICorrelationContext
    {
        public string Id => "it-recovery";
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
        s.AddSingleton<ICurrentActor, TestActor>();
        s.AddSingleton<ICorrelationContext, TestCorrelation>();
        s.AddSingleton<IClock, TestClock>();
        return s.BuildServiceProvider();
    }

    private static async Task<T> InTransactionAsync<T>(ServiceProvider sp, Func<IOwnerRecoveryRepository, Task<T>> work, bool commit = true)
    {
        await using var scope = sp.CreateAsyncScope();
        var unit = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await unit.BeginAsync(default);
        var result = await work(scope.ServiceProvider.GetRequiredService<IOwnerRecoveryRepository>());
        await (commit ? unit.CommitAsync(default) : unit.RollbackAsync(default));
        return result;
    }

    private static OwnerRecovery NewRecovery(Guid? requester = null) =>
        OwnerRecovery.Request(new(OrganizationStatus.Active, false, true), requester ?? Guid.CreateVersion7(), "claimant@example.test", "owner left", "T-9", Now).Value;

    private static async Task<(Guid Id, bool Added)> AddAsync(ServiceProvider sp, OrganizationId organization, OwnerRecovery? recovery = null)
    {
        var id = Guid.CreateVersion7();
        return (id, await InTransactionAsync(sp, r => r.AddAsync(id, organization, recovery ?? NewRecovery(), [], default)));
    }

    private static Task<bool> CancelAsync(ServiceProvider sp, OrganizationId organization, Guid id) => InTransactionAsync(sp, async r =>
    {
        var stored = (await r.LockAsync(organization, id, default))!;
        Assert.True(stored.Recovery.Cancel().IsSuccess);
        return await r.UpdateAsync(stored, Now, default);
    });

    private static OrganizationId NewOrganization() => new(Guid.CreateVersion7());

    private async Task<string?> ScalarAsync(string sql, Guid organization)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("o", organization);
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }

    [Fact]
    public async Task Every_step_is_read_back_as_it_was_written_and_the_final_state_erases_the_address()
    {
        await using var sp = Services();
        var organization = NewOrganization();
        var (requester, admin, owner) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var (id, added) = await AddAsync(sp, organization, NewRecovery(requester));
        Assert.True(added);

        async Task<OwnerRecovery> StepAsync(Func<OwnerRecovery, Result> step)
        {
            await InTransactionAsync(sp, async r =>
            {
                var stored = (await r.LockAsync(organization, id, default))!;
                Assert.True(step(stored.Recovery).IsSuccess);
                Assert.True(await r.UpdateAsync(stored, Now.AddDays(9), default));
                return true;
            });
            return (await InTransactionAsync(sp, r => r.LockAsync(organization, id, default)))!.Recovery;
        }

        var first = await StepAsync(r => r.Approve(admin, false, Now.AddHours(1)));
        Assert.Equal((OwnerRecoveryStatus.AwaitingApproval, requester, "claimant@example.test", "owner left", "T-9", Now), (first.Status, first.RequestedBy, first.Email, first.Reason, first.TicketReference, first.RequestedAt));
        Assert.Equal((admin, false), (first.FirstApprover!.Value, first.FirstApproverIsOwner));
        Assert.Null(first.SecondApprover);

        var waiting = await StepAsync(r => r.Approve(owner, true, Now.AddHours(2)));
        Assert.Equal((OwnerRecoveryStatus.Waiting, owner, Now.AddHours(2)), (waiting.Status, waiting.SecondApprover!.Value, waiting.ApprovedAt!.Value));

        var invited = await StepAsync(r => r.MarkInvited(Now.AddDays(4), Now.AddDays(7)));
        Assert.Equal((OwnerRecoveryStatus.Invited, Now.AddDays(7)), (invited.Status, invited.InvitationExpiresAt!.Value));
        Assert.Equal("true", await ScalarAsync("SELECT (closed_at IS NULL)::text FROM organizations.owner_recoveries WHERE organization_id = @o", organization.Value));

        var cancelled = await StepAsync(r => r.Cancel());
        Assert.Equal(OwnerRecoveryStatus.Cancelled, cancelled.Status);
        Assert.Null(cancelled.Email);
        Assert.Equal("true", await ScalarAsync("SELECT (email IS NULL AND closed_at IS NOT NULL)::text FROM organizations.owner_recoveries WHERE organization_id = @o", organization.Value));
    }

    [Fact]
    [Trait("AS", "AS-RLM-22")]
    public async Task A_second_open_recovery_is_refused_until_the_first_is_closed()
    {
        await using var sp = Services();
        var organization = NewOrganization();
        var (first, _) = await AddAsync(sp, organization);

        Assert.False((await AddAsync(sp, organization)).Added);
        Assert.True((await AddAsync(sp, NewOrganization())).Added);

        Assert.True(await CancelAsync(sp, organization, first));
        var (second, added) = await AddAsync(sp, organization);
        Assert.True(added);
        var listed = await InTransactionAsync(sp, r => r.ListAsync(organization, default));
        Assert.Equal([second, first], listed.Select(s => s.Id));
    }

    [Fact]
    [Trait("AS", "AS-RLM-22")]
    public async Task Requests_made_at_the_same_time_store_one()
    {
        await using var sp = Services();
        var organization = NewOrganization();

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => AddAsync(sp, organization)));

        Assert.Single(results, r => r.Added);
        Assert.Equal("1", await ScalarAsync("SELECT count(*) FROM organizations.owner_recoveries WHERE organization_id = @o", organization.Value));
    }

    [Fact]
    public async Task A_write_from_an_outdated_read_changes_nothing()
    {
        await using var sp = Services();
        var organization = NewOrganization();
        var (id, _) = await AddAsync(sp, organization);
        var stale = (await InTransactionAsync(sp, r => r.LockAsync(organization, id, default)))!;
        Assert.True(await CancelAsync(sp, organization, id));

        stale.Recovery.Approve(Guid.CreateVersion7(), true, Now);

        Assert.False(await InTransactionAsync(sp, r => r.UpdateAsync(stale, Now, default)));
        Assert.Equal("Cancelled", await ScalarAsync("SELECT status FROM organizations.owner_recoveries WHERE organization_id = @o", organization.Value));
    }

    [Fact]
    public async Task A_rolled_back_request_leaves_nothing()
    {
        await using var sp = Services();
        var organization = NewOrganization();

        Assert.True(await InTransactionAsync(sp, r => r.AddAsync(Guid.CreateVersion7(), organization, NewRecovery(), [], default), commit: false));

        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM organizations.owner_recoveries WHERE organization_id = @o", organization.Value));
    }

    [Fact]
    public async Task A_recovery_is_not_reachable_through_another_organization()
    {
        await using var sp = Services();
        var (own, other) = (NewOrganization(), NewOrganization());
        var (id, _) = await AddAsync(sp, own);

        Assert.Null(await InTransactionAsync(sp, r => r.LockAsync(other, id, default)));
        Assert.Empty(await InTransactionAsync(sp, r => r.ListAsync(other, default)));
        var stored = (await InTransactionAsync(sp, r => r.LockAsync(own, id, default)))!;
        stored.Recovery.Cancel();
        Assert.False(await InTransactionAsync(sp, r => r.UpdateAsync(stored with { Organization = other }, Now, default)));
        Assert.Equal("AwaitingApproval", await ScalarAsync("SELECT status FROM organizations.owner_recoveries WHERE organization_id = @o", own.Value));
    }

    [Fact]
    public async Task The_application_role_has_no_privilege_on_the_table()
    {
        await using var connection = await pg.App.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM organizations.owner_recoveries", connection);

        var denied = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteScalarAsync());

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
    }

    [Theory]
    [InlineData("second_approver = first_approver")]
    [InlineData("first_approver = requested_by")]
    [InlineData("email = NULL")]
    [InlineData("status = 'Cancelled'")]
    [InlineData("status = 'Waiting'")]
    [InlineData("status = 'Invited'")]
    public async Task The_database_refuses_an_impossible_row(string change)
    {
        await using var sp = Services();
        var organization = NewOrganization();
        var (id, _) = await AddAsync(sp, organization);
        await InTransactionAsync(sp, async r =>
        {
            var stored = (await r.LockAsync(organization, id, default))!;
            stored.Recovery.Approve(Guid.CreateVersion7(), false, Now);
            return await r.UpdateAsync(stored, Now, default);
        });

        var refused = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync($"UPDATE organizations.owner_recoveries SET {change} WHERE organization_id = @o", organization.Value));

        Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
    }
}
