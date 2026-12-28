using Synvro.Modules.Applications.Application;
using Synvro.Modules.Applications.Domain;

namespace Synvro.Modules.Applications.Tests;

/// <summary>Deleting an application keeps the row and ends everything it could do (FR-APP-001, AS-APP-28, AS-APP-29; owner decisions 2026-12-28).</summary>
public partial class ApplicationTests
{
    private static DeleteApplicationHandler Deleter(Rig rig) => new(rig.Store, new Accessor(), rig.Outbox, new Clock(), new FixedActor(), new Corr());

    [Fact]
    [Trait("FR", "FR-APP-001")]
    [Trait("AS", "AS-APP-28")]
    public async Task A_disabled_application_is_deleted_and_its_secrets_revoked()
    {
        var rig = new Rig();
        var created = (await rig.Create.HandleAsync(Cmd("m2m"), default)).Value;
        var app = rig.Store.Apps[created.Application.Id];
        await rig.SetStatus.HandleAsync(new SetApplicationStatusCommand(app.Id, Active: false), default);

        var result = await Deleter(rig).HandleAsync(new DeleteApplicationCommand(app.Id), default);

        Assert.True(result.IsSuccess);
        Assert.Equal(ApplicationStatus.Deleted, app.Status);
        Assert.All(app.Credentials, c => Assert.Equal(CredentialState.Revoked, c.State));
        Assert.False(ClientAuthenticator.Authenticate(app, created.ClientSecret!, Now, rig.Secrets));
    }

    [Fact]
    [Trait("FR", "FR-APP-001")]
    [Trait("AS", "AS-APP-29")]
    public async Task An_active_application_is_not_deleted()
    {
        var rig = new Rig();
        var id = (await rig.Create.HandleAsync(Cmd("m2m"), default)).Value.Application.Id;

        var result = await Deleter(rig).HandleAsync(new DeleteApplicationCommand(id), default);

        Assert.Equal("application.active", result.Error.Code);
        Assert.Equal(ApplicationStatus.Active, rig.Store.Apps[id].Status);
    }
}
