namespace Synvro.BuildingBlocks.Domain;

/// <summary>Source of the current time. All code reads time through this so tests never sleep (test strategy).</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

/// <summary>The real clock.</summary>
public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
