using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.PlatformBootstrap.Application;
using Synvro.Modules.PlatformBootstrap.Application.Admins;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.PlatformBootstrap.Domain;

namespace Synvro.Modules.PlatformBootstrap.Tests;

public class AdminTests
{
    // AS-PLT-05: with exactly one owner, demoting or disabling that owner is 409 owner.last_owner.
    [Fact]
    [Trait("FR", "FR-PLT-003")]
    [Trait("AS", "AS-PLT-05")]
    public async Task The_last_active_owner_cannot_be_demoted_or_disabled()
    {
        var h = new Harness();
        var owner = h.SeedOwner();

        var demote = await h.Bus.SendAsync(new UpdatePlatformAdminCommand(owner.Id, "platform-admin", null, 1));
        var disable = await h.Bus.SendAsync(new UpdatePlatformAdminCommand(owner.Id, null, "Disabled", 1));

        Assert.Equal("owner.last_owner", demote.Error.Code);
        Assert.Equal(ErrorKind.Conflict, demote.Error.Kind);
        Assert.Equal("owner.last_owner", disable.Error.Code);
        Assert.True(owner.IsActiveOwner);
        Assert.Empty(h.Outbox.Events);
    }

    // Owner decision 2026-11-25: a second platform owner whose user cannot sign in does not count.
    [Fact]
    [Trait("FR", "FR-PLT-003")]
    [Trait("AS", "AS-PLT-19")]
    public async Task The_only_owner_who_can_sign_in_cannot_be_demoted_or_disabled_but_the_other_one_can()
    {
        var h = new Harness();
        var usable = h.SeedOwner();
        var suspended = h.SeedOwner();
        h.SignIn.Suspended.Add(suspended.UserRef);

        var demote = await h.Bus.SendAsync(new UpdatePlatformAdminCommand(usable.Id, "platform-admin", null, 1));
        var disable = await h.Bus.SendAsync(new UpdatePlatformAdminCommand(usable.Id, null, "Disabled", 1));
        var removeSuspended = await h.Bus.SendAsync(new UpdatePlatformAdminCommand(suspended.Id, null, "Disabled", 1));

        Assert.Equal("owner.last_owner", demote.Error.Code);
        Assert.Equal("owner.last_owner", disable.Error.Code);
        Assert.True(usable.IsActiveOwner);
        Assert.True(removeSuspended.IsSuccess, removeSuspended.IsFailure ? removeSuspended.Error.Code : null);
    }

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    public async Task With_a_second_owner_one_can_be_demoted_and_then_the_other_is_protected()
    {
        var h = new Harness();
        var first = h.SeedOwner();
        var second = h.SeedOwner();

        var demoted = await h.Bus.SendAsync(new UpdatePlatformAdminCommand(first.Id, "platform-admin", null, 1));
        var protectedOne = await h.Bus.SendAsync(new UpdatePlatformAdminCommand(second.Id, null, "Disabled", 1));

        Assert.True(demoted.IsSuccess, demoted.IsFailure ? demoted.Error.Code : null);
        Assert.Equal("platform-admin", demoted.Value.Role);
        Assert.Equal("owner.last_owner", protectedOne.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    public async Task Changes_are_audited_published_and_need_step_up_a_permission_and_the_etag()
    {
        var h = new Harness();
        h.SeedOwner();
        var other = h.SeedOwner(PlatformRole.PlatformAuditor);

        var ok = await h.Bus.SendAsync(new UpdatePlatformAdminCommand(other.Id, "platform-security", null, 1));

        Assert.True(ok.IsSuccess, ok.IsFailure ? ok.Error.Code : null);
        Assert.Equal("platform.admin.update", Assert.Single(h.Audit.Records).Action);
        Assert.Equal(PlatformEventTypes.AdminChanged, Assert.Single(h.Outbox.Events).Type);

        var noEtag = await h.Bus.SendAsync(new UpdatePlatformAdminCommand(other.Id, "platform-admin", null, null));
        var stale = await h.Bus.SendAsync(new UpdatePlatformAdminCommand(other.Id, "platform-admin", null, 9));
        Assert.Equal("platform.if_match_required", noEtag.Error.Code);
        Assert.Equal(ErrorKind.PreconditionFailed, stale.Error.Kind);

        var noStepUp = new Harness(stepUp: false);
        var admin = noStepUp.SeedOwner(PlatformRole.PlatformAuditor);
        Assert.Equal("auth.step_up_required", (await noStepUp.Bus.SendAsync(new UpdatePlatformAdminCommand(admin.Id, "platform-admin", null, 1))).Error.Code);

        var noPermission = new Harness(permissions: ["platform.admin.read"]);
        var target = noPermission.SeedOwner(PlatformRole.PlatformAuditor);
        Assert.Equal("authz.denied", (await noPermission.Bus.SendAsync(new UpdatePlatformAdminCommand(target.Id, "platform-admin", null, 1))).Error.Code);
    }

    [Theory]
    [Trait("FR", "FR-PLT-003")]
    [InlineData("superuser", null)]
    [InlineData(null, "Active")]
    [InlineData(null, null)]
    public async Task Unknown_roles_other_statuses_and_empty_changes_are_422(string? role, string? status)
    {
        var h = new Harness();
        h.SeedOwner();
        var other = h.SeedOwner(PlatformRole.PlatformAuditor);

        var result = await h.Bus.SendAsync(new UpdatePlatformAdminCommand(other.Id, role, status, 1));

        Assert.Equal(ErrorKind.Validation, result.Error.Kind);
    }

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    public async Task Inviting_needs_the_identity_service_and_creates_an_invited_administrator()
    {
        var h = new Harness();
        await h.Repository.SaveSetupStateAsync(h.Repository.State, Guid.NewGuid(), default);

        var invited = await h.Bus.SendAsync(new InvitePlatformAdminCommand("new@example.com", "platform-auditor", "k1"));
        var replay = await h.Bus.SendAsync(new InvitePlatformAdminCommand("new@example.com", "platform-auditor", "k1"));
        var badRole = await h.Bus.SendAsync(new InvitePlatformAdminCommand("new@example.com", "root", null));

        Assert.Equal("Invited", invited.Value.Status);
        Assert.Equal(invited.Value.Id, replay.Value.Id);
        Assert.Single(h.Repository.Admins);
        Assert.Equal(ErrorKind.Validation, badRole.Error.Kind);

        var noIdentity = new Harness(withIdentity: false);
        await noIdentity.Repository.SaveSetupStateAsync(noIdentity.Repository.State, Guid.NewGuid(), default);
        Assert.Equal("platform.identity_unavailable", (await noIdentity.Bus.SendAsync(new InvitePlatformAdminCommand("x@example.com", "platform-admin", null))).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    [Trait("AS", "AS-PLT-24")]
    public async Task Sending_an_invitation_again_needs_step_up_an_invited_administrator_and_a_stored_address()
    {
        var noStepUp = new Harness(stepUp: false);
        var waiting = noStepUp.SeedOwner(PlatformRole.PlatformAuditor);
        Assert.Equal("auth.step_up_required", (await noStepUp.Bus.SendAsync(new ResendPlatformAdminInvitationCommand(waiting.Id))).Error.Code);

        var h = new Harness();
        await h.Repository.SaveSetupStateAsync(h.Repository.State, Guid.NewGuid(), default);
        var active = h.SeedOwner();
        Assert.Equal("platform.admin_invalid_state", (await h.Bus.SendAsync(new ResendPlatformAdminInvitationCommand(active.Id))).Error.Code);
        Assert.Equal("platform.admin_not_found", (await h.Bus.SendAsync(new ResendPlatformAdminInvitationCommand(Guid.NewGuid()))).Error.Code);

        var invited = (await h.Bus.SendAsync(new InvitePlatformAdminCommand("new@example.com", "platform-admin", null))).Value;
        var first = h.Repository.Invitations[invited.Id];
        Assert.True((await h.Bus.SendAsync(new ResendPlatformAdminInvitationCommand(invited.Id))).IsSuccess);
        Assert.Equal(first.Email, h.Repository.Invitations[invited.Id].Email); // never another address
        Assert.NotEqual(first.RequestId, h.Repository.Invitations[invited.Id].RequestId);

        h.Repository.Invitations.Remove(invited.Id); // invited before invitations were recorded
        Assert.Equal("platform.admin_invitation_unavailable", (await h.Bus.SendAsync(new ResendPlatformAdminInvitationCommand(invited.Id))).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    public async Task The_list_gives_what_a_change_needs_the_version_and_the_address()
    {
        var harness = new Harness();
        var owner = harness.SeedOwner();

        var listed = Assert.Single((await harness.Queries.ListAsync(null, default)).Value);

        Assert.Equal(1, listed.Version);
        Assert.Equal($"{owner.UserRef:N}@example.com", listed.Email);
    }

    [Fact]
    [Trait("FR", "FR-PLT-003")]
    [Trait("AS", "AS-PLT-07")]
    public async Task Listing_needs_the_read_permission_and_a_platform_caller()
    {
        var tenant = new Harness(platformCaller: false);
        tenant.SeedOwner();
        Assert.Equal("authz.denied", (await tenant.Queries.ListAsync(null, default)).Error?.Code);

        var allowed = new Harness();
        allowed.SeedOwner();
        var denied = new Harness(permissions: []);

        Assert.Single((await allowed.Queries.ListAsync(null, default)).Value);
        Assert.Equal("authz.denied", (await denied.Queries.ListAsync(null, default)).Error.Code);
    }

    private sealed class Directory(Guid? platform, bool activeAdmin) : IPlatformDirectory
    {
        public Task<Guid?> PlatformOrganizationIdAsync(CancellationToken ct) => Task.FromResult(platform);

        public Task<bool> IsActiveAdminAsync(Guid userRef, CancellationToken ct) => Task.FromResult(activeAdmin);
    }

    private sealed class Context(Guid? id) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => id is { } v ? new Ctx(new OrganizationId(v)) : null;
    }

    private sealed record Ctx(OrganizationId OrganizationId) : IOrganizationContext
    {
        public string Slug => "x";

        public Uri Issuer => new("https://x.example/");
    }

    // AS-PLT-07: an organization administrator is never a platform caller, whatever they hold; a platform admin counts only on the platform organization.
    [Theory]
    [Trait("FR", "FR-PLT-004")]
    [Trait("AS", "AS-PLT-07")]
    [InlineData("organization_admin", true, true, false)]
    [InlineData("platform_admin", false, true, false)]
    [InlineData("platform_admin", true, false, false)]
    [InlineData("platform_admin", true, true, true)]
    public async Task Only_an_active_platform_administrator_on_the_platform_organization_is_a_platform_caller(string actorType, bool onPlatformOrg, bool activeAdmin, bool expected)
    {
        var platform = Guid.NewGuid();
        var caller = new PlatformCaller(new Context(onPlatformOrg ? platform : Guid.NewGuid()), new TestActor(actorType), new Directory(platform, activeAdmin));

        Assert.Equal(expected, await caller.IsPlatformCallerAsync(default));
    }

    [Fact]
    [Trait("FR", "FR-PLT-004")]
    [Trait("AS", "AS-PLT-07")]
    public async Task Before_setup_nobody_is_a_platform_caller()
    {
        var caller = new PlatformCaller(new Context(Guid.NewGuid()), new TestActor("platform_admin"), new Directory(null, true));
        var noContext = new PlatformCaller(new Context(null), new TestActor("platform_admin"), new Directory(Guid.NewGuid(), true));

        Assert.False(await caller.IsPlatformCallerAsync(default));
        Assert.False(await noContext.IsPlatformCallerAsync(default));
    }
}
