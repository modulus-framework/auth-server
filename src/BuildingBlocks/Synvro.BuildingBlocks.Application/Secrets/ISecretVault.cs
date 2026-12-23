namespace Synvro.BuildingBlocks.Application.Secrets;

/// <summary>
/// Where a secret that a program (not a person) must read back is kept, in OpenBao KV (ADR-007). Writing the same path again replaces the value, so a retry is safe.
/// Values are never logged, returned by an API or put in an event.
/// </summary>
public interface ISecretVault
{
    Task PutAsync(string path, IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken);

    /// <summary>Removes every version of the secret; one that is not there is not an error. A vault that cannot delete refuses (fail closed).</summary>
    Task DeleteAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException("This secret store cannot delete.");
}
