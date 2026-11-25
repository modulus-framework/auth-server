using System.Text.Json.Serialization;

namespace Synvro.BuildingBlocks.Infrastructure.Health;

public enum HealthState
{
    Up,
    Degraded,
    Down,
}

/// <summary>Health of one dependency. <c>Detail</c> is a short fixed phrase and never contains exception text or connection details.</summary>
public sealed record ComponentHealth(string Name, [property: JsonPropertyName("status")] HealthState State, DateTimeOffset? LastSuccessAt, string? Detail);

public sealed record HealthReport(HealthState Status, IReadOnlyList<ComponentHealth> Components, string Version, DateTimeOffset CheckedAt);

/// <summary>A dependency that contributes to readiness (PostgreSQL, Valkey, OpenBao, migrations).</summary>
public interface IHealthComponent
{
    string Name { get; }

    Task<ComponentHealth> CheckAsync(CancellationToken cancellationToken);
}

/// <summary>Reports migrations that still have to be applied; readiness fails while any are pending.</summary>
public interface IPendingMigrationsProbe
{
    Task<IReadOnlyList<string>> GetPendingAsync(CancellationToken cancellationToken);
}

public sealed class HealthOptions
{
    /// <summary>Per-component time limit; a component that exceeds it is reported <c>down</c> with detail <c>timeout</c>.</summary>
    public TimeSpan ComponentTimeout { get; set; } = TimeSpan.FromSeconds(2);
}
