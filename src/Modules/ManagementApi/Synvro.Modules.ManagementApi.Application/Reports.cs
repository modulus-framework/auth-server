using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Application.Reports;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.ManagementApi.Contracts;

namespace Synvro.Modules.ManagementApi.Application;

public sealed record ReportDto(
    Guid Id,
    string Type,
    string Format,
    string Status,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? DownloadUrl,
    DateTimeOffset ExpiresAt);

public sealed record ReportFile(Guid Id, byte[] Content, string ContentType, string Name);

public sealed record ReportJob(Guid Id, string Type, string Format, string Status, DateTimeOffset ExpiresAt)
{
    /// <summary>A file past its period is gone for the caller, whether or not the hourly job has removed it yet.</summary>
    public ReportDto ToDto(Guid organization, DateTimeOffset now)
    {
        var status = now >= ExpiresAt ? "Expired" : Status;
        return new(Id, Type, Format, status, status == "Completed" ? $"/admin/v1/organizations/{organization}/reports/{Id}/content" : null, ExpiresAt);
    }
}

public sealed record NewReportJob(Guid Id, Guid OrganizationId, Guid RequestedBy, string Type, string Format, IReadOnlyDictionary<string, string> Filters, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt);

/// <summary>The report jobs of an organization, inside the current unit of work.</summary>
public interface IReportStore
{
    /// <summary>Jobs that have not expired at <paramref name="now"/> and whose file was not taken. Holds a lock for the organization until the transaction ends, so that two requests cannot pass the limit together.</summary>
    Task<int> CountLiveAsync(Guid organization, DateTimeOffset now, CancellationToken cancellationToken);

    Task AddAsync(NewReportJob job, CancellationToken cancellationToken);

    /// <summary><paramref name="forDownload"/> locks the row, so that of two downloads only one gets the file.</summary>
    Task<ReportJob?> FindAsync(Guid organization, Guid id, bool forDownload, CancellationToken cancellationToken);

