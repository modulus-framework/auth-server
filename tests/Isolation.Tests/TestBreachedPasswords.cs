using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.Isolation.Tests;

/// <summary>A breached-password list for the paths that set a password (AS-USR-30, AS-USR-31): holds what a test puts in it, or cannot be searched.</summary>
internal sealed class TestBreachedPasswords : IBreachedPasswords
{
    public HashSet<string> Listed { get; } = new(StringComparer.Ordinal);

    public bool Unavailable { get; set; }

    public Task<bool> ContainsAsync(string password, CancellationToken cancellationToken) =>
        Unavailable ? throw new BreachedListUnavailableException("the list cannot be read") : Task.FromResult(Listed.Contains(password));
}
