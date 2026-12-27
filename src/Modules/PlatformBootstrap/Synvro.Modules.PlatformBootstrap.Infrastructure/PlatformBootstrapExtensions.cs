using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.Modules.PlatformBootstrap.Application;
using Synvro.Modules.PlatformBootstrap.Application.Admins;
using Synvro.Modules.PlatformBootstrap.Application.FeatureFlags;
using Synvro.Modules.PlatformBootstrap.Application.Setup;
using Synvro.Modules.PlatformBootstrap.Contracts;

namespace Synvro.Modules.PlatformBootstrap.Infrastructure;

public static class PlatformBootstrapExtensions
{
    /// <summary>Registers module 002 (requires <c>AddSynvroPersistence</c>, <c>AddSynvroCommands</c> and module 001). Replaces the deny-all platform-caller check with the real one.</summary>
    public static IServiceCollection AddPlatformBootstrap(this IServiceCollection services, PlatformOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.AddSingleton(PlatformMigrations.Source);
        services.AddSingleton(options);
        services.AddScoped<IPlatformRepository, PlatformRepository>();
        services.AddSingleton<IPlatformAdminInvitations, PostgresPlatformAdminInvitations>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, PlatformConsoleClientConsumer>();
        services.AddSingleton<PostgresPlatformDirectory>();
        services.AddSingleton<IPlatformDirectory>(sp => sp.GetRequiredService<PostgresPlatformDirectory>());
        services.AddSingleton<Synvro.Modules.PlatformBootstrap.Contracts.IPlatformAdminRoleSource>(sp => sp.GetRequiredService<PostgresPlatformDirectory>());
        services.AddSingleton<Synvro.Modules.PlatformBootstrap.Contracts.IPlatformOwnerDirectory>(sp => sp.GetRequiredService<PostgresPlatformDirectory>());
        services.RemoveAll<IPlatformCaller>();
        services.AddScoped<IPlatformCaller, PlatformCaller>();
        services.AddScoped<ICommandHandler<CompleteSetupCommand, SetupResult>, CompleteSetupHandler>();
        services.AddScoped<ICommandHandler<InvitePlatformAdminCommand, PlatformAdminDto>, InvitePlatformAdminHandler>();
        services.AddScoped<ICommandHandler<UpdatePlatformAdminCommand, PlatformAdminDto>, UpdatePlatformAdminHandler>();
        services.AddScoped<ICommandHandler<ResendPlatformAdminInvitationCommand, PlatformAdminDto>, ResendPlatformAdminInvitationHandler>();
        services.AddScoped<SetupTokenIssuer>();
        services.AddScoped<PlatformAdminQueries>();
        services.AddScoped<IFeatureFlagStore, PostgresFeatureFlagStore>();
        services.AddScoped<FeatureFlagQueries>();
        services.AddScoped<ICommandHandler<PutFeatureFlagsCommand, FeatureFlagPage>, PutFeatureFlagsHandler>();
        services.AddSingleton<IOrganizationResolutionExemption, SetupPathExemption>();
        services.AddSingleton<ISetupTokenDelivery>(sp => new SetupTokenFile(options.SetupTokenDirectory, sp.GetService<IHostEnvironment>()?.IsDevelopment() == true));
        services.AddHostedService<SetupTokenService>();
        return services;
    }
}

/// <summary>First-run setup runs before any organization exists, so <c>/setup/owner</c> is served without organization resolution (the setup token is the credential).</summary>
internal sealed class SetupPathExemption : IOrganizationResolutionExemption
{
    public bool Exempts(PathString path) => path.Equals("/setup/owner", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Issues the setup token when the host starts while setup is open (FR-PLT-001) and leaves it in the operator's file. The token is never written to the logs or the console: the log says only
/// where it is and how to read it. Retries until the database is ready; never throws into the host.
/// </summary>
internal sealed partial class SetupTokenService(IServiceScopeFactory scopes, ISetupTokenDelivery delivery, ILogger<SetupTokenService> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var outcome = await scope.ServiceProvider.GetRequiredService<SetupTokenIssuer>().IssueAndDeliverAsync(delivery, stoppingToken);
                switch (outcome.Kind)
                {
                    case SetupTokenOutcomeKind.Delivered:
                        LogDelivered(logger, delivery.Location, SetupTokenCommand.Name);
                        break;
                    case SetupTokenOutcomeKind.AlreadyWaiting:
                        LogWaiting(logger, delivery.Location, SetupTokenCommand.Name);
                        break;
                    case SetupTokenOutcomeKind.Unavailable:
                        LogUnavailable(logger, outcome.Detail ?? string.Empty);
                        break;
                }

                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                LogRetry(logger, ex.GetType().Name);
                await Task.Delay(RetryDelay, stoppingToken);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "SETUP MODE: a setup token (valid 30 minutes) is in {Location}. Read it once with the '{Command}' command of this host.")]
    private static partial void LogDelivered(ILogger logger, string location, string command);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SETUP MODE: an earlier setup token file is still in {Location} and was left as it is. Read it with the '{Command}' command; if it has expired, restart afterwards for a new one.")]
    private static partial void LogWaiting(ILogger logger, string location, string command);

    [LoggerMessage(Level = LogLevel.Error, Message = "SETUP MODE: no setup token was issued, so setup cannot be completed. {Reason}")]
    private static partial void LogUnavailable(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Setup token could not be issued yet ({ErrorType}); retrying.")]
    private static partial void LogRetry(ILogger logger, string errorType);
}
