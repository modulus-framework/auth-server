using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.Modules.PlatformBootstrap.Application;
using Synvro.Modules.PlatformBootstrap.Application.Admins;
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
        services.AddScoped<SetupTokenIssuer>();
        services.AddScoped<PlatformAdminQueries>();
        services.AddSingleton<IOrganizationResolutionExemption, SetupPathExemption>();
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
/// Issues the setup token when the host starts while setup is open (FR-PLT-001) and writes it to the console only: not to the logging pipeline, which may ship to external systems.
/// Retries until the database is ready; never throws into the host.
/// </summary>
internal sealed partial class SetupTokenService(IServiceScopeFactory scopes, ILogger<SetupTokenService> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var token = await scope.ServiceProvider.GetRequiredService<SetupTokenIssuer>().IssueIfSetupOpenAsync(stoppingToken);
                if (token is not null)
                {
                    await Console.Error.WriteLineAsync($"[synvro] SETUP MODE: one-time setup token (valid 15 minutes, shown once): {token}");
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Setup token could not be issued yet ({ErrorType}); retrying.")]
    private static partial void LogRetry(ILogger logger, string errorType);
}
