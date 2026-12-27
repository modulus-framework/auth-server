namespace Synvro.Modules.ManagementApi.Domain;

/// <summary>How a failed delivery is tried again (AS-API-07): exponential backoff from 30 seconds, four times longer each time, at most 6 hours; 8 attempts, then dead-lettered.</summary>
public static class WebhookRetry
{
    public const int MaxAttempts = 8;

    private static readonly TimeSpan Longest = TimeSpan.FromHours(6);

    /// <summary>Null when <paramref name="attempts"/> was the last one.</summary>
    public static TimeSpan? DelayAfter(int attempts)
    {
        if (attempts >= MaxAttempts)
        {
            return null;
        }

        var delay = TimeSpan.FromSeconds(30 * Math.Pow(4, Math.Max(attempts, 1) - 1));
        return delay < Longest ? delay : Longest;
    }
}
