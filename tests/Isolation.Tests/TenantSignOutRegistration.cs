using Microsoft.Extensions.DependencyInjection;
using Synvro.Modules.Protocol.Contracts;
using Synvro.Modules.Sessions.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// What suspending an organization needs from other modules (AS-RLM-50): the real sessions module (its sign-out gate is written to PostgreSQL), and no logouts. The logouts are signed by
/// the protocol module, which has its own tests (AuthorizationCodeTests.TenantSignOut), so a host that does not run the protocol module queues none.
/// </summary>
internal static class TenantSignOutRegistration
{
    public static IServiceCollection AddTenantSignOutForTests(this IServiceCollection services)
    {
        services.AddSessionsModule();
        services.AddSingleton<ITenantTokenSignOut, NoLogouts>();
        return services;
    }

    /// <summary>For a host whose sessions are already faked (ISessionService): nothing is ended and nothing is queued.</summary>
    public static IServiceCollection AddNoTenantSignOutForTests(this IServiceCollection services)
    {
        services.AddSingleton<Synvro.Modules.Sessions.Contracts.IOrganizationSessionSignOut, NoSessions>();
        services.AddSingleton<ITenantTokenSignOut, NoLogouts>();
        return services;
    }

    private sealed class NoLogouts : ITenantTokenSignOut
    {
        public Task<int> QueueSignOutAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(0);
    }

    private sealed class NoSessions : Synvro.Modules.Sessions.Contracts.IOrganizationSessionSignOut
    {
        public Task<int> SignOutAllAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(0);
    }
}