    /// <summary>The file, which is removed from the job in the same statement's transaction; the job becomes <c>Expired</c>.</summary>
    Task<byte[]?> TakeContentAsync(Guid organization, Guid id, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>Where a report stands (<c>report.read</c>).</summary>
public sealed class ReportQueries(IReportStore store, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork, IOrganizationContextAccessor context, IClock clock)
{
    public async Task<Result<ReportDto>> GetAsync(Guid reportId, CancellationToken cancellationToken)
    {
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        if (!await authorizer.IsAllowedAsync("report.read", cancellationToken))
        {
            return Result.Failure<ReportDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            return await store.FindAsync(organization, reportId, forDownload: false, cancellationToken) is { } job
                ? Result.Success(job.ToDto(organization, clock.UtcNow))
                : Result.Failure<ReportDto>(Error.NotFound("report.not_found", "No such report."));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}

/// <summary>FR-API-007, AS-API-09: ask for a report. It is built from the outbox and kept for a day. Needs <c>report.request</c> and the permission to read the data.</summary>
public sealed record RequestReportCommand(string? Type, string? Format, IReadOnlyDictionary<string, string>? Filters, string? IdempotencyKey)
    : ICommand<ReportDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<ReportDto>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "report.request";

    string IAuditedCommand.AuditAction => "report.request";

    AuditDetails IAuditedCommand<ReportDto>.Audit(ReportDto response, OrganizationId? organization) => AuditDetails.On("report", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class RequestReportHandler(
    IReportStore store, IEnumerable<IReportGenerator> generators, IPermissionAuthorizer authorizer, IEventOutbox outbox, IOrganizationContextAccessor context, ICurrentActor actor,
    ICorrelationContext correlation, IClock clock) : ICommandHandler<RequestReportCommand, ReportDto>
{
    /// <summary>AB-19: how many reports of one organization wait or can be downloaded at once.</summary>
    public const int MaxLive = 5;

    public static readonly TimeSpan Kept = TimeSpan.FromHours(24);

    public async Task<Result<ReportDto>> HandleAsync(RequestReportCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId;
        if (command.Format is not ("csv" or "json"))
        {
            return Invalid("report.format_unsupported", "'format' is 'csv' or 'json'.");
        }

        if (generators.FirstOrDefault(g => g.Definition.Type == command.Type) is not { } generator)
        {
            return Invalid("report.type_unknown", "'type' is one of: " + string.Join(", ", generators.Select(g => g.Definition.Type).Order(StringComparer.Ordinal)) + ".");
        }

        var filters = command.Filters ?? new Dictionary<string, string>();
        if (filters.Any(f => !generator.Definition.Filters.TryGetValue(f.Key, out var values) || !values.Contains(f.Value, StringComparer.Ordinal)))
        {
            return Invalid("report.filter_invalid", "A filter of this report, or its value, is not known.");
        }

        if (!await authorizer.IsAllowedAsync(generator.Definition.DataPermission, cancellationToken))
        {
            return Result.Failure<ReportDto>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        var now = clock.UtcNow;
        if (await store.CountLiveAsync(organization.Value, now, cancellationToken) >= MaxLive)
        {
            return Result.Failure<ReportDto>(Error.Conflict("report.limit", $"At most {MaxLive} reports are kept at once. Download one or wait until one expires."));
        }

        var job = new NewReportJob(Guid.CreateVersion7(), organization.Value, actor.Actor.Id ?? Guid.Empty, generator.Definition.Type, command.Format, filters, now, now + Kept);
        await store.AddAsync(job, cancellationToken);
        await outbox.EnqueueAsync(
            EventEnvelope.Create(ManagementApiEventTypes.ReportRequested, organization, correlation.Id, actor.Actor, new ReportRequested(job.Id), clock), cancellationToken);
        return Result.Success(new ReportDto(job.Id, job.Type, job.Format, "Queued", null, job.ExpiresAt));
    }

    private static Result<ReportDto> Invalid(string code, string message) => Result.Failure<ReportDto>(Error.Validation(code, message));
}

/// <summary>Take a built report. A command because it takes records out of the product, which is audited; the file is given once.</summary>
public sealed record DownloadReportCommand(Guid ReportId) : ICommand<ReportFile>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<ReportFile>
{
    string IPermissionGuarded.Permission => "report.read";

    string IAuditedCommand.AuditAction => "report.download";

    AuditDetails IAuditedCommand<ReportFile>.Audit(ReportFile response, OrganizationId? organization) => AuditDetails.On("report", response.Id);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.On("report", ReportId);
}

public sealed class DownloadReportHandler(IReportStore store, IEnumerable<IReportGenerator> generators, IPermissionAuthorizer authorizer, IOrganizationContextAccessor context, IClock clock)
    : ICommandHandler<DownloadReportCommand, ReportFile>
{
    public async Task<Result<ReportFile>> HandleAsync(DownloadReportCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var organization = (context.Current ?? throw new OrganizationContextMissingException()).OrganizationId.Value;
        var now = clock.UtcNow;
        if (await store.FindAsync(organization, command.ReportId, forDownload: true, cancellationToken) is not { Status: "Completed" } job || now >= job.ExpiresAt)
        {
            return NotReady();
        }

        // The requester's permissions now, not those of whoever asked for the report.
        if (generators.FirstOrDefault(g => g.Definition.Type == job.Type) is not { } generator || !await authorizer.IsAllowedAsync(generator.Definition.DataPermission, cancellationToken))
        {
            return Result.Failure<ReportFile>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        return await store.TakeContentAsync(organization, job.Id, now, cancellationToken) is { } content
            ? Result.Success(new ReportFile(job.Id, content, job.Format == "csv" ? "text/csv" : "application/json", $"{job.Type}-{job.Id:N}.{job.Format}"))
            : NotReady();
    }

    private static Result<ReportFile> NotReady() => Result.Failure<ReportFile>(Error.NotFound("report.not_found", "No such report, or it is not ready, was already downloaded or has expired."));
}
