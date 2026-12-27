using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.ManagementApi.Domain;

namespace Synvro.Modules.ManagementApi.Application;

/// <summary>A webhook as the API shows it. <see cref="Secret"/> is set only in the answer that made it: at creation and at rotation.</summary>
public sealed record WebhookDto(Guid Id, string Url, IReadOnlyList<string> Events, bool Enabled, DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Secret = null)
{
    /// <summary>Sent as the <c>ETag</c>, not in the body.</summary>
    [JsonIgnore]
    public int RowVersion { get; init; } = 1;

    public override string ToString() => $"WebhookDto {{ Id = {Id} }}";
}

public sealed record WebhookPage(IReadOnlyList<WebhookDto> Items, string? NextCursor);

public sealed record StoredWebhook(Guid Id, string Url, IReadOnlyList<string> Events, string SecretRef, bool Enabled, DateTimeOffset CreatedAt, int RowVersion)
{
    public WebhookDto ToDto(string? secret = null) => new(Id, Url, Events, Enabled, CreatedAt, secret) { RowVersion = RowVersion };
}

/// <summary>Persistence port. Every call runs inside a unit of work, with the organization set for row-level security.</summary>
public interface IWebhookStore
{
    Task AddAsync(Guid organizationId, StoredWebhook webhook, CancellationToken cancellationToken);

    Task<StoredWebhook?> FindAsync(Guid id, bool forUpdate, CancellationToken cancellationToken);

    /// <summary>By id, which is the order of creation (UUIDv7).</summary>
    Task<IReadOnlyList<StoredWebhook>> ListAsync(int limit, Guid? after, CancellationToken cancellationToken);

    /// <summary>Holds the organization's webhooks against another creation until the unit of work ends.</summary>
    Task<int> CountForCreateAsync(CancellationToken cancellationToken);

    Task UpdateAsync(StoredWebhook webhook, CancellationToken cancellationToken);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken);
}

/// <summary>Where signing secrets are kept (Constitution IV). The database holds the reference only.</summary>
public interface IWebhookSecrets
{
    bool Available { get; }

    /// <summary>Writes the secret, replacing an earlier one of this webhook, and returns its reference.</summary>
    Task<string> StoreAsync(Guid organizationId, Guid webhookId, string secret, CancellationToken cancellationToken);

    Task RemoveAsync(Guid organizationId, Guid webhookId, CancellationToken cancellationToken);
}

/// <summary>Refuses an address that is itself not a public one (AB-16). A name is resolved and judged at delivery.</summary>
public interface IWebhookDestinations
{
    bool IsAllowed(string url);
}

internal static class WebhookErrors
{
    public static Error NotFound => Error.NotFound("webhook.not_found", "No such webhook.");

    public static Error SecretStore => Error.Unavailable("webhook.secret_store_unavailable", "No secret store is configured, so a signing secret cannot be kept.");

    public static Error NotAllowed => Error.Validation("webhook.url_not_allowed", "The address is not a public one.");

