using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synvro.Modules.Sessions.Application;
using Synvro.Modules.Sessions.Contracts;

namespace Synvro.Modules.Sessions.Infrastructure;

public static class SessionsExtensions
{
    /// <summary>Registers module 011's session service (requires <c>AddSynvroPersistence</c>, which provides the data source).</summary>
    public static IServiceCollection AddSessionsModule(this IServiceCollection services, SessionPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(SessionsMigrations.Source);
        services.AddSingleton(SessionsErasure.Step);
        services.AddSingleton(policy ?? new SessionPolicy());
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<ISessionStore, PostgresSessionStore>(); // scoped: each audit record carries the request's correlation id
        services.AddScoped<ISessionService, SessionService>();
        services.AddScoped<ISessionRotation>(sp => (SessionService)sp.GetRequiredService<ISessionService>());
        services.AddScoped<IAccountSessions>(sp => (SessionService)sp.GetRequiredService<ISessionService>());
        return services;
    }
}
