using Synvro.Modules.Authorization.Infrastructure;
using Synvro.Modules.UsersCredentials.Infrastructure;
using Synvro.Modules.Applications.Infrastructure;
using Synvro.Modules.Sessions.Infrastructure;
using Synvro.Modules.KeyLifecycle.Infrastructure;
using Synvro.Modules.Protocol.Infrastructure;
using System.Diagnostics;
using Npgsql;
using Synvro.BuildingBlocks.Infrastructure.Migrations;
using Synvro.Modules.OrganizationTenancy.Infrastructure;
using Synvro.Modules.PlatformBootstrap.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// A real PostgreSQL with the platform migrations applied by the migrator role, and connections as the restricted application role. Reused by every data module:
/// add the module's migration source below and its tables to the isolation scenarios (M1 exit: reusable fixture).
/// Set <c>SYNVRO_TEST_PG</c> to a connection string of a superuser on an empty database to reuse an existing server; otherwise a uniquely named container is
/// started with the <c>podman</c> or <c>docker</c> CLI and removed afterwards (Testcontainers' start call hangs on Podman, so it is not used).
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string AppPassword = "app-test-pw";

    public const string RetentionPassword = "ret-test-pw";

    private Func<Task>? _removePostgres;
    private string _cli = "docker";

    public string AppConnectionString { get; private set; } = null!;

    public string AdminConnectionString { get; private set; } = null!;

    /// <summary>A development-mode OpenBao for the key lifecycle tests (Transit). In memory, unsealed, removed afterwards.</summary>
    public string OpenBaoAddress { get; private set; } = null!;

    public const string OpenBaoToken = "bao-test-token";

    private string? _baoContainer;

    public NpgsqlDataSource App { get; private set; } = null!;

    public NpgsqlDataSource Migrator { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var admin = Environment.GetEnvironmentVariable("SYNVRO_TEST_PG") ?? await StartContainerAsync();
        var runner = new MigrationRunner(admin, [CoreMigrations.Source, OrganizationTenancyMigrations.Source, PlatformMigrations.Source, AuthorizationMigrations.Source, UsersMigrations.Source, ApplicationsMigrations.Source, SessionsMigrations.Source, Synvro.Modules.Consent.Infrastructure.ConsentMigrations.Source, Synvro.Modules.Notifications.Infrastructure.NotificationsMigrations.Source, Synvro.Modules.MfaTotp.Infrastructure.MfaTotpMigrations.Source, ProtocolMigrations.Source, KeysMigrations.Source, Synvro.Bff.BffMigrations.Source, Synvro.Modules.Audit.Infrastructure.AuditMigrations.Source, Synvro.Modules.UnitsGroups.Infrastructure.UnitsMigrations.Source, Synvro.Modules.OidcFederation.Infrastructure.FederationMigrations.Source, Synvro.Modules.ManagementApi.Infrastructure.ManagementApiMigrations.Source], new RolePasswords(AppPassword, RetentionPassword));
        await runner.ApplyAsync(CancellationToken.None);
        AdminConnectionString = admin;
        Migrator = NpgsqlDataSource.Create(admin);
        var app = new NpgsqlConnectionStringBuilder(admin) { Username = "synvro_app", Password = AppPassword, MaxPoolSize = 8, ConnectionIdleLifetime = 2, ConnectionPruningInterval = 1 }; // every test builds a host with its own pool: close idle connections fast so the server limit is not reached
        AppConnectionString = app.ConnectionString;
        App = NpgsqlDataSource.Create(AppConnectionString);
        await StartOpenBaoAsync();
    }

    private async Task StartOpenBaoAsync()
    {
        _cli = File.Exists("/usr/bin/podman") ? "podman" : _cli;
        _baoContainer = "synvro-bao-" + Guid.NewGuid().ToString("N")[..10];
        await RunAsync(_cli, $"run -d --name {_baoContainer} -p 127.0.0.1::8200 docker.io/openbao/openbao:2 server -dev -dev-root-token-id={OpenBaoToken} -dev-listen-address=0.0.0.0:8200");
        var mapping = (await RunAsync(_cli, $"port {_baoContainer} 8200/tcp")).Trim().Split('\n')[0];
        OpenBaoAddress = $"http://127.0.0.1:{mapping[(mapping.LastIndexOf(':') + 1)..]}";
        using var http = new HttpClient();
        for (var attempt = 0; attempt < 60; attempt++)
        {
            try
            {
                if ((await http.GetAsync(OpenBaoAddress + "/v1/sys/health")).IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (Exception e) when (e is HttpRequestException or System.Net.Sockets.SocketException or IOException)
            {
            }

            await Task.Delay(500);
        }

        throw new TimeoutException("OpenBao did not start in 30 s.");
    }

    /// <summary>Copies <paramref name="directory"/> into the OpenBao container and runs its <c>setup.sh</c> there, with the given <c>exec</c> options (environment).</summary>
    public async Task RunInOpenBaoAsync(string directory, IReadOnlyList<string> environment)
    {
        var target = "/tmp/synvro-" + Guid.NewGuid().ToString("N")[..10]; // one copy per call: tests may call this at the same time
        await RunAsync(_cli, $"cp \"{directory}\" {_baoContainer}:{target}");
        await RunAsync(_cli, $"exec {string.Join(' ', environment)} {_baoContainer} sh {target}/setup.sh");
    }

    public async Task DisposeAsync()
    {
        await App.DisposeAsync();
        await Migrator.DisposeAsync();
        if (_baoContainer is not null)
        {
            await RunAsync(_cli, $"rm -f {_baoContainer}");
        }

        if (_removePostgres is not null)
        {
            await _removePostgres();
        }
    }

    private async Task<string> StartContainerAsync()
    {
        var (connection, remove) = await StartPostgresAsync();
        _removePostgres = remove;
        return connection;
    }

    /// <summary>A PostgreSQL server of the caller's own, for what is shared by every database of a server (roles). The caller removes it.</summary>
    internal static async Task<(string Connection, Func<Task> Remove)> StartPostgresAsync()
    {
        var cli = File.Exists("/usr/bin/podman") ? "podman" : "docker";
        var name = "synvro-it-" + Guid.NewGuid().ToString("N")[..10];
        await RunAsync(cli, $"run -d --name {name} -e POSTGRES_USER=synvro_migrator -e POSTGRES_PASSWORD=migrator-test-pw -e POSTGRES_DB=synvro -p 127.0.0.1::5432 docker.io/library/postgres:17-alpine");
        var mapping = (await RunAsync(cli, $"port {name} 5432/tcp")).Trim().Split('\n')[0];
        var port = mapping[(mapping.LastIndexOf(':') + 1)..];
        var connection = $"Host=127.0.0.1;Port={port};Username=synvro_migrator;Password=migrator-test-pw;Database=synvro";
        for (var attempt = 0; attempt < 60; attempt++)
        {
            try
            {
                await using var probe = new NpgsqlConnection(connection);
                await probe.OpenAsync();
                return (connection, () => RunAsync(cli, $"rm -f {name}"));
            }
            catch (Exception e) when (e is NpgsqlException or System.Net.Sockets.SocketException or EndOfStreamException)
            {
                await Task.Delay(1000);
            }
        }

        throw new TimeoutException("PostgreSQL did not start in 60 s.");
    }

    /// <summary>A Valkey of the caller's own that asks for <paramref name="password"/>. The caller removes it.</summary>
    internal static async Task<(int Port, Func<Task> Remove, Func<string, Task> Control)> StartValkeyAsync(string password)
    {
        var cli = File.Exists("/usr/bin/podman") ? "podman" : "docker";
        var name = "synvro-it-" + Guid.NewGuid().ToString("N")[..10];
        await RunAsync(cli, $"run -d --name {name} -p 127.0.0.1::6379 docker.io/valkey/valkey:8 valkey-server --requirepass {password}");
        var mapping = (await RunAsync(cli, $"port {name} 6379/tcp")).Trim().Split('\n')[0];
        var port = int.Parse(mapping[(mapping.LastIndexOf(':') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        var probe = new Synvro.BuildingBlocks.Infrastructure.Health.ValkeyHealthComponent("127.0.0.1", port, password);
        for (var attempt = 0; attempt < 60; attempt++)
        {
            if ((await probe.CheckAsync(CancellationToken.None)).State == Synvro.BuildingBlocks.Infrastructure.Health.HealthState.Up)
            {
                return (port, () => RunAsync(cli, $"rm -f {name}"), verb => RunAsync(cli, $"{verb} {name}"));
            }

            await Task.Delay(500);
        }

        throw new TimeoutException("Valkey did not start in 30 s.");
    }

    private static async Task<string> RunAsync(string file, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true })
            ?? throw new InvalidOperationException($"Could not start {file}.");
        var output = await p.StandardOutput.ReadToEndAsync();
        var error = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return p.ExitCode == 0 ? output : throw new InvalidOperationException($"{file} {args} failed: {error}");
    }
}

[CollectionDefinition("postgres")]
public sealed class PostgresFixtureDefinition : ICollectionFixture<PostgresFixture>;
