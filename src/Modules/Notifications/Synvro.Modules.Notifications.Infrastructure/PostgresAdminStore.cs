using System.Globalization;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using Synvro.BuildingBlocks.Infrastructure.Persistence;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;

namespace Synvro.Modules.Notifications.Infrastructure;

/// <summary>
/// Admin persistence on the request's unit of work (<see cref="IDbSession"/>): RLS already confines every statement to the caller's organization, and the audit event
/// written by the command pipeline shares the transaction.
/// </summary>
public sealed class PostgresAdminStore(IDbSession session) : INotificationAdminStore
{
    public async Task<EmailSettingsDto?> GetEmailSettingsAsync(CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT host, port, security, username, password_ref, from_address, from_name, enabled, row_version FROM notify.email_settings");
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        return await r.ReadAsync(cancellationToken) ? Read(r) : null;
    }

    public async Task<(UpsertOutcome Outcome, EmailSettingsDto? Settings)> UpsertEmailSettingsAsync(EmailSettingsDto settings, int? ifMatch, CancellationToken cancellationToken)
    {
        var existing = await GetEmailSettingsAsync(cancellationToken);
        if (existing is null)
        {
            await using var insert = Command("INSERT INTO notify.email_settings (organization_id, host, port, security, username, password_ref, from_address, from_name, enabled) VALUES (NULLIF(current_setting('app.organization_id', true), '')::uuid, @host, @port, @security, @username, @pw, @from, @name, @enabled) RETURNING host, port, security, username, password_ref, from_address, from_name, enabled, row_version");
            Bind(insert, settings);
            await using var r = await insert.ExecuteReaderAsync(cancellationToken);
            await r.ReadAsync(cancellationToken);
            return (UpsertOutcome.Saved, Read(r));
        }

        if (ifMatch is not { } expected)
        {
            return (UpsertOutcome.IfMatchRequired, null);
        }

        await using var update = Command("UPDATE notify.email_settings SET host = @host, port = @port, security = @security, username = @username, password_ref = @pw, from_address = @from, from_name = @name, enabled = @enabled, row_version = row_version + 1 WHERE row_version = @expected RETURNING host, port, security, username, password_ref, from_address, from_name, enabled, row_version");
        Bind(update, settings);
        update.Parameters.AddWithValue("expected", expected);
        await using var reader = await update.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (UpsertOutcome.Saved, Read(reader)) : (UpsertOutcome.Stale, null);
    }

