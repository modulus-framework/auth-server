using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.UnitsGroups.Application;
using Synvro.Modules.UnitsGroups.Contracts;

namespace Synvro.Modules.UnitsGroups.Infrastructure;

public static class UnitsExtensions
{
    /// <summary>Registers module 005 (requires <c>AddSynvroPersistence</c> and <c>AddSynvroCommands</c>).</summary>
    public static IServiceCollection AddUnitsGroupsModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(UnitsMigrations.Source);
        services.AddSingleton(UnitsErasure.Step);
        services.AddSingleton(UnitsPersonalData.Step);
        services.AddScoped<IUnitStore, PostgresUnitStore>();
        services.AddScoped<ICommandHandler<CreateUnitCommand, UnitDto>, CreateUnitHandler>();
        services.AddScoped<ICommandHandler<PatchUnitCommand, UnitDto>, PatchUnitHandler>();
        services.AddScoped<ICommandHandler<AddUnitMemberCommand, UnitMemberDto>, AddUnitMemberHandler>();
        services.AddScoped<ICommandHandler<RemoveUnitMemberCommand, UnitMemberDto>, RemoveUnitMemberHandler>();
        services.AddScoped<ICommandHandler<DeleteUnitCommand, UnitMemberDto>, DeleteUnitHandler>();
        services.AddScoped<IGroupStore, PostgresGroupStore>();
        services.AddScoped<ICommandHandler<CreateGroupCommand, GroupDto>, CreateGroupHandler>();
        services.AddScoped<ICommandHandler<PatchGroupCommand, GroupDto>, PatchGroupHandler>();
        services.AddScoped<ICommandHandler<DeleteGroupCommand, GroupMemberDto>, DeleteGroupHandler>();
        services.AddScoped<ICommandHandler<AddGroupMemberCommand, GroupMemberDto>, AddGroupMemberHandler>();
        services.AddScoped<ICommandHandler<RemoveGroupMemberCommand, GroupMemberDto>, RemoveGroupMemberHandler>();
        services.AddScoped<ICommandHandler<PutGroupRolesCommand, GroupRolesDto>, PutGroupRolesHandler>();
        services.AddScoped<ICommandHandler<PutGroupApplicationsCommand, GroupApplicationsDto>, PutGroupApplicationsHandler>();
        services.TryAddScoped<IRoleGrantGate, DenyRoleGrantGate>(); // module 013 replaces it
        services.AddSingleton<IGroupDirectory, PostgresGroupDirectory>();
        services.AddSingleton<IUnitAdminDirectory, PostgresUnitAdminDirectory>();
        services.AddSingleton<IUnitSignInPolicy, PostgresUnitSignInPolicy>();
        services.AddScoped<ICommandHandler<SetUnitPolicyCommand, UnitPolicyDto>, SetUnitPolicyHandler>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IUnitInvitationStore, PostgresUnitInvitationStore>();
        services.AddScoped<ICommandHandler<InviteToUnitCommand, UnitInvitationDto>, InviteToUnitHandler>();
        services.AddScoped<ICommandHandler<RevokeUnitInvitationCommand, UnitMemberDto>, RevokeUnitInvitationHandler>();
        services.AddScoped<ICommandHandler<AcceptUnitInvitationCommand, UnitMemberDto>, AcceptUnitInvitationHandler>();
        services.AddScoped<IUnitInvitationPort, UnitInvitationPort>();
        services.AddScoped<IGroupRoleUsage, PostgresGroupRoleUsage>();
        services.AddScoped<GroupQueries>();
        services.AddScoped<UnitQueries>();
        return services;
    }
}
