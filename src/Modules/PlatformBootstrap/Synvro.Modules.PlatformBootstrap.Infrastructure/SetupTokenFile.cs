using Synvro.Modules.PlatformBootstrap.Application.Setup;

namespace Synvro.Modules.PlatformBootstrap.Infrastructure;

/// <summary>
/// FR-PLT-001, AS-PLT-17: the setup token in a file <c>setup-token</c> of mode 0600 inside a directory of mode 0700 (<c>Platform:SetupTokenDirectory</c>). An existing file is never
/// overwritten. The directory must not be part of any backup; in a container it is on an in-memory file system. Systems without Unix file modes are refused unless
/// <paramref name="allowWithoutUnixModes"/> (the Development environment), because the file could not be restricted.
/// </summary>
public sealed class SetupTokenFile(string? directory, bool allowWithoutUnixModes) : ISetupTokenDelivery
{
    private const string FileName = "setup-token";

    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string? _directory = string.IsNullOrWhiteSpace(directory) ? null : Path.GetFullPath(directory);

    public string Location => _directory is null ? string.Empty : Path.Combine(_directory, FileName);

    public SetupTokenDeliveryCheck Check()
    {
        if (_directory is null)
        {
            return Unavailable("Platform:SetupTokenDirectory is not set.");
        }

        if (OperatingSystem.IsWindows())
        {
            if (!allowWithoutUnixModes)
            {
                return Unavailable("This system has no Unix file modes, so the token file cannot be restricted. Run the web host on Linux.");
            }
        }
        else if (Directory.Exists(_directory) && (new DirectoryInfo(_directory).LinkTarget is not null || File.GetUnixFileMode(_directory) != PrivateDirectory))
        {
            return Unavailable($"{_directory} must be a real directory of mode 0700.");
        }

        // Also a link or anything else at that path: nothing there is ever replaced.
        return Path.Exists(Location)
            ? new SetupTokenDeliveryCheck(SetupTokenDeliveryState.Waiting, "A setup token file is already there.")
            : new SetupTokenDeliveryCheck(SetupTokenDeliveryState.Ready, null);

        static SetupTokenDeliveryCheck Unavailable(string detail) => new(SetupTokenDeliveryState.Unavailable, detail);
    }

    /// <summary>Writes under a temporary name and then renames without overwriting, so a reader never sees a partial token.</summary>
    public async Task DeliverAsync(string token, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var check = Check();
        if (check.State == SetupTokenDeliveryState.Unavailable)
        {
            throw new InvalidOperationException(check.Detail);
        }

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_directory!);
        }
        else
        {
            Directory.CreateDirectory(_directory!, PrivateDirectory);
        }

        var temporary = Path.Combine(_directory!, $".{FileName}.{Guid.NewGuid():N}");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = PrivateFile;
        }

        try
        {
            await using (var stream = new FileStream(temporary, options))
            await using (var writer = new StreamWriter(stream))
            {
                await writer.WriteAsync(token.AsMemory(), cancellationToken);
            }

            File.Move(temporary, Location, overwrite: false);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>
    /// Takes the token: the file is renamed first, so only one caller can get it, then read and deleted. Null when there is none. A link is refused.
    /// </summary>
    public string? Take()
    {
        if (_directory is null || !File.Exists(Location) || new FileInfo(Location).LinkTarget is not null)
        {
            return null;
        }

        var claimed = Path.Combine(_directory, $".{FileName}.taken.{Guid.NewGuid():N}");
        try
        {
            File.Move(Location, claimed, overwrite: false);
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        try
        {
            return File.ReadAllText(claimed).Trim();
        }
        finally
        {
            File.Delete(claimed);
        }
    }
}

/// <summary>The operator command <c>setup-token</c> of the web host: prints the waiting token once, to standard output only, and removes the file. Exit code 1 when there is none.</summary>
public static class SetupTokenCommand
{
    public const string Name = "setup-token";

    public static int Run(SetupTokenFile file, TextWriter output, TextWriter errors)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(errors);
        string? token;
        try
        {
            token = file.Take();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.WriteLine($"The setup token file could not be read ({ex.GetType().Name}). Run this command as the account of the web host.");
            return 1;
        }

        if (string.IsNullOrEmpty(token))
        {
            errors.WriteLine("No setup token is waiting. While setup is open, restarting the web host issues a new one; once setup is completed there is none.");
            return 1;
        }

        output.WriteLine(token);
        errors.WriteLine("The file is removed. The token is valid for 30 minutes from when it was issued. Give it to the first owner over an approved channel.");
        return 0;
    }
}
