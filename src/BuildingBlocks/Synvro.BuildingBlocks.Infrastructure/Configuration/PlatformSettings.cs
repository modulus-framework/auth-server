using System.ComponentModel.DataAnnotations;

namespace Synvro.BuildingBlocks.Infrastructure.Configuration;

/// <summary>PostgreSQL settings. The hosts connect as <c>synvro_app</c>; only the migrator uses <see cref="MigratorConnectionString"/>.</summary>
public sealed class DatabaseSettings
{
    [Required]
    public string ConnectionString { get; set; } = string.Empty;

    public string? MigratorConnectionString { get; set; }

    public string? AppPassword { get; set; }

    public string? RetentionPassword { get; set; }

    /// <summary>Migrator only: go on when it cannot be checked that a role refuses the published password. Never lets through a role seen to accept it.</summary>
    public bool AcceptUncheckedRolePasswords { get; set; }

    /// <summary>Worker only: signs in as <c>synvro_retention</c>.</summary>
    public string? RetentionConnectionString { get; set; }
}

public sealed class ValkeySettings
{
    [Required]
    public string Host { get; set; } = string.Empty;

    [Range(1, 65535)]
    public int Port { get; set; } = 6379;

    public string? Password { get; set; }
}

public sealed class OpenBaoSettings
{
    [Required]
    [Url]
    public string Address { get; set; } = string.Empty;

    public string? Token { get; set; }
}
