namespace Synvro.BuildingBlocks.Application;

/// <summary>The correlation id of the current request or job, for logs, traces, audit and outbound webhook headers (FR-FND-004).</summary>
public interface ICorrelationContext
{
    string Id { get; }
}
