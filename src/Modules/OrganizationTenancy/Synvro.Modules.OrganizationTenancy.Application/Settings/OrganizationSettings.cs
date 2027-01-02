using System.Text.Json;
using System.Text.Json.Nodes;
using Synvro.BuildingBlocks.Application;
using Synvro.BuildingBlocks.Application.Commands;
using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.Modules.OrganizationTenancy.Contracts;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.Modules.OrganizationTenancy.Application.Settings;

/// <summary>
/// Platform policy that organization settings may not weaken (FR-RLM-005). The values are the <b>proposed</b> defaults listed in open-questions.md (spec is silent on the numbers):
/// they are configuration, not constants, and the owner can change them without code changes.
/// </summary>
public sealed record PlatformCeilings(int MinPasswordLength = 12, bool MfaRequired = false, int MaxSessionLifetimeMinutes = 43200);

public sealed record SettingsResult(OrganizationSettingsDto Settings, int RowVersion);

public sealed record StoredSettings(string Json, int RowVersion);

public static class SettingsDocument
{
    public const int SchemaVersion = 1;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static OrganizationSettingsDto Default() => new(
        new JsonObject { ["minLength"] = 12 },
        new JsonObject { ["required"] = false },
        new JsonObject { ["absoluteLifetimeMinutes"] = 720 },
        new JsonObject { ["enabled"] = false },
        new JsonObject { ["enabled"] = true },
        [],
        null,
        SchemaVersion);

    /// <summary>Reads a stored document; an empty <c>{}</c> (organization not configured yet) gives the defaults.</summary>
    public static OrganizationSettingsDto Read(string json)
    {
        var node = JsonNode.Parse(json) as JsonObject;
        return node is null or { Count: 0 } ? Default() : node.Deserialize<OrganizationSettingsDto>(Json) ?? Default();
    }

    public static string Write(OrganizationSettingsDto settings) => JsonSerializer.Serialize(settings, Json);

    /// <summary>Dotted paths of the leaf values that differ. Names only: values never leave this method (Constitution IV).</summary>
    public static IReadOnlyList<string> ChangedFields(OrganizationSettingsDto before, OrganizationSettingsDto after)
    {
        var a = Flatten(JsonSerializer.SerializeToNode(before, Json));
        var b = Flatten(JsonSerializer.SerializeToNode(after, Json));
        return a.Keys.Union(b.Keys).Where(k => a.GetValueOrDefault(k) != b.GetValueOrDefault(k)).Order(StringComparer.Ordinal).ToList();
    }

    private static Dictionary<string, string> Flatten(JsonNode? node)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        Walk(node, string.Empty, result);
        return result;
    }

    private static void Walk(JsonNode? node, string path, Dictionary<string, string> into)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, value) in o)
                {
                    Walk(value, path.Length == 0 ? key : $"{path}.{key}", into);
                }

                break;
            default:
                into[path] = node?.ToJsonString() ?? "null";
                break;
        }
    }
}

/// <summary>Detects property names that look like secrets anywhere in a JSON tree. Used on settings and on configuration documents (Constitution IV).</summary>
public static class SecretKeys
{
    private static readonly string[] Words = ["secret", "password", "passwd", "credential", "privatekey", "private_key", "apikey", "api_key", "signingkey", "signing_key"];

    /// <summary>A key is secret-like when it contains one of the words, or is (or ends with) <c>token</c>. Lifetimes such as <c>accessTokenLifetime</c> are not secrets.</summary>
    public static bool IsSecretName(string key) =>
        Words.Any(w => key.Contains(w, StringComparison.OrdinalIgnoreCase)) || key.EndsWith("token", StringComparison.OrdinalIgnoreCase);

    public static bool Contains(JsonNode node) => node switch
    {
        JsonObject o => o.Any(p => IsSecretName(p.Key) || (p.Value is not null && Contains(p.Value))),
        JsonArray a => a.Any(i => i is not null && Contains(i)),
        _ => false,
    };
}

