using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Notifications.Contracts;

namespace Synvro.Modules.Notifications.Application;

/// <summary>SMTP settings as the admin API shows them (FR-NTF-001). The password is only ever a secret reference, never a value.</summary>
public sealed record EmailSettingsDto(string Host, int Port, string Security, string? Username, string? PasswordRef, string FromAddress, string? FromName, bool Enabled, int RowVersion = 0);

/// <summary>A delivery as the admin API shows it (FR-NTF-004): metadata only, the recipient only as a short fingerprint of the salted hash.</summary>
public sealed record DeliveryDto(Guid Id, string Template, string Locale, string RecipientFingerprint, string Status, int Attempts, DateTimeOffset? NextAttemptAt, string? Error, DateTimeOffset CreatedAt, DateTimeOffset? SentAt);

public sealed record DeliveryPage(IReadOnlyList<DeliveryDto> Items, string? NextCursor);

public sealed record TemplateDto(string Key, string Locale, string Subject, string BodyHtml, string? BodyText, int Version, bool IsSystem, DateTimeOffset? UpdatedAt = null);

public enum UpsertOutcome
{
    Saved,
    Stale,
    IfMatchRequired,
}

/// <summary>Admin-side persistence, scoped to the request's unit of work so the audit event shares the transaction (Constitution V).</summary>
public interface INotificationAdminStore
{
    Task<EmailSettingsDto?> GetEmailSettingsAsync(CancellationToken cancellationToken);

    Task<(UpsertOutcome Outcome, EmailSettingsDto? Settings)> UpsertEmailSettingsAsync(EmailSettingsDto settings, int? ifMatch, CancellationToken cancellationToken);

    Task<DeliveryPage> ListDeliveriesAsync(string? status, int limit, string? cursor, CancellationToken cancellationToken);

    /// <summary>Saves version <paramref name="expectedVersion"/> + 1 (0 = nothing saved yet). Null when that is no longer the current version.</summary>
    Task<int?> SaveTemplateVersionAsync(string key, string locale, int expectedVersion, TemplateContent content, Guid? actorId, DateTimeOffset now, CancellationToken cancellationToken);

    Task<TemplateDto?> FindTemplateAsync(string key, string locale, CancellationToken cancellationToken);
}

/// <summary>Validation of a template draft in the sandbox (Fluid lives in Infrastructure).</summary>
public interface ITemplateValidator
{
    IReadOnlyList<string> Validate(string key, TemplateContent content);

    (TemplatePreview? Preview, IReadOnlyList<string> Errors) Preview(string key, TemplateContent content);
}

public static class SmtpSettingsRules
{
    public static string SecretPrefix(Guid organizationId) => $"bao://secret/synvro/organizations/{organizationId:D}/smtp#";

    public static IReadOnlyList<ErrorDetail> Validate(EmailSettingsDto s, Guid organizationId)
    {
        var errors = new List<ErrorDetail>();
        if (string.IsNullOrWhiteSpace(s.Host) || s.Host.Length > 253 || s.Host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            errors.Add(new ErrorDetail("host", "invalid", "A host name is required."));
        }

        if (s.Port is < 1 or > 65535)
        {
            errors.Add(new ErrorDetail("port", "invalid", "The port must be between 1 and 65535."));
        }

        var security = s.Security?.ToLowerInvariant();
        if (security is not ("none" or "starttls" or "tls"))
        {
            errors.Add(new ErrorDetail("security", "invalid", "Security must be none, starttls or tls."));
        }

        if (string.IsNullOrWhiteSpace(s.FromAddress) || s.FromAddress.Length > 254 || !s.FromAddress.Contains('@', StringComparison.Ordinal) || s.FromAddress.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            errors.Add(new ErrorDetail("fromAddress", "invalid", "A valid sender address is required."));
        }

        if (s.FromName is { } n && (n.Length > 200 || n.Any(char.IsControl)))
        {
            errors.Add(new ErrorDetail("fromName", "invalid", "The sender name must be plain text of at most 200 characters."));
        }

        if (s.PasswordRef is { Length: > 0 } reference && !reference.StartsWith(SecretPrefix(organizationId), StringComparison.Ordinal))
        {
            errors.Add(new ErrorDetail("passwordRef", "invalid", "The secret reference must point inside this organization's own SMTP secret path."));
        }

        if ((s.Username is { Length: > 0 } || s.PasswordRef is { Length: > 0 }) && security == "none")
        {
            errors.Add(new ErrorDetail("security", "invalid", "Credentials are never sent without TLS; choose starttls or tls."));
        }

        return errors;
    }
}

public sealed record PutEmailSettingsCommand(EmailSettingsDto Settings, int? IfMatch)
    : ICommand<EmailSettingsDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<EmailSettingsDto>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => "notification.settings.update";

    string IAuditedCommand.AuditAction => "notification.settings.update";

    AuditDetails IAuditedCommand<EmailSettingsDto>.Audit(EmailSettingsDto response, OrganizationId? organization) => AuditDetails.OnOrganization(organization);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.OnOrganization(organization);
}

