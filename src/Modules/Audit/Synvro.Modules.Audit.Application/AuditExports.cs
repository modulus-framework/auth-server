using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.Audit.Contracts;

namespace Synvro.Modules.Audit.Application;

/// <summary>A stored export job. <c>Status</c> as in the data model: Queued, Completed, Failed, Expired.</summary>
public sealed record ExportJob(Guid Id, string Status, string Format, DateTimeOffset ExpiresAt)
{
    /// <summary>A file past its period is gone for the caller, whether or not the hourly job has removed it yet.</summary>
    public ExportJobDto ToDto(Guid organization, DateTimeOffset now)
    {
        var status = now >= ExpiresAt ? "Expired" : Status;
        return new(Id, status, status == "Completed" ? $"/admin/v1/organizations/{organization}/audit-events/exports/{Id}/content" : null);
    }
}

public sealed record NewExportJob(Guid Id, Guid OrganizationId, Guid RequestedBy, string Format, AuditEventFilter Filter, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <summary>The export jobs of an organization, inside the current unit of work.</summary>
public interface IAuditExportStore
{
    /// <summary>Jobs that have not expired at <paramref name="now"/>. Holds a lock for the organization until the transaction ends, so that the limit cannot be passed by two requests at once.</summary>
    Task<int> CountLiveAsync(Guid organization, DateTimeOffset now, CancellationToken cancellationToken);

    Task AddAsync(NewExportJob job, CancellationToken cancellationToken);

    Task<ExportJob?> FindAsync(Guid organization, Guid id, CancellationToken cancellationToken);

    Task<byte[]?> ContentAsync(Guid organization, Guid id, CancellationToken cancellationToken);
}

/// <summary>Where an export stands (permission <c>audit.export</c>).</summary>
public sealed class AuditExportQueries(IAuditExportStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork, IOrganizationContextAccessor context, IClock clock)
{
    public async Task<Result<ExportJobDto>> FindAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!await authorizer.IsAllowedAsync("audit.export", cancellationToken))
        {
            return Result.Failure<ExportJobDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await store.FindAsync(organization, jobId, cancellationToken) is { } job
                ? Result.Success(job.ToDto(organization, clock.UtcNow))
                : Result.Failure<ExportJobDto>(Error.NotFound("audit.export_not_found", "No such export."));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}

/// <summary>
/// FR-AUD-003, AS-AUD-05: ask for the records of a time range as a file. It is built from the outbox; it is kept for a day. Filters are those of the search, and one that cannot be applied is
/// refused.
/// </summary>
public sealed record RequestAuditExportCommand(DateTimeOffset? From, DateTimeOffset? To, string? Format, IReadOnlyDictionary<string, string>? Filters)
    : ICommand<ExportJobDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<ExportJobDto>
{
    string IPermissionGuarded.Permission => "audit.export";

    string IAuditedCommand.AuditAction => "audit.export";

    AuditDetails IAuditedCommand<ExportJobDto>.Audit(ExportJobDto response, OrganizationId? organization) => AuditDetails.OnOrganization(organization);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.OnOrganization(organization);
}

public sealed class RequestAuditExportHandler(
    IAuditExportStore store, IEventOutbox outbox, IOrganizationContextAccessor context, ICurrentActor actor, ICorrelationContext correlation, IClock clock)
    : ICommandHandler<RequestAuditExportCommand, ExportJobDto>
{
    /// <summary>AB-19: how many unexpired exports one organization has at once.</summary>
    public const int MaxLive = 5;

    public static readonly TimeSpan Kept = TimeSpan.FromHours(24);

    public async Task<Result<ExportJobDto>> HandleAsync(RequestAuditExportCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId;
        if (command.Format is not ("csv" or "json") || command.From is not { } from || command.To is not { } to || from > to)
        {
            return Invalid("audit.export_invalid", "'from' and 'to' are date-times, 'from' not after 'to', and 'format' is 'csv' or 'json'.");
        }

        var filters = command.Filters ?? new Dictionary<string, string>();
        Guid? requested = null;
        if (filters.Keys.Any(k => k is not ("action" or "outcome" or "actor" or "target" or "correlationId"))
            || filters.Values.Any(v => v is null || v.Length is 0 or > 200 || v.Any(char.IsControl))
            || (filters.TryGetValue("outcome", out var outcome) && outcome is not ("success" or "failure" or "denied")))
        {
            return Invalid("audit.filter_invalid", "The filters are 'action', 'outcome', 'actor', 'target' and 'correlationId', as in the search.");
        }

        if (filters.TryGetValue("actor", out var text))
        {
            if (!Guid.TryParse(text, out var id))
            {
                return Invalid("audit.filter_invalid", "'actor' is an id.");
            }

            requested = id;
        }

        var now = clock.UtcNow;
        if (await store.CountLiveAsync(organization.Value, now, cancellationToken) >= MaxLive)
        {
            return Result.Failure<ExportJobDto>(Error.Conflict("audit.export_limit", $"At most {MaxLive} exports are kept at once. Wait until one expires."));
        }

        var filter = new AuditEventFilter(
            from, to, requested, filters.GetValueOrDefault("target"), filters.GetValueOrDefault("action"), filters.GetValueOrDefault("outcome"), filters.GetValueOrDefault("correlationId"));
        var job = new NewExportJob(Guid.CreateVersion7(), organization.Value, actor.Actor.Id ?? Guid.Empty, command.Format, filter, now, now + Kept);
        await store.AddAsync(job, cancellationToken);
        await outbox.EnqueueAsync(EventEnvelope.Create(AuditEventTypes.ExportRequested, organization, correlation.Id, actor.Actor, new AuditExportRequested(job.Id), clock), cancellationToken);
        return Result.Success(new ExportJobDto(job.Id, "Queued", null));
    }

    private static Result<ExportJobDto> Invalid(string code, string message) => Result.Failure<ExportJobDto>(Error.Validation(code, message));
}

/// <summary>Fetch a built export. A command because it takes records out of the product, which is audited.</summary>
public sealed record DownloadAuditExportCommand(Guid JobId) : ICommand<ExportFile>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<ExportFile>
{
    string IPermissionGuarded.Permission => "audit.export";

    string IAuditedCommand.AuditAction => "audit.export.download";

    AuditDetails IAuditedCommand<ExportFile>.Audit(ExportFile response, OrganizationId? organization) => AuditDetails.OnOrganization(organization);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.OnOrganization(organization);
}

public sealed class DownloadAuditExportHandler(IAuditExportStore store, IOrganizationContextAccessor context, IClock clock) : ICommandHandler<DownloadAuditExportCommand, ExportFile>
{
    public async Task<Result<ExportFile>> HandleAsync(DownloadAuditExportCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (await store.FindAsync(organization, command.JobId, cancellationToken) is { Status: "Completed" } job && clock.UtcNow < job.ExpiresAt
            && await store.ContentAsync(organization, job.Id, cancellationToken) is { } content)
        {
            return Result.Success(new ExportFile(content, job.Format == "csv" ? "text/csv" : "application/json", $"audit-{job.Id:N}.{job.Format}"));
        }

        return Result.Failure<ExportFile>(Error.NotFound("audit.export_not_found", "No such export, or it is not ready or has expired."));
    }
}
