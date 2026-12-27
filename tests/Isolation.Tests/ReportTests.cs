using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Application.Reports;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Infrastructure;
using Synvro.Modules.ManagementApi.Application;
using Synvro.Modules.ManagementApi.Contracts;
using Synvro.Modules.ManagementApi.Infrastructure;
using Synvro.Modules.UsersCredentials.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>Reports (FR-API-007, AS-API-09): requested through the command bus, built from the organization's own rows, downloaded once. Real PostgreSQL, application role.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class ReportTests(PostgresFixture pg)
{
    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed class Actor : ICurrentActor
    {
        EventActor ICurrentActor.Actor { get; } = new("user", Guid.CreateVersion7());
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "corr-report";
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public DateTimeOffset UtcNow => Now;
    }

    private sealed class Holds(HashSet<string> permissions) : IPermissionAuthorizer
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(permissions.Contains(permission));
    }

    private readonly Clock _clock = new();
    private readonly HashSet<string> _permissions = ["report.request", "report.read", "user.read", "app.read"];

    private ServiceProvider Services()
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSynvroCommands();
        s.AddSynvroPersistence(pg.AppConnectionString);
        s.AddSingleton<IClock>(_clock);
        s.AddSingleton<ICurrentActor, Actor>();
        s.AddSingleton<ICorrelationContext, Correlation>();
        s.AddSingleton<IPermissionAuthorizer>(new Holds(_permissions));
        s.AddSingleton<IReportGenerator, UserListReport>();
        s.AddSingleton<IReportGenerator, ApplicationListReport>();
        s.AddReports();
        return s.BuildServiceProvider();
    }

    private static async Task<T> InAsync<T>(ServiceProvider sp, Guid organization, Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = sp.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(organization), "r", new Uri("https://r.auth.localhost/")));
        return await action(scope.ServiceProvider);
    }

    private static Task<Result<ReportDto>> RequestAsync(ServiceProvider sp, Guid organization, string type, string format, Dictionary<string, string>? filters = null, string? key = null) =>
        InAsync(sp, organization, p => p.GetRequiredService<ICommandBus>().SendAsync(new RequestReportCommand(type, format, filters, key), default));

    private static Task<Result<ReportDto>> StatusAsync(ServiceProvider sp, Guid organization, Guid report) =>
        InAsync(sp, organization, p => p.GetRequiredService<ReportQueries>().GetAsync(report, default));

    private static Task<Result<ReportFile>> DownloadAsync(ServiceProvider sp, Guid organization, Guid report) =>
        InAsync(sp, organization, p => p.GetRequiredService<ICommandBus>().SendAsync(new DownloadReportCommand(report), default));

    private static Task BuildAsync(ServiceProvider sp, Guid organization, Guid report, int limit = 100_000) =>
        new ReportBuilder(sp.GetRequiredService<NpgsqlDataSource>(), sp.GetServices<IReportGenerator>(), TimeProvider.System, limit).HandleAsync(
            new EventMessage(Guid.CreateVersion7(), organization, ManagementApiEventTypes.ReportRequested, new EventActor("user", Guid.CreateVersion7()),
                JsonSerializer.SerializeToElement(new ReportRequested(report), JsonSerializerOptions.Web), "corr", DateTimeOffset.UtcNow),
            default);

    private async Task ExecuteAsync(string sql, params (string, object)[] parameters)
    {
        await using var connection = await pg.Migrator.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private Task UserAsync(Guid organization, string username, string status = "Active") =>
        ExecuteAsync("INSERT INTO users.users (id, organization_id, username, status) VALUES (@i, @o, @u, @s)", ("i", Guid.CreateVersion7()), ("o", organization), ("u", username), ("s", status));

    [Fact]
    [Trait("FR", "FR-API-007")]
    [Trait("AS", "AS-API-09")]
    public async Task A_report_holds_the_rows_of_its_organization_and_is_downloaded_once()
    {
        var organization = Guid.CreateVersion7();
        await UserAsync(organization, "a@example.test");
        await UserAsync(organization, "gone@example.test", "Deleted");
        await UserAsync(organization, "=cmd@example.test", "Suspended");
        await UserAsync(Guid.CreateVersion7(), "other@example.test");
        await using var sp = Services();

        var requested = await RequestAsync(sp, organization, "user-list", "csv");
        Assert.True(requested.IsSuccess, requested.IsFailure ? requested.Error.Code : null);
        Assert.Equal(("Queued", null), (requested.Value.Status, requested.Value.DownloadUrl));
        Assert.Equal("report.not_found", (await DownloadAsync(sp, organization, requested.Value.Id)).Error.Code);

        await BuildAsync(sp, organization, requested.Value.Id);
        var status = (await StatusAsync(sp, organization, requested.Value.Id)).Value;
        Assert.Equal(("Completed", $"/admin/v1/organizations/{organization}/reports/{status.Id}/content"), (status.Status, status.DownloadUrl));

        var file = await DownloadAsync(sp, organization, requested.Value.Id);
        Assert.True(file.IsSuccess, file.IsFailure ? file.Error.Code : null);
        var lines = Encoding.UTF8.GetString(file.Value.Content).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("text/csv", file.Value.ContentType);
        Assert.StartsWith("\"id\",\"username\",\"displayName\",\"status\"", lines[0], StringComparison.Ordinal);
        Assert.Equal(3, lines.Length); // the header, and neither the deleted user nor the other organization's
        Assert.Contains("\"'=cmd@example.test\"", lines[2], StringComparison.Ordinal);

        Assert.Equal("report.not_found", (await DownloadAsync(sp, organization, requested.Value.Id)).Error.Code);
        Assert.Equal("Expired", (await StatusAsync(sp, organization, requested.Value.Id)).Value.Status);
    }

    [Fact]
    [Trait("FR", "FR-API-007")]
    [Trait("AS", "AS-API-09")]
    public async Task Json_filters_and_organizations()
    {
        var organization = Guid.CreateVersion7();
        await ExecuteAsync(
            "INSERT INTO apps.applications (id, organization_id, client_id, name, type, status, grant_types) VALUES (gen_random_uuid(), @o, @a, 'Machine', 'm2m', 'Active', '{client_credentials}'), (gen_random_uuid(), @o, @b, 'Site', 'web', 'Active', '{authorization_code}')",
            ("o", organization), ("a", Guid.NewGuid().ToString("N")), ("b", Guid.NewGuid().ToString("N")));
        await using var sp = Services();

        var requested = (await RequestAsync(sp, organization, "application-list", "json", new() { ["type"] = "m2m" })).Value;
        await BuildAsync(sp, organization, requested.Id);
        var other = Guid.CreateVersion7();
        Assert.Equal("report.not_found", (await StatusAsync(sp, other, requested.Id)).Error.Code);
        Assert.Equal("report.not_found", (await DownloadAsync(sp, other, requested.Id)).Error.Code);
        var file = (await DownloadAsync(sp, organization, requested.Id)).Value;

        using var document = JsonDocument.Parse(file.Content);
        var row = Assert.Single(document.RootElement.EnumerateArray().ToList());
        Assert.Equal(("Machine", "m2m"), (row.GetProperty("name").GetString(), row.GetProperty("type").GetString()));
    }

    [Fact]
    [Trait("FR", "FR-API-007")]
    [Trait("AS", "AS-API-09")]
    public async Task The_data_permission_of_the_report_is_needed_to_ask_and_to_download()
    {
        var organization = Guid.CreateVersion7();
        await using var sp = Services();
        var requested = (await RequestAsync(sp, organization, "user-list", "json")).Value;
        await BuildAsync(sp, organization, requested.Id);

        _permissions.Remove("user.read");

        Assert.Equal("authz.denied", (await RequestAsync(sp, organization, "user-list", "json")).Error.Code);
        Assert.Equal("authz.denied", (await DownloadAsync(sp, organization, requested.Id)).Error.Code);
        _permissions.Add("user.read");
        Assert.True((await DownloadAsync(sp, organization, requested.Id)).IsSuccess);
    }

    [Theory]
    [Trait("FR", "FR-API-007")]
    [InlineData("user-list", "pdf", null, null, "report.format_unsupported")]
    [InlineData("user-list", "xml", null, null, "report.format_unsupported")]
    [InlineData("secrets", "csv", null, null, "report.type_unknown")]
    [InlineData("user-list", "csv", "username", "a", "report.filter_invalid")]
    [InlineData("user-list", "csv", "status", "Deleted", "report.filter_invalid")]
    public async Task A_request_that_cannot_be_met_is_refused(string type, string format, string? filter, string? value, string code)
    {
        await using var sp = Services();

        var result = await RequestAsync(sp, Guid.CreateVersion7(), type, format, filter is null ? null : new() { [filter] = value! });

        Assert.Equal(code, result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-API-007")]
    [Trait("AS", "AS-API-04")]
    public async Task At_most_five_are_kept_a_repeated_request_adds_none_and_one_too_large_fails()
    {
        var organization = Guid.CreateVersion7();
        await UserAsync(organization, "a@example.test");
        await UserAsync(organization, "b@example.test");
        await using var sp = Services();
        var first = (await RequestAsync(sp, organization, "user-list", "csv", key: "report-1")).Value;
        Assert.Equal(first.Id, (await RequestAsync(sp, organization, "user-list", "csv", key: "report-1")).Value.Id);

        await BuildAsync(sp, organization, first.Id, limit: 1);
        Assert.Equal("Failed", (await StatusAsync(sp, organization, first.Id)).Value.Status);

        // The failed job holds nothing, so it does not count towards the five.
        for (var i = 0; i < 5; i++)
        {
            Assert.True((await RequestAsync(sp, organization, "user-list", "csv")).IsSuccess);
        }

        Assert.Equal("report.limit", (await RequestAsync(sp, organization, "user-list", "csv")).Error.Code);
        _clock.Now += TimeSpan.FromHours(25);
        Assert.True((await RequestAsync(sp, organization, "user-list", "csv")).IsSuccess);
        Assert.Equal("Expired", (await StatusAsync(sp, organization, first.Id)).Value.Status);
    }

    [Fact]
    [Trait("FR", "FR-API-007")]
    public async Task A_file_past_its_period_is_removed_by_the_retention_role()
    {
        var organization = Guid.CreateVersion7();
        await using var sp = Services();
        var requested = (await RequestAsync(sp, organization, "user-list", "json")).Value;
        await BuildAsync(sp, organization, requested.Id);
        await ExecuteAsync("UPDATE api.report_jobs SET expires_at = now() - interval '1 minute' WHERE id = @i", ("i", requested.Id));
        await using var retention = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(pg.AppConnectionString) { Username = "synvro_retention", Password = PostgresFixture.RetentionPassword, Pooling = false }.ConnectionString);

        Assert.True(await new ReportExpiry(retention).RunAsync(default) >= 1);

        await using var check = await pg.Migrator.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT status = 'Expired' AND content IS NULL FROM api.report_jobs WHERE id = @i", check);
        command.Parameters.AddWithValue("i", requested.Id);
        Assert.Equal(true, await command.ExecuteScalarAsync());
    }
}