public sealed class PutEmailSettingsHandler(INotificationAdminStore store, IOrganizationContextAccessor context) : ICommandHandler<PutEmailSettingsCommand, EmailSettingsDto>
{
    public async Task<Result<EmailSettingsDto>> HandleAsync(PutEmailSettingsCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var org = context.Current!.OrganizationId.Value;
        var details = SmtpSettingsRules.Validate(command.Settings, org);
        if (details.Count > 0)
        {
            return Result.Failure<EmailSettingsDto>(Error.Validation("notification.settings_invalid", "The SMTP settings are not valid.", details));
        }

        var normalized = command.Settings with { Security = command.Settings.Security.ToLowerInvariant(), Username = Blank(command.Settings.Username), PasswordRef = Blank(command.Settings.PasswordRef), FromName = Blank(command.Settings.FromName) };
        var (outcome, saved) = await store.UpsertEmailSettingsAsync(normalized, command.IfMatch, cancellationToken);
        return outcome switch
        {
            UpsertOutcome.IfMatchRequired => Result.Failure<EmailSettingsDto>(Error.Validation("notification.if_match_required", "An If-Match header with the ETag you read is required.")),
            UpsertOutcome.Stale => Result.Failure<EmailSettingsDto>(Error.PreconditionFailed("notification.stale_version", "The settings were changed by someone else; reload and retry.")),
            _ => Result.Success(saved!),
        };
    }

    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
}

public sealed record PutTemplateCommand(string Key, string Locale, TemplateContent Content, int? IfMatch = null)
    : ICommand<TemplateDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<TemplateDto>, IRequiresStepUp
{
    string IPermissionGuarded.Permission => "notification.template.update";

    string IAuditedCommand.AuditAction => "notification.template.update";

    AuditDetails IAuditedCommand<TemplateDto>.Audit(TemplateDto response, OrganizationId? organization) => AuditDetails.On("notification_template", $"{response.Key}/{response.Locale}");

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class PutTemplateHandler(INotificationAdminStore store, ITemplateValidator validator, ICurrentActor actor, IClock clock) : ICommandHandler<PutTemplateCommand, TemplateDto>
{
    public async Task<Result<TemplateDto>> HandleAsync(PutTemplateCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var locale = TemplateRules.NormalizeLocale(command.Locale);
        if (locale is null || !TemplateRules.IsKnownKey(command.Key))
        {
            return Result.Failure<TemplateDto>(Error.NotFound("notification.template_unknown", "No such template key or locale."));
        }

        var errors = validator.Validate(command.Key, command.Content);
        if (errors.Count > 0)
        {
            return Result.Failure<TemplateDto>(Error.Validation("notification.template_invalid", "The template is not allowed.", [.. errors.Select(e => new ErrorDetail("template", "invalid", e))]));
        }

        if (command.IfMatch is not { } expected)
        {
            return Result.Failure<TemplateDto>(Error.Validation("notification.if_match_required", "An If-Match header with the ETag you read is required."));
        }

        var now = clock.UtcNow;
        if (await store.SaveTemplateVersionAsync(command.Key, locale, expected, command.Content, actor.Actor.Id, now, cancellationToken) is not { } version)
        {
            return Result.Failure<TemplateDto>(Error.PreconditionFailed("notification.stale_version", "The template was changed by someone else; reload and retry."));
        }

        return Result.Success(new TemplateDto(command.Key, locale, command.Content.Subject, command.Content.BodyHtml, command.Content.BodyText, version, IsSystem: false, UpdatedAt: now));
    }
}

/// <summary>Read side of module 003. Each read checks its permission and runs in a rolled-back unit of work.</summary>
public sealed class NotificationAdminQueries(INotificationAdminStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork, ITemplateValidator validator)
{
    public const int MaxPageSize = 100;

    private static Error Denied => Error.Forbidden("authz.denied", "You are not allowed to perform this action.");

    public async Task<Result<EmailSettingsDto>> GetEmailSettingsAsync(CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("notification.settings.read", cancellationToken))
        {
            return Result.Failure<EmailSettingsDto>(Denied);
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await store.GetEmailSettingsAsync(cancellationToken) is { } s ? Result.Success(s) : Result.Failure<EmailSettingsDto>(Error.NotFound("notification.settings_not_found", "This organization has no SMTP settings."));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<DeliveryPage>> ListDeliveriesAsync(string? status, int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("notification.delivery.read", cancellationToken))
        {
            return Result.Failure<DeliveryPage>(Denied);
        }

        if (status is not null && status is not ("Queued" or "Sent" or "Failed" or "DeadLettered"))
        {
            return Result.Failure<DeliveryPage>(Error.Validation("notification.status_invalid", "Status must be Queued, Sent, Failed or DeadLettered."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return Result.Success(await store.ListDeliveriesAsync(status, Math.Clamp(limit ?? 25, 1, MaxPageSize), cursor, cancellationToken));
        }
        catch (FormatException)
        {
            return Result.Failure<DeliveryPage>(Error.Validation("notification.cursor_invalid", "The cursor is not valid."));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<TemplateDto>> GetTemplateAsync(string key, string locale, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("notification.template.read", cancellationToken))
        {
            return Result.Failure<TemplateDto>(Denied);
        }

        var normalized = TemplateRules.NormalizeLocale(locale);
        if (normalized is null || !TemplateRules.IsKnownKey(key))
        {
            return Result.Failure<TemplateDto>(Error.NotFound("notification.template_unknown", "No such template key or locale."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await store.FindTemplateAsync(key, normalized, cancellationToken) is { } t ? Result.Success(t) : Result.Failure<TemplateDto>(Error.NotFound("notification.template_not_found", "No template for this key and locale."));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }

    public async Task<Result<TemplatePreview>> PreviewAsync(string key, TemplateContent content, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("notification.template.read", cancellationToken))
        {
            return Result.Failure<TemplatePreview>(Denied);
        }

        if (!TemplateRules.IsKnownKey(key))
        {
            return Result.Failure<TemplatePreview>(Error.NotFound("notification.template_unknown", "No such template key."));
        }

        var (preview, errors) = validator.Preview(key, content);
        return preview is null
            ? Result.Failure<TemplatePreview>(Error.Validation("notification.template_invalid", "The template is not allowed.", [.. errors.Select(e => new ErrorDetail("template", "invalid", e))]))
            : Result.Success(preview);
    }
}
