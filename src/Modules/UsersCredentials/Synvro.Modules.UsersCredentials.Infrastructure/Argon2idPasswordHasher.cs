using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NSec.Cryptography;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>
/// The cost of Argon2id (ADR-004: about 100 ms on the operator's hardware, never below m=19 MiB, t=2, p=1). The default, 64 MiB and 3 passes, took 48 ms on a desktop processor of 2024
/// (dependency inventory); slower server cores take longer. Parallelism is always 1.
/// </summary>
public sealed class Argon2Options
{
    public const string Section = "Passwords:Argon2";

    public const int MinMemoryKiB = 19456;
    public const int MaxMemoryKiB = 262144;
    public const int MinIterations = 2;
    public const int MaxIterations = 10;
    public const int MaxConcurrentLimit = 256;

    [Range(MinMemoryKiB, MaxMemoryKiB)]
    public int MemoryKiB { get; set; } = 65536;

    [Range(MinIterations, MaxIterations)]
    public int Iterations { get; set; } = 3;

    /// <summary>How many password hashes this instance computes at once. Together with <see cref="MemoryKiB"/> it bounds the memory logins can take.</summary>
    [Range(1, MaxConcurrentLimit)]
    public int MaxConcurrent { get; set; } = Math.Clamp(Environment.ProcessorCount, 1, MaxConcurrentLimit);
}

/// <summary>
/// <see cref="IPasswordHasher"/> of ADR-004: Argon2id computed by libsodium, in the self-describing form <c>$argon2id$v=19$m=…,t=…,p=1$salt$hash</c>. It also verifies the PBKDF2 hashes
/// stored before, which the next successful login replaces. A stored hash says what verifying it costs, so costs out of bounds are refused before any work. Only
/// <see cref="Argon2Options.MaxConcurrent"/> hashes run at once; further callers wait.
/// </summary>
public sealed class Argon2idPasswordHasher : IPasswordHasher, IDisposable
{
    private const int SaltBytes = 16; // the only length libsodium takes
    private const int HashBytes = 32;
    private const int MaxHashBytes = 64;
    private const int MinStoredMemoryKiB = 8; // Argon2's own minimum with one lane
    private const string Prefix = "$argon2id$v=19$";

    private readonly Argon2Options _options;
    private readonly SemaphoreSlim _gate;
    private readonly bool _ownsGate;
    private readonly Pbkdf2PasswordHasher _earlier = new(new Pbkdf2Options());

    /// <param name="gate">The places for hashes running at once; by default <see cref="Argon2Options.MaxConcurrent"/> of them.</param>
    public Argon2idPasswordHasher(Argon2Options options, SemaphoreSlim? gate = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Require(options.MemoryKiB, Argon2Options.MinMemoryKiB, Argon2Options.MaxMemoryKiB, nameof(options.MemoryKiB));
        Require(options.Iterations, Argon2Options.MinIterations, Argon2Options.MaxIterations, nameof(options.Iterations));
        Require(options.MaxConcurrent, 1, Argon2Options.MaxConcurrentLimit, nameof(options.MaxConcurrent));
        _options = options;
        _ownsGate = gate is null;
        _gate = gate ?? new SemaphoreSlim(options.MaxConcurrent);
        UnmatchableHash = Format(options.MemoryKiB, options.Iterations, RandomNumberGenerator.GetBytes(SaltBytes), RandomNumberGenerator.GetBytes(HashBytes));
    }

    public string Algorithm => "argon2id";

    public string UnmatchableHash { get; }

    public Task<string> HashAsync(string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(password);
        return InTurnAsync(
            () =>
            {
                var salt = RandomNumberGenerator.GetBytes(SaltBytes);
                return Format(_options.MemoryKiB, _options.Iterations, salt, Derive(password, salt, _options.MemoryKiB, _options.Iterations, HashBytes));
            },
            cancellationToken);
    }

    public Task<bool> VerifyAsync(string hash, string password, CancellationToken cancellationToken)
    {
        if (hash is null || password is null)
        {
            return Task.FromResult(false);
        }

        if (!hash.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return InTurnAsync(() => _earlier.Verify(hash, password), cancellationToken);
        }

        return TryParse(hash, out var memory, out var iterations, out var salt, out var expected)
            ? InTurnAsync(() => CryptographicOperations.FixedTimeEquals(Derive(password, salt, memory, iterations, expected.Length), expected), cancellationToken)
            : Task.FromResult(false);
    }

    public bool NeedsRehash(string hash) =>
        !TryParse(hash, out var memory, out var iterations, out _, out var expected) || memory < _options.MemoryKiB || iterations < _options.Iterations || expected.Length < HashBytes;

    public void Dispose()
    {
        if (_ownsGate)
        {
            _gate.Dispose();
        }
    }

    private async Task<T> InTurnAsync<T>(Func<T> work, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return work();
        }
        finally
        {
            _gate.Release();
        }
    }

    private static byte[] Derive(string password, byte[] salt, int memoryKiB, int iterations, int length)
    {
        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            var algorithm = PasswordBasedKeyDerivationAlgorithm.Argon2id(new Argon2Parameters { DegreeOfParallelism = 1, MemorySize = memoryKiB, NumberOfPasses = iterations });
            return algorithm.DeriveBytes((ReadOnlySpan<byte>)bytes, salt, length);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string Format(int memoryKiB, int iterations, byte[] salt, byte[] hash) =>
        string.Create(CultureInfo.InvariantCulture, $"{Prefix}m={memoryKiB},t={iterations},p=1${Encode(salt)}${Encode(hash)}");

    private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=');

    private static byte[]? Decode(string value)
    {
        if (value.Length is 0 or > 128 || value.Contains('=', StringComparison.Ordinal))
        {
            return null;
        }

        var padded = value.PadRight(value.Length + ((4 - (value.Length % 4)) % 4), '=');
        var buffer = new byte[padded.Length];
        return Convert.TryFromBase64String(padded, buffer, out var written) ? buffer[..written] : null;
    }

    private static bool TryParse(string? hash, out int memoryKiB, out int iterations, out byte[] salt, out byte[] expected)
    {
        memoryKiB = 0;
        iterations = 0;
        salt = [];
        expected = [];
        if (hash is null || !hash.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var parts = hash[Prefix.Length..].Split('$');
        if (parts.Length != 3 || parts[0].Split(',') is not [var m, var t, "p=1"]
            || !Number(m, "m=", MinStoredMemoryKiB, Argon2Options.MaxMemoryKiB, out memoryKiB)
            || !Number(t, "t=", 1, Argon2Options.MaxIterations, out iterations)
            || Decode(parts[1]) is not { Length: SaltBytes } decodedSalt
            || Decode(parts[2]) is not { Length: >= 16 and <= MaxHashBytes } decodedHash)
        {
            return false;
        }

        salt = decodedSalt;
        expected = decodedHash;
        return true;
    }

    private static bool Number(string part, string name, int min, int max, out int value)
    {
        value = 0;
        return part.StartsWith(name, StringComparison.Ordinal) && int.TryParse(part.AsSpan(name.Length), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
    }

    private static void Require(int value, int min, int max, string name)
    {
        if (value < min || value > max)
        {
            throw new ArgumentOutOfRangeException(name, value, $"{Argon2Options.Section}:{name} must be between {min} and {max}.");
        }
    }
}
