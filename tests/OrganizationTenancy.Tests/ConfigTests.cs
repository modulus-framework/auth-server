using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Config;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Tests;

public class ConfigTests
{
    private sealed class Outbox : IEventOutbox
    {
        public Task EnqueueAsync(EventEnvelope envelope, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Uow : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct) => Task.CompletedTask;

        public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;

        public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Audit : IAuditWriter
    {
        public List<string> Actions { get; } = [];

        public Task WriteAsync(AuditRecord record, CancellationToken ct) { Actions.Add(record.Action); return Task.CompletedTask; }
    }

    private sealed class Allow : IPermissionAuthorizer
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class Actor : ICurrentActor
    {
        public EventActor Actor_ { get; } = new("platform_admin", Guid.NewGuid());

        EventActor ICurrentActor.Actor => Actor_;
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "corr-6";
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class Context(OrganizationId id) : IOrganizationContext, IOrganizationContextAccessor
    {
        public OrganizationId OrganizationId => id;

        public string Slug => "acme";

        public Uri Issuer => new("https://acme.auth.localhost/");

        public IOrganizationContext? Current => this;
    }

    private sealed class Roles(JsonArray items) : IConfigSectionExporter
    {
        public string Section => "roles";

        public Task<JsonArray> ExportAsync(OrganizationId id, CancellationToken ct) => Task.FromResult((JsonArray)items.DeepClone());
    }

    private sealed class Harness
    {
        public Harness(JsonArray? roles = null)
        {
            Source = Organization.Create(OrganizationId.New(), "Acme", "acme", "acme.auth.localhost", _ => false, new Clock().UtcNow, null).Value;
            Repository.AddAsync(Source, default).GetAwaiter().GetResult();
            var s = new ServiceCollection();
            s.AddSynvroCommands();
            s.AddSingleton<IPermissionAuthorizer, Allow>();
            s.AddSingleton<IOrganizationRepository>(Repository);
            s.AddSingleton<IEventOutbox, Outbox>();
            s.AddScoped<IUnitOfWork, Uow>();
            s.AddSingleton(Audit);
            s.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<Audit>());
            s.AddSingleton<ICurrentActor, Actor>();
            s.AddSingleton<ICorrelationContext, Correlation>();
            s.AddSingleton<IClock, Clock>();
            s.AddSingleton<IOrganizationContextAccessor>(new Context(Source.Id));
            s.AddSingleton(new PlatformCeilings());
            s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
            if (roles is not null)
            {
                s.AddSingleton<IConfigSectionExporter>(new Roles(roles));
            }

            s.AddScoped<ICommandHandler<CreateOrganizationCommand, OrganizationDto>, CreateOrganizationHandler>();
            s.AddScoped<ICommandHandler<ExportOrganizationConfigCommand, ConfigDocumentDto>, ExportOrganizationConfigHandler>();
            s.AddScoped<ICommandHandler<ImportOrganizationConfigCommand, ImportResult>, ImportOrganizationConfigHandler>();
            Bus = s.BuildServiceProvider().CreateScope().ServiceProvider.GetRequiredService<ICommandBus>();
        }

        public Organization Source { get; }

        public InMemoryOrganizationRepository Repository { get; } = new();

        public Audit Audit { get; } = new();

        public ICommandBus Bus { get; }
    }

    private static ConfigDocumentDto Retarget(ConfigDocumentDto d, string slug) =>
        d with { Organization = new JsonObject { ["name"] = "Copy", ["slug"] = slug, ["primaryHostname"] = $"{slug}.auth.localhost" } };

