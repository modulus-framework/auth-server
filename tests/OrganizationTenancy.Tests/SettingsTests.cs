using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Tests;

public class SettingsTests
{
    private sealed class Outbox : IEventOutbox
    {
        public List<EventEnvelope> Events { get; } = [];

        public Task EnqueueAsync(EventEnvelope envelope, CancellationToken ct) { Events.Add(envelope); return Task.CompletedTask; }
    }

    private sealed class Uow : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct) => Task.CompletedTask;

        public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;

        public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Audit : IAuditWriter
    {
        public List<AuditRecord> Records { get; } = [];

        public Task WriteAsync(AuditRecord record, CancellationToken ct) { Records.Add(record); return Task.CompletedTask; }
    }

    private sealed class Allow(bool allowed) : IPermissionAuthorizer
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(allowed);
    }

    private sealed class Actor : ICurrentActor
    {
        public EventActor Actor_ { get; } = new("organization_admin", Guid.Parse("22222222-2222-7222-8222-222222222222"));

        EventActor ICurrentActor.Actor => Actor_;
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "corr-4";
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

    private sealed class Harness
    {
        public Harness(PlatformCeilings? ceilings = null, bool allowed = true)
        {
            Organization = Organization.Create(OrganizationId.New(), "Acme", "acme", "acme.auth.localhost", _ => false, new Clock().UtcNow, null).Value;
            Repository.AddAsync(Organization, default).GetAwaiter().GetResult();
            var services = new ServiceCollection();
            services.AddSynvroCommands();
            services.AddSingleton<IPermissionAuthorizer>(new Allow(allowed));
            services.AddSingleton<IOrganizationRepository>(Repository);
            services.AddSingleton<IEventOutbox>(Outbox);
            services.AddScoped<IUnitOfWork, Uow>();
            services.AddSingleton(Audit);
            services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<Audit>());
            services.AddSingleton<ICurrentActor, Actor>();
            services.AddSingleton<ICorrelationContext, Correlation>();
            services.AddSingleton<IClock, Clock>();
            services.AddSingleton<IOrganizationContextAccessor>(new Context(Organization.Id));
            services.AddSingleton(ceilings ?? new PlatformCeilings());
            services.AddScoped<ICommandHandler<UpdateOrganizationSettingsCommand, SettingsResult>, UpdateOrganizationSettingsHandler>();
            services.AddScoped<OrganizationSettingsReader>();
            var scope = services.BuildServiceProvider().CreateScope();
            Bus = scope.ServiceProvider.GetRequiredService<ICommandBus>();
            Reader = scope.ServiceProvider.GetRequiredService<OrganizationSettingsReader>();
        }

        public Organization Organization { get; }

        public InMemoryOrganizationRepository Repository { get; } = new();

        public Outbox Outbox { get; } = new();

        public Audit Audit { get; } = new();

        public ICommandBus Bus { get; }

        public OrganizationSettingsReader Reader { get; }
    }

    private static OrganizationSettingsDto Valid(Action<OrganizationSettingsDto>? tweak = null)
    {
        var s = SettingsDocument.Default();
        tweak?.Invoke(s);
        return s;
    }

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    public async Task A_new_organization_reads_the_defaults_with_the_initial_etag()
    {
        var h = new Harness();

        var result = await h.Reader.GetAsync(default);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.Value.RowVersion);
        Assert.Equal(SettingsDocument.SchemaVersion, result.Value.Settings.SettingsVersion);
    }

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    public async Task Reading_needs_the_read_permission()
    {
        var h = new Harness(allowed: false);

        Assert.Equal("authz.denied", (await h.Reader.GetAsync(default)).Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    public async Task A_valid_update_bumps_the_etag_audits_and_publishes_changed_field_names_only()
    {
        var h = new Harness();
        var next = Valid(s => s.Password["minLength"] = 16);

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(next, 1));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
        Assert.Equal(2, result.Value.RowVersion);
        Assert.Equal("organization.settings.update", Assert.Single(h.Audit.Records).Action);
        Assert.Equal(h.Organization.Id, h.Audit.Records[0].OrganizationId);
        var evt = Assert.Single(h.Outbox.Events);
        Assert.Equal(OrganizationEventTypes.SettingsChanged, evt.Type);
        var payload = Assert.IsType<OrganizationSettingsChanged>(evt.Data);
        Assert.Equal(["password.minLength"], payload.ChangedFields);
        Assert.DoesNotContain("16", System.Text.Json.JsonSerializer.Serialize(payload.ChangedFields));
    }

    // The security baseline's 12 is a floor: no platform configuration lets an organization store less, because less would never apply.
    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-23")]
    [InlineData(10)]
    [InlineData(12)]
    public async Task A_password_minimum_below_the_baseline_is_refused_whatever_the_platform_configures(int configured)
    {
        var h = new Harness(new PlatformCeilings(MinPasswordLength: configured));

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(s => s.Password["minLength"] = 11), 1));

        Assert.Contains(result.Error.Details, d => d is { Field: "password.minLength", Code: "settings.below_platform_ceiling" });
        Assert.Empty(h.Repository.Settings);
    }

    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-33")]
    [InlineData("4", "settings.below_platform_ceiling")]
    [InlineData("0", "settings.below_platform_ceiling")]
    [InlineData("25", "settings.invalid_value")]
    [InlineData("\"ten\"", "settings.invalid_value")]
    [InlineData("null", "settings.invalid_value")]
    public async Task A_password_history_outside_five_to_twenty_four_is_refused(string json, string code)
    {
        var h = new Harness();

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(s => s.Password["historyCount"] = System.Text.Json.Nodes.JsonNode.Parse(json)), 1));

        Assert.Contains(result.Error.Details, d => d.Field == "password.historyCount" && d.Code == code);
        Assert.Empty(h.Repository.Settings);
    }

    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-USR-33")]
    [InlineData(5)]
    [InlineData(24)]
    public async Task A_password_history_from_five_to_twenty_four_is_accepted(int count)
    {
        var h = new Harness();

        Assert.True((await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(s => s.Password["historyCount"] = count), 1))).IsSuccess);
    }

    // AS-RLM-10: weaker than the platform ceiling → 422; stale row version → 409.
    [Fact]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-RLM-10")]
    public async Task A_policy_weaker_than_the_platform_ceiling_is_refused_with_422_and_nothing_changes()
    {
        var h = new Harness(new PlatformCeilings(MinPasswordLength: 12, MfaRequired: true));
        var weak = Valid(s => { s.Password["minLength"] = 8; s.Mfa["required"] = false; });

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(weak, 1));

        Assert.Equal("settings.invalid", result.Error.Code);
        Assert.Equal(ErrorKind.Validation, result.Error.Kind);
        Assert.Contains(result.Error.Details, d => d is { Field: "password.minLength", Code: "settings.below_platform_ceiling" });
        Assert.Contains(result.Error.Details, d => d is { Field: "mfa.required", Code: "settings.below_platform_ceiling" });
        Assert.Empty(h.Outbox.Events);
        Assert.Empty(h.Audit.Records);
        Assert.Empty(h.Repository.Settings);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(7, true)]
    [InlineData(0, false)]
    [InlineData(8, false)]
    [InlineData(-3, false)]
    [Trait("FR", "FR-RLM-005")]
    [Trait("FR", "FR-USR-002")]
    public async Task The_invitation_lifetime_is_accepted_from_one_to_seven_days_only(int days, bool accepted)
    {
        var h = new Harness(new PlatformCeilings());

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(s => s.Registration["invitationLifetimeDays"] = days), 1));

        Assert.Equal(accepted, result.IsSuccess);
        if (!accepted)
        {
            Assert.Contains(result.Error.Details, d => d is { Field: "registration.invitationLifetimeDays", Code: "settings.invalid_value" });
        }
    }

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    [Trait("FR", "FR-USR-002")]
    public async Task A_lifetime_that_is_not_a_number_is_refused()
    {
        var h = new Harness(new PlatformCeilings());

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(s => s.Registration["invitationLifetimeDays"] = "forever"), 1));

        Assert.Contains(result.Error.Details, d => d.Field == "registration.invitationLifetimeDays");
    }

    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("FR", "FR-USR-002")]
    [InlineData("true", true)]
    [InlineData("false", true)]
    [InlineData("\"true\"", false)]
    [InlineData("1", false)]
    public async Task Self_registration_is_switched_with_a_boolean_only(string json, bool accepted)
    {
        var h = new Harness(new PlatformCeilings());

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(s => s.Registration["selfRegistration"] = System.Text.Json.Nodes.JsonNode.Parse(json)), 1));

        Assert.Equal(accepted, result.IsSuccess);
        if (!accepted)
        {
            Assert.Contains(result.Error.Details, d => d is { Field: "registration.selfRegistration", Code: "settings.invalid_value" });
        }
    }

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-RLM-10")]
    public async Task A_stale_etag_is_refused_with_409_and_a_missing_one_with_a_validation_error()
    {
        var h = new Harness();
        Assert.True((await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(), 1))).IsSuccess);

        var stale = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(s => s.Password["minLength"] = 20), 1));
        var missing = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(), null));

        Assert.Equal("settings.stale_version", stale.Error.Code);
        Assert.Equal(ErrorKind.Conflict, stale.Error.Kind);
        Assert.Equal("settings.if_match_required", missing.Error.Code);
        Assert.Single(h.Outbox.Events);
    }

    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [InlineData("*")]
    [InlineData("https://*.example.com")]
    [InlineData("http://app.example.com")]
    [InlineData("https://app.example.com/path")]
    public async Task Allowed_origins_must_be_exact_https_origins(string origin)
    {
        var h = new Harness();

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid() with { AllowedOrigins = [origin] }, 1));

        Assert.Contains(result.Error.Details, d => d.Field == "allowedOrigins");
    }

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    public async Task An_exact_https_origin_is_accepted()
    {
        var h = new Harness();

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid() with { AllowedOrigins = ["https://app.example.com", "https://localhost:5173"] }, 1));

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : null);
    }

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    public async Task Secrets_in_the_email_section_are_refused_so_they_can_never_reach_audit_or_exports()
    {
        var h = new Harness();
        var withSecret = Valid() with { Email = new JsonObject { ["from"] = "no-reply@example.com", ["smtp"] = new JsonObject { ["password"] = "canary-s3cret" } } };

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(withSecret, 1));

        Assert.Contains(result.Error.Details, d => d is { Field: "email", Code: "settings.secret_not_allowed" });
        Assert.DoesNotContain("canary-s3cret", System.Text.Json.JsonSerializer.Serialize(result.Error));
    }

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    public async Task The_session_lifetime_cannot_exceed_the_platform_ceiling_and_the_schema_version_must_match()
    {
        var h = new Harness(new PlatformCeilings(MaxSessionLifetimeMinutes: 60));

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(s => s.Session["absoluteLifetimeMinutes"] = 120) with { SettingsVersion = 99 }, 1));

        Assert.Contains(result.Error.Details, d => d.Code == "settings.above_platform_ceiling");
        Assert.Contains(result.Error.Details, d => d.Code == "settings.unsupported_schema_version");
    }

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    public void The_update_command_takes_the_organization_from_the_context_not_the_body()
    {
        Assert.IsAssignableFrom<IOrganizationScopedCommand>(new UpdateOrganizationSettingsCommand(null, null));
        Assert.DoesNotContain(typeof(UpdateOrganizationSettingsCommand).GetProperties(), p => p.Name.Contains("OrganizationId", StringComparison.Ordinal));
    }
}
