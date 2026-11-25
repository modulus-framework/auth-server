using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>The secret pepper, base64 of at least 32 random bytes. Null or too short means no secret can be issued or verified (fail closed). OpenBao-backed in production (module 006).</summary>
public sealed record ClientSecretPepperOptions(string? Base64Key, short Id = 1);

internal sealed class ConfiguredPepperSource : IClientSecretPepperSource
{
    private readonly Pepper? _pepper;

    public ConfiguredPepperSource(ClientSecretPepperOptions options)
    {
        if (options.Base64Key is { Length: > 0 } text)
        {
            try
            {
                var key = Convert.FromBase64String(text);
                _pepper = key.Length >= 32 ? new Pepper(options.Id, key) : null;
            }
            catch (FormatException)
            {
                _pepper = null;
            }
        }
    }

    public Pepper? Current => _pepper;

    public Pepper? Find(short id) => _pepper is { } p && p.Id == id ? p : null;
}

public static class ApplicationsExtensions
{
    /// <summary>Registers module 008 (requires <c>AddSynvroPersistence</c> and <c>AddSynvroCommands</c>). Replaces the deny-all client directory of module 007.</summary>
    public static IServiceCollection AddApplicationsModule(this IServiceCollection services, ClientSecretPepperOptions pepper)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(pepper);
        services.AddSingleton(ApplicationsMigrations.Source);
        services.AddSingleton<IClientSecretPepperSource>(new ConfiguredPepperSource(pepper));
        services.AddSingleton<ClientSecrets>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IApplicationStore, PostgresApplicationStore>();
        services.AddSingleton<IAdminSignInClientPort, AdminSignInClientPort>();
        services.RemoveAll<IProtocolClientDirectory>();
        services.AddSingleton<IProtocolClientDirectory, PostgresClientDirectory>();
        services.AddScoped<ICommandHandler<CreateApplicationCommand, CreatedApplicationDto>, CreateApplicationHandler>();
        services.AddScoped<ICommandHandler<RotateClientSecretCommand, RotatedSecretDto>, RotateClientSecretHandler>();
        services.AddScoped<ICommandHandler<RevokeCredentialCommand, CredentialInfoDto>, RevokeCredentialHandler>();
        services.AddScoped<ApplicationQueries>();
        services.AddScoped<ICommandHandler<SetApplicationStatusCommand, ApplicationDto>, SetApplicationStatusHandler>();
        services.AddScoped<ICommandHandler<ReplaceApplicationUrisCommand, UriListDto>, ReplaceApplicationUrisHandler>();
        services.AddScoped<ICommandHandler<SetBackchannelLogoutCommand, BackchannelLogoutDto>, SetBackchannelLogoutHandler>();
        services.AddScoped<ICommandHandler<SetApplicationMfaPolicyCommand, MfaPolicyDto>, SetApplicationMfaPolicyHandler>();
        services.AddScoped<ICommandHandler<PatchApplicationCommand, ApplicationDto>, PatchApplicationHandler>();
        return services;
    }
}