public static class SettingsValidator
{
    /// <summary>Validates a settings document. All problems are returned at once; weaker-than-ceiling values use <c>settings.below_platform_ceiling</c>.</summary>
    public static IReadOnlyList<ErrorDetail> Validate(OrganizationSettingsDto s, PlatformCeilings ceilings)
    {
        var errors = new List<ErrorDetail>();
        if (s.SettingsVersion != SettingsDocument.SchemaVersion)
        {
            errors.Add(new("settingsVersion", "settings.unsupported_schema_version"));
        }

        if (!TryInt(s.Password, "minLength", out var minLength) || minLength > 128)
        {
            errors.Add(new("password.minLength", "settings.invalid_value"));
        }
        else if (minLength < Math.Max(IOrganizationPasswordPolicy.Floor, ceilings.MinPasswordLength))
        {
            errors.Add(new("password.minLength", "settings.below_platform_ceiling"));
        }

        // Optional: without it the baseline's number applies.
        if (s.Password is { } password && password.ContainsKey("historyCount"))
        {
            if (!TryInt(password, "historyCount", out var history) || history > IOrganizationPasswordPolicy.HistoryCeiling)
            {
                errors.Add(new("password.historyCount", "settings.invalid_value"));
            }
            else if (history < IOrganizationPasswordPolicy.HistoryFloor)
            {
                errors.Add(new("password.historyCount", "settings.below_platform_ceiling"));
            }
        }

        // Optional: without it passwords do not expire.
        if (s.Password is { } expiring && expiring.ContainsKey("expiryDays")
            && (!TryInt(expiring, "expiryDays", out var expiry) || expiry is < IOrganizationPasswordPolicy.ExpiryMinDays or > IOrganizationPasswordPolicy.ExpiryMaxDays))
        {
            errors.Add(new("password.expiryDays", "settings.invalid_value", "Passwords can expire after 30 to 365 days."));
        }

        if (!TryBool(s.Mfa, "required", out var mfa))
        {
            errors.Add(new("mfa.required", "settings.invalid_value"));
        }
        else if (ceilings.MfaRequired && !mfa)
        {
            errors.Add(new("mfa.required", "settings.below_platform_ceiling"));
        }

        // At least the smallest idle timeout: a shorter lifetime makes signing in useless (spec 011 section 9, decided 2026-12-22). Values stored earlier are still read as they are.
        if (!TryInt(s.Session, "absoluteLifetimeMinutes", out var lifetime) || lifetime < IOrganizationSessionPolicy.MinIdleMinutes)
        {
            errors.Add(new("session.absoluteLifetimeMinutes", "settings.invalid_value", "A session lasts at least 5 minutes."));
        }
        else if (lifetime > ceilings.MaxSessionLifetimeMinutes)
        {
            errors.Add(new("session.absoluteLifetimeMinutes", "settings.above_platform_ceiling"));
        }

        // Optional (FR-SES-002, AS-SES-02): without it the host's default idle timeout applies.
        if (s.Session.ContainsKey("idleTimeoutMinutes"))
        {
            if (!TryInt(s.Session, "idleTimeoutMinutes", out var idle) || idle < IOrganizationSessionPolicy.MinIdleMinutes)
            {
                errors.Add(new("session.idleTimeoutMinutes", "settings.invalid_value", "A session may be idle for at least 5 minutes."));
            }
            else if (idle > ceilings.MaxSessionLifetimeMinutes)
            {
                errors.Add(new("session.idleTimeoutMinutes", "settings.above_platform_ceiling"));
            }
        }

        // Optional (FR-SES-002, AS-SES-03): without a limit a person may hold any number of sessions. A strategy alone would be read by nothing, so it is refused.
        if (s.Session.ContainsKey("maxConcurrentSessions")
            && (!TryInt(s.Session, "maxConcurrentSessions", out var concurrent) || concurrent is < 1 or > ConcurrentSessionLimit.MaxAllowed))
        {
            errors.Add(new("session.maxConcurrentSessions", "settings.invalid_value", "A person may hold 1 to 100 sessions at once."));
        }

        if (s.Session.ContainsKey("concurrentSessionStrategy")
            && (!s.Session.ContainsKey("maxConcurrentSessions")
                || s.Session["concurrentSessionStrategy"] is not JsonValue strategy || !strategy.TryGetValue(out string? name)
                || name is not (ConcurrentSessionLimit.EvictOldestName or ConcurrentSessionLimit.BlockName)))
        {
            errors.Add(new("session.concurrentSessionStrategy", "settings.invalid_value", "Use evict-oldest or block, together with maxConcurrentSessions."));
        }

        if (s.Registration?["invitationLifetimeDays"] is { } days && !(days is JsonValue dv && dv.TryGetValue(out int dayCount) && dayCount is >= IOrganizationInvitationPolicy.MinDays and <= IOrganizationInvitationPolicy.MaxDays))
        {
            errors.Add(new("registration.invitationLifetimeDays", "settings.invalid_value", "Invitations stay valid for 1 to 7 days."));
        }

        if (s.Registration is { } approval && approval.ContainsKey("requireApproval") && !(approval["requireApproval"] is JsonValue wait && wait.TryGetValue(out bool _)))
        {
            errors.Add(new("registration.requireApproval", "settings.invalid_value", "Approval of registrations is switched with true or false."));
        }

        if (s.Registration is { } registration && registration.ContainsKey("selfRegistration") && !(registration["selfRegistration"] is JsonValue open && open.TryGetValue(out bool _)))
        {
            errors.Add(new("registration.selfRegistration", "settings.invalid_value", "Self-registration is switched with true or false."));
        }

        if (s.Email is not null && ContainsSecretKey(s.Email))
        {
            errors.Add(new("email", "settings.secret_not_allowed", "Secrets belong in the secret store, not in settings."));
        }
        else if (s.Email is { Count: > 0 })
        {
            errors.Add(NotSupported("email"));
        }

        // Optional (FR-OID-005): each lifetime can only shorten the platform's.
        CheckMinutes(s.Tokens, "accessTokenMinutes", TokenLifetimes.MinShortMinutes, TokenLifetimes.MaxShortMinutes, errors);
        CheckMinutes(s.Tokens, "idTokenMinutes", TokenLifetimes.MinShortMinutes, TokenLifetimes.MaxShortMinutes, errors);
        CheckMinutes(s.Tokens, "refreshTokenMinutes", TokenLifetimes.MinRefreshMinutes, TokenLifetimes.MaxRefreshMinutes, errors);

        RefuseWhatNothingEnforces(s, errors);

        return errors;
    }

