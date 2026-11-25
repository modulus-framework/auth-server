using Npgsql;
using Synvro.Modules.Notifications.Application;
using Synvro.Modules.Notifications.Contracts;
using Synvro.Modules.Notifications.Infrastructure;

namespace Synvro.Isolation.Tests;

/// <summary>FR-NTF-003 on PostgreSQL: versioned immutable templates, rejected drafts never stored, organizations never see each other's templates.</summary>
[Collection("postgres")]
[Trait("Category", "Isolation")]
public class NotificationsTemplatesTests(PostgresFixture pg)
{
    private TemplateStore Store() => new TemplateStore(new PostgresTemplateRepository(pg.App), TimeProvider.System);

    private static TemplateContent Content(string subject) => new(subject, "<p>{{ link }}</p>", "{{ link }}");

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    [Trait("AS", "AS-NTF-04")]
    public async Task A_rejected_template_is_not_stored_and_a_valid_one_gets_the_next_version_each_time()
    {
        var org = Guid.CreateVersion7();
        var store = Store();

        var bad = await store.SaveAsync(org, TemplateKeys.Reset, "en", new TemplateContent("s", "{{ secret }}", null), null, default);
        Assert.False(bad.Succeeded);
        Assert.Equal(0, await CountAsync(org));

        Assert.Equal(1, (await store.SaveAsync(org, TemplateKeys.Reset, "en", Content("one"), Guid.CreateVersion7(), default)).Saved!.Version);
        Assert.Equal(2, (await store.SaveAsync(org, TemplateKeys.Reset, "EN", Content("two"), null, default)).Saved!.Version);
        Assert.Equal("two", (await store.GetAsync(org, TemplateKeys.Reset, "en", default))!.Content.Subject);
        Assert.Equal(2, await CountAsync(org));
    }

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    public async Task Concurrent_saves_never_collide_on_a_version()
    {
        var org = Guid.CreateVersion7();
        var store = Store();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => store.SaveAsync(org, TemplateKeys.Reset, "en", Content("v" + i), null, default)));
        Assert.Equal(Enumerable.Range(1, 8), results.Select(r => r.Saved!.Version).Order());
    }

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    public async Task Without_an_own_template_the_system_template_is_returned_and_organizations_never_see_each_others_templates()
    {
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        var store = Store();
        await store.SaveAsync(a, TemplateKeys.Reset, "fr", Content("Bonjour"), null, default);

        Assert.Equal("Bonjour", (await store.GetAsync(a, TemplateKeys.Reset, "fr", default))!.Content.Subject);
        Assert.Null(await store.GetAsync(b, TemplateKeys.Reset, "fr", default));
        var system = await store.GetAsync(b, TemplateKeys.Reset, "en", default);
        Assert.True(system!.IsSystem);
        Assert.Equal(0, system.Version);
    }

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    public async Task Preview_renders_a_draft_without_storing_it()
    {
        var org = Guid.CreateVersion7();
        var (preview, errors) = await Store().PreviewAsync(TemplateKeys.Reset, Content("Hi {{ user.display_name }}"), default);
        Assert.Empty(errors);
        Assert.Equal("Hi sample-user.display_name", preview!.Subject);
        Assert.Equal(0, await CountAsync(org));
    }

    [Fact]
    [Trait("FR", "FR-NTF-003")]
    public async Task Template_versions_are_append_only_for_the_application_role()
    {
        var org = Guid.CreateVersion7();
        await Store().SaveAsync(org, TemplateKeys.Reset, "en", Content("one"), null, default);
        await using var connection = await pg.App.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('app.organization_id', @o, true)", connection, tx))
        {
            set.Parameters.AddWithValue("o", org.ToString());
            await set.ExecuteNonQueryAsync();
        }

        await using var update = new NpgsqlCommand("UPDATE notify.template_versions SET subject = 'x'", connection, tx);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => update.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
    }

    private async Task<long> CountAsync(Guid org)
    {
        await using var c = await pg.Migrator.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM notify.template_versions WHERE organization_id = @o", c);
        cmd.Parameters.AddWithValue("o", org);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
