using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.OrganizationTenancy.Application;
using Microsoft.AspNetCore.Builder;
using Synvro.Modules.OrganizationTenancy.Application.Config;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Application.Erasure;
using Synvro.Modules.OrganizationTenancy.Application.Lifecycle;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.OrganizationTenancy.Application.Provisioning;
using Synvro.Modules.OrganizationTenancy.Application.Queries;
using Synvro.Modules.OrganizationTenancy.Application.ReservedSlugs;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Application.Statistics;
using Synvro.Modules.OrganizationTenancy.Application.Resolution;
using Synvro.Modules.OrganizationTenancy.Infrastructure.Resolution;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.OrganizationTenancy.Infrastructure;

public static class OrganizationTenancyExtensions
{
    /// <summary>Registers module 001: migrations, repository and command handlers. Requires <c>AddSynvroPersistence</c> and <c>AddSynvroCommands</c>.</summary>
    public static IServiceCollection AddOrganizationTenancy(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(OrganizationTenancyMigrations.Source);
        services.AddScoped<IOrganizationRepository, OrganizationRepository>();
        services.AddOwnerRecoveryEnding();
        services.AddScoped<OwnerRecoveryStateChange>();
        services.AddScoped<ISecondAuditTrail<RequestOwnerRecoveryCommand>, PlatformRecoveryTrail>();
        services.AddScoped<ISecondAuditTrail<ApproveOwnerRecoveryCommand>, PlatformRecoveryTrail>();
        services.AddScoped<ISecondAuditTrail<CancelOwnerRecoveryCommand>, OwnerCancellationTrail>();
        services.AddScoped<OwnerRecoveryQueries>();
        services.AddSingleton<IValidator<RequestOwnerRecoveryCommand>, RequestOwnerRecoveryValidator>();
        services.AddScoped<ICommandHandler<RequestOwnerRecoveryCommand, OwnerRecoveryRef>, RequestOwnerRecoveryHandler>();
        services.AddScoped<ICommandHandler<ApproveOwnerRecoveryCommand, OwnerRecoveryRef>, ApproveOwnerRecoveryHandler>();
        services.AddScoped<ICommandHandler<CancelOwnerRecoveryCommand, OwnerRecoveryNoticeDto>, CancelOwnerRecoveryHandler>();
        services.AddScoped<ISecondAuditTrail<SetLegalHoldCommand>, LegalHoldTrail>();
        services.AddScoped<ISecondAuditTrail<ReleaseLegalHoldCommand>, LegalHoldTrail>();
        services.AddScoped<ICommandHandler<SetLegalHoldCommand, LegalHoldDto>, SetLegalHoldHandler>();
        services.AddScoped<ICommandHandler<ReleaseLegalHoldCommand, LegalHoldDto>, ReleaseLegalHoldHandler>();
        services.AddScoped<LegalHoldQueries>();
        services.AddScoped<LegalHoldChange>();
        services.AddSingleton<IOrganizationDirectory, PostgresOrganizationDirectory>();
        services.AddSingleton<IOrganizationOwnerInvitations, PostgresOrganizationOwnerInvitations>();
        services.AddSingleton<IOrganizationOwnerRecoveryInvitations, PostgresOwnerRecoveryInvitations>();
        services.AddSingleton<IOrganizationIssuers, PostgresOrganizationIssuers>();
        services.AddSingleton<IOrganizationDeletionSchedule, PostgresOrganizationDeletionSchedule>();
        services.AddScoped<ICommandHandler<ResendOwnerInvitationCommand, OwnerInvitationDto>, ResendOwnerInvitationHandler>();
        services.AddScoped<ICommandHandler<ReplaceOwnerInvitationCommand, OwnerInvitationDto>, ReplaceOwnerInvitationHandler>();
        services.AddSingleton<IOrganizationLister, PostgresOrganizationLister>();
        services.AddSingleton<IOrganizationLegalHold, PostgresOrganizationLister>();
        services.AddSingleton<IOrganizationExistence, PostgresOrganizationLister>();
        services.AddSingleton<IOrganizationAuthPolicy, PostgresOrganizationAuthPolicy>();
        services.AddSingleton<IOrganizationInvitationPolicy, PostgresOrganizationInvitationPolicy>();
        services.AddSingleton<IOrganizationRegistrationPolicy, PostgresOrganizationRegistrationPolicy>();
        services.AddSingleton<IOrganizationPasswordPolicy, PostgresOrganizationPasswordPolicy>();
        services.AddSingleton<IOrganizationSessionPolicy, PostgresOrganizationSessionPolicy>();
        services.AddSingleton<IOrganizationTokenPolicy, PostgresOrganizationTokenPolicy>();
        services.AddSingleton<OrganizationResolver>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, Provisioning.ProvisioningStepConsumer>();
        services.AddScoped<CreateOrganizationHandler>();
        services.AddScoped<ICommandHandler<CreateOrganizationCommand, OrganizationDto>>(sp => sp.GetRequiredService<CreateOrganizationHandler>());
        services.AddScoped<IOrganizationCreator, OrganizationCreator>();
        services.AddSingleton(new OrganizationLifecycleOptions());
        services.AddScoped<ICommandHandler<TransitionOrganizationCommand, OrganizationDto>, TransitionOrganizationHandler>();
        // Without an eraser connection nothing is verified, so nothing completes. The host that erases registers the real check.
        services.TryAddSingleton<IErasureVerifier, NoErasureVerifier>();
        services.AddScoped<ICommandHandler<CompleteErasureCommand, ErasureCompletion>, CompleteErasureHandler>();
        services.AddSingleton(new PlatformCeilings());
        services.AddScoped<ICommandHandler<ReplaceReservedSlugsCommand, IReadOnlyList<ReservedSlugDto>>, ReplaceReservedSlugsHandler>();
        services.AddScoped<ICommandHandler<ExportOrganizationConfigCommand, ConfigDocumentDto>, ExportOrganizationConfigHandler>();
        services.AddScoped<ICommandHandler<ImportOrganizationConfigCommand, ImportResult>, ImportOrganizationConfigHandler>();
        services.AddScoped<ICommandHandler<RenameOrganizationCommand, OrganizationResource>, RenameOrganizationHandler>();
        services.AddScoped<OrganizationQueries>();
        services.AddScoped<ReservedSlugReader>();
        services.AddScoped<OrganizationStatisticsReader>();
        services.AddScoped<ICommandHandler<UpdateOrganizationSettingsCommand, SettingsResult>, UpdateOrganizationSettingsHandler>();
        services.AddScoped<OrganizationSettingsReader>();
        services.AddScoped<ICommandHandler<CompleteProvisioningStepCommand, ProvisioningOutcome>, CompleteProvisioningStepHandler>();
        services.AddScoped<ICommandHandler<FailProvisioningStepCommand, ProvisioningOutcome>, FailProvisioningStepHandler>();
        return services;
    }

    /// <summary>Adds organization resolution (FR-RLM-004). Call it right after <c>UseSynvroHttp()</c> so unknown and unavailable organizations are refused before anything else runs.</summary>
    public static IApplicationBuilder UseOrganizationResolution(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<OrganizationResolutionMiddleware>();
    }
}
