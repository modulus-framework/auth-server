using Microsoft.Extensions.DependencyInjection;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application.Ownership;

namespace Synvro.Isolation.Tests;

/// <summary>
/// An endpoint runs a command and then reads the result for its answer, in one request scope and therefore with the same repository objects, but in a second transaction. The
/// platform role lasts one transaction (ADR-002 constraint 5), so it has to be entered again.
/// </summary>
public partial class OwnerRecoveryCommandTests
{
    [Fact]
    [Trait("AS", "AS-RLM-19")]
    public async Task A_request_scope_can_read_what_its_command_just_wrote()
    {
        await using var t = await NewCaseAsync();
        var world = t.World;
        world.Actor = new EventActor("platform_admin", t.Requester);
        await using var scope = t.NewScope();
        scope.ServiceProvider.GetRequiredService<IOrganizationContextSetter>().Set(new Context(new OrganizationId(world.PlatformId), "platform", new Uri("https://platform.auth.localhost/")));
        var bus = scope.ServiceProvider.GetRequiredService<ICommandBus>();
        var queries = scope.ServiceProvider.GetRequiredService<OwnerRecoveryQueries>();

        var requested = await bus.SendAsync(new RequestOwnerRecoveryCommand(t.Organization, Address, "owner left", "T-1"));
        var listed = await queries.ListAsync(t.Organization, default);

        Assert.True(listed.IsSuccess, listed.IsFailure ? listed.Error.Code : null);
        Assert.Equal(requested.Value.Id, Assert.Single(listed.Value.Items).Id);
        Assert.Single((await queries.ListAsync(t.Organization, default)).Value.Items); // and a third transaction
    }
}
