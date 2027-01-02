namespace Synvro.Modules.UsersCredentials.Contracts;

/// <summary>
/// Self-registration (FR-USR-002) as the public pages use it. <see cref="RequestAsync"/> answers nothing, whatever the address is: the caller shows the same page and runs it after the answer.
/// <see cref="CompleteAsync"/> fails with one error for every problem with the link, and with a password policy error that is safe to show.
/// </summary>
public interface IRegistrationPort
{
    Task<bool> IsOpenAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <summary><paramref name="correlationId"/> is that of the visitor's request: this runs after the answer, outside the request, and its audit record must still carry it (FR-FND-004).</summary>
    Task RequestAsync(Guid organizationId, Uri organizationBaseUri, string? email, string? displayName, string correlationId, CancellationToken cancellationToken);

    /// <summary>On success the value says whether the account now waits for an administrator's approval.</summary>
    Task<Synvro.BuildingBlocks.Domain.Result<bool>> CompleteAsync(Guid organizationId, string? token, string? password, CancellationToken cancellationToken);
}
