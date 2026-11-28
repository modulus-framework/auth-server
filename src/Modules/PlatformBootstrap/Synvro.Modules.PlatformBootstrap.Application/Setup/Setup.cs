using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.Applications.Contracts;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.PlatformBootstrap.Contracts;
using Synvro.Modules.PlatformBootstrap.Domain;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.Modules.PlatformBootstrap.Application.Setup;

/// <summary>
/// Set per installation. <c>SetupTokenDirectory</c> (<c>Platform:SetupTokenDirectory</c>) is where the setup token is left for the operator. <c>Hostname</c> (<c>Platform:Hostname</c>) is where the Platform Organization lives. <c>AdminSignInRedirectUris</c> (<c>Platform:AdminSignInRedirectUris</c>) are the
/// exact addresses of the admin sign-in client; without a valid one setup is refused.
/// </summary>
public sealed record PlatformOptions(string Hostname = "platform.auth.localhost", string OrganizationName = "Platform", IReadOnlyList<string>? AdminSignInRedirectUris = null, string? SetupTokenDirectory = null);

/// <summary>
/// FR-PLT-001 / FR-PLT-002: complete first-run setup. Unauthenticated by design: the one-time token is the credential. In one transaction it verifies the token under a row lock,
/// creates the Platform Organization through module 001 (normal provisioning saga), creates the owner through the identity port, records the owner as platform owner, grants them
/// <c>organization-owner</c> of that organization (so that a person, not a service client, can administer it) and marks setup completed.
/// A failure anywhere rolls everything back, so a failed attempt does not burn the token and a second attempt after success is 409.
/// </summary>
public sealed record CompleteSetupCommand(string? SetupToken, string? Email, string? DisplayName, string? Password) : ICommand<SetupResult>, IAuditedCommand<SetupResult>
{
    public const int MinPasswordLength = 12;

    string IAuditedCommand.AuditAction => "platform.setup.complete";