    private static void CheckMinutes(JsonObject? values, string name, int least, int most, List<ErrorDetail> errors)
    {
        if (values is null || !values.ContainsKey(name))
        {
            return;
        }

        if (!TryInt(values, name, out var minutes) || minutes < least)
        {
            errors.Add(new($"tokens.{name}", "settings.invalid_value", $"Use a whole number of minutes from {least} to {most}."));
        }
        else if (minutes > most)
        {
            errors.Add(new($"tokens.{name}", "settings.above_platform_ceiling"));
        }
    }

    private static ErrorDetail NotSupported(string field) =>
        new(field, "settings.not_supported", "This setting is not available yet: nothing would enforce it. Leave it at its default.");

    private static ErrorDetail Unknown(string field) => new(field, "settings.unknown_setting", "There is no setting of this name.");

    /// <summary>
    /// Gap G-26 (owner decision 2026-11-29): a setting that nothing reads is refused rather than stored, so that nobody believes a rule is in force when it is not. Only the values that
    /// choose nothing pass. A setting is added here in the change that enforces it.
    /// </summary>
    private static void RefuseWhatNothingEnforces(OrganizationSettingsDto s, List<ErrorDetail> errors)
    {
        RefuseOtherNames("password", s.Password, errors, "minLength", "historyCount", "expiryDays");
        RefuseOtherNames("mfa", s.Mfa, errors, "required");
        RefuseOtherNames("session", s.Session, errors, "absoluteLifetimeMinutes", "idleTimeoutMinutes", "maxConcurrentSessions", "concurrentSessionStrategy");
        RefuseOtherNames("registration", s.Registration, errors, "selfRegistration", "requireApproval", "invitationLifetimeDays", "enabled");
        RefuseOtherNames("recovery", s.Recovery, errors, "enabled");
        RefuseOtherNames("tokens", s.Tokens, errors, "accessTokenMinutes", "idTokenMinutes", "refreshTokenMinutes");

        // Both are in the default document. Nothing reads them, so they stay as they are there: selfRegistration is the switch that works, and password reset is always available.
        RefuseOtherValue("registration.enabled", s.Registration, false, errors);
        RefuseOtherValue("recovery.enabled", s.Recovery, true, errors);

        if (s.AllowedOrigins is { Count: > 0 })
        {
            errors.Add(NotSupported("allowedOrigins"));
        }

        foreach (var name in s.Unknown?.Keys ?? [])
        {
            // "issuer" is in the published contract.
            errors.Add(name.Equals("issuer", StringComparison.OrdinalIgnoreCase) ? NotSupported("issuer") : Unknown(name));
        }
    }

    private static void RefuseOtherNames(string section, JsonObject? values, List<ErrorDetail> errors, params string[] known) =>
        errors.AddRange((values ?? []).Where(p => !known.Contains(p.Key, StringComparer.Ordinal)).Select(p => Unknown($"{section}.{p.Key}")));

    private static void RefuseOtherValue(string field, JsonObject? section, bool only, List<ErrorDetail> errors)
    {
        if (section is not null && section.TryGetPropertyValue("enabled", out var value) && !(value is JsonValue v && v.TryGetValue(out bool chosen) && chosen == only))
        {
            errors.Add(NotSupported(field));
        }
    }

    private static bool ContainsSecretKey(JsonNode node) => SecretKeys.Contains(node);

    private static bool TryInt(JsonObject? o, string key, out int value)
    {
        value = 0;
        return o?[key] is JsonValue v && v.TryGetValue(out value);
    }

    private static bool TryBool(JsonObject? o, string key, out bool value)
    {
        value = false;
        return o?[key] is JsonValue v && v.TryGetValue(out value);
    }
}

