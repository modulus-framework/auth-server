namespace Synvro.BuildingBlocks.Domain;

/// <summary>
/// Token lifetimes in minutes, as an organization or an application chose them (FR-OID-005, spec 007 section 9). Null: not chosen. A choice can only shorten what the platform issues,
/// never lengthen it (owner decision 2027-01-02).
/// </summary>
public sealed record TokenLifetimes(int? AccessTokenMinutes = null, int? IdTokenMinutes = null, int? RefreshTokenMinutes = null)
{
    public const int MinShortMinutes = 1;

    /// <summary>The platform's access token lifetime, which is also the most an ID token may be set to.</summary>
    public const int MaxShortMinutes = 10;

    public const int MinRefreshMinutes = 60;

    /// <summary>30 days, the platform's refresh token lifetime.</summary>
    public const int MaxRefreshMinutes = 43200;

    public static readonly TokenLifetimes None = new();

    public bool IsEmpty => this == None;

    public bool IsWithinPlatformBounds =>
        (AccessTokenMinutes is null or >= MinShortMinutes and <= MaxShortMinutes)
        && (IdTokenMinutes is null or >= MinShortMinutes and <= MaxShortMinutes)
        && (RefreshTokenMinutes is null or >= MinRefreshMinutes and <= MaxRefreshMinutes);

    /// <summary>True when every value chosen here is at most the one <paramref name="ceiling"/> chose, where it chose one.</summary>
    public bool IsWithin(TokenLifetimes ceiling)
    {
        ArgumentNullException.ThrowIfNull(ceiling);
        return Fits(AccessTokenMinutes, ceiling.AccessTokenMinutes) && Fits(IdTokenMinutes, ceiling.IdTokenMinutes) && Fits(RefreshTokenMinutes, ceiling.RefreshTokenMinutes);

        static bool Fits(int? value, int? most) => value is null || most is null || value <= most;
    }

    /// <summary>The shorter of the two for each kind; one alone when the other chose nothing.</summary>
    public TokenLifetimes Shortest(TokenLifetimes other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new(Less(AccessTokenMinutes, other.AccessTokenMinutes), Less(IdTokenMinutes, other.IdTokenMinutes), Less(RefreshTokenMinutes, other.RefreshTokenMinutes));

        static int? Less(int? a, int? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);
    }
}
