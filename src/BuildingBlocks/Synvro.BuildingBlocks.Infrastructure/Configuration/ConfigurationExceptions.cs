namespace Synvro.BuildingBlocks.Infrastructure.Configuration;

/// <summary>A configuration problem. Messages name the setting and never contain its value.</summary>
public sealed class ConfigurationException : Exception
{
    public ConfigurationException()
    {
    }

    public ConfigurationException(string message)
        : base(message)
    {
    }

    public ConfigurationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Thrown at start-up when options fail validation; lists the failing settings by name only.</summary>
public sealed class OptionsStartupException : Exception
{
    public OptionsStartupException()
    {
    }

    public OptionsStartupException(string message)
        : base(message)
    {
    }

    public OptionsStartupException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
