using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Api;
using Synvro.Modules.OrganizationTenancy.Application;
using Synvro.Modules.OrganizationTenancy.Application.Config;
using Synvro.Modules.OrganizationTenancy.Application.Create;
using Synvro.Modules.Authorization.Contracts;
using Synvro.Modules.OrganizationTenancy.Application.Lifecycle;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.OrganizationTenancy.Application.Queries;
using Synvro.Modules.OrganizationTenancy.Application.ReservedSlugs;
using Synvro.Modules.OrganizationTenancy.Application.Resolution;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Application.Erasure;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Tests;

/// <summary>The admin API over HTTP with in-memory ports: routes, status codes, ETag/If-Match, 404 on foreign ids (AS-RLM-14), fail-closed default.</summary>
public class ApiTests
{
    /// <summary>Suspension signs everyone out (AS-RLM-50); these tests do not exercise sessions, so it does nothing.</summary>
    private sealed class NoSignOut : Synvro.Modules.Sessions.Contracts.IOrganizationSessionSignOut, Synvro.Modules.Protocol.Contracts.ITenantTokenSignOut
    {
        public Task<int> SignOutAllAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(0);

        public Task<int> QueueSignOutAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult(0);
    }

    private sealed class Uow : IUnitOfWork
    {
        public Task BeginAsync(CancellationToken ct) => Task.CompletedTask;

        public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;

