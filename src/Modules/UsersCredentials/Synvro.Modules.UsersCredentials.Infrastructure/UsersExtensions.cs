using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.Modules.UsersCredentials.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

public static class UsersExtensions
{
    /// <summary>Registers module 004 (requires <c>AddSynvroPersistence</c>). Provides <see cref="IPlatformIdentityPort"/>, so first-run setup and administrator invitations work.</summary>
    public static IServiceCollection AddUsersModule(this IServiceCollection services, BreachedPasswordOptions breached)
    {
        services.AddSingleton(UserReports.List);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(breached);
        // Opened here, while the host is being built: a configured list that cannot be used stops it (AS-USR-31). A blank setting means no list.
        services.AddSingleton<IBreachedPasswords>(string.IsNullOrWhiteSpace(breached.Path) ? new NoBreachedPasswords() : BreachedPasswordList.Open(breached.Path));
        services.AddSingleton<BreachedPasswordReport>();
        services.AddSingleton<IBreachedCheckFailures>(sp => sp.GetRequiredService<BreachedPasswordReport>());
        services.AddHostedService(sp => sp.GetRequiredService<BreachedPasswordReport>());
        services.AddScoped<NewPasswordPolicy>();
        services.AddSingleton(UsersMigrations.Source);
        services.AddSingleton(UsersErasure.Step);
        // Argon2id at the configured cost; a cost out of bounds stops the host.
        services.AddValidatedOptions<Argon2Options>(Argon2Options.Section);
        services.AddSingleton<IPasswordHasher>(sp => new Argon2idPasswordHasher(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Argon2Options>>().Value));
        services.AddScoped<IUserStore, PostgresUserStore>();
        services.AddScoped<IFederatedUsers, PostgresFederatedUsers>();
        services.AddScoped<ILoginStore, PostgresLoginStore>(); // scoped: each audit record carries the request's correlation id
        services.AddSingleton<IUserProfileReader, PostgresUserProfileReader>();
        services.AddSingleton<IUserAttributeReader, PostgresUserProfileReader>();
        services.AddSingleton<IUserDirectory, PostgresUserDirectory>();
        services.AddSingleton<IUserRoster, PostgresUserDirectory>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IPasswordAuthenticator, PasswordAuthenticator>();
        services.AddScoped<IKnownBrowsers, PostgresKnownBrowsers>();
        services.AddSingleton<IPasswordResetStore, PostgresPasswordResetStore>();
        services.AddScoped<PasswordResetService>();
        services.AddScoped<IPasswordResetPort>(sp => sp.GetRequiredService<PasswordResetService>());
        services.AddSingleton<IPasswordChangeStore, PostgresPasswordChangeStore>();
        services.AddScoped<IPasswordChangePort, PasswordChangeService>();
        services.AddSingleton<IForcedPasswordChangeStore, PostgresForcedPasswordChangeStore>();
        services.AddScoped<IForcedPasswordChange, ForcedPasswordChangeService>();
        services.AddSingleton<IRegistrationStore, PostgresRegistrationStore>();
        services.AddScoped<Synvro.Modules.UsersCredentials.Contracts.IRegistrationPort, RegistrationService>();
        services.AddSingleton<IInvitationStore, PostgresInvitationStore>();
        services.AddScoped<InvitationService>();
        services.AddScoped<IInvitationPort>(sp => sp.GetRequiredService<InvitationService>());
        services.AddScoped<InvitationHandlers>();
        services.AddScoped<ICommandHandler<SendInvitationCommand, InvitationDto>>(sp => sp.GetRequiredService<InvitationHandlers>());
        services.AddScoped<ICommandHandler<RevokeInvitationCommand, InvitationDto>>(sp => sp.GetRequiredService<InvitationHandlers>());
        services.AddScoped<InvitationQueries>();
        services.AddScoped<IUserReader, PostgresUserReader>();
        services.AddScoped<UserQueries>();
        services.AddSingleton<Synvro.Modules.UsersCredentials.Contracts.IActiveUserDirectory, PostgresActiveUserDirectory>();
        services.AddScoped<LastOwnerGuard>();
        services.AddScoped<ICommandHandler<CreateUserCommand, UserDto>, CreateUserHandler>();
        services.AddScoped<PatchUserHandler>();
        services.AddScoped<ICommandHandler<PatchUserCommand, UserDto>>(sp => sp.GetRequiredService<PatchUserHandler>());
        services.AddScoped<ICommandHandler<UpdateOwnProfileCommand, UserDto>, UpdateOwnProfileHandler>();
        services.AddScoped<IOwnProfilePort, OwnProfileService>();
        services.AddScoped<ICommandHandler<SuspendUserCommand, UserStatusDto>, UserStatusHandlers>();
        services.AddScoped<ICommandHandler<DeactivateUserCommand, UserStatusDto>, UserStatusHandlers>();
        services.AddScoped<ICommandHandler<ArchiveUserCommand, UserStatusDto>, UserStatusHandlers>();
        services.AddScoped<ICommandHandler<RestoreUserCommand, UserStatusDto>, UserStatusHandlers>();
        services.AddScoped<ICommandHandler<UnlockUserCommand, UserStatusDto>, UserStatusHandlers>();
        services.AddScoped<ICommandHandler<RequirePasswordChangeCommand, PasswordChangeRequiredDto>, RequirePasswordChangeHandler>();
        services.AddScoped<IAfterCommit<RequirePasswordChangeCommand>, EndAccessAfterRequiringAChange>();
        services.AddScoped<ICommandHandler<ReactivateUserCommand, UserStatusDto>, UserStatusHandlers>();
        services.AddScoped<IPlatformIdentityPort, PlatformIdentityService>();
        services.AddSingleton<IUserContactStore, PostgresUserContactStore>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, OwnerInvitationOnActivationConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, OwnerInvitationRequestedConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, OwnerRecoveryRequestedConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, PlatformKeyRevocationRequestedConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, OwnerRecoveryInvitedConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, OrganizationDeletionNoticeConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, PlatformAdminInvitationConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, SecurityEventNoticeConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, DeviceWaitingNoticeConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, DevicePolicyResetNoticeConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, UnusualSignInNoticeConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, RegistrationWaitingNoticeConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, RegistrationApprovalRequestConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, RegistrationApprovedNoticeConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, MfaResetNoticeConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, MfaRecoveryCodeNoticeConsumer>();
        services.AddSingleton<ILockoutNoticeStore, PostgresLockoutNoticeStore>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, PasswordLockNoticeConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, SecondStepLockNoticeConsumer>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, PasswordChangedNoticeConsumer>();
        // Account deletion and data export (FR-USR-009).
        services.AddSingleton(UsersPersonalData.Profile);
        services.AddSingleton(UsersPersonalData.Emails);
        services.AddSingleton(UsersPersonalData.Removal);
        services.AddScoped<IAccountDeletionStore, PostgresAccountDeletionStore>();
        services.AddScoped<IAccountDeletionPort, AccountDeletionService>();
        services.AddSingleton<IDataExportStore, PostgresDataExportStore>();
        services.AddScoped<IDataExportPort, DataExportService>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, DeletionRequestedNoticeConsumer>();
        return services;
    }
}
