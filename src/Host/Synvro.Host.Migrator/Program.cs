using Microsoft.Extensions.Configuration;
using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Configuration;
using Synvro.BuildingBlocks.Infrastructure.Migrations;
using Synvro.Modules.OrganizationTenancy.Infrastructure;
using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.UsersCredentials.Infrastructure;
using Synvro.Modules.Applications.Infrastructure;
using Synvro.Modules.MfaTotp.Infrastructure;
using Synvro.Modules.KeyLifecycle.Infrastructure;
using Synvro.Modules.Notifications.Infrastructure;
using Synvro.Modules.Consent.Infrastructure;
using Synvro.Modules.Sessions.Infrastructure;
using Synvro.Modules.Protocol.Infrastructure;
using Synvro.Modules.PlatformBootstrap.Infrastructure;

// One-shot migrator: waits for PostgreSQL, applies pending migrations as the owner role, exits 0.
// Settings (environment, prefix SYNVRO_): Database__MigratorConnectionString, Database__AppPassword, Database__RetentionPassword. The two passwords are needed while the roles do not
// exist yet. Every run checks that existing roles refuse the published password; Database__AcceptUncheckedRolePasswords=true goes on when that cannot be checked.
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var configuration = await ConfigurationLoader.LoadAsync(new Dictionary<string, string?>(), [], "SYNVRO_", resolver: null, cts.Token);
var settings = configuration.GetSection("Database").Get<DatabaseSettings>() ?? new DatabaseSettings();
if (string.IsNullOrWhiteSpace(settings.MigratorConnectionString))
{
    Console.Error.WriteLine("Setting 'Database:MigratorConnectionString' is required.");
    return 2;
}

var runner = new MigrationRunner(
    settings.MigratorConnectionString,
    [CoreMigrations.Source, OrganizationTenancyMigrations.Source, PlatformMigrations.Source, AuthorizationMigrations.Source, UsersMigrations.Source, ApplicationsMigrations.Source, SessionsMigrations.Source, ConsentMigrations.Source, NotificationsMigrations.Source, MfaTotpMigrations.Source, ProtocolMigrations.Source, KeysMigrations.Source, Synvro.Bff.BffMigrations.Source, Synvro.Modules.Audit.Infrastructure.AuditMigrations.Source, Synvro.Modules.UnitsGroups.Infrastructure.UnitsMigrations.Source, Synvro.Modules.OidcFederation.Infrastructure.FederationMigrations.Source, Synvro.Modules.ManagementApi.Infrastructure.ManagementApiMigrations.Source],
    new RolePasswords(settings.AppPassword, settings.RetentionPassword, settings.AcceptUncheckedRolePasswords),
    Console.Error.WriteLine);

var deadline = DateTime.UtcNow.AddSeconds(90);
while (true)
{
    try
    {
        var applied = await runner.ApplyAsync(cts.Token);
        Console.WriteLine(applied.Count == 0 ? "Migrations: nothing to apply." : $"Migrations applied: {string.Join(", ", applied)}");
        return 0;
    }
    catch (RolePasswordRequiredException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 2;
    }
    catch (Exception ex) when (ex is NpgsqlException or System.Net.Sockets.SocketException or IOException && DateTime.UtcNow < deadline)
    {
        Console.WriteLine("Waiting for PostgreSQL...");
        await Task.Delay(TimeSpan.FromSeconds(2), cts.Token);
    }
}