        public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Audit : IAuditWriter
    {
        public Task WriteAsync(AuditRecord record, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Outbox : IEventOutbox
    {
        public Task EnqueueAsync(EventEnvelope envelope, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Everything(bool allowed) : IPermissionAuthorizer, IStepUpVerifier, IPlatformCaller
    {
        public Task<bool> IsAllowedAsync(string permission, CancellationToken ct) => Task.FromResult(allowed);

        public Task<bool> IsSatisfiedAsync(CancellationToken ct) => Task.FromResult(allowed);

        public Task<bool> IsPlatformCallerAsync(CancellationToken ct) => Task.FromResult(allowed);
    }

    private sealed class Actor : ICurrentActor
    {
        public EventActor Actor_ { get; set; } = new("platform_admin", Guid.NewGuid());

        EventActor ICurrentActor.Actor => Actor_;
    }

    private sealed class Correlation : ICorrelationContext
    {
        public string Id => "corr-api";
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class NoDirectory : IOrganizationDirectory
    {
        public Task<ResolvedOrganization?> FindByHostnameAsync(string hostname, CancellationToken ct) => Task.FromResult<ResolvedOrganization?>(null);
    }

    private sealed class Ctx : IOrganizationContext, IOrganizationContextAccessor
    {
        public required OrganizationId Id { get; init; }

        public OrganizationId OrganizationId => Id;

        public string Slug => "x";

        public Uri Issuer => new("https://x.auth.localhost/");

        public IOrganizationContext? Current => this;
    }

    /// <summary>What the other modules answer: whoever calls as a user owns the organization of the request, and every platform administrator is a platform owner.</summary>
    private sealed class RecoveryWorld(Guid own, Actor actor) : IOrganizationOwnerDirectory, IPlatformAdminRoleSource, IOwnerRecoveryParties
    {
        public Task<IReadOnlyList<Guid>> UserOwnersAsync(Guid organizationId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Guid>>(organizationId == own && actor.Actor_.Type == "user" ? [actor.Actor_.Id!.Value] : [Guid.NewGuid()]);

        public Task<string?> RoleOfAsync(Guid organizationId, Guid userRef, CancellationToken ct) => Task.FromResult<string?>("platform-owner");

        public Task<Guid?> PlatformOrganizationIdAsync(CancellationToken ct) => Task.FromResult<Guid?>(Guid.CreateVersion7());

        public Task<bool> OrganizationExistsAsync(Guid organizationId, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class Server : IAsyncDisposable
    {
        public required HttpClient Client { get; init; }

        public required Actor Caller { get; init; }

        public required InMemoryOrganizationRepository Repository { get; init; }

        public required Organization Own { get; init; }

        public required Organization Foreign { get; init; }

        public required IHost Host { get; init; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.StopAsync();
            Host.Dispose();
        }
    }

    private static async Task<Server> StartAsync(bool allowed)
    {
        var repo = new InMemoryOrganizationRepository();
        var own = Organization.Create(OrganizationId.New(), "Own", "owner-org", "owner-org.auth.localhost", _ => false, new Clock().UtcNow, null).Value;
        var foreign = Organization.Create(OrganizationId.New(), "Foreign", "foreign", "foreign.auth.localhost", _ => false, new Clock().UtcNow, null).Value;
        await repo.AddAsync(own, default);
        await repo.AddAsync(foreign, default);
        var everything = new Everything(allowed);
        var actor = new Actor();
        var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddRouting();
                s.AddSynvroHttp();
                s.AddSynvroCommands();
                s.AddSingleton<IPermissionAuthorizer>(everything);
                s.AddSingleton<IStepUpVerifier>(everything);
                s.AddSingleton<IPlatformCaller>(everything);
                s.AddSingleton<IOrganizationRepository>(repo);
                s.AddSingleton<IEventOutbox, Outbox>();
                s.AddScoped<IUnitOfWork, Uow>();
                s.AddScoped<IAuditWriter, Audit>();
                s.AddSingleton<ICurrentActor>(actor);
                s.AddSingleton<IClock, Clock>();
                s.AddSingleton<IOrganizationContextAccessor>(new Ctx { Id = own.Id });
                s.AddSingleton(new PlatformCeilings());
                s.AddSingleton(new OrganizationLifecycleOptions());
                s.AddSingleton<IIdempotencyStore, InMemoryIdempotencyStore>();
                s.AddSingleton<IOrganizationDirectory, NoDirectory>();
                s.AddSingleton<OrganizationResolver>();
                s.AddScoped<ICommandHandler<CreateOrganizationCommand, OrganizationDto>, CreateOrganizationHandler>();
                s.AddScoped<ICommandHandler<Synvro.Modules.OrganizationTenancy.Application.Ownership.ResendOwnerInvitationCommand, OwnerInvitationDto>, Synvro.Modules.OrganizationTenancy.Application.Ownership.ResendOwnerInvitationHandler>();
                s.AddScoped<ICommandHandler<Synvro.Modules.OrganizationTenancy.Application.Ownership.ReplaceOwnerInvitationCommand, OwnerInvitationDto>, Synvro.Modules.OrganizationTenancy.Application.Ownership.ReplaceOwnerInvitationHandler>();
                s.AddSingleton<Synvro.Modules.Sessions.Contracts.IOrganizationSessionSignOut, NoSignOut>();
                s.AddSingleton<Synvro.Modules.Protocol.Contracts.ITenantTokenSignOut, NoSignOut>();
                s.AddScoped<ICommandHandler<TransitionOrganizationCommand, OrganizationDto>, TransitionOrganizationHandler>();
                s.AddScoped<ICommandHandler<UpdateOrganizationSettingsCommand, SettingsResult>, UpdateOrganizationSettingsHandler>();
                s.AddScoped<ICommandHandler<RenameOrganizationCommand, OrganizationResource>, RenameOrganizationHandler>();
                s.AddScoped<ICommandHandler<ExportOrganizationConfigCommand, ConfigDocumentDto>, ExportOrganizationConfigHandler>();
                s.AddScoped<ICommandHandler<ImportOrganizationConfigCommand, ImportResult>, ImportOrganizationConfigHandler>();
                s.AddScoped<ICommandHandler<ReplaceReservedSlugsCommand, IReadOnlyList<ReservedSlugDto>>, ReplaceReservedSlugsHandler>();
                s.AddScoped<OrganizationQueries>();
                s.AddScoped<OrganizationSettingsReader>();
                s.AddScoped<ReservedSlugReader>();
                var recovery = new RecoveryWorld(own.Id.Value, actor);
                s.AddSingleton<IOwnerRecoveryRepository, InMemoryOwnerRecoveryRepository>();
                s.AddSingleton<IOrganizationOwnerDirectory>(recovery);
                s.AddSingleton<IPlatformAdminRoleSource>(recovery);
                s.AddSingleton<IOwnerRecoveryParties>(recovery);
                s.AddScoped<ICommandHandler<RequestOwnerRecoveryCommand, OwnerRecoveryRef>, RequestOwnerRecoveryHandler>();
                s.AddScoped<ICommandHandler<ApproveOwnerRecoveryCommand, OwnerRecoveryRef>, ApproveOwnerRecoveryHandler>();
                s.AddScoped<ICommandHandler<CancelOwnerRecoveryCommand, OwnerRecoveryNoticeDto>, CancelOwnerRecoveryHandler>();
                s.AddScoped<ISecondAuditTrail<RequestOwnerRecoveryCommand>, PlatformRecoveryTrail>();
                s.AddScoped<ISecondAuditTrail<ApproveOwnerRecoveryCommand>, PlatformRecoveryTrail>();
                s.AddScoped<ISecondAuditTrail<CancelOwnerRecoveryCommand>, OwnerCancellationTrail>();
                s.AddScoped<OwnerRecoveryQueries>();
                s.AddScoped<OwnerRecoveryStateChange>();
                s.AddScoped<ICommandHandler<SetLegalHoldCommand, LegalHoldDto>, SetLegalHoldHandler>();
                s.AddScoped<ICommandHandler<ReleaseLegalHoldCommand, LegalHoldDto>, ReleaseLegalHoldHandler>();
                s.AddScoped<ISecondAuditTrail<SetLegalHoldCommand>, LegalHoldTrail>();
                s.AddScoped<ISecondAuditTrail<ReleaseLegalHoldCommand>, LegalHoldTrail>();
                s.AddScoped<LegalHoldQueries>();
                s.AddScoped<LegalHoldChange>();
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.UseRouting();
                app.UseEndpoints(e => e.MapOrganizationTenancyApi());
            })).StartAsync();
        return new Server { Caller = actor, Client = host.GetTestClient(), Repository = repo, Own = own, Foreign = foreign, Host = host };
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    // Fail closed: with the default (deny-all) authorizer nothing is reachable.
    [Fact]
    [Trait("FR", "FR-RLM-003")]
    public async Task Every_admin_endpoint_is_refused_when_the_caller_has_no_permission()
    {
        await using var s = await StartAsync(allowed: false);
        var id = s.Own.Id.Value;

        var calls = new (HttpMethod Method, string Url)[]
        {
            (HttpMethod.Post, "/admin/v1/organizations"),
            (HttpMethod.Get, "/admin/v1/organizations"),
            (HttpMethod.Get, $"/admin/v1/organizations/{id}"),
            (HttpMethod.Post, $"/admin/v1/organizations/{id}:suspend"),
            (HttpMethod.Post, $"/admin/v1/organizations/{id}:delete"),
            (HttpMethod.Get, $"/admin/v1/organizations/{id}/settings"),
            (HttpMethod.Post, $"/admin/v1/organizations/{id}/config:export"),
            (HttpMethod.Get, "/admin/v1/reserved-slugs"),
        };
        foreach (var (method, url) in calls)
        {
            var response = await s.Client.SendAsync(new HttpRequestMessage(method, url) { Content = JsonContent.Create(new { name = "x", slug = "xxxx", primaryHostname = "x.example.com", reason = "r" }) });
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("authz.denied", (await JsonAsync(response)).GetProperty("code").GetString());
        }
    }

    [Fact]
    [Trait("FR", "FR-RLM-001")]
    public async Task Creating_returns_202_with_a_location_and_a_422_problem_for_a_reserved_slug()
    {
        await using var s = await StartAsync(allowed: true);

        var ok = await s.Client.PostAsJsonAsync("/admin/v1/organizations", new CreateOrganizationRequest("Acme", "acme", "acme.auth.localhost", "owner@example.test"));
        var reserved = await s.Client.PostAsJsonAsync("/admin/v1/organizations", new CreateOrganizationRequest("Admin", "admin", "admin.auth.localhost", "owner@example.test"));

        Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);
        Assert.StartsWith("/admin/v1/organizations/", ok.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reserved.StatusCode);
        Assert.Equal("organization.slug_reserved", (await JsonAsync(reserved)).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("template", "\"strict\"")]
    [Trait("FR", "FR-RLM-001")]
    public async Task A_create_field_that_is_not_supported_yet_is_refused_and_nothing_is_created(string field, string value)
    {
        await using var s = await StartAsync(allowed: true);
        using var body = new StringContent($$"""{"name":"Acme","slug":"acme","primaryHostname":"acme.auth.localhost","ownerEmail":"owner@example.test","{{field}}":{{value}}}""", System.Text.Encoding.UTF8, "application/json");

        var response = await s.Client.PostAsync(new Uri("/admin/v1/organizations", UriKind.Relative), body);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("organization.field_not_supported", (await JsonAsync(response)).GetProperty("code").GetString());
        Assert.Contains(field, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        // Nothing was created: the same slug and hostname are still free.
        Assert.Equal(HttpStatusCode.Accepted, (await s.Client.PostAsJsonAsync("/admin/v1/organizations", new CreateOrganizationRequest("Acme", "acme", "acme.auth.localhost", "owner@example.test"))).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-RLM-003")]
    [Trait("AS", "AS-RLM-05")]
    public async Task Lifecycle_actions_use_the_colon_routes_and_need_a_reason()
    {
        await using var s = await StartAsync(allowed: true);
        s.Foreign.CompleteProvisioning(new Clock().UtcNow);

        var noReason = await s.Client.PostAsJsonAsync($"/admin/v1/organizations/{s.Foreign.Id.Value}:suspend", new TransitionRequest(" "));
        var suspended = await s.Client.PostAsJsonAsync($"/admin/v1/organizations/{s.Foreign.Id.Value}:suspend", new TransitionRequest("abuse"));
        var again = await s.Client.PostAsJsonAsync($"/admin/v1/organizations/{s.Foreign.Id.Value}:suspend", new TransitionRequest("abuse"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, noReason.StatusCode);
        Assert.Equal(HttpStatusCode.OK, suspended.StatusCode);
        Assert.Equal("Suspended", (await JsonAsync(suspended)).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    // AS-RLM-14: ids of another organization used in organization-scoped paths give 404 and reveal nothing.
    [Fact]
    [Trait("FR", "FR-RLM-004")]
    [Trait("AS", "AS-RLM-14")]
    public async Task Organization_scoped_endpoints_answer_404_for_a_foreign_organization_id()
    {
        await using var s = await StartAsync(allowed: true);
        var foreign = s.Foreign.Id.Value;

        var responses = new[]
        {
            await s.Client.GetAsync($"/admin/v1/organizations/{foreign}/settings"),
            await s.Client.PutAsJsonAsync($"/admin/v1/organizations/{foreign}/settings", SettingsDocument.Default()),
            await s.Client.PatchAsJsonAsync($"/admin/v1/organizations/{foreign}", new OrganizationPatch("Hacked")),
            await s.Client.PostAsync($"/admin/v1/organizations/{foreign}/config:export", null),
        };

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));
        Assert.Equal("Foreign", s.Foreign.Name);
        Assert.Empty(s.Repository.Settings);
    }

    [Fact]
    [Trait("FR", "FR-RLM-005")]
    [Trait("AS", "AS-RLM-10")]
    public async Task Settings_use_etag_and_if_match_and_refuse_stale_or_missing_preconditions()
    {
        await using var s = await StartAsync(allowed: true);
        var url = $"/admin/v1/organizations/{s.Own.Id.Value}/settings";

        var read = await s.Client.GetAsync(url);
        Assert.Equal("\"1\"", read.Headers.ETag!.Tag);

        var missing = await s.Client.PutAsJsonAsync(url, SettingsDocument.Default());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);

        var put = new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(SettingsDocument.Default()) };
        put.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        var ok = await s.Client.SendAsync(put);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("\"2\"", ok.Headers.ETag!.Tag);

        var stale = new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(SettingsDocument.Default()) };
        stale.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.SendAsync(stale)).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-RLM-008")]
    [Trait("AS", "AS-RLM-49")]
    public async Task The_reserved_slug_list_can_be_listed_and_replaced()
    {
        await using var s = await StartAsync(allowed: true);
        var list = ProtectedSlugs.All.Select(x => new ReservedSlugDto(x, "platform", null)).ToList();

        async Task<HttpResponseMessage> Put(List<ReservedSlugDto> body, string? ifMatch)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, "/admin/v1/reserved-slugs") { Content = JsonContent.Create(body) };
            if (ifMatch is not null)
            {
                request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            }

            return await s.Client.SendAsync(request);
        }

        var read = (await s.Client.GetAsync("/admin/v1/reserved-slugs")).Headers.ETag!.Tag;
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Put(list, null)).StatusCode);
        var put = await Put(list, read);
        // A second save from the version read before the first changes nothing (AS-RLM-49).
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Put([.. list, new ReservedSlugDto("late", "x", null)], read)).StatusCode);
        var get = await s.Client.GetAsync("/admin/v1/reserved-slugs");

        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal(ProtectedSlugs.All.Count, (await JsonAsync(get)).GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Put([], put.Headers.ETag!.Tag)).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-RLM-006")]
    [Trait("AS", "AS-RLM-11")]
    public async Task Export_and_dry_run_import_round_trip_over_http()
    {
        await using var s = await StartAsync(allowed: true);

        var export = await s.Client.PostAsync($"/admin/v1/organizations/{s.Own.Id.Value}/config:export", null);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var document = (await export.Content.ReadFromJsonAsync<ConfigDocumentDto>(SettingsDocument.Json))!;
        document.Organization["slug"] = "imported";
        document.Organization["primaryHostname"] = "imported.auth.localhost";

        var dry = await s.Client.PostAsJsonAsync("/admin/v1/organizations:import", new { document, dryRun = true });

        Assert.Equal(HttpStatusCode.OK, dry.StatusCode);
        Assert.True((await JsonAsync(dry)).GetProperty("dryRun").GetBoolean());
        Assert.Equal(2, s.Repository.Items.Count);
    }

    [Fact]
    [Trait("FR", "FR-RLM-009")]
    [Trait("AS", "AS-RLM-19")]
    [Trait("AS", "AS-RLM-24")]
    public async Task A_recovery_is_requested_approved_twice_and_cancelled_over_http()
    {
        await using var s = await StartAsync(allowed: true);
        // The organization of the request stands in for the one being recovered, so that its owner routes can be called too.
        var now = new Clock().UtcNow;
        foreach (var step in new[] { "keys", "rbac-defaults", "console-client", "notifications-defaults" })
        {
            await s.Repository.SetProvisioningStepAsync(s.Own.Id, step, ProvisioningStepState.Done, null, now, default);
        }

        Assert.True(s.Own.CompleteProvisioning(now).IsSuccess);
        var id = s.Own.Id.Value;
        var body = new { ownerEmail = "new-owner@claimant.example", reason = "owner left", ticketReference = "T-7" };

        var created = await s.Client.PostAsJsonAsync($"/admin/v1/organizations/{id}/owner-recoveries", body);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var recovery = await JsonAsync(created);
        var recoveryId = recovery.GetProperty("id").GetGuid();
        Assert.Equal(("AwaitingApproval", "new-owner@claimant.example"), (recovery.GetProperty("status").GetString(), recovery.GetProperty("ownerEmail").GetString()));
        Assert.Equal(0, recovery.GetProperty("approvedBy").GetArrayLength());
        Assert.False(recovery.TryGetProperty("invitationNotBefore", out _));
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.PostAsJsonAsync($"/admin/v1/organizations/{id}/owner-recoveries", body)).StatusCode);

        foreach (var expected in new[] { "AwaitingApproval", "Waiting" })
        {
            s.Caller.Actor_ = new EventActor("platform_admin", Guid.NewGuid());
            var approved = await s.Client.PostAsync($"/admin/v1/organizations/{id}/owner-recoveries/{recoveryId}:approve", null);
            Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
            Assert.Equal(expected, (await JsonAsync(approved)).GetProperty("status").GetString());
        }

        var listed = await JsonAsync(await s.Client.GetAsync($"/admin/v1/organizations/{id}/owner-recoveries"));
        Assert.Equal(2, listed.GetProperty("items")[0].GetProperty("approvedBy").GetArrayLength());

        s.Caller.Actor_ = new EventActor("user", Guid.NewGuid());
        var open = await JsonAsync(await s.Client.GetAsync($"/admin/v1/organizations/{id}/owner-recovery"));
        Assert.True(open.TryGetProperty("invitationNotBefore", out _));
        Assert.False(open.TryGetProperty("requestedBy", out _) || open.TryGetProperty("approvedBy", out _));
        var foreign = s.Foreign.Id.Value;
        Assert.Equal(HttpStatusCode.NotFound, (await s.Client.GetAsync($"/admin/v1/organizations/{foreign}/owner-recovery")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await s.Client.PostAsync($"/admin/v1/organizations/{foreign}/owner-recovery/{recoveryId}:cancel", null)).StatusCode);

        var cancelled = await s.Client.PostAsync($"/admin/v1/organizations/{id}/owner-recovery/{recoveryId}:cancel", null);

        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        var notice = await JsonAsync(cancelled);
        Assert.Equal("Cancelled", notice.GetProperty("status").GetString());
        Assert.False(notice.TryGetProperty("ownerEmail", out _));
        Assert.Equal(HttpStatusCode.NotFound, (await s.Client.GetAsync($"/admin/v1/organizations/{id}/owner-recovery")).StatusCode);
    }

