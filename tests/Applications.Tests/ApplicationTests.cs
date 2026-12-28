using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Tests;

public partial class ApplicationTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly DateTimeOffset Now = new(2026, 11, 22, 10, 0, 0, TimeSpan.Zero);

    // ----- fakes -----
    private sealed class Pepper1 : IClientSecretPepperSource
    {
        private readonly Pepper _pepper = new(1, Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        public Pepper? Current => Available ? _pepper : null;
        public bool Available { get; set; } = true;
        public Pepper? Find(short id) => Available && id == 1 ? _pepper : null;
    }

    private sealed class Store : IApplicationStore
    {
        public Dictionary<Guid, OAuthApplication> Apps { get; } = [];
        public bool ClientIdTaken { get; set; }
        public Task<bool> AddAsync(OAuthApplication app, CancellationToken ct)
        {
            if (ClientIdTaken) { return Task.FromResult(false); }
            Apps[app.Id] = app;
            return Task.FromResult(true);
        }
        public Task<OAuthApplication?> FindAsync(Guid id, CancellationToken ct) => Task.FromResult(Apps.GetValueOrDefault(id));
        public Task<OAuthApplication?> FindBySystemPurposeAsync(string purpose, CancellationToken ct) => Task.FromResult(Apps.Values.SingleOrDefault(a => a.SystemPurpose == purpose));
        public Task<IReadOnlyList<OAuthApplication>> ListAsync(int limit, Guid? after, CancellationToken ct) => Task.FromResult<IReadOnlyList<OAuthApplication>>([.. Apps.Values.OrderBy(a => a.Id).Where(a => after is null || a.Id.CompareTo(after.Value) > 0).Take(limit)]);
        public Task<bool> UpdateAsync(OAuthApplication app, CancellationToken ct, int? expectedVersion = null) { Apps[app.Id] = app; return Task.FromResult(true); }
    }

    private sealed class Outbox : IEventOutbox
    {
        public List<EventEnvelope> Events { get; } = [];
        public Task EnqueueAsync(EventEnvelope e, CancellationToken ct) { Events.Add(e); return Task.CompletedTask; }
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;
    private sealed class Accessor : IOrganizationContextAccessor { public IOrganizationContext? Current { get; } = new Ctx(new OrganizationId(Org), "a", new Uri("https://a.auth.localhost/")); }
    private sealed class FixedActor : ICurrentActor { public EventActor Actor { get; } = new("user", Guid.NewGuid()); }
    private sealed class Clock : IClock { public DateTimeOffset UtcNow => Now; }
    private sealed class Corr : ICorrelationContext { public string Id => "corr-app"; }

    private sealed class Rig
    {
        public Store Store { get; } = new();
        public Outbox Outbox { get; } = new();
        public Pepper1 Pepper { get; } = new();
        public CreateApplicationHandler Create { get; }
        public RotateClientSecretHandler Rotate { get; }
        public SetApplicationStatusHandler SetStatus { get; }
        public ClientSecrets Secrets { get; }

        public Rig()
        {
            Secrets = new ClientSecrets(Pepper);
            Create = new CreateApplicationHandler(Store, Secrets, new Accessor(), Outbox, new Clock(), new FixedActor(), new Corr(), new ScopeTests.Store { KnowsAll = true });
            Rotate = new RotateClientSecretHandler(Store, Secrets, new Accessor(), Outbox, new Clock(), new FixedActor(), new Corr());
            SetStatus = new SetApplicationStatusHandler(Store, new Accessor(), Outbox, new Clock(), new FixedActor(), new Corr());
        }
    }

    private static CreateApplicationCommand Cmd(string type, string[]? redirects = null, string[]? scopes = null, string[]? grants = null, bool secret = true) =>
        new("My app", type, redirects ?? [], scopes ?? ["orders.read"], grants, secret, null);

    // ----- AS-APP-01 -----
    [Theory]
    [Trait("FR", "FR-APP-001")]
    [Trait("AS", "AS-APP-01")]
    [InlineData("spa")]
    [InlineData("native")]
    [InlineData("mobile")]
    public async Task Public_application_types_cannot_have_a_secret(string type)
    {
        var rig = new Rig();
        var result = await rig.Create.HandleAsync(Cmd(type, redirects: ["https://app.example.com/cb", "com.example.app:/cb"], secret: true), default);

        Assert.Equal("application.secret_not_allowed", result.Error.Code);
        Assert.Empty(rig.Store.Apps);
    }

    [Fact]
    [Trait("FR", "FR-APP-001")]
    [Trait("AS", "AS-APP-01")]
    public async Task A_machine_to_machine_application_cannot_use_user_flows()
    {
        var rig = new Rig();
        var result = await rig.Create.HandleAsync(Cmd("m2m", grants: ["client_credentials", "authorization_code"]), default);

        Assert.Equal("application.grant_not_allowed", result.Error.Code);
    }

    [Theory]
    [Trait("FR", "FR-APP-001")]
    [InlineData("implicit")]
    [InlineData("password")]
    [InlineData("urn:ietf:params:oauth:grant-type:device_code")]
    public async Task Forbidden_or_unknown_grant_types_are_rejected(string grant)
    {
        var result = await new Rig().Create.HandleAsync(Cmd("web", redirects: ["https://app.example.com/cb"], grants: [grant]), default);
        Assert.Equal("application.grant_not_allowed", result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-APP-001")]
    public async Task Type_defaults_apply_when_no_grants_are_given()
    {
        var rig = new Rig();
        var m2m = (await rig.Create.HandleAsync(Cmd("m2m"), default)).Value.Application;
        var web = (await rig.Create.HandleAsync(Cmd("web", redirects: ["https://app.example.com/cb"]), default)).Value.Application;

        Assert.Equal(["client_credentials"], m2m.GrantTypes);
        Assert.Equal(["authorization_code", "refresh_token"], web.GrantTypes.Order());
    }

    [Fact]
    [Trait("FR", "FR-APP-001")]
    public async Task An_unknown_type_or_blank_name_is_rejected()
    {
        var rig = new Rig();
        Assert.Equal("application.type_invalid", (await rig.Create.HandleAsync(Cmd("toaster"), default)).Error.Code);
        Assert.Equal("application.name_invalid", (await rig.Create.HandleAsync(Cmd("m2m") with { Name = "  " }, default)).Error.Code);
    }

    // ----- AS-APP-02 -----
    [Fact]
    [Trait("FR", "FR-APP-002")]
    [Trait("AS", "AS-APP-02")]
    public async Task The_secret_is_shown_once_and_only_a_hash_is_stored()
    {
        var rig = new Rig();
        var created = (await rig.Create.HandleAsync(Cmd("m2m"), default)).Value;

        Assert.NotNull(created.ClientSecret);
        Assert.True(created.ClientSecret!.Length >= 43); // 256 bits base64url
        var credential = Assert.Single(rig.Store.Apps[created.Application.Id].Credentials);
        Assert.Equal(32, credential.SecretHash.Length);
        Assert.NotEqual(System.Text.Encoding.UTF8.GetBytes(created.ClientSecret), credential.SecretHash);
        Assert.DoesNotContain(created.ClientSecret, System.Text.Json.JsonSerializer.Serialize(created.Application), StringComparison.Ordinal);
        Assert.DoesNotContain(created.ClientSecret, System.Text.Json.JsonSerializer.Serialize(Assert.Single(rig.Outbox.Events).Data), StringComparison.Ordinal);
        Assert.True(rig.Secrets.Verify(created.ClientSecret, credential));
        Assert.False(rig.Secrets.Verify(created.ClientSecret + "x", credential));
    }

    [Fact]
    [Trait("FR", "FR-APP-002")]
    public async Task Secrets_are_unique_per_application()
    {
        var rig = new Rig();
        var a = (await rig.Create.HandleAsync(Cmd("m2m"), default)).Value;
        var b = (await rig.Create.HandleAsync(Cmd("m2m"), default)).Value;
        Assert.NotEqual(a.ClientSecret, b.ClientSecret);
        Assert.NotEqual(a.Application.ClientId, b.Application.ClientId);
    }

    // Fail closed: without a pepper no secret can be issued or verified.
    [Fact]
    [Trait("FR", "FR-APP-002")]
    public async Task Without_a_pepper_no_secret_is_issued()
    {
        var rig = new Rig();
        rig.Pepper.Available = false;
        var result = await rig.Create.HandleAsync(Cmd("m2m"), default);

        Assert.Equal("application.pepper_unavailable", result.Error.Code);
        Assert.Equal(ErrorKind.Unavailable, result.Error.Kind);
        Assert.Empty(rig.Store.Apps);
    }

    // ----- AS-APP-03 -----
    [Fact]
    [Trait("FR", "FR-APP-002")]
    [Trait("AS", "AS-APP-03")]
    public async Task Rotation_with_overlap_accepts_both_secrets_until_expiry_then_only_the_new_one()
    {
        var rig = new Rig();
        var created = (await rig.Create.HandleAsync(Cmd("m2m"), default)).Value;
        var oldSecret = created.ClientSecret!;
        var rotated = (await rig.Rotate.HandleAsync(new RotateClientSecretCommand(created.Application.Id, 24), default)).Value;
        var app = rig.Store.Apps[created.Application.Id];

        bool Accepts(string secret, DateTimeOffset at) => ClientAuthenticator.Authenticate(app, secret, at, rig.Secrets);

        Assert.True(Accepts(oldSecret, Now.AddHours(23)));
        Assert.True(Accepts(rotated.ClientSecret, Now.AddHours(23)));
        Assert.False(Accepts(oldSecret, Now.AddHours(25)));
        Assert.True(Accepts(rotated.ClientSecret, Now.AddHours(25)));
        Assert.Equal(Now.AddHours(24), rotated.PreviousExpiresAt);
    }

    [Fact]
    [Trait("FR", "FR-APP-002")]
    public async Task Rotation_without_overlap_revokes_the_old_secret_at_once()
    {
        var rig = new Rig();
        var created = (await rig.Create.HandleAsync(Cmd("m2m"), default)).Value;
        await rig.Rotate.HandleAsync(new RotateClientSecretCommand(created.Application.Id, 0), default);

        Assert.False(ClientAuthenticator.Authenticate(rig.Store.Apps[created.Application.Id], created.ClientSecret!, Now, rig.Secrets));
    }

    // A hard rotation also cuts secrets that were still inside an earlier overlap.
    [Fact]
    [Trait("FR", "FR-APP-002")]
    public async Task Rotation_without_overlap_also_revokes_secrets_still_in_an_earlier_overlap()
    {
        var rig = new Rig();
        var created = (await rig.Create.HandleAsync(Cmd("m2m"), default)).Value;
        var second = (await rig.Rotate.HandleAsync(new RotateClientSecretCommand(created.Application.Id, 24), default)).Value;
        var third = (await rig.Rotate.HandleAsync(new RotateClientSecretCommand(created.Application.Id, 0), default)).Value;
        var app = rig.Store.Apps[created.Application.Id];

        Assert.False(ClientAuthenticator.Authenticate(app, created.ClientSecret!, Now, rig.Secrets));
        Assert.False(ClientAuthenticator.Authenticate(app, second.ClientSecret, Now, rig.Secrets));
        Assert.True(ClientAuthenticator.Authenticate(app, third.ClientSecret, Now, rig.Secrets));
    }

    [Theory]
    [Trait("FR", "FR-APP-002")]
    [InlineData(-1)]
    [InlineData(169)]
    public async Task The_overlap_is_bounded_to_seven_days(int hours)
    {
        var rig = new Rig();
        var created = (await rig.Create.HandleAsync(Cmd("m2m"), default)).Value;
        var result = await rig.Rotate.HandleAsync(new RotateClientSecretCommand(created.Application.Id, hours), default);
        Assert.Equal("application.overlap_invalid", result.Error.Code);
    }

    [Fact]
    [Trait("FR", "FR-APP-002")]
    public async Task Rotating_an_unknown_application_is_not_found()
    {
        var result = await new Rig().Rotate.HandleAsync(new RotateClientSecretCommand(Guid.NewGuid(), 1), default);
        Assert.Equal(ErrorKind.NotFound, result.Error.Kind);
    }

    // ----- BR-011: a disabled application cannot authenticate -----
    [Fact]
    [Trait("FR", "FR-APP-001")]
    public async Task A_disabled_application_cannot_authenticate_and_can_be_reactivated()
    {
        var rig = new Rig();
        var created = (await rig.Create.HandleAsync(Cmd("m2m"), default)).Value;
        var app = rig.Store.Apps[created.Application.Id];

        await rig.SetStatus.HandleAsync(new SetApplicationStatusCommand(created.Application.Id, Active: false), default);
        Assert.False(ClientAuthenticator.Authenticate(app, created.ClientSecret!, Now, rig.Secrets));

        await rig.SetStatus.HandleAsync(new SetApplicationStatusCommand(created.Application.Id, Active: true), default);
        Assert.True(ClientAuthenticator.Authenticate(app, created.ClientSecret!, Now, rig.Secrets));
    }

    // ----- AS-APP-05 -----
    [Theory]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-05")]
    [InlineData("https://*.example.com/cb")]
    [InlineData("https://app.example.com/*")]
    [InlineData("http://app.example.com/cb")]
    [InlineData("https://app.example.com/cb#frag")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://user:pw@app.example.com/cb")]
    [InlineData("/relative")]
    [InlineData("")]
    public void Unsafe_redirect_uris_are_rejected(string uri) =>
        Assert.True(RedirectUriRules.Validate(uri, ApplicationType.Web).IsFailure);

    [Theory]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-05")]
    [InlineData("https://app.example.com/cb", ApplicationType.Web)]
    [InlineData("https://app.example.com/cb?x=1", ApplicationType.Spa)]
    [InlineData("http://127.0.0.1:8123/cb", ApplicationType.Native)]
    [InlineData("http://[::1]:8123/cb", ApplicationType.Native)]
    [InlineData("http://localhost:3000/cb", ApplicationType.Spa)]
    [InlineData("com.example.app:/oauth2redirect", ApplicationType.Mobile)]
    public void Safe_redirect_uris_are_accepted(string uri, ApplicationType type) =>
        Assert.True(RedirectUriRules.Validate(uri, type).IsSuccess);

    [Fact]
    [Trait("FR", "FR-APP-003")]
    public void Post_logout_uris_follow_the_redirect_uri_rules()
    {
        var org = Guid.NewGuid();
        var ok = OAuthApplication.Create(org, "c1", "App", ApplicationType.Web, null, ["https://app.example.com/cb"], ["openid"], postLogoutUris: ["https://app.example.com/bye"]);
        Assert.True(ok.IsSuccess);
        Assert.Equal(["https://app.example.com/bye"], ok.Value.PostLogoutUris);

        foreach (var bad in new[] { "http://app.example.com/bye", "https://app.example.com/*", "https://app.example.com/bye#x", "javascript:alert(1)" })
        {
            Assert.True(OAuthApplication.Create(org, "c2", "App", ApplicationType.Web, null, ["https://app.example.com/cb"], ["openid"], postLogoutUris: [bad]).IsFailure);
        }
    }

    [Theory]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-06")]
    [InlineData("https://app.example.com")]
    [InlineData("https://app.example.com:8443")]
    [InlineData("http://localhost:3000")]
    [InlineData("http://127.0.0.1:5173")]
    [InlineData("http://[::1]:5173")]
    public void A_cors_origin_is_a_bare_https_origin_or_a_loopback_http_one(string origin) =>
        Assert.True(OriginRules.Validate(origin).IsSuccess);

    [Theory]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-06")]
    [InlineData("*")]
    [InlineData("https://*.example.com")]
    [InlineData("https://app.example.com/")]            // a path, even the empty one: an origin has none
    [InlineData("https://app.example.com/app")]
    [InlineData("https://app.example.com?x=1")]
    [InlineData("https://app.example.com#x")]
    [InlineData("https://user:pw@app.example.com")]
    [InlineData("http://app.example.com")]             // plain http, not loopback
    [InlineData("com.example.app://host")]
    [InlineData("HTTPS://APP.EXAMPLE.COM")]            // exact, in canonical (lower) case
    [InlineData("https://app.example.com:443")]        // the default port is not written
    [InlineData("null")]
    [InlineData("")]
    public void An_unsafe_or_non_canonical_cors_origin_is_refused(string origin) =>
        Assert.True(OriginRules.Validate(origin).IsFailure);

    [Fact]
    [Trait("FR", "FR-APP-003")]
    [Trait("AS", "AS-APP-06")]
    public void Origins_are_replaced_as_a_whole_without_duplicates_and_nothing_changes_on_failure()
    {
        var app = OAuthApplication.Create(Guid.NewGuid(), "c1", "App", ApplicationType.Spa, null, ["https://app.example.com/cb"], ["openid"]).Value;
        Assert.Empty(app.AllowedOrigins);

        Assert.True(app.ReplaceAllowedOrigins(["https://app.example.com", "https://app.example.com", "http://localhost:3000"]).IsSuccess);
        Assert.Equal(["https://app.example.com", "http://localhost:3000"], app.AllowedOrigins);

        Assert.True(app.ReplaceAllowedOrigins(["https://other.example.com", "*"]).IsFailure);
        Assert.Equal(["https://app.example.com", "http://localhost:3000"], app.AllowedOrigins);

        Assert.True(app.ReplaceAllowedOrigins([]).IsSuccess);
        Assert.Empty(app.AllowedOrigins);
    }

    [Theory]
    [Trait("FR", "FR-APP-003")]
    [InlineData("com.example.app:/cb", ApplicationType.Web)]
    [InlineData("com.example.app:/cb", ApplicationType.Spa)]
    public void Custom_schemes_are_only_for_native_and_mobile(string uri, ApplicationType type) =>
        Assert.True(RedirectUriRules.Validate(uri, type).IsFailure);

    [Fact]
    [Trait("FR", "FR-APP-003")]
    public async Task A_bad_redirect_uri_fails_creation_with_a_validation_error()
    {
        var rig = new Rig();
        var result = await rig.Create.HandleAsync(Cmd("web", redirects: ["https://*.example.com/cb"]), default);
        Assert.Equal("application.redirect_uri_invalid", result.Error.Code);
        Assert.Empty(rig.Store.Apps);
    }

    [Fact]
    [Trait("FR", "FR-APP-003")]
    public async Task A_web_application_needs_at_least_one_redirect_uri()
    {
        var result = await new Rig().Create.HandleAsync(Cmd("web", redirects: []), default);
        Assert.Equal("application.redirect_uri_required", result.Error.Code);
    }

    // ----- scopes: no wildcards (Constitution II) -----
    [Theory]
    [Trait("FR", "FR-APP-005")]
    [InlineData("*")]
    [InlineData("orders.*")]
    [InlineData("has space")]
    [InlineData("")]
    public async Task Wildcard_or_malformed_scopes_are_rejected(string scope)
    {
        var result = await new Rig().Create.HandleAsync(Cmd("m2m", scopes: [scope]), default);
        Assert.Equal("application.scope_invalid", result.Error.Code);
    }

    // ----- AS-APP-12 -----
    [Fact]
    [Trait("FR", "FR-APP-001")]
    [Trait("AS", "AS-APP-12")]
    public async Task A_duplicate_client_id_in_the_organization_is_a_conflict()
    {
        var rig = new Rig();
        rig.Store.ClientIdTaken = true;
        var result = await rig.Create.HandleAsync(Cmd("m2m"), default);
        Assert.Equal("application.client_id_taken", result.Error.Code);
        Assert.Equal(ErrorKind.Conflict, result.Error.Kind);
    }

    // ----- AS-APP-24: the caller may choose the client id -----
    [Fact]
    [Trait("FR", "FR-APP-001")]
    [Trait("AS", "AS-APP-24")]
    public async Task A_chosen_client_id_is_kept_and_one_is_generated_without_it()
    {
        var rig = new Rig();
        var chosen = (await rig.Create.HandleAsync(Cmd("m2m") with { ClientId = "Orders.api_v2~eu-1" }, default)).Value.Application;
        var generated = (await rig.Create.HandleAsync(Cmd("m2m"), default)).Value.Application;
        var empty = (await rig.Create.HandleAsync(Cmd("m2m") with { ClientId = "" }, default)).Value.Application;

        Assert.Equal("Orders.api_v2~eu-1", chosen.ClientId);
        Assert.Equal(24, generated.ClientId.Length);
        Assert.Equal(24, empty.ClientId.Length);
        Assert.NotEqual(generated.ClientId, empty.ClientId);
    }

    [Theory]
    [Trait("FR", "FR-APP-001")]
    [Trait("AS", "AS-APP-24")]
    [InlineData(" ")]
    [InlineData("two words")]
    [InlineData("a:b")]
    [InlineData("a/b")]
    [InlineData("a%41")]
    [InlineData("tab\there")]
    [InlineData("\u00fcber")]
    [InlineData("trailing\n")]
    public async Task A_client_id_outside_the_unreserved_characters_is_refused(string clientId)
    {
        var rig = new Rig();
        var result = await rig.Create.HandleAsync(Cmd("m2m") with { ClientId = clientId }, default);

        Assert.Equal("application.client_id_invalid", result.Error.Code);
        Assert.Empty(rig.Store.Apps);
        Assert.Empty(rig.Outbox.Events);
    }

    [Fact]
    [Trait("FR", "FR-APP-001")]
    [Trait("AS", "AS-APP-24")]
    public async Task A_client_id_has_at_most_128_characters()
    {
        var rig = new Rig();
        Assert.True((await rig.Create.HandleAsync(Cmd("m2m") with { ClientId = new string('a', 128) }, default)).IsSuccess);
        Assert.Equal("application.client_id_invalid", (await rig.Create.HandleAsync(Cmd("m2m") with { ClientId = new string('a', 129) }, default)).Error.Code);
    }

    [Theory]
    [Trait("FR", "FR-APP-001")]
    [Trait("AS", "AS-APP-24")]
    [InlineData("synvro-admin-console")]
    [InlineData("Synvro-anything")]
    [InlineData("01980000-0000-7000-8000-000000000001")] // a machine token's sub is the client id: it must not look like a user's
    [InlineData("01980000000070008000000000000001")]
    public async Task A_client_id_kept_for_the_platform_or_shaped_like_a_user_id_is_refused(string clientId)
    {
        var rig = new Rig();
        var result = await rig.Create.HandleAsync(Cmd("m2m") with { ClientId = clientId }, default);

        Assert.Equal("application.client_id_reserved", result.Error.Code);
        Assert.Empty(rig.Store.Apps);
    }

    [Fact]
    [Trait("FR", "FR-APP-001")]
    public async Task Creation_announces_the_application_with_ids_only()
    {
        var rig = new Rig();
        var created = (await rig.Create.HandleAsync(Cmd("m2m"), default)).Value;
        var evt = Assert.Single(rig.Outbox.Events);
        Assert.Equal(ApplicationEventTypes.ApplicationCreated, evt.Type);
        Assert.Equal(Org, evt.OrganizationId!.Value.Value);
        Assert.Equal(created.Application.Id, ((ApplicationCreated)evt.Data).ApplicationId);
    }

    [Fact]
    [Trait("FR", "FR-APP-001")]
    public void Application_commands_are_guarded_audited_and_organization_scoped()
    {
        var create = Cmd("m2m");
        var rotate = new RotateClientSecretCommand(Guid.NewGuid(), 1);
        var status = new SetApplicationStatusCommand(Guid.NewGuid(), false);

        Assert.Equal("app.create", ((IPermissionGuarded)create).Permission);
        Assert.Equal("app.secret.rotate", ((IPermissionGuarded)rotate).Permission);
        Assert.Equal("app.update", ((IPermissionGuarded)status).Permission);
        Assert.All<object>([create, rotate, status], c => Assert.True(c is IAuditedCommand && c is IOrganizationScopedCommand));
        Assert.IsAssignableFrom<IRequiresStepUp>(rotate);
        Assert.IsAssignableFrom<IIdempotentCommand>(create);
    }

    [Theory]
    [InlineData("https://rp.example.com/logout", true)]
    [InlineData("http://localhost:5000/bcl", true)]
    [InlineData("http://rp.example.com/bcl", false)]
    [InlineData("https://rp.example.com/*", false)]
    [InlineData("https://rp.example.com/bcl#frag", false)]
    [InlineData("https://user:pw@rp.example.com/bcl", false)]
    [InlineData("com.example.app:/bcl", false)]
    [InlineData("javascript:alert(1)", false)]
    [Trait("FR", "FR-AUT-004")]
    public void The_back_channel_logout_uri_is_https_or_loopback_and_exact(string uri, bool valid)
    {
        var app = OAuthApplication.Create(Org, "bcl-client", "Web", ApplicationType.Web, null, ["https://rp.example.com/cb"], ["openid"]).Value;

        var result = app.SetBackchannelLogout(uri, true);

        Assert.Equal(valid, result.IsSuccess);
        Assert.Equal(valid ? uri : null, app.BackchannelLogoutUri);
    }

    [Fact]
    [Trait("FR", "FR-AUT-004")]
    public void A_null_uri_clears_the_back_channel_logout_registration()
    {
        var app = OAuthApplication.Create(Org, "bcl-client", "Web", ApplicationType.Web, null, ["https://rp.example.com/cb"], ["openid"]).Value;
        app.SetBackchannelLogout("https://rp.example.com/bcl", true);

        app.SetBackchannelLogout(null, true);

        Assert.Null(app.BackchannelLogoutUri);
        Assert.False(app.BackchannelLogoutSessionRequired);
    }

    [Fact]
    [Trait("FR", "FR-AUT-004")]
    public void Setting_the_back_channel_logout_is_guarded_audited_and_organization_scoped()
    {
        var command = new SetBackchannelLogoutCommand(Guid.NewGuid(), "https://rp.example.com/bcl", true);

        Assert.Equal("app.update", ((IPermissionGuarded)command).Permission);
        Assert.True(command is IAuditedCommand && command is IOrganizationScopedCommand);
    }
}
