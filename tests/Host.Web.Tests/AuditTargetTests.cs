using Synvro.Modules.Authorization.Application.ApplicationPermissions;
using Synvro.Modules.Authorization.Application.Policies;
using System.Reflection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Consent.Application;
using Synvro.Modules.Audit.Application;
using Synvro.Modules.Audit.Contracts;
using Synvro.Modules.Authorization.Application.Roles;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.KeyLifecycle.Application;
using Synvro.Modules.KeyLifecycle.Contracts;
using Synvro.Modules.MfaTotp.Application;
using Synvro.Modules.MfaTotp.Contracts;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.OrganizationTenancy.Application.Erasure;
using Synvro.Modules.OrganizationTenancy.Application.Config;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Application.Lifecycle;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Application.Provisioning;
using Synvro.Modules.OrganizationTenancy.Application.Queries;
using Synvro.Modules.OrganizationTenancy.Application.ReservedSlugs;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.PlatformBootstrap.Application.Admins;
using Synvro.Modules.PlatformBootstrap.Application.FeatureFlags;
using Synvro.Modules.PlatformBootstrap.Application.Setup;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.Sessions.Application;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.OidcFederation.Application;
using Synvro.Modules.ManagementApi.Application;
using Synvro.Modules.UnitsGroups.Application;
using Synvro.Modules.UsersCredentials.Application;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Host.Web.Tests;

/// <summary>FR-AUD-001, AS-AUD-01: every audited command says what it acted on. A new audited command fails <see cref="Every_audited_command_has_a_case"/> until it has a case here.</summary>
public sealed class AuditTargetTests
{
    private static readonly Guid Current = Guid.Parse("00000000-0000-0000-0000-0000000000a1"); // the organization the request runs in
    private static readonly Guid Id = Guid.Parse("00000000-0000-0000-0000-0000000000b2"); // what the command names or creates
    private static readonly Guid Other = Guid.Parse("00000000-0000-0000-0000-0000000000c3"); // an id that must not be taken for the target
    private static readonly DateTimeOffset At = new(2026, 11, 26, 0, 0, 0, TimeSpan.Zero);

    private sealed record Case(string Name, IAuditedCommand Command, object Response, string? Type, string? TargetId, string[]? Roles = null);

    private static Case Of<TCommand, TResponse>(TCommand command, TResponse response, string? type, object? targetId, string[]? roles = null, string? variant = null)
        where TCommand : ICommand<TResponse>, IAuditedCommand<TResponse>
        where TResponse : notnull =>
        new($"{typeof(TCommand).Name}{(variant is null ? string.Empty : " " + variant)}", command, response, type, targetId?.ToString(), roles);

    private static OrganizationDto Organization(Guid id) => new(id, "acme", "Acme", "Active", "acme.example", "https://acme.example/", null, At, At);

    private static UserDto User() => new(Id, "someone", "Active", "someone@example.com", true, null, null, null, At);

    private static ApplicationDto App() => new(Id, "client-1", "App", "web", "Active", [], [], []);

    private static ResourceDto Resource() => new(Id, "https://orders.example", "Orders", [], false, null);

    private static KeyVersionDto Key(string kid) => new(kid, "signing", "ES256", "Active", null, null, null, At);

