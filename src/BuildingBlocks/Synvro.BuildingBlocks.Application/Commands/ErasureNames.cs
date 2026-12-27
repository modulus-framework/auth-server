namespace Synvro.BuildingBlocks.Application.Commands;

/// <summary>The names under which the steps of an erasure are recorded (FR-RLM-010), in their order: the modules' data, then the OpenBao secrets, then the keys, then the key records.</summary>
public static class ErasureStepNames
{
    /// <summary>The data steps that must be complete before anything in OpenBao is destroyed.</summary>
    public static IReadOnlyList<string> Data { get; } =
        ["users", "mfa", "sessions", "consent", "console-sessions", "applications", "units", "federation", "webhooks", "protocol", "authorization", "notifications", "audit-exports", "events"];

    public const string Secrets = "openbao-secrets";

    public const string Keys = "openbao-keys";

    /// <summary>Removes the database records of the keys, after the keys are destroyed.</summary>
    public const string KeyRecords = "key-records";
}

/// <summary>What still stands between a started erasure and its completion (FR-RLM-010): steps without a record, rows left, and tables that cannot be checked. Names only, never data.</summary>
public interface IErasureVerifier
{
    Task<IReadOnlyList<string>> OutstandingAsync(Guid organizationId, CancellationToken cancellationToken);
}

/// <summary>Where no eraser connection is configured, no erasure can be completed (fail closed).</summary>
public sealed class NoErasureVerifier : IErasureVerifier
{
    public Task<IReadOnlyList<string>> OutstandingAsync(Guid organizationId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(["no eraser connection is configured"]);
}
