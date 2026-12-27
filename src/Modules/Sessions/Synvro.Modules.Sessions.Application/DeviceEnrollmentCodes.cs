using System.Security.Cryptography;
using System.Text;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Sessions.Contracts;
using Synvro.Modules.UsersCredentials.Contracts;

namespace Synvro.Modules.Sessions.Application;

/// <summary>
/// FR-SES-009: an enrollment code is ten characters from a 32-letter alphabet without look-alikes (I, L, O, 0, 1), shown as two groups of five. Only its SHA-256 is stored, and
/// it is good once, for the person it was issued to, for 24 hours.
/// </summary>
public static class EnrollmentCodes
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static string Generate()
    {
        // 256 is a multiple of 32, so every letter is as likely as every other.
        var bytes = RandomNumberGenerator.GetBytes(10);
        var chars = bytes.Select(b => Alphabet[b % Alphabet.Length]).ToArray();
        return $"{new string(chars, 0, 5)}-{new string(chars, 5, 5)}";
    }

    /// <summary>What a typed code is compared as: letters and digits, upper case. Dashes and spaces do not count.</summary>
    public static string Normalize(string value) => new(value.Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    public static byte[] Hash(string code) => SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(code)));
}

/// <summary>An administrator issues an enrollment code for a person (permission <c>device.approve</c>, step-up): the way back when their devices are lost (FR-SES-010).</summary>
public sealed record IssueEnrollmentCodeCommand(Guid UserId, string? IdempotencyKey = null) : ICommand<EnrollmentCodeDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<EnrollmentCodeDto>, IIdempotentCommand, IReplaysWithoutSecrets<EnrollmentCodeDto>
{
    // Shown once: a repeat issues nothing and has no code to give (FR-AUD-006). The contract requires the field, so it is empty.
    EnrollmentCodeDto IReplaysWithoutSecrets<EnrollmentCodeDto>.ForReplay(EnrollmentCodeDto response) => response with { Code = string.Empty };

    string IPermissionGuarded.Permission => "device.approve";

    string IAuditedCommand.AuditAction => "device.enrollment_code_issue";

    AuditDetails IAuditedCommand<EnrollmentCodeDto>.Audit(EnrollmentCodeDto response, OrganizationId? organization) => AuditDetails.On("user", UserId);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("user", UserId);
}

public sealed class IssueEnrollmentCodeHandler(IDeviceStore store, IOrganizationContextAccessor context, ICurrentActor actor, IUserDirectory users, IClock clock)
    : ICommandHandler<IssueEnrollmentCodeCommand, EnrollmentCodeDto>
{
    public async Task<Result<EnrollmentCodeDto>> HandleAsync(IssueEnrollmentCodeCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!await users.ExistsAsync(organization, command.UserId, cancellationToken))
        {
            return Result.Failure<EnrollmentCodeDto>(SessionErrors.NoSuchUser);
        }

        var now = clock.UtcNow;
        var code = EnrollmentCodes.Generate();
        var expiresAt = now + EnrollmentCodes.Lifetime;
        await store.AddEnrollmentCodeAsync(organization, Guid.CreateVersion7(), command.UserId, EnrollmentCodes.Hash(code), actor.Actor.Id ?? Guid.Empty, now, expiresAt, cancellationToken);
        return Result.Success(new EnrollmentCodeDto(code, expiresAt));
    }
}
