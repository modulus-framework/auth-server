using System.Text.Json;
using System.Text.Json.Nodes;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;
using Synvro.Modules.OrganizationTenancy.Application.Settings;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.Modules.OrganizationTenancy.Domain;

namespace Synvro.Modules.OrganizationTenancy.Application.Config;

public static class ConfigDocument
{
    public const int SchemaVersion = 1;

    /// <summary>The sections other modules own. They must be arrays; the keys are fixed so an unknown section cannot smuggle data (for example <c>users</c>) into an import.</summary>
    public static readonly string[] ArraySections = ["applications", "scopes", "roles", "identityProviders"];

    /// <summary>
    /// True when the document carries a secret-like field. The settings section is a policy document (it legitimately has a <c>password</c> policy), so only its <c>email</c> part
    /// is scanned; every other section is scanned completely.
    /// </summary>
    public static bool ContainsSecret(ConfigDocumentDto d) =>
        SecretKeys.Contains(d.Organization) ||
        (d.Settings["email"] is { } email && SecretKeys.Contains(email)) ||
        new[] { d.Applications, d.Scopes, d.Roles, d.IdentityProviders }.Any(a => SecretKeys.Contains(a));

    public static ConfigDocumentDto Empty(JsonObject organization, JsonObject settings) =>
        new(SchemaVersion, organization, settings, [], [], [], []);
}

/// <summary>FR-RLM-006: export the configuration of the current organization. No secrets, no users; audited in the same transaction.</summary>
public sealed record ExportOrganizationConfigCommand : ICommand<ConfigDocumentDto>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<ConfigDocumentDto>
{
    string IPermissionGuarded.Permission => "organization.config.export";

    string IAuditedCommand.AuditAction => "organization.config.export";

    AuditDetails IAuditedCommand<ConfigDocumentDto>.Audit(ConfigDocumentDto response, OrganizationId? organization) => AuditDetails.OnOrganization(organization);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.OnOrganization(organization);
}

public sealed class ExportOrganizationConfigHandler(
    IOrganizationRepository repository,
    IOrganizationContextAccessor context,
    IEnumerable<IConfigSectionExporter> exporters) : ICommandHandler<ExportOrganizationConfigCommand, ConfigDocumentDto>
{
    public async Task<Result<ConfigDocumentDto>> HandleAsync(ExportOrganizationConfigCommand command, CancellationToken cancellationToken)
    {
        var id = context.Current?.OrganizationId ?? throw new OrganizationContextMissingException();
        var organization = await repository.FindAsync(id, cancellationToken);
        var stored = await repository.GetSettingsAsync(id, cancellationToken);
        if (organization is null || stored is null)
        {
            return Result.Failure<ConfigDocumentDto>(Error.NotFound("organization.not_found", "No such organization."));
        }

        var sections = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
        foreach (var exporter in exporters)
        {
            sections[exporter.Section] = await exporter.ExportAsync(id, cancellationToken);
        }

        var settings = (JsonObject)JsonSerializer.SerializeToNode(SettingsDocument.Read(stored.Json), SettingsDocument.Json)!;
        var document = new ConfigDocumentDto(
            ConfigDocument.SchemaVersion,
            new JsonObject { ["name"] = organization.Name, ["slug"] = organization.Slug.Value, ["primaryHostname"] = organization.PrimaryHostname.Value },
            settings,
            sections.GetValueOrDefault("applications") ?? [],
            sections.GetValueOrDefault("scopes") ?? [],
            sections.GetValueOrDefault("roles") ?? [],
            sections.GetValueOrDefault("identityProviders") ?? []);

        // Fail closed: a section that leaks a secret must not produce a file.
        return ConfigDocument.ContainsSecret(document)
            ? Result.Failure<ConfigDocumentDto>(Error.Conflict("config.export_contains_secret", "The configuration contains a secret-like field and was not exported."))
            : Result.Success(document);
    }
}

/// <summary>
/// FR-RLM-006: import a configuration document as a <b>new</b> organization (platform command). <c>DryRun</c> validates everything (document, slug, hostname, settings against the
/// platform ceilings) and returns the planned changes as paths without persisting anything. Importing into an existing organization is not supported.
/// A real import creates a normal organization, so it needs <c>OwnerEmail</c> like any other creation (FR-RLM-001). The address is not part of the document.
/// </summary>
public sealed record ImportOrganizationConfigCommand(ConfigDocumentDto? Document, bool DryRun, string? IdempotencyKey, string? OwnerEmail = null)
    : ICommand<ImportResult>, IPermissionGuarded, IAuditedCommand<ImportResult>, IIdempotentCommand
{
    string IPermissionGuarded.Permission => "organization.config.import";

    string IAuditedCommand.AuditAction => DryRun ? "organization.config.import_dry_run" : "organization.config.import";

    AuditDetails IAuditedCommand<ImportResult>.Audit(ImportResult response, OrganizationId? organization) => response.CreatedOrganizationId is { } created ? AuditDetails.On("organization", created) : AuditDetails.NoTarget;

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.NoTarget;
}

