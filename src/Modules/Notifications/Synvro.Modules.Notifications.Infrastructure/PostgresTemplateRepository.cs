using Npgsql;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;

namespace Synvro.Modules.Notifications.Infrastructure;

/// <summary>Runs as <c>synvro_app</c> with <c>app.organization_id</c> set per transaction (RLS).</summary>
public sealed class PostgresTemplateRepository(NpgsqlDataSource dataSource) : ITemplateRepository
{
    public async Task<StoredTemplate?> FindCurrentAsync(Guid organizationId, string key, string locale, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, tx, organizationId, cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "SELECT v.version, v.subject, v.body_html, v.body_text FROM notify.templates t JOIN notify.template_versions v ON v.template_id = t.id AND v.version = t.current_version WHERE t.organization_id = @org AND t.key = @key AND t.locale = @locale",
            connection,
            tx);
        cmd.Parameters.AddWithValue("org", organizationId);
        cmd.Parameters.AddWithValue("key", key);
        cmd.Parameters.AddWithValue("locale", locale);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? new StoredTemplate(r.GetInt32(0), new TemplateContent(r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3))) : null;
    }

    public async Task<int> SaveVersionAsync(Guid organizationId, string key, string locale, TemplateContent content, Guid? actorId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        await SetOrganizationAsync(connection, tx, organizationId, cancellationToken);

        // The template row is created or locked first, so two saves of the same template serialize and versions never collide.
        await using var upsert = new NpgsqlCommand(
            "INSERT INTO notify.templates (id, organization_id, key, locale, current_version, created_at, updated_at) VALUES (@id, @org, @key, @locale, 1, @now, @now) ON CONFLICT (organization_id, key, locale) DO UPDATE SET current_version = notify.templates.current_version + 1, updated_at = @now, row_version = notify.templates.row_version + 1 RETURNING id, current_version",
            connection,
            tx);
        upsert.Parameters.AddWithValue("id", Guid.CreateVersion7());
        upsert.Parameters.AddWithValue("org", organizationId);
        upsert.Parameters.AddWithValue("key", key);
        upsert.Parameters.AddWithValue("locale", locale);
        upsert.Parameters.AddWithValue("now", now);
        Guid templateId;
        int version;
        await using (var r = await upsert.ExecuteReaderAsync(cancellationToken))
        {
            await r.ReadAsync(cancellationToken);
            templateId = r.GetGuid(0);
            version = r.GetInt32(1);
        }

        await using var insert = new NpgsqlCommand(
            "INSERT INTO notify.template_versions (template_id, organization_id, version, subject, body_html, body_text, created_by, created_at) VALUES (@tid, @org, @version, @subject, @html, @text, @by, @now)",
            connection,
            tx);
        insert.Parameters.AddWithValue("tid", templateId);
        insert.Parameters.AddWithValue("org", organizationId);
        insert.Parameters.AddWithValue("version", version);
        insert.Parameters.AddWithValue("subject", content.Subject);
        insert.Parameters.AddWithValue("html", content.BodyHtml);
        insert.Parameters.Add(new NpgsqlParameter("text", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)content.BodyText ?? DBNull.Value });
        insert.Parameters.Add(new NpgsqlParameter("by", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)actorId ?? DBNull.Value });
        insert.Parameters.AddWithValue("now", now);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return version;
    }

    private static async Task SetOrganizationAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var setup = new NpgsqlCommand("SELECT set_config('app.organization_id', @org, true)", connection, tx);
        setup.Parameters.AddWithValue("org", organizationId.ToString());
        await setup.ExecuteNonQueryAsync(cancellationToken);
    }
}

public sealed class TemplateStore(ITemplateRepository repository, TimeProvider clock) : ITemplateStore
{
    public async Task<SavedTemplate?> GetAsync(Guid organizationId, string key, string locale, CancellationToken cancellationToken)
    {
        var normalized = TemplateRules.NormalizeLocale(locale);
        if (normalized is null || !TemplateRules.IsKnownKey(key))
        {
            return null;
        }

        if (await repository.FindCurrentAsync(organizationId, key, normalized, cancellationToken) is { } own)
        {
            return new SavedTemplate(key, normalized, own.Version, own.Content, IsSystem: false);
        }

        return SystemTemplates.Find(key, normalized) is { } system ? new SavedTemplate(key, normalized, 0, system, IsSystem: true) : null;
    }

    public async Task<TemplateSaveResult> SaveAsync(Guid organizationId, string key, string locale, TemplateContent content, Guid? actorId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var normalized = TemplateRules.NormalizeLocale(locale);
        if (normalized is null)
        {
            return new TemplateSaveResult(null, ["The locale is not a valid language tag."]);
        }

        var errors = TemplateEngine.Validate(key, content);
        if (errors.Count > 0)
        {
            return new TemplateSaveResult(null, errors);
        }

        var version = await repository.SaveVersionAsync(organizationId, key, normalized, content, actorId, clock.GetUtcNow(), cancellationToken);
        return new TemplateSaveResult(new SavedTemplate(key, normalized, version, content, IsSystem: false), []);
    }

    public Task<(TemplatePreview? Preview, IReadOnlyList<string> Errors)> PreviewAsync(string key, TemplateContent content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var errors = TemplateEngine.Validate(key, content);
        if (errors.Count > 0)
        {
            return Task.FromResult<(TemplatePreview?, IReadOnlyList<string>)>((null, errors));
        }

        var allowed = TemplateRules.AllowedVariables(key)!;
        var rendered = TemplateEngine.Render(key, content, allowed.ToDictionary(n => n, n => "sample-" + n, StringComparer.Ordinal));
        return Task.FromResult<(TemplatePreview?, IReadOnlyList<string>)>((new TemplatePreview(rendered.Subject, rendered.BodyHtml, rendered.BodyText), []));
    }
}

/// <summary>The renderer for the delivery worker: tries each locale of <see cref="TemplateRules.LocaleChain"/>, the organization's template before the built-in one, and returns null when nothing matches.</summary>
public sealed class TemplateMessageRenderer(ITemplateRepository repository, IOrganizationDefaultLocale defaultLocale) : IMessageRenderer
{
    public async Task<RenderedMessage?> RenderAsync(Guid organizationId, string templateKey, string locale, IReadOnlyDictionary<string, string> variables, CancellationToken cancellationToken)
    {
        var platformOnly = TemplateRules.IsPlatformOnly(templateKey);
        if (!platformOnly && !TemplateRules.IsKnownKey(templateKey))
        {
            return null;
        }

        var chain = TemplateRules.LocaleChain(locale, await defaultLocale.GetAsync(organizationId, cancellationToken));
        foreach (var candidate in chain)
        {
            var own = platformOnly ? null : await repository.FindCurrentAsync(organizationId, templateKey, candidate, cancellationToken);
            var content = own?.Content ?? SystemTemplates.Find(templateKey, candidate);
            if (content is null)
            {
                continue;
            }

            if (LinkTemplateRules.Check(templateKey, content).Count > 0)
            {
                return null; // a template that could send the link elsewhere is never sent, also one saved before the rule (AS-NTF-10)
            }

            try
            {
                return TemplateEngine.Render(templateKey, content, variables);
            }
            catch (TemplateRejectedException)
            {
                return null; // a stored template that no longer renders can never succeed on retry
            }
        }

        return null;
    }
}

internal sealed class NoOrganizationDefaultLocale : IOrganizationDefaultLocale
{
    public Task<string?> GetAsync(Guid organizationId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}
