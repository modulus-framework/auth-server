using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Http;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Infrastructure;
using Synvro.Modules.MfaTotp.Api;
using Synvro.Modules.MfaTotp.Application;
using Synvro.Modules.MfaTotp.Infrastructure;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Isolation.Tests;

/// <summary>
/// <c>GET /admin/v1/organizations/{organizationId}/users/{userId}/mfa-history</c> (FR-MFA-007, AS-MFA-10) on real PostgreSQL, as the application role: the MFA events of one user with who did
/// them, newest first, and nothing of other users or other kinds of event.
/// </summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public sealed class MfaHistoryTests(PostgresFixture pg)
{
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);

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

    private sealed class Directory(params Guid[] known) : IUserDirectory
    {
        public Task<bool> ExistsAsync(Guid organizationId, Guid userId, CancellationToken cancellationToken) => Task.FromResult(known.Contains(userId));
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

        public string? NextCursor => Body.TryGetProperty("nextCursor", out var c) ? c.GetString() : null;

        public string Code => Body.GetProperty("code").GetString()!;
    }

    private async Task<Reply> HistoryAsync(Guid organization, Guid user, string query = "", Caller? caller = null, Guid? route = null, params Guid[] known)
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
                s.AddSingleton<IUserDirectory>(new Directory(known.Length == 0 ? [user] : known));
                s.AddAuditModule(new AuditAnchorOptions(null));
                s.AddMfaHistory();
            })
            .Configure(app =>
            {
                app.UseSynvroHttp();
                app.Use(async (context, next) =>
                {
                    context.RequestServices.GetRequiredService<IOrganizationContextSetter>().Set(new Accessor(organization).Current!);
                    await next();
                });
                app.UseRouting();
                app.UseEndpoints(e => e.MapMfaAdminApi());
            })).StartAsync();
        using var response = await host.GetTestClient().GetAsync($"/admin/v1/organizations/{route ?? organization}/users/{user}/mfa-history{query}");
        var text = await response.Content.ReadAsStringAsync();
        return new Reply(response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone(), text);
    }

    private async Task WriteAsync(Guid organization, string action, int minute, Guid? actor, Guid target, string actorType = "user")
    {
        await using var uow = new NpgsqlUnitOfWork(pg.App, new Accessor(organization));
        await uow.BeginAsync(default);
        await new OutboxAuditWriter(uow).WriteAsync(
            new AuditRecord(action, new OrganizationId(organization), new EventActor(actorType, actor), Guid.CreateVersion7().ToString("N"), Start.AddMinutes(minute), new AuditTarget("user", target.ToString()), ["auditor"], null),
            default);
        await uow.CommitAsync(default);
    }

    [Fact]
    [Trait("FR", "FR-MFA-007")]
    [Trait("AS", "AS-MFA-10")]
    public async Task The_history_lists_enrolment_removal_reset_failures_and_recovery_use_of_that_user_with_the_actor_newest_first()
    {
        var (organization, user, other, admin) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await WriteAsync(organization, "user.mfa.enroll", 0, user, user);
        await WriteAsync(organization, "user.mfa.verify", 1, null, user, "anonymous");
        await WriteAsync(organization, "user.mfa.recovery_code.use", 2, user, user);
        await WriteAsync(organization, "user.mfa.remove", 3, user, user);
        await WriteAsync(organization, "user.mfa.reset", 4, admin, user);
        await WriteAsync(organization, "user.mfa.enroll", 5, other, other); // another user
        await WriteAsync(organization, "user.sign_in", 6, user, user); // not an MFA event
        await WriteAsync(organization, "user.mfa.enroll", 7, user, user);
        await WriteAsync(organization, "user.mfa.recovery_codes.regenerate", 8, user, user);
        var caller = new Caller();

        var reply = await HistoryAsync(organization, user, caller: caller);

        Assert.Equal(HttpStatusCode.OK, reply.Status);
        Assert.Equal(["mfa.history.read"], caller.Asked);
        Assert.Equal(["recovery_codes_regenerated", "enrolled", "reset", "removed", "recovery_code_used", "challenge_failed", "enrolled"], reply.Items.Select(i => i.GetProperty("event").GetString()));
        Assert.Equal(["recovery_code", "totp", "totp", "totp", "recovery_code", "totp", "totp"], reply.Items.Select(i => i.GetProperty("methodId").GetString()));
        Assert.Equal(admin, reply.Items[2].GetProperty("actor").GetGuid());
        Assert.Equal(user, reply.Items[1].GetProperty("actor").GetGuid());
        Assert.False(reply.Items[5].TryGetProperty("actor", out _)); // the refused code had no signed-in actor
        Assert.Equal(Start.AddMinutes(8), reply.Items[0].GetProperty("at").GetDateTimeOffset());
        Assert.All(reply.Items, i => Assert.Equal(["at", "event", "methodId"], i.EnumerateObject().Select(p => p.Name).Where(n => n != "actor").Order()));
        Assert.Null(reply.NextCursor);
    }

    [Fact]
    [Trait("FR", "FR-MFA-007")]
    [Trait("AS", "AS-MFA-10")]
    public async Task The_history_pages_with_limit_and_cursor_without_a_gap_or_a_repeat()
    {
        var (organization, user) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        for (var i = 0; i < 5; i++)
        {
            await WriteAsync(organization, "user.mfa.enroll", i, user, user);
        }

        var seen = new List<DateTimeOffset>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var reply = await HistoryAsync(organization, user, "?limit=2" + (cursor is null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor)));
            Assert.Equal(HttpStatusCode.OK, reply.Status);
            seen.AddRange(reply.Items.Select(i => i.GetProperty("at").GetDateTimeOffset()));
            cursor = reply.NextCursor;
            pages++;
        }
        while (cursor is not null && pages < 10);

        Assert.Equal(3, pages);
        Assert.Equal(Enumerable.Range(0, 5).Reverse().Select(m => Start.AddMinutes(m)), seen);
        Assert.Equal("request.invalid_cursor", (await HistoryAsync(organization, user, "?cursor=not-a-cursor")).Code);
    }

    [Fact]
    [Trait("FR", "FR-MFA-007")]
    [Trait("AS", "AS-MFA-10")]
    public async Task Without_the_permission_it_is_refused_and_another_organizations_user_or_an_unknown_user_is_not_found()
    {
        var (a, b, user) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await WriteAsync(a, "user.mfa.enroll", 0, user, user);

        Assert.Equal(HttpStatusCode.Forbidden, (await HistoryAsync(a, user, caller: new Caller { Allowed = false })).Status);

        // The route names an organization other than the request's: 404, and the other organization's trail is not read.
        Assert.Equal(HttpStatusCode.NotFound, (await HistoryAsync(b, user, route: a)).Status);

        // The organization of the request has no such user: 404, not an empty list (the same user id in another organization has records).
        var asB = await HistoryAsync(b, user, known: Guid.CreateVersion7());
        Assert.Equal(HttpStatusCode.NotFound, asB.Status);

        // A user of organization b with the same id would see nothing of a's records.
        var same = await HistoryAsync(b, user);
        Assert.Equal(HttpStatusCode.OK, same.Status);
        Assert.Empty(same.Items);
    }
}