    AuditDetails IAuditedCommand<SetupResult>.Audit(SetupResult response, OrganizationId? organization) => AuditDetails.On("organization", response.PlatformOrganizationId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class CompleteSetupHandler(
    IPlatformRepository repository,
    IOrganizationCreator organizations,
    IEnumerable<IPlatformIdentityPort> identity,
    IEnumerable<IPlatformOwnerRolePort> ownerRoles,
    IEnumerable<IAdminSignInClientPort> signInClients,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation,
    PlatformOptions options) : ICommandHandler<CompleteSetupCommand, SetupResult>
{
    public async Task<Result<SetupResult>> HandleAsync(CompleteSetupCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var state = await repository.LockSetupStateAsync(cancellationToken);
        var now = clock.UtcNow;
        var verified = state.Verify(command.SetupToken, now);
        if (verified.IsFailure)
        {
            return Result.Failure<SetupResult>(verified.Error);
        }

        var problems = Validate(command);
        if (problems.Count > 0)
        {
            return Result.Failure<SetupResult>(Error.Validation("setup.invalid", "The request is invalid.", problems));
        }

        var port = identity.FirstOrDefault();
        if (port is null)
        {
            return Result.Failure<SetupResult>(Error.Unavailable("setup.identity_unavailable", "The identity service is not available yet; setup cannot complete."));
        }

        // Checked before anything is created: an owner without the organization role could administer nothing.
        if (ownerRoles.FirstOrDefault() is not { } roles)
        {
            return Result.Failure<SetupResult>(Error.Unavailable("setup.authorization_unavailable", "The authorization service is not available yet; setup cannot complete."));
        }

        // Checked before anything is created: without the sign-in client nobody could use the admin API, and setup runs only once (AS-PLT-18).
        if (signInClients.FirstOrDefault() is not { } clients || !clients.AcceptsRedirectUris(options.AdminSignInRedirectUris ?? []))
        {
            return Result.Failure<SetupResult>(Error.Unavailable("setup.admin_sign_in_unconfigured", "Set Platform:AdminSignInRedirectUris to the exact address (https, or http on loopback) of the admin sign-in application, then try again."));
        }

        var organization = await organizations.CreatePlatformOrganizationAsync(options.OrganizationName, options.Hostname, cancellationToken);
        if (organization.IsFailure)
        {
            return Result.Failure<SetupResult>(organization.Error);
        }

        var owner = await port.CreateOwnerAsync(organization.Value.Id, command.Email!.Trim(), command.DisplayName!.Trim(), command.Password!, [organization.Value.Slug, options.OrganizationName], cancellationToken);
        if (owner.IsFailure)
        {
            return Result.Failure<SetupResult>(owner.Error);
        }

        await repository.AddAdminAsync(PlatformAdmin.FirstOwner(owner.Value), cancellationToken);
        await roles.GrantAsync(organization.Value.Id, owner.Value, cancellationToken);
        state.Complete(now);
        await repository.SaveSetupStateAsync(state, organization.Value.Id, cancellationToken);
        await outbox.EnqueueAsync(
            EventEnvelope.Create(
                PlatformEventTypes.SetupCompleted,
                new Synvro.BuildingBlocks.Organizations.OrganizationId(organization.Value.Id),
                correlation.Id,
                actor.Actor,
                new PlatformSetupCompleted(organization.Value.Id, owner.Value),
                clock),
            cancellationToken);
        return Result.Success(new SetupResult(organization.Value.Id));
    }

    private static List<ErrorDetail> Validate(CompleteSetupCommand c)
    {
        var errors = new List<ErrorDetail>();
        if (string.IsNullOrWhiteSpace(c.Email) || c.Email.Length > 254 || !c.Email.Contains('@', StringComparison.Ordinal) || c.Email.StartsWith('@') || c.Email.EndsWith('@'))
        {
            errors.Add(new("email", "setup.email_invalid"));
        }

        if (string.IsNullOrWhiteSpace(c.DisplayName) || c.DisplayName.Trim().Length > 120)
        {
            errors.Add(new("displayName", "setup.display_name_invalid"));
        }

        if (c.Password is null || c.Password.Length < CompleteSetupCommand.MinPasswordLength || c.Password.Length > 256)
        {
            errors.Add(new("password", "setup.password_too_weak"));
        }

        return errors;
    }
}

/// <summary>
/// Issues the one-time setup token on start (FR-PLT-001). Only the hash is stored; the token itself goes to <see cref="ISetupTokenDelivery"/> and nowhere else. A start that can deliver replaces
/// the token, so an expired one is fixed by retrieving (or removing) the old file and restarting (AS-PLT-03). A start that cannot deliver changes nothing (AS-PLT-20).
/// </summary>
public sealed class SetupTokenIssuer(IPlatformRepository repository, IUnitOfWork unitOfWork, IClock clock)
{
    /// <summary>Issues and delivers a token while setup is open. The hash is committed before the token is delivered; if delivery fails the caller retries, which issues another.</summary>
    public async Task<SetupTokenOutcome> IssueAndDeliverAsync(ISetupTokenDelivery delivery, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        SetupTokenDeliveryCheck? blocked = null;
        var token = await IssueAsync(
            () =>
            {
                var check = delivery.Check();
                blocked = check.State == SetupTokenDeliveryState.Ready ? null : check;
                return blocked is null;
            },
            cancellationToken);
        if (blocked is not null)
        {
            return new SetupTokenOutcome(blocked.State == SetupTokenDeliveryState.Waiting ? SetupTokenOutcomeKind.AlreadyWaiting : SetupTokenOutcomeKind.Unavailable, blocked.Detail);
        }

        if (token is null)
        {
            return new SetupTokenOutcome(SetupTokenOutcomeKind.SetupCompleted);
        }

        await delivery.DeliverAsync(token, cancellationToken);
        return new SetupTokenOutcome(SetupTokenOutcomeKind.Delivered);
    }

    /// <summary>Returns the new token, or null when setup is already completed. The caller must keep it out of logs, events and responses.</summary>
    public Task<string?> IssueIfSetupOpenAsync(CancellationToken cancellationToken) => IssueAsync(static () => true, cancellationToken);

    private async Task<string?> IssueAsync(Func<bool> mayReplace, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var state = await repository.LockSetupStateAsync(cancellationToken);
            if (state.IsCompleted || !mayReplace())
            {
                await unitOfWork.RollbackAsync(cancellationToken);
                return null;
            }

            var token = state.IssueToken(clock.UtcNow);
            if (token.IsFailure)
            {
                await unitOfWork.RollbackAsync(cancellationToken);
                return null;
            }

            await repository.SaveSetupStateAsync(state, null, cancellationToken);
            await unitOfWork.CommitAsync(cancellationToken);
            return token.Value;
        }
        catch
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            throw;
        }
    }
}