    [Fact]
    [Trait("FR", "FR-RLM-011")]
    [Trait("AS", "AS-RLM-41")]
    [Trait("AS", "AS-RLM-42")]
    public async Task A_legal_hold_is_set_read_and_released_over_http_and_never_on_the_platform_organization()
    {
        await using var s = await StartAsync(allowed: true);
        var path = $"/admin/v1/organizations/{s.Foreign.Id.Value}/legal-hold";
        Assert.False((await JsonAsync(await s.Client.GetAsync(path))).GetProperty("held").GetBoolean());

        var set = await s.Client.PutAsJsonAsync(path, new { reason = "case 7" });

        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        var held = await JsonAsync(await s.Client.GetAsync(path));
        Assert.Equal((true, "case 7"), (held.GetProperty("held").GetBoolean(), held.GetProperty("reason").GetString()));
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.PutAsJsonAsync(path, new { reason = "again" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await s.Client.PostAsJsonAsync(path + ":release", new { reason = "  " })).StatusCode);
        var released = await s.Client.PostAsJsonAsync(path + ":release", new { reason = "closed" });
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);
        var after = await JsonAsync(released);
        Assert.False(after.GetProperty("held").GetBoolean());
        Assert.False(after.TryGetProperty("reason", out var reason) && reason.ValueKind != JsonValueKind.Null);
        Assert.Equal(HttpStatusCode.Conflict, (await s.Client.PostAsJsonAsync(path + ":release", new { reason = "twice" })).StatusCode);

