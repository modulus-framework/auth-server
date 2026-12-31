using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Consent.Application;
using Synvro.Modules.Consent.Contracts;
using Synvro.Modules.Consent.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>The administrator's side of consent (FR-CNS-003, FR-CNS-004, AS-CNS-04, AS-CNS-05). Real PostgreSQL, application role.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class ConsentAdminTests(PostgresFixture pg)
{
    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed record Accessor(Guid Organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => new Ctx(new OrganizationId(Organization), "c", new Uri("https://c.auth.localhost/"));
    }

    private sealed class Admin : ICurrentActor
    {
        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private async Task GrantAsync(Guid organization, Guid user, Guid application) =>
        await new PostgresConsentStore(pg.App).GrantAsync(organization, user, application, ["openid"], [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1), default);

    private async Task<T> InAsync<T>(Guid organization, Func<PostgresConsentAdminStore, Task<T>> work)
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        var result = await work(new PostgresConsentAdminStore(uow));
        await uow.CommitAsync(default);
        return result;
    }

    private Task<IReadOnlyList<AdminConsent>> ListAsync(Guid organization, Guid? user = null, Guid? application = null, ConsentPosition? after = null, int limit = 50) =>
        InAsync(organization, s => s.ListLiveAsync(organization, user, application, after, limit, DateTimeOffset.UtcNow, default));

    private Task<RevokedConsent?> RevokeAsync(Guid organization, Guid consent) =>
        InAsync(organization, s => s.RevokeAsync(organization, consent, new Admin().Actor.Id!.Value, DateTimeOffset.UtcNow, default));

    private async Task<long> EventsAsync(Guid organization, string type)
    {
        await using var command = pg.Migrator.CreateCommand("SELECT count(*) FROM core.outbox_messages WHERE organization_id = @o AND type = @t");
        command.Parameters.AddWithValue("o", organization);
        command.Parameters.AddWithValue("t", type);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    [Trait("FR", "FR-CNS-003")]
    public async Task The_list_holds_the_live_consents_of_the_organization_only_filtered_and_paged()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7(), other = Guid.CreateVersion7(), app = Guid.CreateVersion7();
        await GrantAsync(organization, user, app);
        await GrantAsync(organization, user, app); // the earlier one ends
        await GrantAsync(organization, user, Guid.CreateVersion7());
        await GrantAsync(organization, other, app);
        await GrantAsync(Guid.CreateVersion7(), user, app);

        Assert.Equal(3, (await ListAsync(organization)).Count);
        Assert.Equal(2, (await ListAsync(organization, user: user)).Count);
        Assert.Equal(2, (await ListAsync(organization, application: app)).Count);
        var first = await ListAsync(organization, limit: 2);
        var rest = await ListAsync(organization, after: new ConsentPosition(first[^1].GrantedAt, first[^1].Id), limit: 2);
        Assert.Equal(3, first.Concat(rest).Select(c => c.Id).Distinct().Count());
    }

    [Fact]
    [Trait("FR", "FR-CNS-003")]
    [Trait("AS", "AS-CNS-04")]
    public async Task An_administrator_revokes_one_consent_of_their_own_organization_and_may_repeat_it()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7(), app = Guid.CreateVersion7();
        await GrantAsync(organization, user, app);
        var id = Assert.Single(await ListAsync(organization)).Id;

        Assert.Null(await RevokeAsync(Guid.CreateVersion7(), id));
        Assert.Equal(new RevokedConsent(user, app), await RevokeAsync(organization, id));
        Assert.Equal(new RevokedConsent(user, app), await RevokeAsync(organization, id)); // so that ending the tokens can be tried again
        Assert.Empty(await ListAsync(organization));
        Assert.Equal(1, await EventsAsync(organization, ConsentEventTypes.Revoked));
        Assert.Equal(1, await EventsAsync(organization, ConsentEventTypes.Granted));

        // Once the person has agreed again, the old id says nothing about the new consent.
        await GrantAsync(organization, user, app);
        Assert.Null(await RevokeAsync(organization, id));
        Assert.Single(await ListAsync(organization));
    }

    [Fact]
    [Trait("FR", "FR-CNS-004")]
    [Trait("AS", "AS-CNS-05")]
    public async Task The_report_counts_live_consents_by_application_or_by_person_within_the_organization()
    {
        Guid organization = Guid.CreateVersion7(), a = Guid.CreateVersion7(), b = Guid.CreateVersion7(), busy = Guid.CreateVersion7(), quiet = Guid.CreateVersion7();
        await GrantAsync(organization, a, busy);
        await GrantAsync(organization, b, busy);
        await GrantAsync(organization, a, quiet);
        await GrantAsync(Guid.CreateVersion7(), a, busy);

        var byApplication = await InAsync(organization, s => s.CountAsync(organization, byUser: false, 10, DateTimeOffset.UtcNow, default));
        var byUser = await InAsync(organization, s => s.CountAsync(organization, byUser: true, 10, DateTimeOffset.UtcNow, default));

        Assert.Equal([(busy, 2L), (quiet, 1L)], byApplication.Select(c => (c.Id, c.Count)));
        Assert.Equal([(a, 2L), (b, 1L)], byUser.Select(c => (c.Id, c.Count)));
    }

    [Fact]
    [Trait("FR", "FR-CNS-001")]
    public async Task A_consent_covers_a_token_only_while_it_is_live_and_holds_every_scope_of_it()
    {
        Guid organization = Guid.CreateVersion7(), user = Guid.CreateVersion7(), app = Guid.CreateVersion7();
        await GrantAsync(organization, user, app);
        var service = new AuthorizationConsentService(new PostgresConsentStore(pg.App), new PostgresConsentStore(pg.App), new Synvro.Modules.Applications.Infrastructure.PostgresScopeDescriptions(pg.App), TimeProvider.System);

        Assert.True(await service.StillGrantedAsync(organization, user, app, ["openid"], default));
        Assert.False(await service.StillGrantedAsync(organization, user, app, ["openid", "orders.read"], default));
        Assert.False(await service.StillGrantedAsync(Guid.CreateVersion7(), user, app, ["openid"], default));
        await new PostgresConsentStore(pg.App).RevokeAsync(organization, user, app, DateTimeOffset.UtcNow, default);
        Assert.False(await service.StillGrantedAsync(organization, user, app, ["openid"], default));
    }
}