    [Fact]
    [Trait("FR", "FR-RLM-006")]
    public async Task Export_returns_a_versioned_document_without_secrets_or_users_and_is_audited()
    {
        var h = new Harness(roles: [new JsonObject { ["name"] = "auditor", ["permissions"] = new JsonArray("audit.read") }]);

        var result = await h.Bus.SendAsync(new ExportOrganizationConfigCommand());

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        Assert.Equal(ConfigDocument.SchemaVersion, result.Value.SchemaVersion);
        Assert.Equal("acme", result.Value.Organization["slug"]!.GetValue<string>());
        Assert.Single(result.Value.Roles);
        var json = JsonSerializer.Serialize(result.Value, SettingsDocument.Json);
        Assert.DoesNotContain("\"users\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("organization.config.export", h.Audit.Actions);
    }

    [Fact]
    [Trait("FR", "FR-RLM-006")]
    public async Task Export_refuses_to_produce_a_file_when_a_module_section_leaks_a_secret()
    {
        var h = new Harness(roles: [new JsonObject { ["name"] = "x", ["clientSecret"] = "canary-s3cret" }]);

        var result = await h.Bus.SendAsync(new ExportOrganizationConfigCommand());

        Assert.Equal("config.export_contains_secret", result.Error.Code);
        Assert.DoesNotContain("canary-s3cret", JsonSerializer.Serialize(result.Error));
    }

    // AS-RLM-11: dry-run import into a new organization returns a diff and changes nothing.
    [Fact]
    [Trait("FR", "FR-RLM-006")]
    [Trait("AS", "AS-RLM-11")]
    public async Task A_dry_run_import_returns_a_diff_and_creates_nothing()
    {
        var h = new Harness(roles: [new JsonObject { ["name"] = "auditor" }]);
        var exported = (await h.Bus.SendAsync(new ExportOrganizationConfigCommand())).Value;

        var result = await h.Bus.SendAsync(new ImportOrganizationConfigCommand(Retarget(exported, "copy"), DryRun: true, null));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        Assert.True(result.Value.DryRun);
        Assert.Null(result.Value.CreatedOrganizationId);
        Assert.Contains(result.Value.Diff, d => d is { Path: "organization", Change: "add" });
        Assert.Contains(result.Value.Diff, d => d.Path == "roles[0]");
        Assert.Single(h.Repository.Items);
        Assert.Contains("organization.config.import_dry_run", h.Audit.Actions);
    }

    [Fact]
    [Trait("FR", "FR-RLM-006")]
    public async Task A_real_import_creates_a_new_organization_with_the_settings_of_the_document()
    {
        var h = new Harness();
        var exported = (await h.Bus.SendAsync(new ExportOrganizationConfigCommand())).Value;
        exported.Settings["password"]!["minLength"] = 24;

        var result = await h.Bus.SendAsync(new ImportOrganizationConfigCommand(Retarget(exported, "copy"), DryRun: false, "import-1", "owner@example.test"));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        var id = result.Value.CreatedOrganizationId!.Value;
        Assert.Equal(2, h.Repository.Items.Count);
        Assert.Contains(result.Value.Diff, d => d.Path == "settings.password.minLength");
        Assert.Equal(24, SettingsDocument.Read(h.Repository.Settings[id].Json).Password["minLength"]!.GetValue<int>());
    }

    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("FR", "FR-RLM-006")]
    [Trait("AS", "AS-RLM-18")]
    [InlineData("allowedOrigins", """["https://app.example.com"]""", "settings.allowedOrigins")]
    [InlineData("recovery", """{"enabled":false}""", "settings.recovery.enabled")]
    [InlineData("issuer", "\"https://login.example.com/\"", "settings.issuer")]
    public async Task An_import_with_a_setting_nothing_enforces_is_refused(string part, string value, string field)
    {
        var h = new Harness();
        var exported = (await h.Bus.SendAsync(new ExportOrganizationConfigCommand())).Value;
        exported.Settings[part] = JsonNode.Parse(value);

        var result = await h.Bus.SendAsync(new ImportOrganizationConfigCommand(Retarget(exported, "copy"), DryRun: false, "import-1", "owner@example.test"));

        Assert.True(result.IsFailure);
        Assert.Contains(result.Error.Details, d => d.Field == field && d.Code == "settings.not_supported");
        Assert.Single(h.Repository.Items);
    }

    [Fact]
    [Trait("FR", "FR-RLM-006")]
    public async Task Importing_over_an_existing_slug_or_hostname_is_a_409_even_in_a_dry_run()
    {
        var h = new Harness();
        var exported = (await h.Bus.SendAsync(new ExportOrganizationConfigCommand())).Value;

        var dry = await h.Bus.SendAsync(new ImportOrganizationConfigCommand(exported, DryRun: true, null));
        var real = await h.Bus.SendAsync(new ImportOrganizationConfigCommand(exported, DryRun: false, null, "owner@example.test"));

        Assert.Equal("organization.slug_taken", dry.Error.Code);
        Assert.Equal("organization.slug_taken", real.Error.Code);
        Assert.Single(h.Repository.Items);
    }

    [Fact]
    [Trait("FR", "FR-RLM-006")]
    public async Task Documents_with_secrets_users_a_wrong_version_or_settings_below_the_ceiling_are_refused()
    {
        var h = new Harness();
        var exported = (await h.Bus.SendAsync(new ExportOrganizationConfigCommand())).Value;
        var good = Retarget(exported, "copy");

        var secret = good with { Applications = [new JsonObject { ["name"] = "app", ["client_secret"] = "x" }] };
        var users = good with { Roles = [new JsonObject { ["name"] = "r", ["token"] = "y" }] };
        var version = good with { SchemaVersion = 99 };
        var weak = good with { Settings = (JsonObject)JsonSerializer.SerializeToNode(SettingsDocument.Default() with { Password = new JsonObject { ["minLength"] = 4 } }, SettingsDocument.Json)! };

        Assert.Contains((await h.Bus.SendAsync(new ImportOrganizationConfigCommand(secret, true, null))).Error.Details, d => d.Code == "config.secret_not_allowed");
        Assert.Contains((await h.Bus.SendAsync(new ImportOrganizationConfigCommand(users, true, null))).Error.Details, d => d.Code == "config.secret_not_allowed");
        Assert.Contains((await h.Bus.SendAsync(new ImportOrganizationConfigCommand(version, true, null))).Error.Details, d => d.Code == "config.unsupported_schema_version");
        Assert.Contains((await h.Bus.SendAsync(new ImportOrganizationConfigCommand(weak, true, null))).Error.Details, d => d.Code == "settings.below_platform_ceiling");
        Assert.Equal("config.invalid", (await h.Bus.SendAsync(new ImportOrganizationConfigCommand(null, true, null))).Error.Code);
        Assert.Single(h.Repository.Items);
    }
}
