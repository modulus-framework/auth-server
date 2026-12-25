using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Consent.Application;
using Synvro.Modules.Consent.Contracts;

namespace Synvro.Modules.Consent.Infrastructure;

public static class ConsentExtensions
{
    /// <summary>Registers module 012 (requires <c>AddSynvroPersistence</c>, which provides the data source).</summary>
    public static IServiceCollection AddConsentModule(this IServiceCollection services)
    {
        services.AddSingleton(ConsentPersonalData.Step);
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(ConsentMigrations.Source);
        services.AddSingleton(ConsentErasure.Step);
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IConsentStore, PostgresConsentStore>(); // scoped: each audit record carries the request's correlation id
        services.AddScoped<IConsentDecisionStore>(sp => (PostgresConsentStore)sp.GetRequiredService<IConsentStore>());
        services.AddScoped<IAuthorizationConsent, AuthorizationConsentService>();
        services.AddScoped<ConsentService>();
        services.AddScoped<IAccountConsents>(sp => sp.GetRequiredService<ConsentService>());
        services.AddScoped<IConsentGrants>(sp => sp.GetRequiredService<ConsentService>());
        services.AddScoped<IConsentAdminStore>(sp => new PostgresConsentAdminStore(sp.GetRequiredService<IDbSession>()));
        services.AddScoped<ConsentAdminQueries>();
        services.AddScoped<ICommandHandler<RevokeConsentCommand, RevokedConsent>, RevokeConsentHandler>();
        services.AddScoped<ICommandHandler<ConsentReportCommand, ConsentReport>, ConsentReportHandler>();
        return services;
    }
}
