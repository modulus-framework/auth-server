using Synvro.Modules.PlatformBootstrap.Application.Setup;
using Synvro.Modules.PlatformBootstrap.Domain;
using Synvro.Modules.PlatformBootstrap.Infrastructure;

namespace Synvro.Modules.PlatformBootstrap.Tests;

/// <summary>FR-PLT-001, AS-PLT-17: the setup token reaches the operator in a file that only the service account can read, never overwritten, and a command prints it once and removes it.</summary>
public sealed class SetupTokenDeliveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "synvro-setup-" + Guid.NewGuid().ToString("N"));

    private string Folder => Path.Combine(_root, "setup");

    // Windows has no Unix modes; there the store works only when told that is acceptable (the Development environment).
    private SetupTokenFile File_(string? directory = null) => new(directory ?? Folder, allowWithoutUnixModes: OperatingSystem.IsWindows());

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-17")]
    public async Task A_delivered_token_is_in_a_file_only_its_owner_can_read_inside_a_private_directory()
    {
        var store = File_();
        Assert.Equal(SetupTokenDeliveryState.Ready, store.Check().State);

        await store.DeliverAsync("the-token", default);

        Assert.Equal("the-token", await File.ReadAllTextAsync(store.Location));
        Assert.Equal(["setup-token"], Directory.GetFileSystemEntries(Folder).Select(Path.GetFileName));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.Location));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Folder));
        }
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-17")]
    public async Task An_existing_token_file_is_never_overwritten()
    {
        var store = File_();
        await store.DeliverAsync("first", default);

        Assert.Equal(SetupTokenDeliveryState.Waiting, store.Check().State);
        await Assert.ThrowsAnyAsync<IOException>(() => store.DeliverAsync("second", default));

        Assert.Equal("first", await File.ReadAllTextAsync(store.Location));
        Assert.Single(Directory.GetFileSystemEntries(Folder));
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-17")]
    public async Task The_retrieval_command_prints_the_token_once_and_removes_the_file()
    {
        var store = File_();
        await store.DeliverAsync("the-token", default);
        using var output = new StringWriter();
        using var errors = new StringWriter();

        var first = SetupTokenCommand.Run(store, output, errors);
        var second = SetupTokenCommand.Run(store, output, errors);

        Assert.Equal(0, first);
        Assert.Equal(1, second);
        Assert.Equal("the-token" + Environment.NewLine, output.ToString());
        Assert.DoesNotContain("the-token", errors.ToString(), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(Folder));
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-17")]
    public async Task Without_a_configured_directory_nothing_is_delivered()
    {
        var store = new SetupTokenFile(null, allowWithoutUnixModes: true);

        Assert.Equal(SetupTokenDeliveryState.Unavailable, store.Check().State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeliverAsync("the-token", default));
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-17")]
    public void A_directory_that_others_can_open_or_a_system_without_file_modes_is_refused()
    {
        Directory.CreateDirectory(Folder);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(SetupTokenDeliveryState.Unavailable, new SetupTokenFile(Folder, allowWithoutUnixModes: false).Check().State);
        }
        else
        {
            File.SetUnixFileMode(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead);
            Assert.Equal(SetupTokenDeliveryState.Unavailable, File_().Check().State);
        }
    }

    private sealed class Delivery : ISetupTokenDelivery
    {
        public SetupTokenDeliveryState State { get; set; } = SetupTokenDeliveryState.Ready;

        public List<string> Delivered { get; } = [];

        public Action? BeforeDeliver { get; set; }

        public string Location => "/run/test/setup-token";

        public SetupTokenDeliveryCheck Check() => new(State, State == SetupTokenDeliveryState.Ready ? null : "why");

        public Task DeliverAsync(string token, CancellationToken cancellationToken)
        {
            BeforeDeliver?.Invoke();
            Delivered.Add(token);
            return Task.CompletedTask;
        }
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-17")]
    public async Task The_token_goes_only_to_the_delivery_and_only_after_its_hash_is_committed()
    {
        var h = new Harness();
        var delivery = new Delivery();
        delivery.BeforeDeliver = () => Assert.Equal(["begin", "commit"], h.Uow.Steps);

        var outcome = await h.Issuer.IssueAndDeliverAsync(delivery, default);

        Assert.Equal(SetupTokenOutcomeKind.Delivered, outcome.Kind);
        var token = Assert.Single(delivery.Delivered);
        Assert.Equal(SetupState.Hash(token), h.Repository.State.TokenHash);
        Assert.DoesNotContain(token, outcome.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-20")]
    [InlineData(SetupTokenDeliveryState.Waiting, SetupTokenOutcomeKind.AlreadyWaiting)]
    [InlineData(SetupTokenDeliveryState.Unavailable, SetupTokenOutcomeKind.Unavailable)]
    public async Task When_nothing_can_be_delivered_the_token_stored_before_stays_valid(SetupTokenDeliveryState state, SetupTokenOutcomeKind expected)
    {
        var h = new Harness();
        var earlier = await h.Issuer.IssueIfSetupOpenAsync(default);
        var delivery = new Delivery { State = state };

        var outcome = await h.Issuer.IssueAndDeliverAsync(delivery, default);

        Assert.Equal(expected, outcome.Kind);
        Assert.Empty(delivery.Delivered);
        Assert.Equal(SetupState.Hash(earlier!), h.Repository.State.TokenHash);
    }

    [Fact]
    [Trait("FR", "FR-PLT-001")]
    [Trait("AS", "AS-PLT-17")]
    public async Task After_setup_nothing_is_issued_or_delivered()
    {
        var h = new Harness();
        var token = await h.Issuer.IssueIfSetupOpenAsync(default);
        await h.Bus.SendAsync(new CompleteSetupCommand(token, "owner@example.com", "Owner", "correct-horse-battery"));
        var delivery = new Delivery();

        var outcome = await h.Issuer.IssueAndDeliverAsync(delivery, default);

        Assert.Equal(SetupTokenOutcomeKind.SetupCompleted, outcome.Kind);
        Assert.Empty(delivery.Delivered);
    }
}
