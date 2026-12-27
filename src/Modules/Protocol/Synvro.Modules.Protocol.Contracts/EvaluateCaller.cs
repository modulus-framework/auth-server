namespace Synvro.Modules.Protocol.Contracts;

/// <summary>
/// The calling application of the current evaluate-API request (FR-AZ-004), or null when the request carries no evaluate token. Filled by the evaluate bearer middleware of module 007.
/// </summary>
public interface IEvaluateCallerAccessor
{
    Guid? ApplicationId { get; }
}
