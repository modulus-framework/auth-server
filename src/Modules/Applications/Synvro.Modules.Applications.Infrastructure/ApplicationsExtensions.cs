using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Protocol.Contracts;

namespace Synvro.Modules.Applications.Infrastructure;

/// <summary>
/// The peppers that key the hash of client secrets: <c>Applications:SecretPepper</c> (base64, at least 32 random bytes) with its id <c>Applications:SecretPepperId</c> (1 to 32767, default 1), and
/// <c>Applications:RetiredSecretPeppers:&lt;id&gt;</c> for earlier peppers that stored hashes still need. Each stored hash names its pepper. Interim until module 006 keeps them in OpenBao.
/// </summary>
public sealed record ClientSecretPepperOptions(string? Base64Key, string? Id = null, IReadOnlyDictionary<string, string?>? Retired = null);

/// <summary>Construction fails on any missing or unusable pepper, which stops the host (FR-FND-005); messages name the setting and never its value.</summary>
internal sealed class ConfiguredPepperSource : IClientSecretPepperSource
{
    private const int MinimumSize = 32;
    private readonly Dictionary<short, Pepper> _peppers = [];
    private readonly Pepper _current;

    public ConfiguredPepperSource(ClientSecretPepperOptions options)
    {
        var id = string.IsNullOrWhiteSpace(options.Id) ? (short)1 : IdOf(options.Id, "Applications:SecretPepperId");
        _current = new Pepper(id, KeyOf(options.Base64Key, "Applications:SecretPepper"));
        _peppers[id] = _current;
        foreach (var (retiredId, value) in options.Retired ?? new Dictionary<string, string?>())
        {
            var name = "Applications:RetiredSecretPeppers:" + retiredId;
            var pepper = new Pepper(IdOf(retiredId, name), KeyOf(value, name));
            if (!_peppers.TryAdd(pepper.Id, pepper))
            {
                throw new InvalidOperationException($"Setting '{name}' has the id of another configured pepper.");
            }
        }
    }

    public Pepper? Current => _current;

    public Pepper? Find(short id) => _peppers.GetValueOrDefault(id);

    private static short IdOf(string value, string name) =>
        short.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : throw new InvalidOperationException($"Setting '{name}' must be a pepper id from 1 to {short.MaxValue}.");

    private static byte[] KeyOf(string? value, string name)
    {
        var invalid = new InvalidOperationException($"Setting '{name}' is required: base64 of at least {MinimumSize} random bytes.");
        if (string.IsNullOrWhiteSpace(value))
        {
            throw invalid;
        }

        var buffer = new byte[value.Length];
        return Convert.TryFromBase64String(value, buffer, out var written) && written >= MinimumSize ? buffer[..written] : throw invalid;
    }
}

