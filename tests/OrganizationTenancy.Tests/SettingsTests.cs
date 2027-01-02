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

    private sealed class Context(OrganizationId id, string slug) : IOrganizationContext, IOrganizationContextAccessor
    {
        public OrganizationId OrganizationId => id;

        public string Slug => slug;

        public Uri Issuer => new("https://acme.auth.localhost/");

        public IOrganizationContext? Current => this;
    }

    private sealed class Harness
    {
        public Harness(PlatformCeilings? ceilings = null, bool allowed = true, string slug = "acme")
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
            services.AddSingleton<IOrganizationContextAccessor>(new Context(Organization.Id, slug));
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

    // The same validator refuses a saved and an imported document.
    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("FR", "FR-USR-003")]
    [Trait("AS", "AS-USR-44")]
    [InlineData("29")]
    [InlineData("366")]
    [InlineData("0")]
    [InlineData("90.5")]
    [InlineData("\"90\"")]
    [InlineData("null")]
    public async Task A_password_expiry_that_is_not_a_whole_number_from_30_to_365_days_is_refused(string json)
    {
        var h = new Harness();
        var document = Valid(s => s.Password["expiryDays"] = System.Text.Json.Nodes.JsonNode.Parse(json));

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(document, 1));

        Assert.Contains(result.Error.Details, d => d.Field == "password.expiryDays" && d.Code == "settings.invalid_value");
        Assert.Contains(SettingsValidator.Validate(document, new PlatformCeilings()), d => d.Field == "password.expiryDays");
        Assert.Empty(h.Repository.Settings);
    }

    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-USR-44")]
    [InlineData(30)]
    [InlineData(365)]
    public async Task A_password_expiry_from_30_to_365_days_is_accepted_and_none_is_the_default(int days)
    {
        var h = new Harness();

        Assert.False(SettingsDocument.Default().Password.ContainsKey("expiryDays"));
        Assert.True((await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(s => s.Password["expiryDays"] = days), 1))).IsSuccess);
    }

    // The Platform Organization's passwords do not expire, so the setting is refused there rather than stored and ignored (G-26).
    [Fact]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-USR-44")]
    public async Task The_Platform_Organization_cannot_set_a_password_expiry()
    {
        var h = new Harness(slug: "platform");

        var refused = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(s => s.Password["expiryDays"] = 90), 1));

        Assert.Contains(refused.Error.Details, d => d is { Field: "password.expiryDays", Code: "settings.not_supported" });
        Assert.Empty(h.Repository.Settings);
        Assert.True((await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(), 1))).IsSuccess);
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

    private static JsonNode? Node(string json) => JsonNode.Parse(json);

    private static async Task AssertRefusedAsync(OrganizationSettingsDto settings, string field, string code)
    {
        var h = new Harness();

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(settings, 1));

        Assert.Equal("settings.invalid", result.Error.Code);
        Assert.Contains(result.Error.Details, d => d.Field == field && d.Code == code);
        Assert.Empty(h.Repository.Settings);
        Assert.Empty(h.Outbox.Events);
        Assert.Empty(h.Audit.Records);
    }

    // A setting that nothing enforces is refused, so that nobody believes a rule is in force when it is not (gap G-26).
    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-RLM-18")]
    [InlineData("https://app.example.com")]
    [InlineData("*")]
    public async Task Allowed_origins_are_refused_while_nothing_enforces_them(string origin) =>
        await AssertRefusedAsync(Valid() with { AllowedOrigins = [origin] }, "allowedOrigins", "settings.not_supported");

    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-RLM-18")]
    [InlineData("""{"enabled":false}""", "recovery.enabled", "settings.not_supported")]
    [InlineData("""{"enabled":"true"}""", "recovery.enabled", "settings.not_supported")]
    [InlineData("""{"enabled":true,"methods":["sms"]}""", "recovery.methods", "settings.unknown_setting")]
    public async Task A_recovery_rule_nothing_enforces_is_refused(string json, string field, string code) =>
        await AssertRefusedAsync(Valid() with { Recovery = (JsonObject)Node(json)! }, field, code);

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-RLM-18")]
    public async Task Email_settings_are_refused_while_nothing_reads_them() =>
        await AssertRefusedAsync(Valid() with { Email = new JsonObject { ["from"] = "no-reply@example.com" } }, "email", "settings.not_supported");

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-RLM-18")]
    public async Task The_registration_flag_that_nothing_reads_cannot_be_switched_on() =>
        await AssertRefusedAsync(Valid(s => s.Registration["enabled"] = true), "registration.enabled", "settings.not_supported");

    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-RLM-18")]
    [InlineData("password", "requireSymbols")]
    [InlineData("password", "MinLength")] // names are exact: the enforced one is minLength
    [InlineData("mfa", "methods")]
    [InlineData("session", "idleMinutes")]
    [InlineData("registration", "approval")]
    public async Task An_unknown_setting_in_a_section_is_refused(string section, string name)
    {
        var settings = Valid();
        var sections = new Dictionary<string, JsonObject> { ["password"] = settings.Password, ["mfa"] = settings.Mfa, ["session"] = settings.Session, ["registration"] = settings.Registration };
        sections[section][name] = 1;

        await AssertRefusedAsync(settings, $"{section}.{name}", "settings.unknown_setting");
    }

    // As the API reads a request body: what the document has no place for must not be dropped in silence.
    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-RLM-18")]
    [InlineData("issuer", "\"https://login.example.com/\"", "settings.not_supported")]
    [InlineData("branding", "{}", "settings.unknown_setting")]
    public async Task An_unknown_part_of_the_document_is_refused_and_not_dropped(string name, string value, string code)
    {
        var body = (JsonObject)Node(SettingsDocument.Write(SettingsDocument.Default()))!;
        body[name] = Node(value);

        await AssertRefusedAsync(System.Text.Json.JsonSerializer.Deserialize<OrganizationSettingsDto>(body.ToJsonString(), SettingsDocument.Json)!, name, code);
    }

    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-RLM-18")]
    [InlineData("""{"enabled":true}""", null)]
    [InlineData("""{}""", "{}")] // empty sections choose nothing
    public async Task The_values_that_choose_nothing_are_accepted(string recovery, string? email)
    {
        var h = new Harness();
        var settings = Valid() with { Recovery = (JsonObject)Node(recovery)!, Email = email is null ? null : (JsonObject)Node(email)! };

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(settings, 1));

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

    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("FR", "FR-SES-002")]
    [InlineData(5, true)]
    [InlineData(720, true)]
    [InlineData(4, false)]   // a lifetime of a minute would make signing in useless, an administrator's own included
    [InlineData(1, false)]
    [InlineData(0, false)]
    public async Task The_session_lifetime_is_at_least_five_minutes(int minutes, bool accepted)
    {
        var h = new Harness();

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(s => s.Session["absoluteLifetimeMinutes"] = minutes), 1));

        Assert.Equal(accepted, result.IsSuccess);
        if (!accepted)
        {
            Assert.Contains(result.Error.Details, d => d.Field == "session.absoluteLifetimeMinutes" && d.Code == "settings.invalid_value");
        }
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

    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("FR", "FR-SES-002")]
    [InlineData(1, "evict-oldest", true)]
    [InlineData(100, "block", true)]
    [InlineData(3, null, true)]      // the strategy defaults to evict-oldest
    [InlineData(0, "block", false)]
    [InlineData(101, "block", false)]
    [InlineData(-1, null, false)]
    [InlineData(2, "kick-newest", false)]
    [InlineData(2, "BLOCK", false)]
    public async Task The_concurrent_session_limit_is_one_to_a_hundred_with_a_known_strategy(int max, string? strategy, bool accepted)
    {
        var h = new Harness();

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(s =>
        {
            s.Session["maxConcurrentSessions"] = max;
            if (strategy is not null)
            {
                s.Session["concurrentSessionStrategy"] = strategy;
            }
        }), 1));

        Assert.Equal(accepted, result.IsSuccess);
        if (!accepted)
        {
            Assert.Contains(result.Error.Details, d => d.Field.StartsWith("session.", StringComparison.Ordinal) && d.Code == "settings.invalid_value");
        }
    }

    [Fact]
    [Trait("FR", "FR-SES-002")]
    public async Task A_strategy_without_a_limit_is_refused_because_nothing_would_read_it()
    {
        var h = new Harness();

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(s => s.Session["concurrentSessionStrategy"] = "block"), 1));

        Assert.False(result.IsSuccess);
    }

    [Theory]
    [Trait("FR", "FR-RLM-005")]
    [Trait("FR", "FR-SES-002")]
    [InlineData(5, true)]
    [InlineData(60, true)]
    [InlineData(720, true)]
    [InlineData(4, false)]
    [InlineData(0, false)]
    [InlineData(-30, false)]
    [InlineData(43201, false)] // above the platform's ceiling
    public async Task The_idle_timeout_is_five_minutes_up_to_the_platform_ceiling(int minutes, bool accepted)
    {
        var h = new Harness();

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid(s => s.Session["idleTimeoutMinutes"] = minutes), 1));

        Assert.Equal(accepted, result.IsSuccess);
        if (!accepted)
        {
            Assert.Contains(result.Error.Details, d => d.Field == "session.idleTimeoutMinutes");
        }
    }

    [Theory]
    [Trait("FR", "FR-OID-005")]
    [Trait("AS", "AS-OID-07")]
    [InlineData("accessTokenMinutes", 1, null)]
    [InlineData("accessTokenMinutes", 10, null)]
    [InlineData("accessTokenMinutes", 11, "settings.above_platform_ceiling")]
    [InlineData("accessTokenMinutes", 0, "settings.invalid_value")]
    [InlineData("idTokenMinutes", 11, "settings.above_platform_ceiling")]
    [InlineData("refreshTokenMinutes", 60, null)]
    [InlineData("refreshTokenMinutes", 43200, null)]
    [InlineData("refreshTokenMinutes", 59, "settings.invalid_value")]
    [InlineData("refreshTokenMinutes", 43201, "settings.above_platform_ceiling")]
    [InlineData("deviceCodeMinutes", 5, "settings.unknown_setting")]
    public async Task Token_lifetimes_can_only_shorten_the_platforms(string name, int minutes, string? refusal)
    {
        var h = new Harness();

        var result = await h.Bus.SendAsync(new UpdateOrganizationSettingsCommand(Valid() with { Tokens = new System.Text.Json.Nodes.JsonObject { [name] = minutes } }, 1));

        Assert.Equal(refusal is null, result.IsSuccess);
        if (refusal is not null)
        {
            Assert.Contains(result.Error.Details, d => d.Field == $"tokens.{name}" && d.Code == refusal);
        }
    }

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    public void The_update_command_takes_the_organization_from_the_context_not_the_body()
    {
        Assert.IsAssignableFrom<IOrganizationScopedCommand>(new UpdateOrganizationSettingsCommand(null, null));
        Assert.DoesNotContain(typeof(UpdateOrganizationSettingsCommand).GetProperties(), p => p.Name.Contains("OrganizationId", StringComparison.Ordinal));
    }
}