    private static IEnumerable<Case> Cases()
    {
        // Sessions
        yield return Of(new RevokeUserSessionCommand(Other, Id), new RevokedUserSession(Id), "session", Id);
        yield return Of(new RevokeAllUserSessionsCommand(Id), new RevokedUserSessions(Id), "user", Id);
        yield return Of(new SignOutOrganizationCommand("r"), new OrganizationSignedOut(1, 1), "organization", Current);
        yield return Of(new SignOutTenantCommand(Id, "r"), new OrganizationSignedOut(1, 1), "organization", Id);
        var device = new DeviceDto(Id, "Laptop", "Approved", "webcrypto-p256", "thumb", DateTimeOffset.UnixEpoch, null, null);
        yield return Of(new DecideDeviceCommand(Other, Id, DeviceDecision.Approve), new DeviceDecided(device), "device", Id);
        yield return Of(new RejectDeviceCommand(Other, Id), new DeviceDecided(device), "device", Id);
        yield return Of(new IssueEnrollmentCodeCommand(Id), new EnrollmentCodeDto("AAAAA-AAAAA", At), "user", Id);
        yield return Of(new ReplaceDevicePolicyCommand("off", "admin", 3, null, 0), new DevicePolicyDto("off", "admin", 3, null, 1), "organization", Current);
        var reset = new DevicePolicyResetDto(Other, "AwaitingApproval", 0, Other, "r", "T", At, At);
        yield return Of(new RequestDevicePolicyResetCommand(Id, "r", "T"), reset, "organization", Id);
        yield return Of(new ApproveDevicePolicyResetCommand(Id, Other), reset, "organization", Id);

        var policyVersion = new PolicyVersionDto(1, "Draft", default, "h", At);
        yield return Of(new CreateApplicationPermissionCommand("orders.read", null, null, null), new ApplicationPermissionDto("orders.read", null, null), "permission", "orders.read");
        yield return Of(new DeleteApplicationPermissionCommand("orders.read"), new ApplicationPermissionDto("orders.read", null, null), "permission", "orders.read");
        yield return Of(new CreatePolicyCommand("k", null, null), new PolicyDto(Id, "k", null, null), "policy", Id);
        yield return Of(new UpdatePolicyCommand(Id, null, "d", 1), new PolicyDto(Id, "k", "d", null), "policy", Id);
        yield return Of(new DeletePolicyCommand(Id), new PolicyDto(Id, "k", null, null), "policy", Id);
        yield return Of(new CreatePolicyVersionCommand(Id, "{}", null), policyVersion, "policy", Id);
        yield return Of(new TestPolicyVersionCommand(Id, 1, null), new TestResultDto(true, []), "policy", Id);
        yield return Of(new PublishPolicyVersionCommand(Id, 1), policyVersion, "policy", Id);
        yield return Of(new RollbackPolicyVersionCommand(Id, 1), policyVersion, "policy", Id);

        // Webhooks
        var webhook = new WebhookDto(Id, "https://hooks.example.com/in", ["user.created"], true, At);
        yield return Of(new CreateWebhookCommand("https://hooks.example.com/in", ["user.created"], null, null), webhook, "webhook", Id);
        yield return Of(new UpdateWebhookCommand(Id, 1, "https://hooks.example.com/in", ["user.created"], null), webhook, "webhook", Id);
        yield return Of(new DeleteWebhookCommand(Id), webhook, "webhook", Id);
        yield return Of(new RotateWebhookSecretCommand(Id), webhook, "webhook", Id);
        var delivery = new WebhookDeliveryDto(Other, Other, "Queued", 0, null, null);
        yield return Of(new TestWebhookCommand(Id), delivery, "webhook", Id);
        yield return Of(new ReplayWebhookDeliveryCommand(Id, Other), delivery, "webhook", Id);
        // Federation
        var provider = new IdentityProviderDto("corp", "Corp", "oidc", "https://idp.example", "c", null, ["openid"], true, "deny");
        var input = new ProviderInput("corp", "Corp", "oidc", "https://idp.example", null, "c", "s", null, null, null);
        yield return Of(new CreateProviderCommand(input, null), provider, "identity-provider", "corp");
        yield return Of(new UpdateProviderCommand("corp", 1, input), provider, "identity-provider", "corp");
        yield return Of(new DeleteProviderCommand("corp"), provider, "identity-provider", "corp");
        yield return Of(new PutMappersCommand("corp", []), new MappersDto([]), "identity-provider", "corp");
        var linkOwner = Guid.CreateVersion7();
        yield return Of(new UnlinkAccountCommand(linkOwner, Guid.CreateVersion7()), new Synvro.Modules.OidcFederation.Contracts.LinkedAccount(Guid.CreateVersion7(), "corp", "Corp", "0f", DateTimeOffset.UtcNow), "user", linkOwner.ToString());
        yield return Of(new DiscoverProviderCommand("corp"), new DiscoverResultDto("https://idp.example", new Dictionary<string, string>(), []), "identity-provider", "corp");

        // Units
        yield return Of(new CreateUnitCommand(null, "Sales"), new UnitDto(Id, null, "Sales", "Active", 1), "unit", Id);
        yield return Of(new CreateGroupCommand(null, null, "Staff"), new GroupDto(Id, null, null, "Staff", 1), "group", Id);
        yield return Of(PatchGroupCommand.RenameTo(Id, "Staff"), new GroupDto(Id, null, null, "Staff", 1), "group", Id);
        yield return Of(new DeleteGroupCommand(Id), new GroupMemberDto(Guid.Empty), "group", Id);
        yield return Of(new AddGroupMemberCommand(Id, Other), new GroupMemberDto(Other, true), "group", Id);
        yield return Of(new RemoveGroupMemberCommand(Id, Other), new GroupMemberDto(Other), "group", Id);
        yield return Of(new PutGroupRolesCommand(Id, ["auditor"], "\"v\""), new GroupRolesDto(["auditor"]), "group", Id, ["auditor"]);
        yield return Of(new PutGroupApplicationsCommand(Id, [Other], null), new GroupApplicationsDto([Other]), "group", Id);
        yield return Of(new InviteToUnitCommand(Id, "a@example.com", "member"), new UnitInvitationDto(Other, At, true), "unit", Id);
        yield return Of(new SetUnitPolicyCommand(Id, true), new UnitPolicyDto(true), "unit", Id);
        yield return Of(new RevokeUnitInvitationCommand(Id, Other), new UnitMemberDto(Guid.Empty, string.Empty), "unit", Id);
        yield return Of(new DeleteUnitCommand(Id, null, null), new UnitMemberDto(Guid.Empty, string.Empty), "unit", Id);
        yield return Of(new AddUnitMemberCommand(Id, Other, "member"), new UnitMemberDto(Other, "member", true), "unit", Id);
        yield return Of(new RemoveUnitMemberCommand(Id, Other), new UnitMemberDto(Other, string.Empty), "unit", Id);
        yield return Of(PatchUnitCommand.RenameTo(Id, "Sales"), new UnitDto(Id, null, "Sales", "Active", 1), "unit", Id);

        // Organizations
        yield return Of(new CreateOrganizationCommand("Acme", "acme", "acme.example", null), Organization(Id), "organization", Id);
        yield return Of(new TransitionOrganizationCommand(Id, OrganizationAction.Suspend, "r"), Organization(Id), "organization", Id);
        yield return Of(new CompleteErasureCommand(Id), new ErasureCompletion(Id, "acme", At), "organization", Id);
        yield return Of(new CompleteProvisioningStepCommand(Id, "keys"), new ProvisioningOutcome(Id, default), "organization", Id);
        yield return Of(new FailProvisioningStepCommand(Id, "keys", "e"), new ProvisioningOutcome(Id, default), "organization", Id);
        yield return Of(new ResendOwnerInvitationCommand(Id), new OwnerInvitationDto(Id, "Requested", At), "organization", Id);
        yield return Of(new ReplaceOwnerInvitationCommand(Id, "owner@example.com"), new OwnerInvitationDto(Id, "Requested", At), "organization", Id);
        yield return Of(new RequestOwnerRecoveryCommand(Id, "owner@example.com", "r", "t"), new OwnerRecoveryRef(Other), "organization", Id);
        yield return Of(new ApproveOwnerRecoveryCommand(Id, Other), new OwnerRecoveryRef(Other), "organization", Id);
        yield return Of(new CancelOwnerRecoveryCommand(Other), new OwnerRecoveryNoticeDto(Other, "Cancelled", null, At, null), "organization", Current);
        yield return Of(new ExpireOwnerRecoveryCommand(Id, Other), new OwnerRecoveryRef(Other), "organization", Id);
        yield return Of(new CloseInactiveOwnerRecoveryCommand(Id, Other), new OwnerRecoveryRef(Other), "organization", Id);
        yield return Of(new SendOwnerRecoveryInvitationCommand(Id, Other), new OwnerRecoveryRef(Other), "organization", Id);
        yield return Of(new SetLegalHoldCommand(Id, "r"), new LegalHoldDto(true, "r"), "organization", Id);
        yield return Of(new ReleaseLegalHoldCommand(Id, "r"), new LegalHoldDto(false, null), "organization", Id);
        yield return Of(new UpdateOrganizationSettingsCommand(null, 1), new SettingsResult(null!, 2), "organization", Current);
        yield return Of(new RenameOrganizationCommand("Acme", 1), new OrganizationResource(Organization(Current), 2), "organization", Current);
        yield return Of(new ExportOrganizationConfigCommand(), (ConfigDocumentDto)new(1, [], [], [], [], [], []), "organization", Current);
        yield return Of(new ImportOrganizationConfigCommand(null, false, null), new ImportResult(false, [], Id), "organization", Id);
        yield return Of(new ImportOrganizationConfigCommand(null, true, null), new ImportResult(true, [], null), null, null, variant: "dry run"); // nothing exists yet
        yield return Of(new ReplaceReservedSlugsCommand([]), (IReadOnlyList<ReservedSlugDto>)[], null, null); // the platform's one list has no id

        yield return Of(new PutFeatureFlagsCommand([]), new FeatureFlagPage([], null), null, null); // one set for the whole installation

        yield return Of(new RequestReportCommand("user-list", "csv", null, null), new ReportDto(Id, "user-list", "csv", "Queued", null, default), "report", Id);
        yield return Of(new DownloadReportCommand(Id), new ReportFile(Id, [], "text/csv", "r.csv"), "report", Id);

        // Platform administrators: the target is the person whose access changes, as platform.setup.owner_roles records it.
        yield return Of(new InvitePlatformAdminCommand("a@example.com", "platform-admin", null), new PlatformAdminDto(Other, Id, "platform-admin", "Invited"), "user", Id, ["platform-admin"]);
        yield return Of(new ResendPlatformAdminInvitationCommand(Other), new PlatformAdminDto(Other, Id, "platform-admin", "Invited"), "user", Id, ["platform-admin"]);
        yield return Of(new UpdatePlatformAdminCommand(Other, "platform-auditor", null, 1), new PlatformAdminDto(Other, Id, "platform-auditor", "Active"), "user", Id, ["platform-auditor"]);
        yield return Of(new CompleteSetupCommand("t", "a@example.com", "A", "not-a-real-password"), new SetupResult(Id), "organization", Id);

        // Roles
        yield return Of(new CreateCustomRoleCommand("r", null, [], null), new RoleDto(Id.ToString(), "r", null, []), "role", Id);
        yield return Of(new UpdateCustomRoleCommand(Id.ToString().ToUpperInvariant(), "r", null), new RoleRefDto(Id.ToString().ToUpperInvariant()), "role", Id); // one spelling per role
        yield return Of(new DeleteCustomRoleCommand(Id.ToString()), new RoleRefDto(Id.ToString()), "role", Id);
        yield return Of(new AssignRoleCommand(Id, "organization-admin", null), new RoleAssignmentDto(Id, "organization-admin"), "user", Id, ["organization-admin"]);
        yield return Of(new UnassignRoleCommand(Id, "organization-admin", "client"), new RoleAssignmentDto(Id, "organization-admin"), "client", Id, ["organization-admin"]);
        yield return Of(new ReplaceRoleAssignmentsCommand("user", Id, ["a", "b"]), (IReadOnlyList<RoleAssignmentDto>)[new(Id, "a"), new(Id, "b")], "user", Id, ["a", "b"]); // the roles held afterwards

        // Users
        yield return Of(new CreateUserCommand("someone", "someone@example.com", null, null, null), User(), "user", Id);
        yield return Of(new PatchUserCommand(Id, 1, null, null, null, null, false), User(), "user", Id);
        yield return Of(new UpdateOwnProfileCommand(Id, null, null, null), User(), "user", Id);
        yield return Of(new SuspendUserCommand(Id, "r"), new UserStatusDto(Id, "Suspended"), "user", Id);
        yield return Of(new ReactivateUserCommand(Id, "r"), new UserStatusDto(Id, "Active"), "user", Id);
        yield return Of(new DeactivateUserCommand(Id, "r"), new UserStatusDto(Id, "Inactive"), "user", Id);
        yield return Of(new ArchiveUserCommand(Id, "r"), new UserStatusDto(Id, "Archived"), "user", Id);
        yield return Of(new RestoreUserCommand(Id, "r"), new UserStatusDto(Id, "Inactive"), "user", Id);
        yield return Of(new UnlockUserCommand(Id, "r"), new UserStatusDto(Id, "Active"), "user", Id);
        yield return Of(new RequirePasswordChangeCommand(Id), new PasswordChangeRequiredDto(Id), "user", Id);
        yield return Of(new ResetUserMfaCommand(Id), new MfaResetDto(Id), "user", Id);

        // Applications
        yield return Of(new CreateApplicationCommand("App", "web", [], [], [], false, null), new CreatedApplicationDto(App(), "not-a-real-secret"), "application", Id);
        yield return Of(new RotateClientSecretCommand(Id, 24), new RotatedSecretDto(Id, "not-a-real-secret", null, Other), "application", Id);
        yield return Of(new RotateSystemClientSecretCommand(Id, "console"), new SystemClientSecretRotatedDto("console", null), "organization", Id);
        yield return Of(new RevokeCredentialCommand(Id, Other), new CredentialInfoDto(Other, "secret", "Revoked", null, At), "application", Id);
        yield return Of(new ReplaceApplicationUrisCommand(Id, false, []), new UriListDto([]), "application", Id);
        yield return Of(new ReplaceApplicationOriginsCommand(Id, []), new UriListDto([]), "application", Id);
        yield return Of(new SetBackchannelLogoutCommand(Id, null, false), new BackchannelLogoutDto(null, false), "application", Id);
        yield return Of(new SetApplicationMfaPolicyCommand(Id, true), new MfaPolicyDto(true), "application", Id);
        yield return Of(new RegisterClientKeyCommand(Id, null), new CredentialInfoDto(Other, "private_key_jwt", "Active", null, At), "application", Id);
        yield return Of(new SetClientJwksUriCommand(Id, null), new ClientJwksUriDto(null), "application", Id);
        yield return Of(new SetApplicationTokenPolicyCommand(Id, new TokenLifetimesDto(5)), new TokenLifetimesDto(5), "application", Id);
        yield return Of(new SetApplicationAssignmentPolicyCommand(Id, true), new AssignmentPolicyDto(true), "application", Id);
        yield return Of(new PatchApplicationCommand(Id, "App", null, null, null), App(), "application", Id);
        yield return Of(new SetApplicationStatusCommand(Id, false), App(), "application", Id);
        yield return Of(new DeleteApplicationCommand(Id), App(), "application", Id);
        yield return Of(new CreateResourceCommand("https://orders.example", "Orders", [], null, null), Resource(), "resource", Id);
        yield return Of(new UpdateResourceCommand(Id, "https://orders.example", "Orders", [], null, null, 1), Resource(), "resource", Id);
        yield return Of(new DeleteResourceCommand(Id), new DeletedResourceDto(Id), "resource", Id);
        yield return Of(new CreateScopeCommand("orders.read", null, null), new ScopeDto(Id, "orders.read", null, null, false), "scope", "orders.read");
        yield return Of(new UpdateScopeCommand("orders.read", null, null, null, 1), new ScopeDto(Id, "orders.read", null, null, false), "scope", "orders.read");
        yield return Of(new DeleteScopeCommand("orders.read"), new DeletedScopeDto("orders.read"), "scope", "orders.read");

        // Audit: the integrity check is itself audited. The platform chain has no id, and its record has its own action.
        yield return Of(new VerifyAuditChainCommand(false, null, null), new VerifyResultDto(true, At, At, 0, null, false), "organization", Current);
        yield return Of(new VerifyAuditChainCommand(true, null, null), new VerifyResultDto(true, At, At, 0, null, false), null, null, variant: "platform");

        yield return Of(new RequestAuditExportCommand(At, At, "csv", null), new ExportJobDto(Id, "Queued", null), "organization", Current);
        yield return Of(new DownloadAuditExportCommand(Id), new ExportFile([], "text/csv", "audit.csv"), "organization", Current);

        yield return Of(new ReplaceRetentionPolicyCommand([], false, null, 0), new RetentionPolicyDto([], false, null, 1), "organization", Current);

        yield return Of(new RevokeConsentCommand(Id), new RevokedConsent(Other, Id), "user", Other);
        yield return Of(new ConsentReportCommand(null), new ConsentReport(false, [], false, At), "organization", Current);

        // Keys and notifications
        yield return Of(new RotateKeysCommand("r"), Key("new-kid"), "key", "new-kid");
        yield return Of(new RevokeKeyCommand("old-kid", "r"), Key("old-kid"), "key", "old-kid");
        yield return Of(new RevokeTenantKeyCommand(Id, "old-kid", "r"), Key("old-kid"), "key", "old-kid");
        yield return Of(new ListTenantKeysCommand(Id, null, null), (IReadOnlyList<TenantKeyVersionDto>)[], "organization", Id);
        yield return Of(new RequestPlatformKeyRevocationCommand("old-kid", "r"), new PlatformKeyApprovalDto(Id, "old-kid", At, At), "key", "old-kid");
        yield return Of(new ApprovePlatformKeyRevocationCommand("old-kid", Id), Key("old-kid"), "key", "old-kid");
        yield return Of(new CancelPlatformKeyRevocationCommand("old-kid", Id), new CancelledPlatformKeyRequest(Id, "old-kid"), "key", "old-kid");
        yield return Of(new PutEmailSettingsCommand(null!, 1), new EmailSettingsDto("smtp.example", 587, "StartTls", null, null, "a@example.com", null, true), "organization", Current);
        yield return Of(new PutTemplateCommand("some.key", "EN", new TemplateContent("s", "b", null)), new TemplateDto("some.key", "en", "s", "b", null, 2, false), "notification_template", "some.key/en");
    }