    /// <summary>256 random bits. The HMAC key of a delivery is this text's UTF-8 bytes.</summary>
    public static string NewSecret() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static Guid Organization(IOrganizationContextAccessor context) => (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
}

public sealed record CreateWebhookCommand(string? Url, IReadOnlyList<string>? Events, bool? Enabled, string? IdempotencyKey)
    : ICommand<WebhookDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<WebhookDto>, IIdempotentCommand, IReplaysWithoutSecrets<WebhookDto>
{
    WebhookDto IReplaysWithoutSecrets<WebhookDto>.ForReplay(WebhookDto response) => response with { Secret = null };

    string IPermissionGuarded.Permission => "webhook.manage";

    string IAuditedCommand.AuditAction => "webhook.create";

    AuditDetails IAuditedCommand<WebhookDto>.Audit(WebhookDto response, OrganizationId? organization) => AuditDetails.On("webhook", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class CreateWebhookHandler(IWebhookStore webhooks, IWebhookSecrets secrets, IWebhookDestinations destinations, IOrganizationContextAccessor context, IClock clock)
    : ICommandHandler<CreateWebhookCommand, WebhookDto>
{
    /// <summary>A bound on what one organization can make the server call (AB-19; spec 016 section 9).</summary>
    public const int MaxWebhooks = 20;

    public async Task<Result<WebhookDto>> HandleAsync(CreateWebhookCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = WebhookErrors.Organization(context);
        var definition = WebhookRules.Check(command.Url, command.Events);
        if (definition.IsFailure)
        {
            return Result.Failure<WebhookDto>(definition.Error);
        }

        if (!destinations.IsAllowed(definition.Value.Url))
        {
            return Result.Failure<WebhookDto>(WebhookErrors.NotAllowed);
        }

        if (!secrets.Available)
        {
            return Result.Failure<WebhookDto>(WebhookErrors.SecretStore);
        }

        if (await webhooks.CountForCreateAsync(cancellationToken) >= MaxWebhooks)
        {
            return Result.Failure<WebhookDto>(Error.Conflict("webhook.too_many", $"An organization has at most {MaxWebhooks} webhooks."));
        }

        var id = Guid.CreateVersion7();
        var secret = WebhookErrors.NewSecret();
        // Written before the commit: if the row is not stored, nothing uses the secret, and erasing the organization removes it.
        var reference = await secrets.StoreAsync(organization, id, secret, cancellationToken);
        var stored = new StoredWebhook(id, definition.Value.Url, definition.Value.Events, reference, command.Enabled ?? true, clock.UtcNow, 1);
        await webhooks.AddAsync(organization, stored, cancellationToken);
        return Result.Success(stored.ToDto(secret));
    }
}

public sealed record UpdateWebhookCommand(Guid Id, int? IfMatch, string? Url, IReadOnlyList<string>? Events, bool? Enabled)
    : ICommand<WebhookDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<WebhookDto>
{
    string IPermissionGuarded.Permission => "webhook.manage";

    string IAuditedCommand.AuditAction => "webhook.update";

    AuditDetails IAuditedCommand<WebhookDto>.Audit(WebhookDto response, OrganizationId? organization) => AuditDetails.On("webhook", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("webhook", Id);
}

public sealed class UpdateWebhookHandler(IWebhookStore webhooks, IWebhookDestinations destinations) : ICommandHandler<UpdateWebhookCommand, WebhookDto>
{
    public async Task<Result<WebhookDto>> HandleAsync(UpdateWebhookCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.IfMatch is null)
        {
            return Result.Failure<WebhookDto>(Error.Validation("request.if_match_required", "If-Match with the ETag of the webhook is required."));
        }

        if (await webhooks.FindAsync(command.Id, forUpdate: true, cancellationToken) is not { } current)
        {
            return Result.Failure<WebhookDto>(WebhookErrors.NotFound);
        }

        if (current.RowVersion != command.IfMatch)
        {
            return Result.Failure<WebhookDto>(Error.PreconditionFailed("webhook.stale_version", "The webhook was changed by someone else; reload and retry."));
        }

        var definition = WebhookRules.Check(command.Url, command.Events);
        if (definition.IsFailure)
        {
            return Result.Failure<WebhookDto>(definition.Error);
        }

        if (!destinations.IsAllowed(definition.Value.Url))
        {
            return Result.Failure<WebhookDto>(WebhookErrors.NotAllowed);
        }

        var changed = current with { Url = definition.Value.Url, Events = definition.Value.Events, Enabled = command.Enabled ?? current.Enabled, RowVersion = current.RowVersion + 1 };
        await webhooks.UpdateAsync(changed, cancellationToken);
        return Result.Success(changed.ToDto());
    }
}

public sealed record DeleteWebhookCommand(Guid Id) : ICommand<WebhookDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<WebhookDto>
{
    string IPermissionGuarded.Permission => "webhook.manage";

    string IAuditedCommand.AuditAction => "webhook.delete";

    AuditDetails IAuditedCommand<WebhookDto>.Audit(WebhookDto response, OrganizationId? organization) => AuditDetails.On("webhook", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("webhook", Id);
}

public sealed class DeleteWebhookHandler(IWebhookStore webhooks, IWebhookSecrets secrets, IOrganizationContextAccessor context) : ICommandHandler<DeleteWebhookCommand, WebhookDto>
{
    public async Task<Result<WebhookDto>> HandleAsync(DeleteWebhookCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await webhooks.FindAsync(command.Id, forUpdate: true, cancellationToken) is not { } current)
        {
            return Result.Failure<WebhookDto>(WebhookErrors.NotFound);
        }

        await webhooks.DeleteAsync(current.Id, cancellationToken);
        if (secrets.Available)
        {
            await secrets.RemoveAsync(WebhookErrors.Organization(context), current.Id, cancellationToken);
        }

        return Result.Success(current.ToDto());
    }
}

public sealed record RotateWebhookSecretCommand(Guid Id) : ICommand<WebhookDto>, IOrganizationScopedCommand, IPermissionGuarded, IRequiresStepUp, IAuditedCommand<WebhookDto>
{
    string IPermissionGuarded.Permission => "webhook.manage";

    string IAuditedCommand.AuditAction => "webhook.rotate_secret";

    AuditDetails IAuditedCommand<WebhookDto>.Audit(WebhookDto response, OrganizationId? organization) => AuditDetails.On("webhook", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("webhook", Id);
}

public sealed class RotateWebhookSecretHandler(IWebhookStore webhooks, IWebhookSecrets secrets, IOrganizationContextAccessor context) : ICommandHandler<RotateWebhookSecretCommand, WebhookDto>
{
    public async Task<Result<WebhookDto>> HandleAsync(RotateWebhookSecretCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (await webhooks.FindAsync(command.Id, forUpdate: true, cancellationToken) is not { } current)
        {
            return Result.Failure<WebhookDto>(WebhookErrors.NotFound);
        }

        if (!secrets.Available)
        {
            return Result.Failure<WebhookDto>(WebhookErrors.SecretStore);
        }

        // The old secret is replaced at once: a receiver is told the new one in this answer.
        var secret = WebhookErrors.NewSecret();
        var reference = await secrets.StoreAsync(WebhookErrors.Organization(context), current.Id, secret, cancellationToken);
        var changed = current with { SecretRef = reference, RowVersion = current.RowVersion + 1 };
        await webhooks.UpdateAsync(changed, cancellationToken);
        return Result.Success(changed.ToDto(secret));
    }
}

/// <summary>Reads, behind <c>webhook.read</c>.</summary>
public sealed class WebhookQueries(IWebhookStore webhooks, IWebhookDeliveryStore deliveries, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    private const int MaxLimit = 200;

    public async Task<Result<WebhookPage>> ListAsync(int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("webhook.read", cancellationToken))
        {
            return Result.Failure<WebhookPage>(Denied);
        }

        if (Page(limit, cursor) is not { IsSuccess: true } page1)
        {
            return Result.Failure<WebhookPage>(Page(limit, cursor).Error);
        }

        var (size, after) = page1.Value;
        var rows = await InTransactionAsync(() => webhooks.ListAsync(size + 1, after, cancellationToken), cancellationToken);
        var page = rows.Take(size).ToList();
        return Result.Success(new WebhookPage([.. page.Select(w => w.ToDto())], rows.Count > size ? page[^1].Id.ToString("N") : null));
    }

    public async Task<Result<WebhookDto>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("webhook.read", cancellationToken))
        {
            return Result.Failure<WebhookDto>(Denied);
        }

        var found = await InTransactionAsync(() => webhooks.FindAsync(id, forUpdate: false, cancellationToken), cancellationToken);
        return found is null ? Result.Failure<WebhookDto>(WebhookErrors.NotFound) : Result.Success(found.ToDto());
    }

    public async Task<Result<WebhookDeliveryPage>> DeliveriesAsync(Guid webhookId, int? limit, string? cursor, CancellationToken cancellationToken)
    {
        if (!await authorizer.IsAllowedAsync("webhook.read", cancellationToken))
        {
            return Result.Failure<WebhookDeliveryPage>(Denied);
        }

        if (Page(limit, cursor) is not { IsSuccess: true } page1)
        {
            return Result.Failure<WebhookDeliveryPage>(Page(limit, cursor).Error);
        }

        var (size, before) = page1.Value;
        var rows = await InTransactionAsync(
            async () => await webhooks.FindAsync(webhookId, forUpdate: false, cancellationToken) is null ? null : await deliveries.ListAsync(webhookId, size + 1, before, cancellationToken),
            cancellationToken);
        if (rows is null)
        {
            return Result.Failure<WebhookDeliveryPage>(WebhookErrors.NotFound);
        }

        var page = rows.Take(size).ToList();
        return Result.Success(new WebhookDeliveryPage(page, rows.Count > size ? page[^1].Id.ToString("N") : null));
    }

    /// <summary>The page size and where it starts (FR-API-003): a size outside 1 to 200, or a cursor this list did not give, is refused.</summary>
    private static Result<(int Size, Guid? At)> Page(int? limit, string? cursor)
    {
        var size = limit ?? 50;
        if (size is < 1 or > MaxLimit)
        {
            return Result.Failure<(int, Guid?)>(Error.Validation("request.limit_invalid", $"limit must be between 1 and {MaxLimit}."));
        }

        if (string.IsNullOrEmpty(cursor))
        {
            return Result.Success<(int, Guid?)>((size, null));
        }

        return Guid.TryParseExact(cursor, "N", out var at)
            ? Result.Success<(int, Guid?)>((size, at))
            : Result.Failure<(int, Guid?)>(Error.Validation("request.cursor_invalid", "The cursor is not one this list gave."));
    }

    private static Error Denied => Error.Forbidden("authz.denied", "You are not allowed to perform this action.");

    private async Task<T> InTransactionAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
    {
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await read();
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}
