using Synvro.BuildingBlocks.Application.Commands;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;

namespace Synvro.Modules.Notifications.Infrastructure;

/// <summary>Secrets of module 003, read once at startup. Anything missing or malformed stops the host (fail closed); messages never name the value.</summary>
public sealed record NotificationsSecrets(PayloadKeyRing Keys, byte[] RecipientSalt)
{
    public const string Section = "Notifications";

    /// <summary>
    /// <c>Notifications:PayloadKey</c> (base64, exactly 32 bytes), optional <c>Notifications:PayloadKeyVersion</c> (1 to 255, default 1), optional <c>Notifications:RetiredPayloadKeys:&lt;version&gt;</c> (base64, 32 bytes),
    /// <c>Notifications:RecipientSalt</c> (base64, at least 16 bytes).
    /// </summary>
    public static NotificationsSecrets From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(Section);
        var version = section["PayloadKeyVersion"] is { Length: > 0 } v ? (byte.TryParse(v, out var parsed) && parsed > 0 ? parsed : throw Invalid("Notifications:PayloadKeyVersion")) : (byte)1;
        var key = Decode(section["PayloadKey"], "Notifications:PayloadKey", 32, exact: true);
        var retired = new Dictionary<byte, byte[]>();
        foreach (var child in section.GetSection("RetiredPayloadKeys").GetChildren())
        {
            var retiredVersion = byte.TryParse(child.Key, out var rv) && rv > 0 && rv != version ? rv : throw Invalid($"Notifications:RetiredPayloadKeys:{child.Key}");
            retired[retiredVersion] = Decode(child.Value, $"Notifications:RetiredPayloadKeys:{child.Key}", 32, exact: true);
        }

        var salt = Decode(section["RecipientSalt"], "Notifications:RecipientSalt", 16, exact: false);
        return new NotificationsSecrets(new PayloadKeyRing(version, key, retired), salt);
    }

    private static byte[] Decode(string? value, string name, int length, bool exact)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Setting '{name}' is required.");
        }

        Span<byte> buffer = new byte[value.Length];
        if (!Convert.TryFromBase64String(value, buffer, out var written) || (exact ? written != length : written < length))
        {
            throw Invalid(name, length, exact);
        }

        return buffer[..written].ToArray();
    }

    private static InvalidOperationException Invalid(string name, int length = 0, bool exact = true) =>
        new(length == 0 ? $"Setting '{name}' is invalid." : $"Setting '{name}' must be base64 of {(exact ? "exactly" : "at least")} {length} bytes.");
}

/// <summary>Settings of the delivery worker (<c>Notifications:Delivery</c>).</summary>
public sealed class NotificationDeliveryOptions
{
    public const string Section = "Notifications:Delivery";

    public bool Enabled { get; set; } = true;

    [System.ComponentModel.DataAnnotations.Range(1, 300)]
    public int PollSeconds { get; set; } = 5;

    [System.ComponentModel.DataAnnotations.Range(1, 200)]
    public int BatchSize { get; set; } = 20;
}

public static class NotificationsExtensions
{
    /// <summary>Registers the queue (<see cref="INotificationSender"/>) of module 003. Requires <c>AddSynvroPersistence</c>. Throws at startup when the secrets are missing or malformed.</summary>
    public static IServiceCollection AddNotificationsModule(this IServiceCollection services, IConfiguration configuration) =>
        services.AddNotificationsModule(NotificationsSecrets.From(configuration));

