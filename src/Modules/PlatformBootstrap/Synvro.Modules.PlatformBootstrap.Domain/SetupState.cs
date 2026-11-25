using System.Security.Cryptography;
using Synvro.BuildingBlocks.Domain;

namespace Synvro.Modules.PlatformBootstrap.Domain;

/// <summary>
/// First-run setup (FR-PLT-001). A one-time token is issued on start, only its SHA-256 hash is kept, it expires after 15 minutes, and exactly one owner can be created with it:
/// afterwards setup mode is permanently disabled.
/// </summary>
public sealed class SetupState
{
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(15);

    private SetupState(DateTimeOffset? completedAt, byte[]? tokenHash, DateTimeOffset? tokenExpiresAt)
    {
        CompletedAt = completedAt;
        TokenHash = tokenHash;
        TokenExpiresAt = tokenExpiresAt;
    }

    public DateTimeOffset? CompletedAt { get; private set; }

    public byte[]? TokenHash { get; private set; }

    public DateTimeOffset? TokenExpiresAt { get; private set; }

    public bool IsCompleted => CompletedAt is not null;

    public static SetupState Fresh() => new(null, null, null);

    public static SetupState Rehydrate(DateTimeOffset? completedAt, byte[]? tokenHash, DateTimeOffset? tokenExpiresAt) => new(completedAt, tokenHash, tokenExpiresAt);

    public static byte[] Hash(string token) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));

    /// <summary>Issues a new token (256 bits of randomness) and replaces any earlier one. The plaintext is returned once and never stored.</summary>
    public Result<string> IssueToken(DateTimeOffset now)
    {
        if (IsCompleted)
        {
            return Result.Failure<string>(Completed());
        }

        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        TokenHash = Hash(token);
        TokenExpiresAt = now + TokenLifetime;
        return Result.Success(token);
    }

    /// <summary>Checks a presented token. Completed: 409. Wrong, missing or expired: 401, with the same response shape for wrong and missing.</summary>
    public Result Verify(string? token, DateTimeOffset now)
    {
        if (IsCompleted)
        {
            return Result.Failure(Completed());
        }

        if (string.IsNullOrEmpty(token) || TokenHash is null || !CryptographicOperations.FixedTimeEquals(Hash(token), TokenHash))
        {
            return Result.Failure(Error.Unauthorized("setup.token_invalid", "The setup token is not valid."));
        }

        return TokenExpiresAt is { } expires && now > expires
            ? Result.Failure(Error.Unauthorized("setup.token_expired", "The setup token has expired; restart the service to get a new one."))
            : Result.Success();
    }

    public Result Complete(DateTimeOffset now)
    {
        if (IsCompleted)
        {
            return Result.Failure(Completed());
        }

        CompletedAt = now;
        TokenHash = null;
        TokenExpiresAt = null;
        return Result.Success();
    }

    private static Error Completed() => Error.Conflict("setup.completed", "Setup is already completed and cannot be run again.");

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