    public async Task<DeliveryPage> ListDeliveriesAsync(string? status, int limit, string? cursor, CancellationToken cancellationToken)
    {
        DateTimeOffset? afterAt = null;
        Guid? afterId = null;
        if (cursor is not null)
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split('|');
            if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) || !Guid.TryParse(parts[1], out var id))
            {
                throw new FormatException("cursor");
            }

            afterAt = new DateTimeOffset(ticks, TimeSpan.Zero);
            afterId = id;
        }

        // Explicit columns: the sealed payload is never read. The recipient hash is only used to build a short fingerprint.
        await using var cmd = Command("SELECT id, template_key, locale, recipient_hash, status, attempts, next_attempt_at, error, created_at, sent_at FROM notify.deliveries WHERE (@status::text IS NULL OR status = @status) AND (@at::timestamptz IS NULL OR (created_at, id) < (@at, @aid)) ORDER BY created_at DESC, id DESC LIMIT @limit");
        cmd.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Text) { Value = (object?)status ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = (object?)afterAt ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("aid", NpgsqlDbType.Uuid) { Value = (object?)afterId ?? DBNull.Value });
        cmd.Parameters.AddWithValue("limit", limit + 1);
        var items = new List<DeliveryDto>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            var hash = (byte[])r.GetValue(3);
            items.Add(new DeliveryDto(r.GetGuid(0), r.GetString(1), r.GetString(2), Convert.ToHexString(hash.AsSpan(0, Math.Min(6, hash.Length))).ToLowerInvariant(), r.GetString(4), r.GetInt32(5), r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetFieldValue<DateTimeOffset>(8), r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9)));
        }

        string? next = null;
        if (items.Count > limit)
        {
            items.RemoveAt(limit);
            var last = items[^1];
            next = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{last.CreatedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)}|{last.Id}"));
        }

        return new DeliveryPage(items, next);
    }

    public async Task<int?> SaveTemplateVersionAsync(string key, string locale, int expectedVersion, TemplateContent content, Guid? actorId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // One statement decides: of two saves from the same version, one finds no row to change.
        await using var upsert = Command(expectedVersion == 0
            ? "INSERT INTO notify.templates (id, organization_id, key, locale, current_version, created_at, updated_at) VALUES (@id, NULLIF(current_setting('app.organization_id', true), '')::uuid, @key, @locale, 1, @now, @now) ON CONFLICT (organization_id, key, locale) DO NOTHING RETURNING id, current_version, organization_id"
            : "UPDATE notify.templates SET current_version = current_version + 1, updated_at = @now, row_version = row_version + 1 WHERE key = @key AND locale = @locale AND current_version = @expected RETURNING id, current_version, organization_id");
        upsert.Parameters.AddWithValue("id", Guid.CreateVersion7());
        upsert.Parameters.AddWithValue("expected", expectedVersion);
        upsert.Parameters.AddWithValue("key", key);
        upsert.Parameters.AddWithValue("locale", locale);
        upsert.Parameters.AddWithValue("now", now);
        Guid templateId;
        Guid organizationId;
        int version;
        await using (var r = await upsert.ExecuteReaderAsync(cancellationToken))
        {
            if (!await r.ReadAsync(cancellationToken))
            {
                return null;
            }

            templateId = r.GetGuid(0);
            version = r.GetInt32(1);
            organizationId = r.GetGuid(2);
        }

        await using var insert = Command("INSERT INTO notify.template_versions (template_id, organization_id, version, subject, body_html, body_text, created_by, created_at) VALUES (@tid, @org, @version, @subject, @html, @text, @by, @now)");
        insert.Parameters.AddWithValue("tid", templateId);
        insert.Parameters.AddWithValue("org", organizationId);
        insert.Parameters.AddWithValue("version", version);
        insert.Parameters.AddWithValue("subject", content.Subject);
        insert.Parameters.AddWithValue("html", content.BodyHtml);
        insert.Parameters.Add(new NpgsqlParameter("text", NpgsqlDbType.Text) { Value = (object?)content.BodyText ?? DBNull.Value });
        insert.Parameters.Add(new NpgsqlParameter("by", NpgsqlDbType.Uuid) { Value = (object?)actorId ?? DBNull.Value });
        insert.Parameters.AddWithValue("now", now);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        return version;
    }

    public async Task<TemplateDto?> FindTemplateAsync(string key, string locale, CancellationToken cancellationToken)
    {
        await using var cmd = Command("SELECT v.version, v.subject, v.body_html, v.body_text, t.updated_at FROM notify.templates t JOIN notify.template_versions v ON v.template_id = t.id AND v.version = t.current_version WHERE t.key = @key AND t.locale = @locale");
        cmd.Parameters.AddWithValue("key", key);
        cmd.Parameters.AddWithValue("locale", locale);
        await using (var r = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            if (await r.ReadAsync(cancellationToken))
            {
                return new TemplateDto(key, locale, r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetInt32(0), IsSystem: false, UpdatedAt: r.GetFieldValue<DateTimeOffset>(4));
            }
        }

        return SystemTemplates.Find(key, locale) is { } system ? new TemplateDto(key, locale, system.Subject, system.BodyHtml, system.BodyText, 0, IsSystem: true) : null;
    }

    private static EmailSettingsDto Read(NpgsqlDataReader r) =>
        new(r.GetString(0), r.GetInt32(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetBoolean(7), r.GetInt32(8));

    private static void Bind(NpgsqlCommand cmd, EmailSettingsDto s)
    {
        cmd.Parameters.AddWithValue("host", s.Host.Trim());
        cmd.Parameters.AddWithValue("port", s.Port);
        cmd.Parameters.AddWithValue("security", s.Security);
        cmd.Parameters.Add(new NpgsqlParameter("username", NpgsqlDbType.Text) { Value = (object?)s.Username ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("pw", NpgsqlDbType.Text) { Value = (object?)s.PasswordRef ?? DBNull.Value });
        cmd.Parameters.AddWithValue("from", s.FromAddress.Trim());
        cmd.Parameters.Add(new NpgsqlParameter("name", NpgsqlDbType.Text) { Value = (object?)s.FromName ?? DBNull.Value });
        cmd.Parameters.AddWithValue("enabled", s.Enabled);
    }

    private NpgsqlCommand Command(string sql) => new(sql, session.Connection, session.Transaction);
}

public sealed class TemplateSandboxValidator : ITemplateValidator
{
    public IReadOnlyList<string> Validate(string key, TemplateContent content) => TemplateEngine.Validate(key, content);

    public (TemplatePreview? Preview, IReadOnlyList<string> Errors) Preview(string key, TemplateContent content)
    {
        var errors = TemplateEngine.Validate(key, content);
        if (errors.Count > 0)
        {
            return (null, errors);
        }

        var rendered = TemplateEngine.Render(key, content, TemplateRules.AllowedVariables(key)!.ToDictionary(n => n, n => "sample-" + n, StringComparer.Ordinal));
        return (new TemplatePreview(rendered.Subject, rendered.BodyHtml, rendered.BodyText), []);
    }
}