    public static TheoryData<string> Names() => [.. Cases().Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(Names))]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-01")]
    public void Audited_command_names_what_it_acted_on(string name)
    {
        var expected = Cases().Single(c => c.Name == name);

        var details = expected.Command.DescribeAudit(expected.Response, new OrganizationId(Current));

        Assert.Equal(expected.Type, details.Target?.Type);
        Assert.Equal(expected.TargetId, details.Target?.Id);
        Assert.Equal(expected.Roles, details.Roles);
    }

    /// <summary>
    /// The cases whose refused attempt names no target: the id does not exist yet, comes only with the response, or is text from the request that nothing has checked when access is refused.
    /// Every other case names the same target as a success does.
    /// </summary>
    private static readonly HashSet<string> NamesNothingWhenRefused =
    [
        "CreateOrganizationCommand", "RevokeConsentCommand", "ImportOrganizationConfigCommand", "ImportOrganizationConfigCommand dry run", "ReplaceReservedSlugsCommand", "PutFeatureFlagsCommand", "InvitePlatformAdminCommand",
        "UpdatePlatformAdminCommand", "ResendPlatformAdminInvitationCommand", "CompleteSetupCommand", "CreateCustomRoleCommand", "CreateUserCommand", "CreateApplicationCommand", "CreateUnitCommand", "CreateGroupCommand", "CreateResourceCommand", "CreateScopeCommand", "CreatePolicyCommand", "CreateApplicationPermissionCommand", "VerifyAuditChainCommand platform",
        "CreateProviderCommand", "UpdateProviderCommand", "DeleteProviderCommand", "DiscoverProviderCommand", "PutMappersCommand", "CreateWebhookCommand", "RequestReportCommand",
        "RotateKeysCommand", "RevokeKeyCommand", "RevokeTenantKeyCommand", "RequestPlatformKeyRevocationCommand", "ApprovePlatformKeyRevocationCommand", "CancelPlatformKeyRevocationCommand", "PutTemplateCommand",
    ];

    [Theory]
    [MemberData(nameof(Names))]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-10")]
    public void Refused_command_names_only_what_the_request_already_identifies(string name)
    {
        var expected = Cases().Single(c => c.Name == name);
        var named = !NamesNothingWhenRefused.Contains(name);

        var details = expected.Command.Attempted(new OrganizationId(Current));

        Assert.Equal(named ? expected.Type : null, details.Target?.Type);
        Assert.Equal(named ? expected.TargetId : null, details.Target?.Id);
        Assert.Null(details.Roles);
    }

    [Fact]
    [Trait("FR", "FR-AUD-006")]
    [Trait("AS", "AS-AUD-10")]
    public void Refused_command_never_records_unchecked_text_from_the_request()
    {
        const string typed = "typed by a person";
        IAuditedCommand[] commands =
        [
            new AssignRoleCommand(Id, "organization-admin", null, typed), new UnassignRoleCommand(Id, "organization-admin", typed), new ReplaceRoleAssignmentsCommand(typed, Id, ["a"]),
            new UpdateCustomRoleCommand(typed, "r", null), new DeleteCustomRoleCommand(typed),
        ];

        Assert.All(commands, c => Assert.Null(c.Attempted(new OrganizationId(Current)).Target));
    }

    [Fact]
    [Trait("FR", "FR-AUD-001")]
    [Trait("AS", "AS-AUD-01")]
    public void Every_audited_command_has_a_case()
    {
        var types = ModuleTypes().Where(t => !t.IsAbstract && typeof(IAuditedCommand).IsAssignableFrom(t)).ToList();
        var covered = Cases().Select(c => c.Command.GetType()).ToHashSet();

        Assert.True(types.Count >= covered.Count);
        Assert.Empty(types.Where(t => !covered.Contains(t)).Select(t => t.Name));
        // The pipeline passes the command's own response: the typed declaration must be for that type.
        Assert.All(types, t =>
        {
            var response = t.GetInterfaces().Single(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICommand<>)).GetGenericArguments()[0];
            Assert.True(typeof(IAuditedCommand<>).MakeGenericType(response).IsAssignableFrom(t), $"{t.Name} must declare IAuditedCommand<{response.Name}>");
        });
    }

    private static IEnumerable<Type> ModuleTypes() =>
        Directory.EnumerateFiles(AppContext.BaseDirectory, "Synvro.Modules.*.dll").SelectMany(f => Assembly.Load(Path.GetFileNameWithoutExtension(f)).GetTypes());
}
