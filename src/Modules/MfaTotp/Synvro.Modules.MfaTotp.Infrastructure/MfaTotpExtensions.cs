using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Synvro.Modules.MfaTotp.Application;
using Synvro.Modules.MfaTotp.Contracts;

namespace Synvro.Modules.MfaTotp.Infrastructure;

public static partial class MfaTotpExtensions
{
    /// <summary>Registers module 010's TOTP service (requires <c>AddSynvroPersistence</c>, which provides the data source).</summary>
    public static IServiceCollection AddMfaTotpModule(this IServiceCollection services, MfaSecretKeyOptions key, MfaPolicy? policy = null)
    {
        services.AddSingleton(MfaReports.List);
        services.AddSingleton(MfaPersonalData.Step);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(key);
        services.AddSingleton(MfaTotpMigrations.Source);
        services.AddSingleton(MfaErasure.Step);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(policy ?? new MfaPolicy());
        services.AddSingleton<ISecretProtector>(new AesGcmSecretProtector(key));
        // Scoped so that what the store writes to the outbox carries the request's correlation id.
        services.AddScoped<ITotpStore, PostgresTotpStore>();
        services.AddSingleton<IMfaSecurityEvents, LoggingSecurityEvents>();
        services.AddScoped<IMfaService, MfaService>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Commands.ICommandHandler<ResetUserMfaCommand, MfaResetDto>, ResetUserMfaHandler>();
        services.AddMfaHistory();
        // FR-MFA-008: TOTP and recovery codes are delivered through the authenticator contract; a later method adds itself the same way.
        services.AddScoped<IAuthenticator, TotpAuthenticator>();
        services.AddScoped<IAuthenticator, RecoveryCodeAuthenticator>();
        services.AddScoped<IAuthenticatorRegistry, AuthenticatorRegistry>();
        return services;
    }

    /// <summary>The MFA history query (FR-MFA-007). It needs <c>IUserAuditTrail</c> (module 015), <c>IUserDirectory</c> (module 004) and a permission authorizer.</summary>
    public static IServiceCollection AddMfaHistory(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<MfaHistoryQueries>();
        return services;
    }

    private sealed partial class LoggingSecurityEvents(ILogger<LoggingSecurityEvents> logger) : IMfaSecurityEvents
    {
        public void TotpLocked(Guid organizationId, Guid userId, DateTimeOffset lockedUntil) => LogLocked(logger, organizationId, userId, lockedUntil);

        public void RecoveryCodeUsed(Guid organizationId, Guid userId, int remaining) => LogUsed(logger, organizationId, userId, remaining);

        public void TotpRemoved(Guid organizationId, Guid userId) => LogRemoved(logger, organizationId, userId);

        [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "mfa.totp_removed organization {OrganizationId} user {UserId}")]
        private static partial void LogRemoved(ILogger logger, Guid organizationId, Guid userId);

        public void RecoveryCodesRegenerated(Guid organizationId, Guid userId) => LogRegenerated(logger, organizationId, userId);

        [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "mfa.recovery_code_used organization {OrganizationId} user {UserId} remaining {Remaining}")]
        private static partial void LogUsed(ILogger logger, Guid organizationId, Guid userId, int remaining);

        [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "mfa.recovery_codes_regenerated organization {OrganizationId} user {UserId}")]
        private static partial void LogRegenerated(ILogger logger, Guid organizationId, Guid userId);

        [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "mfa.totp_locked organization {OrganizationId} user {UserId} until {LockedUntil}")]
        private static partial void LogLocked(ILogger logger, Guid organizationId, Guid userId, DateTimeOffset lockedUntil);
    }
}
