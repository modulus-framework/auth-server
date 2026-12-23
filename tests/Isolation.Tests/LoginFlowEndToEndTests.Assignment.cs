using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Applications.Application;
using Synvro.Modules.UnitsGroups.Application;

namespace Synvro.Isolation.Tests;

/// <summary>An application that requires an assignment serves the members of its groups only (FR-APP-004, FR-ORG-004, AS-APP-08), on the real stores and endpoints.</summary>
public sealed partial class LoginFlowEndToEndTests
{
    private async Task<Result<T>> SendAsync<T>(Guid organization, ICommand<T> command)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Ctx(new OrganizationId(organization), "x", new Uri("https://x.auth.localhost/")));
        return await scope.ServiceProvider.GetRequiredService<ICommandBus>().SendAsync(command);
    }

    private async Task<T> OkAsync<T>(Guid organization, ICommand<T> command)
    {
        var result = await SendAsync(organization, command);
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Code : string.Empty);
        return result.Value;
    }

    [Fact]
    [Trait("FR", "FR-APP-004")]
    [Trait("FR", "FR-ORG-004")]
    [Trait("AS", "AS-APP-08")]
    public async Task An_application_that_requires_assignment_serves_the_members_of_its_groups_only()
    {
        var username = "asg-" + Guid.NewGuid().ToString("N")[..8];
        var user = await SeedUserAsync(OrgA, username);
        var clientId = await CreateSpaAsync(OrgA, "offline_access");
        var application = Guid.Parse(await ScalarAsync("SELECT id::text FROM apps.applications WHERE client_id = @c", ("c", clientId)));
        var (verifier, challenge) = Pkce();
        var offline = AuthorizeUrl(clientId, challenge).Replace("openid%20profile", "openid%20offline_access", StringComparison.Ordinal);
        var (_, browser) = await SignInAsync(clientId, username, Pkce().Challenge);
        await OkAsync(OrgA, new SetApplicationAssignmentPolicyCommand(application, true));

        async Task<string> SilentErrorAsync() => Param((await browser.GetAsync(offline + "&prompt=none")).Headers.Location!, "error");

        Assert.Equal("access_denied", await SilentErrorAsync());

        // Assigned through the group above the one the person is in.
        var parent = await OkAsync(OrgA, new CreateGroupCommand(null, null, "Sales " + username));
        var child = await OkAsync(OrgA, new CreateGroupCommand(null, parent.Id, "Field " + username));
        await OkAsync(OrgA, new PutGroupApplicationsCommand(parent.Id, [application], null));
        Assert.Equal("access_denied", await SilentErrorAsync());
        await OkAsync(OrgA, new AddGroupMemberCommand(child.Id, user));
        var authorize = await browser.GetAsync(offline);
        var code = Param(authorize.Headers.Location!, "code");
        Assert.NotEqual(string.Empty, code);
        var token = await browser.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = clientId, ["redirect_uri"] = Redirect });
        Assert.Equal(HttpStatusCode.OK, token.StatusCode);
        var refresh = JsonDocument.Parse(await token.Content.ReadAsStringAsync()).RootElement.GetProperty("refresh_token").GetString()!;

        // A code issued while assigned is not exchanged, and a refresh token not used, after the person is taken out.
        var (secondVerifier, secondChallenge) = Pkce();
        var held = Param((await browser.GetAsync(AuthorizeUrl(clientId, secondChallenge))).Headers.Location!, "code");
        await OkAsync(OrgA, new RemoveGroupMemberCommand(child.Id, user));

        foreach (var form in new[]
        {
            new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = clientId },
            new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = held, ["code_verifier"] = secondVerifier, ["client_id"] = clientId, ["redirect_uri"] = Redirect },
        })
        {
            var refused = await browser.TokenAsync(form);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("invalid_grant", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        Assert.Equal("access_denied", await SilentErrorAsync());

        await OkAsync(OrgA, new SetApplicationAssignmentPolicyCommand(application, false));
        Assert.Equal(string.Empty, await SilentErrorAsync());
    }

    [Fact]
    [Trait("FR", "FR-ORG-004")]
    public async Task A_group_is_assigned_only_to_applications_of_its_own_organization_from_the_version_read()
    {
        var mine = Guid.Parse(await ScalarAsync("SELECT id::text FROM apps.applications WHERE client_id = @c", ("c", await CreateSpaAsync(OrgA))));
        var theirs = Guid.Parse(await ScalarAsync("SELECT id::text FROM apps.applications WHERE client_id = @c", ("c", await CreateSpaAsync(OrgB))));
        var group = await OkAsync(OrgA, new CreateGroupCommand(null, null, "Apps " + Guid.NewGuid().ToString("N")[..8]));

        Assert.Equal("application.not_found", (await SendAsync(OrgA, new PutGroupApplicationsCommand(group.Id, [theirs], null))).Error.Code);
        Assert.Equal("group.not_found", (await SendAsync(OrgB, new PutGroupApplicationsCommand(group.Id, [theirs], null))).Error.Code);
        var set = await OkAsync(OrgA, new PutGroupApplicationsCommand(group.Id, [mine, mine], null));
        Assert.Equal([mine], set.Ids);
        Assert.Equal("group.applications_stale", (await SendAsync(OrgA, new PutGroupApplicationsCommand(group.Id, [], "\"stale\""))).Error.Code);
        Assert.Empty((await OkAsync(OrgA, new PutGroupApplicationsCommand(group.Id, [], set.ETag))).Ids);
        Assert.Equal("2", await ScalarAsync("SELECT count(*) FROM audit.audit_events WHERE organization_id = @o AND action = 'group.applications.replace' AND outcome = 'success' AND target_id = @t", ("o", OrgA), ("t", group.Id.ToString())));

        await OkAsync(OrgA, new PutGroupApplicationsCommand(group.Id, [mine], null));
        await OkAsync(OrgA, new DeleteGroupCommand(group.Id));
        Assert.Equal("0", await ScalarAsync("SELECT count(*) FROM units.group_application_links WHERE group_id = @g", ("g", group.Id)));
    }
}
