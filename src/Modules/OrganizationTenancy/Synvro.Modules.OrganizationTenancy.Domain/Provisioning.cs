namespace Synvro.Modules.OrganizationTenancy.Domain;

public enum ProvisioningStepState
{
    Pending,
    Done,
    Failed,
    Compensated,
}

public sealed record ProvisioningStep(string Name, ProvisioningStepState State, int Attempts);

/// <summary>
/// The provisioning saga's plan (FR-RLM-002): create rows → keys → defaults → roles → verify → Active. <c>hostname</c> and <c>issuer</c> are module 001's own work and are done
/// when the organization is created; the others are completed by the owning modules through <c>organization.provisioning_step_completed</c>; <c>activate</c> is the saga's last step.
/// </summary>
public static class ProvisioningPlan
{
    public const string Activate = "activate";

    public const int MaxAttempts = 3;

    public static IReadOnlyList<string> All { get; } = ["hostname", "issuer", "keys", "rbac-defaults", "console-client", "notifications-defaults", Activate];

    public static IReadOnlyList<string> CompletedAtCreation { get; } = ["hostname", "issuer"];

    public static bool IsKnown(string? step) => step is not null && All.Contains(step, StringComparer.Ordinal);

    /// <summary>Steps other modules complete (everything except the ones done at creation and <c>activate</c>).</summary>
    public static bool IsExternal(string? step) => IsKnown(step) && step != Activate && !CompletedAtCreation.Contains(step!, StringComparer.Ordinal);

    /// <summary>The organization may become <c>Active</c> only when every step before <c>activate</c> is <c>Done</c>: never with missing keys (AS-RLM-03).</summary>
    public static bool ReadyToActivate(IEnumerable<ProvisioningStep> steps) =>
        All.Where(name => name != Activate).All(name => steps.Any(s => s.Name == name && s.State == ProvisioningStepState.Done));
}