public static class ApplicationsExtensions
{
    /// <summary>Registers module 008 (requires <c>AddSynvroPersistence</c> and <c>AddSynvroCommands</c>). Replaces the deny-all client directory of module 007.</summary>
    public static IServiceCollection AddApplicationsModule(this IServiceCollection services, ClientSecretPepperOptions pepper, bool allowPrivateNetworks = false)
    {
        services.AddSingleton(ApplicationReports.List);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(pepper);
        services.AddSingleton(ApplicationsMigrations.Source);
        services.AddSingleton(ApplicationsErasure.Step);
        services.Configure<ClientKeySourceOptions>(o => o.AllowPrivateNetworks = allowPrivateNetworks);
        services.AddHttpClient(HttpClientKeySource.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(sp => HttpClientKeySource.Handler(sp.GetRequiredService<IOptions<ClientKeySourceOptions>>()));
        services.AddSingleton<HttpClientKeySource>();
        services.AddSingleton<IClientKeySource>(sp => sp.GetRequiredService<HttpClientKeySource>());
        services.AddSingleton<IClientSecretPepperSource>(new ConfiguredPepperSource(pepper));
        services.AddSingleton<ClientSecrets>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IApplicationStore, PostgresApplicationStore>();
        services.AddScoped<IApplicationNames, ApplicationNameLookup>();
        services.AddScoped<IApplicationCatalog, ApplicationCatalog>();
        services.AddSingleton<IAdminSignInClientPort, AdminSignInClientPort>();
        services.RemoveAll<IProtocolClientDirectory>();
        services.AddSingleton<IProtocolClientDirectory, PostgresClientDirectory>();
        services.RemoveAll<IResourceDirectory>();
        services.AddSingleton<IResourceDirectory, PostgresResourceDirectory>();
        services.RemoveAll<IScopeClaimDirectory>();
        services.AddSingleton<IScopeClaimDirectory, PostgresScopeClaimDirectory>();
        services.RemoveAll<IScopeRequirements>();
        services.AddSingleton<IScopeRequirements, PostgresScopeRequirements>();
        services.AddScoped<IResourceStore, PostgresResourceStore>();
        services.AddScoped<ResourceQueries>();
        services.AddScoped<IScopeStore, PostgresScopeStore>();
        services.AddScoped<ScopeQueries>();
        services.AddScoped<ICommandHandler<CreateScopeCommand, ScopeDto>, CreateScopeHandler>();
        services.AddScoped<ICommandHandler<UpdateScopeCommand, ScopeDto>, UpdateScopeHandler>();
        services.AddScoped<ICommandHandler<DeleteScopeCommand, DeletedScopeDto>, DeleteScopeHandler>();
        services.AddSingleton<IScopeDescriptions, PostgresScopeDescriptions>();
        services.AddScoped<ICommandHandler<CreateResourceCommand, ResourceDto>, CreateResourceHandler>();
        services.AddScoped<ICommandHandler<UpdateResourceCommand, ResourceDto>, UpdateResourceHandler>();
        services.AddScoped<ICommandHandler<DeleteResourceCommand, DeletedResourceDto>, DeleteResourceHandler>();
        services.AddScoped<ICommandHandler<CreateApplicationCommand, CreatedApplicationDto>, CreateApplicationHandler>();
        services.AddScoped<ICommandHandler<RotateClientSecretCommand, RotatedSecretDto>, RotateClientSecretHandler>();
        services.AddScoped<ICommandHandler<RevokeCredentialCommand, CredentialInfoDto>, RevokeCredentialHandler>();
        services.AddSingleton<ISystemClientSecretRotator, SystemClientSecretRotator>();
        services.AddScoped<ICommandHandler<RotateSystemClientSecretCommand, SystemClientSecretRotatedDto>, RotateSystemClientSecretHandler>();
        services.AddScoped<ApplicationQueries>();
        services.AddScoped<ICommandHandler<SetApplicationStatusCommand, ApplicationDto>, SetApplicationStatusHandler>();
        services.AddScoped<ICommandHandler<DeleteApplicationCommand, ApplicationDto>, DeleteApplicationHandler>();
        services.AddScoped<ICommandHandler<ReplaceApplicationUrisCommand, UriListDto>, ReplaceApplicationUrisHandler>();
        services.AddScoped<ICommandHandler<ReplaceApplicationOriginsCommand, UriListDto>, ReplaceApplicationOriginsHandler>();
        services.AddScoped<ICommandHandler<SetBackchannelLogoutCommand, BackchannelLogoutDto>, SetBackchannelLogoutHandler>();
        services.AddScoped<ICommandHandler<SetApplicationMfaPolicyCommand, MfaPolicyDto>, SetApplicationMfaPolicyHandler>();
        services.AddScoped<ICommandHandler<SetApplicationTokenPolicyCommand, TokenLifetimesDto>, SetApplicationTokenPolicyHandler>();
        services.AddScoped<ICommandHandler<RegisterClientKeyCommand, CredentialInfoDto>, RegisterClientKeyHandler>();
        services.AddScoped<ICommandHandler<SetClientJwksUriCommand, ClientJwksUriDto>, SetClientJwksUriHandler>();
        services.AddScoped<ICommandHandler<SetApplicationAssignmentPolicyCommand, AssignmentPolicyDto>, SetApplicationAssignmentPolicyHandler>();
        services.AddScoped<ICommandHandler<PatchApplicationCommand, ApplicationDto>, PatchApplicationHandler>();
        return services;
    }
}
