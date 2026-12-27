using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Web;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Api;
using Synvro.Modules.Audit.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>
/// <c>GET /admin/v1/organizations/{organizationId}/audit-events</c> (FR-AUD-003, AS-AUD-05, AS-AUD-09) on real PostgreSQL, as the application role. Every test writes its records into
/// organizations of its own.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class AuditSearchTests(PostgresFixture pg)
{
    private static readonly DateTimeOffset Start = new(2026, 11, 28, 8, 0, 0, TimeSpan.Zero);

    private sealed class Caller : IPermissionAuthorizer, ICurrentActor
    {
        public bool Allowed { get; set; } = true;

        public List<string> Asked { get; } = [];

        public EventActor Actor { get; } = new("user", Guid.CreateVersion7());

        public Task<bool> IsAllowedAsync(string permission, CancellationToken cancellationToken)
        {
            Asked.Add(permission);
            return Task.FromResult(Allowed);
        }
    }

    private sealed class UtcClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    private sealed record Ctx(OrganizationId OrganizationId, string Slug, Uri Issuer) : IOrganizationContext;

    private sealed record Accessor(Guid Organization) : IOrganizationContextAccessor
    {
        public IOrganizationContext? Current => new Ctx(new OrganizationId(Organization), "t", new Uri("https://t.auth.localhost/"));
    }

    private sealed record Reply(HttpStatusCode Status, JsonElement Body, string Text)
    {
        public List<JsonElement> Items => [.. Body.GetProperty("items").EnumerateArray()];

        public IEnumerable<string> Correlations => Items.Select(i => i.GetProperty("correlationId").GetString()!);

        public string? NextCursor => Body.TryGetProperty("nextCursor", out var c) ? c.GetString() : null;

        public string Code => Body.GetProperty("code").GetString()!;
    }

    /// <param name="organization">The organization of the request.</param>
    /// <param name="route">The organization named in the route; the same one unless a test says otherwise.</param>
    private async Task<Reply> SearchAsync(Guid organization, string query = "", Caller? caller = null, Guid? route = null)
    {
        var who = caller ?? new Caller();
        using var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s =>
            {
                s.AddRouting();
                s.AddLogging();
                s.AddSynvroHttp();
                s.AddSynvroCommands();
                s.AddSynvroPersistence(pg.AppConnectionString);
                s.AddSingleton<IPermissionAuthorizer>(who);
                s.AddSingleton<ICurrentActor>(who);
                s.AddSingleton<IClock, UtcClock>();
                s.AddAuditModule(new AuditAnchorOptions(null));
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.UseListQueryRules();
                app.Use(async (context, next) =>
                {
                    context.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Accessor(organization).Current!);
                    await next();
                });
                app.UseRouting();
                app.UseEndpoints(e => e.MapAuditApi());
            })).StartAsync();
        using var response = await host.GetTestClient().GetAsync($"/admin/v1/organizations/{route ?? organization}/audit-events{query}");
        var text = await response.Content.ReadAsStringAsync();
        return new Reply(response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone(), text);
    }

    /// <summary>One record written by the real writer, as <c>correlation</c> says which it is.</summary>
    private async Task WriteAsync(Guid organization, string correlation, int minute = 0, string action = "user.suspend", Guid? actor = null, string? target = null,
        string? refusal = null, string? address = null)
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        using var client = ClientAddress.Use(address is null ? null : IPAddress.Parse(address));
        await new OutboxAuditWriter(uow).WriteAsync(
            new AuditRecord(action, new OrganizationId(organization), new EventActor("user", actor ?? Guid.CreateVersion7()), correlation, Start.AddMinutes(minute),
                target is null ? null : new AuditTarget("user", target), refusal is null ? ["auditor"] : null, refusal),
            default);
        await uow.CommitAsync(default);
    }

    private static string At(int minute) => Uri.EscapeDataString(Start.AddMinutes(minute).ToString("yyyy-MM-dd'T'HH:mm:ssK", System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    [Trait("FR", "FR-AUD-003")]
    [Trait("AS", "AS-AUD-05")]
    public async Task A_record_is_returned_as_the_contract_describes_it()
    {
        var (organization, actor, user) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7().ToString());
        await WriteAsync(organization, "corr-first-1", 0, actor: actor, target: user, address: "203.0.113.7");
        await WriteAsync(organization, "corr-second", 1, refusal: "authz.denied");

        var reply = await SearchAsync(organization);

        Assert.Equal(HttpStatusCode.OK, reply.Status);
        var (newest, oldest) = (reply.Items[0], reply.Items[1]);
        Assert.Equal(("denied", "{\"failure\":\"authz.denied\"}"), (newest.GetProperty("outcome").GetString(), newest.GetProperty("data").GetRawText().Replace(" ", "", StringComparison.Ordinal)));
        Assert.False(newest.TryGetProperty("targetId", out _));
        Assert.False(newest.TryGetProperty("targetType", out _));
        Assert.False(newest.TryGetProperty("ip", out _));
        Assert.Equal(actor, oldest.GetProperty("actorId").GetGuid());
        Assert.Equal(("user", "user.suspend", "user", user, "success", "corr-first-1", "203.0.113.7"),
            (oldest.GetProperty("actorType").GetString(), oldest.GetProperty("action").GetString(), oldest.GetProperty("targetType").GetString(), oldest.GetProperty("targetId").GetString(),
             oldest.GetProperty("outcome").GetString(), oldest.GetProperty("correlationId").GetString(), oldest.GetProperty("ip").GetString()));
        Assert.Equal(Start, oldest.GetProperty("occurredAt").GetDateTimeOffset());
        Assert.Matches("^[0-9a-f]{64}$", oldest.GetProperty("hash").GetString()!);
        Assert.Equal(new string('0', 64), oldest.GetProperty("prevHash").GetString());
        Assert.Equal(oldest.GetProperty("hash").GetString(), newest.GetProperty("prevHash").GetString());
        Assert.Null(reply.NextCursor);

        var contract = new OpenApiBodyValidator(Path.Combine(RepositoryRoot(), "specs", "015-audit-security-events", "contracts", "openapi.yaml"));
        Assert.Empty(contract.Response("/admin/v1/organizations/{organizationId}/audit-events", "get", 200, reply.Text));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "Synvro.slnx")))
        {
            directory = directory.Parent;
        }

        return directory.FullName;
    }

    [Fact]
    [Trait("FR", "FR-AUD-003")]
    [Trait("AS", "AS-AUD-05")]
    public async Task Each_filter_narrows_the_result_and_filters_combine()
    {
        var (organization, admin, alice, bob) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7().ToString());
        await WriteAsync(organization, "corr-by-admin-on-alice", 0, actor: admin, target: alice.ToString());
        await WriteAsync(organization, "corr-by-alice-on-bob", 1, action: "user.unlock", actor: alice, target: bob);
        await WriteAsync(organization, "corr-denied-alice", 2, actor: alice, target: bob, refusal: "authz.denied");

        async Task<string[]> Found(string query) => [.. (await SearchAsync(organization, query)).Correlations];

        Assert.Equal(["corr-denied-alice", "corr-by-alice-on-bob"], await Found($"?actor={alice}"));
        Assert.Equal(["corr-by-admin-on-alice"], await Found($"?target={alice}")); // done to Alice, not by Alice
        Assert.Equal(["corr-by-alice-on-bob"], await Found("?action=user.unlock"));
        Assert.Equal(["corr-denied-alice"], await Found("?outcome=denied"));
        Assert.Equal(["corr-by-alice-on-bob"], await Found("?correlationId=corr-by-alice-on-bob"));
        Assert.Equal(["corr-by-alice-on-bob"], await Found($"?from={At(1)}&to={At(1)}")); // both ends count
        Assert.Equal(["corr-by-alice-on-bob"], await Found($"?actor={alice}&target={bob}&outcome=success"));
        Assert.Empty(await Found("?action=user.suspen")); // whole values only
        Assert.Empty(await Found("?target=%25"));
    }

    [Fact]
    [Trait("FR", "FR-AUD-003")]
    [Trait("AS", "AS-AUD-05")]
    public async Task Pages_follow_each_other_without_gaps_or_repeats_even_at_the_same_instant()
    {
        var organization = Guid.CreateVersion7();
        foreach (var (name, minute) in new[] { ("corr-rec-1", 0), ("corr-rec-2", 1), ("corr-rec-3", 1), ("corr-rec-4", 1), ("corr-rec-5", 2) })
        {
            await WriteAsync(organization, name, minute);
        }

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await SearchAsync(organization, "?limit=2" + (cursor is null ? "" : "&cursor=" + cursor));
            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.True(page.Items.Count <= 2);
            seen.AddRange(page.Correlations);
            cursor = page.NextCursor;
            if (seen.Count == 2)
            {
                await WriteAsync(organization, "corr-newer", 3); // a record that arrives while paging does not shift the pages
            }
        }
        while (cursor is not null);

        Assert.Equal(["corr-rec-5", "corr-rec-4", "corr-rec-3", "corr-rec-2", "corr-rec-1"], seen);
    }

    [Fact]
    [Trait("FR", "FR-AUD-003")]
    [Trait("AS", "AS-AUD-05")]
    public async Task A_page_holds_fifty_records_by_default_and_at_most_two_hundred_and_more_is_refused()
    {
        var organization = Guid.CreateVersion7();
        for (var i = 0; i < 201; i++)
        {
            await WriteAsync(organization, $"corr-many-{i}", i);
        }

        Assert.Equal(50, (await SearchAsync(organization)).Items.Count);
        Assert.Equal(200, (await SearchAsync(organization, "?limit=200")).Items.Count);
        foreach (var query in new[] { "?limit=201", "?limit=0", "?sort=occurredAt" })
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SearchAsync(organization, query)).Status);
        }
    }

    [Fact]
    [Trait("FR", "FR-AUD-003")]
    [Trait("AS", "AS-AUD-09")]
    public async Task An_organization_reads_only_its_own_records()
    {
        var (own, foreign) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await WriteAsync(own, "corr-own-record", address: "203.0.113.1");
        await WriteAsync(foreign, "corr-foreign-record", address: "203.0.113.2");

        var mine = await SearchAsync(own);
        var theirs = await SearchAsync(own, route: foreign);
        var guessed = await SearchAsync(own, "?correlationId=corr-foreign-record");

        Assert.Equal(["corr-own-record"], mine.Correlations);
        Assert.Equal(HttpStatusCode.NotFound, theirs.Status);
        Assert.Empty(guessed.Items);
    }

    [Fact]
    [Trait("FR", "FR-AUD-003")]
    [Trait("AS", "AS-AUD-09")]
    public async Task Reading_needs_the_audit_read_permission()
    {
        var organization = Guid.CreateVersion7();
        await WriteAsync(organization, "corr-secret-record");
        var caller = new Caller { Allowed = false };

        var reply = await SearchAsync(organization, caller: caller);

        Assert.Equal((HttpStatusCode.Forbidden, "authz.denied"), (reply.Status, reply.Code));
        Assert.Equal(["audit.read"], caller.Asked);
        Assert.DoesNotContain("corr-secret-record", reply.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("?from=2026-11-28T08:00:00", "audit.range_invalid")]
    [InlineData("?to=yesterday", "audit.range_invalid")]
    [InlineData("?from=2026-11-28T09:00:00Z&to=2026-11-28T08:00:00Z", "audit.range_invalid")]
    [InlineData("?actor=alice", "audit.filter_invalid")]
    [InlineData("?outcome=maybe", "audit.filter_invalid")]
    [InlineData("?target=a%00b", "audit.filter_invalid")]
    [InlineData("?action=", "audit.filter_invalid")]
    [InlineData("?cursor=not-a-cursor", "request.invalid_cursor")]
    [InlineData("?cursor=OTk5OTk5OTk5OTk5OTk5OTk5OS4x", "request.invalid_cursor")] // a time past the last one that exists
    [Trait("FR", "FR-AUD-003")]
    [Trait("AS", "AS-AUD-05")]
    public async Task A_filter_that_cannot_be_applied_is_refused_and_not_ignored(string query, string code)
    {
        var reply = await SearchAsync(Guid.CreateVersion7(), query);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, code), (reply.Status, reply.Code));
    }

    [Fact]
    [Trait("FR", "FR-AUD-003")]
    [Trait("AS", "AS-AUD-05")]
    public async Task A_very_long_filter_is_refused()
    {
        var reply = await SearchAsync(Guid.CreateVersion7(), "?correlationId=" + new string('a', 201));

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "audit.filter_invalid"), (reply.Status, reply.Code));
    }
}
