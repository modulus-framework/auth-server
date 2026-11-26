namespace Synvro.Architecture.Tests;

/// <summary>
/// FR-AUD-001: one place writes audit records into the outbox. It hands the client's address to the audit store without keeping it in the outbox; a record written any other way would
/// silently have none.
/// </summary>
public sealed class AuditWriterTests
{
    [Fact]
    [Trait("FR", "FR-AUD-001")]
    public void Only_AuditOutbox_writes_audit_records()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Synvro.slnx")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        string[] types = ["audit.recorded", "audit.platform_scope_entered"];
        var offenders = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && Path.GetFileName(f) != "AuditOutbox.cs")
            .Where(f => File.ReadAllText(f) is var text && types.Any(t => text.Contains($"'{t}'", StringComparison.Ordinal) || text.Contains($"\"{t}\"", StringComparison.Ordinal)))
            .Select(Path.GetFileName)
            .ToList();

        Assert.Empty(offenders);
    }
}
