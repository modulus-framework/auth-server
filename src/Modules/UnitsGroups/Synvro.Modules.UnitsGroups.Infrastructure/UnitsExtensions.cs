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
        services.AddScoped<ICommandHandler<RenameUnitCommand, UnitDto>, RenameUnitHandler>();
        services.AddScoped<ICommandHandler<MoveUnitCommand, UnitDto>, MoveUnitHandler>();
        services.AddScoped<ICommandHandler<SetUnitStatusCommand, UnitDto>, SetUnitStatusHandler>();
        return services;
    }
}
