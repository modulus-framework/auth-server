using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Synvro.BuildingBlocks.Application.Commands;

namespace Synvro.BuildingBlocks.Infrastructure.Persistence;

public static class PersistenceExtensions
{
    /// <summary>Registers the Npgsql data source, the unit of work and session, the platform scope and the outbox audit writer.</summary>
    public static IServiceCollection AddSynvroPersistence(this IServiceCollection services, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.AddSingleton(NpgsqlDataSource.Create(connectionString));
        services.AddSingleton<Synvro.BuildingBlocks.Application.Events.IOrganizationEventPublisher, PostgresOrganizationEventPublisher>();
        services.TryAddScoped<Synvro.BuildingBlocks.Application.Commands.IIdempotencyStore, PostgresIdempotencyStore>();
        services.TryAddScoped<OrganizationContextAccessor>();
        services.TryAddScoped<IOrganizationContextAccessor>(sp => sp.GetRequiredService<OrganizationContextAccessor>());
        services.TryAddScoped<IOrganizationContextSetter>(sp => sp.GetRequiredService<OrganizationContextAccessor>());
        services.AddScoped<NpgsqlUnitOfWork>();
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<NpgsqlUnitOfWork>());
        services.AddScoped<IDbSession>(sp => sp.GetRequiredService<NpgsqlUnitOfWork>());
        services.AddScoped<PlatformScope>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Commands.IOwnershipLock, PostgresOwnershipLock>();
        services.AddScoped<IAuditWriter, OutboxAuditWriter>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IEventOutbox, PostgresEventOutbox>();
        return services;
    }
}
