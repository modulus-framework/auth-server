using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.UnitsGroups.Application;

namespace Synvro.Modules.UnitsGroups.Infrastructure;

public static class UnitsExtensions
{
    /// <summary>Registers module 005 (requires <c>AddSynvroPersistence</c> and <c>AddSynvroCommands</c>).</summary>
    public static IServiceCollection AddUnitsGroupsModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(UnitsMigrations.Source);
        services.AddSingleton(UnitsErasure.Step);
        services.AddScoped<IUnitStore, PostgresUnitStore>();
        services.AddScoped<ICommandHandler<CreateUnitCommand, UnitDto>, CreateUnitHandler>();
        services.AddScoped<ICommandHandler<PatchUnitCommand, UnitDto>, PatchUnitHandler>();
        services.AddScoped<ICommandHandler<AddUnitMemberCommand, UnitMemberDto>, AddUnitMemberHandler>();
        services.AddScoped<ICommandHandler<RemoveUnitMemberCommand, UnitMemberDto>, RemoveUnitMemberHandler>();
        services.AddScoped<ICommandHandler<DeleteUnitCommand, UnitMemberDto>, DeleteUnitHandler>();
        services.AddScoped<UnitQueries>();
        return services;
    }
}