        var platform = Organization.Create(OrganizationId.New(), "Platform", "platform", "platform.auth.localhost", _ => false, new Clock().UtcNow, null).Value;
        await s.Repository.AddAsync(platform, default);
        var refused = await s.Client.PutAsJsonAsync($"/admin/v1/organizations/{platform.Id.Value}/legal-hold", new { reason = "r" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("organization.platform_protected", (await JsonAsync(refused)).GetProperty("code").GetString());
        Assert.Null(platform.LegalHoldReason);
    }

    // T022: the implemented routes and the OpenAPI contract describe the same operations, in both directions.
    [Fact]
    [Trait("FR", "FR-RLM-001")]
    public async Task The_implemented_routes_match_the_openapi_contract_exactly()
    {
        await using var s = await StartAsync(allowed: true);
        var source = s.Host.Services.GetRequiredService<EndpointDataSource>();
        var implemented = source.Endpoints.OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []).Select(m => $"{m} {Normalize(e.RoutePattern.RawText!)}"))
            .Order().ToList();

        var contract = new List<string>();
        string? path = null;
        foreach (var line in await File.ReadAllLinesAsync(ContractPath()))
        {
            if (line.StartsWith("components:", StringComparison.Ordinal))
            {
                break;
            }

            if (line.StartsWith("  /", StringComparison.Ordinal) && line.TrimEnd().EndsWith(':'))
            {
                path = line.Trim().TrimEnd(':');
            }
            else if (path is not null && line.Length > 4 && line.StartsWith("    ", StringComparison.Ordinal) && line[4] != ' ' && line.Trim().EndsWith(':') && line.Trim()[..^1] is "get" or "post" or "put" or "patch" or "delete")
            {
                contract.Add($"{line.Trim()[..^1].ToUpperInvariant()} {path}");
            }
        }

        Assert.Equal(26, contract.Count);
        Assert.Equal(contract.Order().ToList(), implemented);
    }

    private static string Normalize(string pattern) => System.Text.RegularExpressions.Regex.Replace(pattern, @"\{(\w+):guid\}", "{$1}");

    private static string ContractPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Synvro.slnx")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir!.FullName, "specs", "001-organization-tenancy", "contracts", "openapi.yaml");
    }
}
