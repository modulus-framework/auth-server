using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Sessions.Application;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.Sessions.Infrastructure;

public static class SessionsExtensions
{
    /// <summary>Registers module 011's session service (requires <c>AddSynvroPersistence</c>, which provides the data source).</summary>
    public static IServiceCollection AddSessionsModule(this IServiceCollection services, SessionPolicy? policy = null)
    {
        services.AddSingleton(SessionReports.List);
        services.AddSingleton(SessionsPersonalData.Step);
        services.AddSingleton(SessionsPersonalData.Devices);
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(SessionsMigrations.Source);
        services.AddSingleton(SessionsErasure.Step);
        services.AddSingleton(policy ?? new SessionPolicy());
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<ISessionStore, PostgresSessionStore>(); // scoped: each audit record carries the request's correlation id
        services.AddScoped<ISessionService, SessionService>();
        services.AddScoped<ISessionRotation>(sp => (SessionService)sp.GetRequiredService<ISessionService>());
        services.AddScoped<IAccountSessions>(sp => (SessionService)sp.GetRequiredService<ISessionService>());
        services.AddScoped<IUserSessionAdministration>(sp => (SessionService)sp.GetRequiredService<ISessionService>());
        services.AddScoped<IOrganizationSessionSignOut>(sp => (SessionService)sp.GetRequiredService<ISessionService>());
        services.AddScoped<ICommandHandler<SignOutOrganizationCommand, OrganizationSignedOut>, SignOutOrganizationHandler>();
        services.AddScoped<ICommandHandler<SignOutTenantCommand, OrganizationSignedOut>, SignOutTenantHandler>();
        services.AddScoped<ISecondAuditTrail<SignOutTenantCommand>, SignOutTenantTrail>();
        services.AddScoped<IPlatformTrailAccess, PlatformTrailAccess>();
        services.AddScoped<UserSessionQueries>();
        services.AddScoped<IDeviceStore, PostgresDeviceStore>();
        services.AddScoped<DeviceEnrollment>();
        services.AddScoped<IDeviceEnrollment>(sp => sp.GetRequiredService<DeviceEnrollment>());
        services.AddScoped<IAccountDevices>(sp => sp.GetRequiredService<DeviceEnrollment>());
        services.AddScoped<IDeviceApprovals>(sp => sp.GetRequiredService<DeviceEnrollment>());
        services.AddScoped<DeviceQueries>();
        services.AddScoped<DeviceReadinessQuery>();
        services.AddScoped<IDevicePolicyResetStore, PostgresDevicePolicyResetStore>();
        services.AddScoped<ICommandHandler<RequestDevicePolicyResetCommand, DevicePolicyResetDto>, RequestDevicePolicyResetHandler>();
        services.AddScoped<ICommandHandler<ApproveDevicePolicyResetCommand, DevicePolicyResetDto>, ApproveDevicePolicyResetHandler>();
        services.AddScoped<ISecondAuditTrail<RequestDevicePolicyResetCommand>, DevicePolicyResetTrail>();
        services.AddScoped<ISecondAuditTrail<ApproveDevicePolicyResetCommand>, DevicePolicyResetTrail>();
        services.AddScoped<DevicePolicyResetQueries>();
        services.AddScoped<IDeviceGate, DeviceGate>();
        services.AddScoped<DevicePolicyQueries>();
        services.AddScoped<ICommandHandler<ReplaceDevicePolicyCommand, DevicePolicyDto>, ReplaceDevicePolicyHandler>();
        services.AddScoped<ICommandHandler<DecideDeviceCommand, DeviceDecided>, DecideDeviceHandler>();
        services.AddScoped<ICommandHandler<RejectDeviceCommand, DeviceDecided>, DecideDeviceHandler>();
        services.AddScoped<ICommandHandler<IssueEnrollmentCodeCommand, EnrollmentCodeDto>, IssueEnrollmentCodeHandler>();
        services.AddScoped<ICommandHandler<RevokeUserSessionCommand, RevokedUserSession>, RevokeUserSessionHandler>();
        services.AddScoped<ICommandHandler<RevokeAllUserSessionsCommand, RevokedUserSessions>, RevokeAllUserSessionsHandler>();
        return services;
    }
}

/// <summary>AS-SES-27: the audited entry into the platform scope for the tenant's copy of the sign-out record.</summary>
public sealed class PlatformTrailAccess(PlatformScope scope) : IPlatformTrailAccess
{
    public Task EnterAsync(CancellationToken cancellationToken) => scope.EnterAsync("sign-out of another organization", cancellationToken);
}
