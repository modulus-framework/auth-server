using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Synvro.Modules.Audit.Application;

namespace Synvro.Modules.Audit.Infrastructure;

/// <summary>
/// <c>Audit:Anchors:Directory</c>: where the daily anchors go (owner decision 2026-11-27). The Worker writes there and the web host reads. The operator mounts it from other storage that
/// refuses changes and removal; the software cannot tell whether it does. Null: no anchors.
/// </summary>
public sealed record AuditAnchorOptions
{
    public const string Setting = "Audit:Anchors:Directory";

    public AuditAnchorOptions(string? directory)
    {
        Directory = string.IsNullOrWhiteSpace(directory) ? null : directory;
        if (Directory is not null && !Path.IsPathFullyQualified(Directory))
        {
            throw new InvalidOperationException($"Setting '{Setting}' must be an absolute path.");
        }
    }

    public string? Directory { get; }
}

/// <summary>One file per chain and day, <c>{scope}_{yyyy-MM-dd}.json</c>. A file is created once and never replaced.</summary>
internal sealed partial class AnchorFolder(AuditAnchorOptions options, ILogger logger) : IAnchorReader
{
    private const int MaxBytes = 4096;
    private const string DayFormat = "yyyy-MM-dd";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Content(int Version, string? Scope, string? Day, long LastSeq, string? Hash);

    private static string NameOf(string scope, DateOnly day) => $"{scope}_{day.ToString(DayFormat, CultureInfo.InvariantCulture)}.json";

    public async Task<AnchorFiles> ReadAsync(string scope, CancellationToken cancellationToken)
    {
        if (options.Directory is not { } directory)
        {
            return AnchorFiles.Unavailable;
        }

        try
        {
            var anchors = new List<AuditAnchor>();
            var unreadable = 0;
            foreach (var path in Directory.EnumerateFiles(directory, scope + "_*.json"))
            {
                if (await ParseAsync(path, scope, cancellationToken) is { } anchor)
                {
                    anchors.Add(anchor);
                }
                else
                {
                    unreadable++;
                    LogUnreadable(logger, Path.GetFileName(path));
                }
            }

            return new AnchorFiles(true, anchors, unreadable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogUnavailable(logger, ex.GetType().Name);
            return AnchorFiles.Unavailable;
        }
    }

    /// <summary>The chains that have a file here: they are checked even when nothing of them is left in the database. Null when the folder cannot be listed.</summary>
    public IReadOnlyCollection<string>? Scopes()
    {
        if (options.Directory is not { } directory)
        {
            return null;
        }

        try
        {
            return Directory.EnumerateFiles(directory, "*_*.json")
                .Select(path => Path.GetFileName(path).Split('_')[0])
                .Where(scope => scope == AuditChains.Platform || Guid.TryParseExact(scope, "D", out _))
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogUnavailable(logger, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Null unless the file holds the anchor of the chain and day its name says.</summary>
    private static async Task<AuditAnchor?> ParseAsync(string path, string scope, CancellationToken cancellationToken)
    {
        if (new FileInfo(path).Length > MaxBytes)
        {
            return null;
        }

        try
        {
            var content = JsonSerializer.Deserialize<Content>(await File.ReadAllBytesAsync(path, cancellationToken), Json);
            return content is { Version: 1, LastSeq: > 0, Hash: { Length: 64 } hash }
                && content.Scope == scope
                && DateOnly.TryParseExact(content.Day, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                && Path.GetFileName(path) == NameOf(scope, day)
                    ? new AuditAnchor(scope, day, content.LastSeq, hash)
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The anchor kept for that chain and day, or null when there is no file.</summary>
    public async Task<(bool Exists, AuditAnchor? Anchor)> FindAsync(string scope, DateOnly day, CancellationToken cancellationToken)
    {
        var path = Path.Combine(Root(), NameOf(scope, day));
        return File.Exists(path) ? (true, await ParseAsync(path, scope, cancellationToken)) : (false, null);
    }

    public async Task WriteAsync(AuditAnchor anchor, DateTimeOffset createdAt, CancellationToken cancellationToken)
    {
        var path = Path.Combine(Root(), NameOf(anchor.Scope, anchor.Day));
        var temporary = Path.Combine(Root(), $".{Guid.NewGuid():N}.tmp");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new { version = 1, scope = anchor.Scope, day = anchor.Day.ToString(DayFormat, CultureInfo.InvariantCulture), lastSeq = anchor.LastSeq, hash = anchor.Hash, createdAt }, Json);
        try
        {
            // Written whole under another name first: a half-written anchor would read as tampering.
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: false);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>The folder must already be there: creating it would keep the copies on this machine when the mount is missing.</summary>
    public string Root() =>
        options.Directory is { } directory && Directory.Exists(directory)
            ? directory
            : throw new DirectoryNotFoundException($"The folder of setting '{AuditAnchorOptions.Setting}' does not exist.");

    [LoggerMessage(EventId = 60, Level = LogLevel.Error, Message = "Audit anchor file {File} does not hold the anchor its name says")]
    private static partial void LogUnreadable(ILogger logger, string file);

    [LoggerMessage(EventId = 61, Level = LogLevel.Error, Message = "The audit anchors cannot be read: {ErrorType}")]
    private static partial void LogUnavailable(ILogger logger, string errorType);
}