/// <summary>
/// FR-RLM-005: replace the settings of the current organization. The organization comes from the context, never the body (Constitution I). <c>IfMatch</c> is the row version
/// from the ETag the caller read; a stale value gives 409. The change event carries the names of the changed fields only.
/// </summary>
public sealed record UpdateOrganizationSettingsCommand(OrganizationSettingsDto? Settings, int? IfMatch)
    : ICommand<SettingsResult>, IOrganizationScopedCommand, IPermissionGuarded, IAuditedCommand<SettingsResult>
{
    string IPermissionGuarded.Permission => "organization.settings.update";

    string IAuditedCommand.AuditAction => "organization.settings.update";

    AuditDetails IAuditedCommand<SettingsResult>.Audit(SettingsResult response, OrganizationId? organization) => AuditDetails.OnOrganization(organization);

    AuditDetails IAuditedCommand.Attempted(OrganizationId? organization) => AuditDetails.OnOrganization(organization);
}

public sealed class UpdateOrganizationSettingsHandler(
    IOrganizationRepository repository,
    IOrganizationContextAccessor context,
    IEventOutbox outbox,
    IClock clock,
    ICurrentActor actor,
    ICorrelationContext correlation,
    PlatformCeilings ceilings) : ICommandHandler<UpdateOrganizationSettingsCommand, SettingsResult>
{
    public async Task<Result<SettingsResult>> HandleAsync(UpdateOrganizationSettingsCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var id = context.Current?.OrganizationId ?? throw new OrganizationContextMissingException();
        if (command.IfMatch is not { } expected)
        {
            return Result.Failure<SettingsResult>(Error.Validation("settings.if_match_required", "An If-Match header with the ETag you read is required."));
        }

        if (command.Settings is null)
        {
            return Result.Failure<SettingsResult>(Error.Validation("settings.invalid", "A settings document is required."));
        }

        var details = SettingsValidator.Validate(command.Settings, ceilings).ToList();
        // The Platform Organization's passwords do not expire (FR-USR-003): the setting is refused there rather than stored and ignored (gap G-26).
        if (context.Current.Slug == Create.OrganizationCreator.PlatformSlug && command.Settings.Password?.ContainsKey("expiryDays") == true)
        {
            details.Add(new("password.expiryDays", "settings.not_supported", "Passwords of the Platform Organization do not expire."));
        }

        if (details.Count > 0)
        {
            return Result.Failure<SettingsResult>(Error.Validation("settings.invalid", "The settings are invalid or weaker than the platform policy.", details));
        }

        var stored = await repository.GetSettingsAsync(id, cancellationToken);
        if (stored is null)
        {
            return Result.Failure<SettingsResult>(Error.NotFound("organization.not_found", "No such organization."));
        }

        var before = SettingsDocument.Read(stored.Json);
        if (!await repository.UpdateSettingsAsync(id, SettingsDocument.Write(command.Settings), expected, clock.UtcNow, cancellationToken))
        {
            return Result.Failure<SettingsResult>(Error.Conflict("settings.stale_version", "The settings were changed by someone else; reload and retry."));
        }

        await outbox.EnqueueAsync(
            EventEnvelope.Create(
                OrganizationEventTypes.SettingsChanged,
                id,
                correlation.Id,
                actor.Actor,
                new OrganizationSettingsChanged(id.Value, command.Settings.SettingsVersion, SettingsDocument.ChangedFields(before, command.Settings)),
                clock),
            cancellationToken);
        return Result.Success(new SettingsResult(command.Settings, expected + 1));
    }
}

/// <summary>Read side of FR-RLM-005 for the current organization; checks the read permission itself because queries do not pass through the command pipeline.</summary>
public sealed class OrganizationSettingsReader(IOrganizationRepository repository, IOrganizationContextAccessor context, IPermissionAuthorizer authorizer, IUnitOfWork unitOfWork)
{
    public async Task<Result<SettingsResult>> GetAsync(CancellationToken cancellationToken)
    {
        var id = context.Current?.OrganizationId ?? throw new OrganizationContextMissingException();
        if (!await authorizer.IsAllowedAsync("organization.settings.read", cancellationToken))
        {
            return Result.Failure<SettingsResult>(Error.Forbidden("authz.denied", "You are not allowed to perform this action."));
        }

        // Read-only unit of work: sets the organization context for the database and ends without a commit.
        await unitOfWork.BeginAsync(cancellationToken);
        try
        {
            var stored = await repository.GetSettingsAsync(id, cancellationToken);
            return stored is null
                ? Result.Failure<SettingsResult>(Error.NotFound("organization.not_found", "No such organization."))
                : Result.Success(new SettingsResult(SettingsDocument.Read(stored.Json), stored.RowVersion));
        }
        finally
        {
            await unitOfWork.RollbackAsync(cancellationToken);
        }
    }
}