    public static IServiceCollection AddNotificationsModule(this IServiceCollection services, NotificationsSecrets secrets)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(secrets);
        services.AddSingleton(NotificationsMigrations.Source);
        services.AddSingleton(NotificationsErasure.Step);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IPayloadSealer>(new AesGcmPayloadSealer(secrets.Keys));
        services.AddSingleton<PostgresDeliveryStore>();
        services.AddScoped<Synvro.BuildingBlocks.Application.Events.IIntegrationEventConsumer, NotificationsProvisioningConsumer>();
        services.AddSingleton<IDeliveryStore>(sp => sp.GetRequiredService<PostgresDeliveryStore>());
        services.AddSingleton<INotificationHistory>(sp => sp.GetRequiredService<PostgresDeliveryStore>());
        services.AddSingleton<ITemplateRepository, PostgresTemplateRepository>();
        services.AddSingleton<ITemplateStore, TemplateStore>();
        services.AddScoped<INotificationAdminStore, PostgresAdminStore>();
        services.AddSingleton<ITemplateValidator, TemplateSandboxValidator>();
        services.AddScoped<NotificationAdminQueries>();
        services.AddScoped<ICommandHandler<PutEmailSettingsCommand, EmailSettingsDto>, PutEmailSettingsHandler>();
        services.AddScoped<ICommandHandler<PutTemplateCommand, TemplateDto>, PutTemplateHandler>();
        services.TryAddSingleton<IOrganizationDefaultLocale, NoOrganizationDefaultLocale>();
        services.AddSingleton<IMessageRenderer, TemplateMessageRenderer>();
        services.AddSingleton<INotificationSender>(sp => new NotificationSender(sp.GetRequiredService<IDeliveryStore>(), sp.GetRequiredService<IPayloadSealer>(), secrets.RecipientSalt, sp.GetRequiredService<TimeProvider>()));
        return services;
    }

    public static IServiceCollection AddSmtpChannel(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var options = configuration.GetSection(SmtpOptions.Section).Get<SmtpOptions>() ?? new SmtpOptions();
        var trust = SmtpTrust.Load(options.TrustedCaBundlePath); // first, so that a bad bundle stops startup even without a platform server
        if (string.IsNullOrWhiteSpace(options.Host))
        {
            return services; // no platform server: the worker stays idle (and warns) unless an organization has its own override
        }

        services.AddSingleton(options);
        services.AddSingleton<IEmailSettingsStore, PostgresEmailSettingsStore>();
        services.AddSingleton<INotificationChannel>(sp => new SmtpNotificationChannel(options, sp.GetRequiredService<IEmailSettingsStore>(), sp.GetService<ISecretResolver>(), sp.GetRequiredService<ILogger<SmtpNotificationChannel>>(), trust));
        return services;
    }

    /// <summary>
    /// Registers the delivery worker (worker hosts only; call after <see cref="AddNotificationsModule(IServiceCollection, IConfiguration)"/>). It needs an <see cref="INotificationChannel"/> (see <see cref="AddSmtpChannel"/>) and an
    /// <see cref="IMessageRenderer"/>; until both are registered it only logs a warning and leaves messages queued.
    /// </summary>
    public static IServiceCollection AddNotificationDelivery(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddValidatedOptions<NotificationDeliveryOptions>(NotificationDeliveryOptions.Section);
        services.AddHostedService<NotificationDeliveryService>();
        return services;
    }
}

internal sealed partial class NotificationDeliveryService(IServiceProvider services, IOrganizationLister organizations, IOptions<NotificationDeliveryOptions> options, ILogger<NotificationDeliveryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            return;
        }

        var channel = services.GetService<INotificationChannel>();
        var renderer = services.GetService<IMessageRenderer>();
        if (channel is null || renderer is null)
        {
            LogIdle(logger);
            return;
        }

        var processor = new DeliveryProcessor(services.GetRequiredService<IDeliveryStore>(), services.GetRequiredService<IPayloadSealer>(), renderer, channel, services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<DeliveryProcessor>>());
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.PollSeconds));
        do
        {
            try
            {
                foreach (var organization in await organizations.ListIdsAsync(stoppingToken))
                {
                    try
                    {
                        await processor.RunOrganizationAsync(organization, settings.BatchSize, stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        LogOrganizationFailed(logger, organization, ex.GetType().Name);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                LogRunFailed(logger, ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(EventId = 34, Level = LogLevel.Warning, Message = "Notification delivery is idle: no provider (INotificationChannel) or renderer (IMessageRenderer) is registered; queued messages wait")]
    private static partial void LogIdle(ILogger logger);

    [LoggerMessage(EventId = 35, Level = LogLevel.Warning, Message = "Notification delivery failed for organization {OrganizationId}: {ErrorType}")]
    private static partial void LogOrganizationFailed(ILogger logger, Guid organizationId, string errorType);

    [LoggerMessage(EventId = 36, Level = LogLevel.Error, Message = "Notification delivery run failed: {ErrorType}")]
    private static partial void LogRunFailed(ILogger logger, string errorType);
}
