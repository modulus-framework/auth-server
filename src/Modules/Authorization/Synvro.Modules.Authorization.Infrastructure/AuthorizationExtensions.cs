using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.Authorization.Application;
using Synvro.Modules.Authorization.Application.ApplicationPermissions;
using Synvro.Modules.Authorization.Application.Policies;
using Synvro.Modules.Authorization.Application.Roles;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.UnitsGroups.Contracts;

namespace Synvro.Modules.Authorization.Infrastructure;

public static class AuthorizationExtensions
{
    /// <summary>Registers module 013 (requires <c>AddSynvroPersistence</c> and <c>AddSynvroCommands</c>). Replaces the deny-all permission authorizer with the RBAC one.</summary>
    public static IServiceCollection AddAuthorizationModule(this IServiceCollection services)
    {
        services.AddSingleton(AuthorizationPersonalData.Step);
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(AuthorizationMigrations.Source);
        services.AddSingleton(AuthorizationErasure.Step);
        services.AddSingleton<PostgresRoleReader>();
        // Platform administrators (module 002) get their role in the Platform Organization; without module 002 registered only assignments count.
        services.AddSingleton<ISubjectRoleDirectory>(sp =>
        {
            ISubjectRoleDirectory directory = sp.GetRequiredService<PostgresRoleReader>();
            if (sp.GetService<IGroupDirectory>() is { } groups)
            {
                directory = new GroupAwareRoleDirectory(directory, groups);
            }

            directory = new UnitScopedRoleDirectory(directory);
            return sp.GetService<IPlatformAdminRoleSource>() is { } source ? new PlatformAwareRoleDirectory(directory, source) : directory;
        });
        services.AddSingleton<ICustomRoleStore>(sp => sp.GetRequiredService<PostgresRoleReader>());
        services.TryAddSingleton<IDecisionLog, StructuredLogDecisionLog>();
        services.AddSingleton<IClaimsResolver>(sp => new ClaimsResolver(
            sp.GetRequiredService<ISubjectRoleDirectory>(),
            sp.GetRequiredService<ICustomRoleStore>(),
            sp.GetRequiredService<PostgresRoleReader>(),
            sp.GetRequiredService<IRegisteredPermissionReader>(),
            sp.GetService<IGroupDirectory>()));
        services.AddSingleton<IScopePermissionCheck>(sp => new ScopePermissionCheck(
            sp.GetRequiredService<ISubjectRoleDirectory>(),
            sp.GetRequiredService<ICustomRoleStore>(),
            sp.GetRequiredService<IRegisteredPermissionReader>()));
        services.RemoveAll<IPermissionAuthorizer>();
        services.AddScoped<IPermissionAuthorizer, RbacPermissionAuthorizer>();
        services.AddScoped<IRoleWriter, PostgresRoleWriter>();
        services.AddScoped<IPlatformOwnerRolePort, PlatformOwnerRolePort>();
        services.AddScoped<Synvro.Modules.Authorization.Application.Roles.OwnerRemovalRule>();
        services.AddSingleton<IOrganizationOwnerDirectory, PostgresOrganizationOwnerDirectory>();
        services.AddSingleton<ISecurityAdminDirectory, PostgresSecurityAdminDirectory>();
        services.AddSingleton<IInvitedOwnerRolePort, InvitedOwnerRolePort>();
        services.AddScoped<ActorPermissions>();
        services.RemoveAll<IRoleGrantGate>();
        services.AddScoped<IRoleGrantGate, RoleGrantGate>();
        services.AddScoped<IRoleReader, PostgresRoleQueryReader>();
        services.AddScoped<RoleQueries>();
        services.AddScoped<CapabilityQueries>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IPolicyStore, PostgresPolicyStore>();
        services.AddScoped<PolicyQueries>();
        services.AddScoped<IApplicationPermissionStore, PostgresApplicationPermissionStore>();
        services.AddSingleton<IRegisteredPermissionReader, PostgresRegisteredPermissionReader>();
        services.AddScoped<ApplicationPermissionQueries>();
        services.AddScoped<Synvro.Modules.Authorization.Application.Decisions.IDecisionStore, PostgresDecisionStore>();
        services.AddScoped<Synvro.Modules.Authorization.Application.Decisions.DecisionQueries>();
        services.AddScoped<ICommandHandler<Synvro.Modules.Authorization.Application.Decisions.EvaluateDecisionCommand, Synvro.Modules.Authorization.Application.Decisions.EvaluationDto>, Synvro.Modules.Authorization.Application.Decisions.EvaluateDecisionHandler>();
        services.AddScoped<ICommandHandler<CreateApplicationPermissionCommand, ApplicationPermissionDto>, CreateApplicationPermissionHandler>();
        services.AddScoped<ICommandHandler<DeleteApplicationPermissionCommand, ApplicationPermissionDto>, DeleteApplicationPermissionHandler>();
        services.AddScoped<ICommandHandler<CreatePolicyCommand, PolicyDto>, PolicyHandlers>();
        services.AddScoped<ICommandHandler<UpdatePolicyCommand, PolicyDto>, PolicyHandlers>();
        services.AddScoped<ICommandHandler<DeletePolicyCommand, PolicyDto>, PolicyHandlers>();
        services.AddScoped<ICommandHandler<CreatePolicyVersionCommand, PolicyVersionDto>, PolicyHandlers>();
        services.AddScoped<ICommandHandler<TestPolicyVersionCommand, TestResultDto>, PolicyHandlers>();
        services.AddScoped<ICommandHandler<PublishPolicyVersionCommand, PolicyVersionDto>, PolicyHandlers>();
        services.AddScoped<ICommandHandler<RollbackPolicyVersionCommand, PolicyVersionDto>, PolicyHandlers>();
        services.AddScoped<ICommandHandler<CreateCustomRoleCommand, RoleDto>, CreateCustomRoleHandler>();
        services.AddScoped<ICommandHandler<UpdateCustomRoleCommand, RoleRefDto>, UpdateCustomRoleHandler>();
        services.AddScoped<ICommandHandler<DeleteCustomRoleCommand, RoleRefDto>, DeleteCustomRoleHandler>();
        services.AddScoped<ICommandHandler<ReplaceRoleAssignmentsCommand, IReadOnlyList<RoleAssignmentDto>>, ReplaceRoleAssignmentsHandler>();
        services.AddScoped<ICommandHandler<AssignRoleCommand, RoleAssignmentDto>, AssignRoleHandler>();
        services.AddScoped<ICommandHandler<UnassignRoleCommand, RoleAssignmentDto>, UnassignRoleHandler>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, RbacDefaultsProvisioningConsumer>();
        return services;
    }
}
