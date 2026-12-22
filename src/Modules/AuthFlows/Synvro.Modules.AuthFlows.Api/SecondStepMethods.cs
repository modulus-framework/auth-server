using Microsoft.Extensions.DependencyInjection;
using Synvro.Modules.MfaTotp.Contracts;

namespace Synvro.Modules.AuthFlows.Api;

/// <summary>
/// The person's second-step methods, found through the registry (FR-MFA-008): module 009 never names a method. Used by the sign-in and by the pages that ask for more than the password
/// (password change, account deletion).
/// </summary>
internal static class SecondStepMethods
{
    /// <summary>
    /// The methods the person may answer with: those of the Secondary role first, then the Recovery role (the way back in), each strongest first. Empty when the installation has no registry or the
    /// person has no second-step method (recovery codes alone do not make a person challenged: they only exist next to a method).
    /// </summary>
    public static async Task<IReadOnlyList<IAuthenticator>> EnrolledAsync(IServiceProvider services, Guid organizationId, Guid userId, CancellationToken cancellationToken)
    {
        if (services.GetService<IAuthenticatorRegistry>() is not { } registry)
        {
            return [];
        }

        var secondary = await registry.EnrolledAsync(organizationId, userId, AuthenticatorRole.Secondary, cancellationToken);
        return secondary.Count == 0 ? [] : [.. secondary, .. await registry.EnrolledAsync(organizationId, userId, AuthenticatorRole.Recovery, cancellationToken)];
    }

    /// <summary>The response goes to the first enrolled method that recognizes its form. A response nobody recognizes is refused and counts against no method.</summary>
    public static async Task<(MfaOutcome Outcome, IAuthenticator? Method)> VerifyAsync(IReadOnlyList<IAuthenticator> methods, Guid organizationId, Guid userId, string? response, CancellationToken cancellationToken)
    {
        if (methods.FirstOrDefault(m => m.Recognizes(response)) is not { } method)
        {
            return (MfaOutcome.Invalid, null);
        }

        return (await method.VerifyAsync(organizationId, userId, response, cancellationToken), method);
    }
}
