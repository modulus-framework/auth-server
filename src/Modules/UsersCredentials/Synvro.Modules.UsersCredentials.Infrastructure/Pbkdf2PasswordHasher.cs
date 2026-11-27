using System.Globalization;
using System.Security.Cryptography;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>Cost of PBKDF2-HMAC-SHA256. The default is the OWASP minimum (600 000); tests lower it.</summary>
public sealed record Pbkdf2Options(int Iterations = 600_000);

/// <summary>
/// Interim <see cref="IPasswordHasher"/> (ADR-004): PBKDF2-HMAC-SHA256 from the .NET BCL, so no dependency is needed before an Argon2id library is verified
/// (<c>docs/compliance/dependency-inventory.md</c>). The self-describing format <c>$pbkdf2-sha256$i=N$salt$hash</c> and <c>NeedsRehash</c> let the Argon2id hasher replace it without a migration.
/// </summary>
public sealed class Pbkdf2PasswordHasher(Pbkdf2Options options) : IPasswordHasher
{
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const string Prefix = "$pbkdf2-sha256$i=";

    public string Algorithm => "pbkdf2-sha256";

    public string UnmatchableHash { get; } = Format(options.Iterations, RandomNumberGenerator.GetBytes(SaltBytes), RandomNumberGenerator.GetBytes(HashBytes));

    private static string Format(int iterations, byte[] salt, byte[] hash) => $"{Prefix}{iterations.ToString(CultureInfo.InvariantCulture)}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";

    public Task<string> HashAsync(string password, CancellationToken cancellationToken) => Task.FromResult(Hash(password));

    public Task<bool> VerifyAsync(string hash, string password, CancellationToken cancellationToken) => Task.FromResult(Verify(hash, password));

    public string Hash(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, options.Iterations, HashAlgorithmName.SHA256, HashBytes);
        return Format(options.Iterations, salt, hash);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "The synchronous form of VerifyAsync, on the same instance.")]
    public bool Verify(string hash, string password)
    {
        if (!TryParse(hash, out var iterations, out var salt, out var expected) || password is null)
        {
            return false;
        }

        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public bool NeedsRehash(string hash) => !TryParse(hash, out var iterations, out _, out _) || iterations < options.Iterations;

    private static bool TryParse(string? hash, out int iterations, out byte[] salt, out byte[] expected)
    {
        iterations = 0;
        salt = [];
        expected = [];
        if (hash is null || !hash.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var parts = hash[Prefix.Length..].Split('$');
        if (parts.Length != 3 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out iterations) || iterations is < 1 or > 10_000_000)
        {
            return false;
        }

        try
        {
            salt = Convert.FromBase64String(parts[1]);
            expected = Convert.FromBase64String(parts[2]);
        }
        catch (FormatException)
        {
            return false;
        }

        return salt.Length > 0 && expected.Length > 0;
    }
}
