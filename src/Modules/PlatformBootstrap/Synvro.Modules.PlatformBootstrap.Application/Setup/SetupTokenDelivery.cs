namespace Synvro.Modules.PlatformBootstrap.Application.Setup;

public enum SetupTokenDeliveryState
{
    Ready,

    /// <summary>A token file is already there. It is never overwritten.</summary>
    Waiting,

    /// <summary>No token can be delivered safely.</summary>
    Unavailable,
}

public sealed record SetupTokenDeliveryCheck(SetupTokenDeliveryState State, string? Detail);

/// <summary>How the setup token reaches the operator (FR-PLT-001, AS-PLT-17). The token goes nowhere else: not to a log, an event or a response.</summary>
public interface ISetupTokenDelivery
{
    /// <summary>Where the operator finds the token. Not secret.</summary>
    string Location { get; }

    SetupTokenDeliveryCheck Check();

    /// <summary>Stores the token for retrieval. Fails rather than overwrite.</summary>
    Task DeliverAsync(string token, CancellationToken cancellationToken);
}

public enum SetupTokenOutcomeKind
{
    SetupCompleted,
    Delivered,
    AlreadyWaiting,
    Unavailable,
}

/// <summary>What a start did about the setup token. It never carries the token.</summary>
public sealed record SetupTokenOutcome(SetupTokenOutcomeKind Kind, string? Detail = null);
