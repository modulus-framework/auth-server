using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.UsersCredentials.Domain;

namespace Synvro.Modules.UsersCredentials.Application;

/// <summary>The passwords known from data breaches, as the operator supplies them (FR-USR-003; owner decisions 2026-11-28).</summary>
public interface IBreachedPasswords
{
    /// <summary>Whether the password, exactly as typed, is on the list. Throws <see cref="BreachedListUnavailableException"/> when that cannot be told: never "no" for want of an answer.</summary>
    Task<bool> ContainsAsync(string password, CancellationToken cancellationToken);
}

/// <summary>The list could not be searched. The message is one of a few fixed reasons: never a password, a hash or a line of the list.</summary>
public sealed class BreachedListUnavailableException : Exception
{
    public BreachedListUnavailableException()
    {
    }

    public BreachedListUnavailableException(string message)
        : base(message)
    {
    }

    public BreachedListUnavailableException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>Tells the operator that a check could not be made.</summary>
public interface IBreachedCheckFailures
{
    void CheckFailed(BreachedListUnavailableException failure);
}

/// <summary>
/// The rules for a password that is being chosen: <see cref="PasswordPolicy"/>, then the breached list. Every path that sets a password asks here and nowhere else (an architecture test
/// holds it to that). A password that cannot be checked is refused (AS-USR-31). Signing in does not come here: passwords already set are not checked again.
/// </summary>
public sealed class NewPasswordPolicy(IBreachedPasswords breached, IBreachedCheckFailures? failures = null)
{
    private static readonly Error Breached = Error.Validation("user.password_breached", "This password appears in a list of passwords exposed in data breaches. Choose a different one.");

    private static readonly Error Unchecked = Error.Unavailable(
        "user.password_check_unavailable", "Your password could not be checked against the list of breached passwords, so it was not accepted. Try again later, or contact your administrator.");

    /// <param name="identifier">The normalised email address, or the username of a user without one.</param>
    public async Task<Result> CheckAsync(string? password, string identifier, OrganizationPasswordRules rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var basic = PasswordPolicy.Check(password, identifier, rules.MinimumLength, rules.Names);
        if (basic.IsFailure)
        {
            return basic;
        }

        try
        {
            return await breached.ContainsAsync(password!, cancellationToken) ? Result.Failure(Breached) : Result.Success();
        }
        catch (BreachedListUnavailableException failure)
        {
            failures?.CheckFailed(failure);
            return Result.Failure(Unchecked);
        }
    }
}