public sealed class ImportOrganizationConfigHandler(
    IOrganizationRepository repository,
    ICommandHandler<Create.CreateOrganizationCommand, OrganizationDto> create,
    PlatformCeilings ceilings,
    IClock clock) : ICommandHandler<ImportOrganizationConfigCommand, ImportResult>
{
    private const int MaxItemsPerSection = 1000;

    public async Task<Result<ImportResult>> HandleAsync(ImportOrganizationConfigCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var document = command.Document;
        var problems = ValidateShape(document);
        if (problems.Count > 0)
        {
            return Failure(problems);
        }

        var org = document!.Organization;
        var name = org["name"]?.GetValue<string>();
        var slug = org["slug"]?.GetValue<string>();
        var host = org["primaryHostname"]?.GetValue<string>();

        OrganizationSettingsDto settings;
        try
        {
            settings = document.Settings.Deserialize<OrganizationSettingsDto>(SettingsDocument.Json) ?? SettingsDocument.Default();
        }
        catch (JsonException)
        {
            return Failure([new("settings", "config.settings_invalid")]);
        }

        var settingsProblems = SettingsValidator.Validate(settings, ceilings);
        if (settingsProblems.Count > 0)
        {
            return Failure([.. settingsProblems.Select(d => d with { Field = $"settings.{d.Field}" })]);
        }

        var diff = Plan(document, settings);
        if (command.DryRun)
        {
            // Same checks as creation, without writing: reserved, malformed, taken.
            var reserved = await repository.ReservedSlugsAsync(cancellationToken);
            var probe = Organization.Create(OrganizationId.New(), name, slug, host, reserved.Contains, DateTimeOffset.UnixEpoch, null);
            if (probe.IsFailure)
            {
                return Result.Failure<ImportResult>(probe.Error);
            }

            if (await repository.SlugExistsAsync(probe.Value.Slug.Value, cancellationToken))
            {
                return Result.Failure<ImportResult>(Error.Conflict("organization.slug_taken", "An organization or a tombstone already uses this slug."));
            }

            if (await repository.HostnameExistsAsync(probe.Value.PrimaryHostname.Value, cancellationToken))
            {
                return Result.Failure<ImportResult>(Error.Conflict("organization.hostname_taken", "This hostname is already bound to an organization."));
            }

            return Result.Success(new ImportResult(true, diff, null));
        }

        var created = await create.HandleAsync(new Create.CreateOrganizationCommand(name, slug, host, null, command.OwnerEmail), cancellationToken);
        if (created.IsFailure)
        {
            return Result.Failure<ImportResult>(created.Error);
        }

        var id = new OrganizationId(created.Value.Id);
        await repository.UpdateSettingsAsync(id, SettingsDocument.Write(settings), 1, clock.UtcNow, cancellationToken);
        return Result.Success(new ImportResult(false, diff, created.Value.Id));
    }

    private static Result<ImportResult> Failure(IReadOnlyList<ErrorDetail> details) =>
        Result.Failure<ImportResult>(Error.Validation("config.invalid", "The configuration document is invalid.", details));

    private static List<ErrorDetail> ValidateShape(ConfigDocumentDto? d)
    {
        var errors = new List<ErrorDetail>();
        if (d is null)
        {
            errors.Add(new("document", "config.required"));
            return errors;
        }

        if (d.SchemaVersion != ConfigDocument.SchemaVersion)
        {
            errors.Add(new("schemaVersion", "config.unsupported_schema_version"));
        }

        if (d.Organization is null || d.Settings is null || d.Applications is null || d.Scopes is null || d.Roles is null || d.IdentityProviders is null)
        {
            errors.Add(new("document", "config.section_missing"));
            return errors;
        }

        if (d.Organization["name"] is not JsonValue || d.Organization["slug"] is not JsonValue || d.Organization["primaryHostname"] is not JsonValue)
        {
            errors.Add(new("organization", "config.organization_incomplete"));
        }

        if (new[] { d.Applications, d.Scopes, d.Roles, d.IdentityProviders }.Any(a => a.Count > MaxItemsPerSection))
        {
            errors.Add(new("document", "config.too_many_items"));
        }

        // No secrets and no users, anywhere in the document (FR-RLM-006).
        if (ConfigDocument.ContainsSecret(d))
        {
            errors.Add(new("document", "config.secret_not_allowed"));
        }

        return errors;
    }

    private static List<ConfigDiffEntry> Plan(ConfigDocumentDto document, OrganizationSettingsDto settings)
    {
        var diff = new List<ConfigDiffEntry> { new("organization", "add") };
        diff.AddRange(SettingsDocument.ChangedFields(SettingsDocument.Default(), settings).Select(f => new ConfigDiffEntry($"settings.{f}", "set")));
        AddItems(diff, "applications", document.Applications);
        AddItems(diff, "scopes", document.Scopes);
        AddItems(diff, "roles", document.Roles);
        AddItems(diff, "identityProviders", document.IdentityProviders);
        return diff;
    }

    private static void AddItems(List<ConfigDiffEntry> diff, string section, JsonArray items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            diff.Add(new ConfigDiffEntry($"{section}[{i}]", "add"));
        }
    }
}
