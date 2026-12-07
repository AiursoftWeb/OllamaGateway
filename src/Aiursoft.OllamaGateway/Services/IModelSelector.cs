using Aiursoft.OllamaGateway.Entities;

namespace Aiursoft.OllamaGateway.Services;

public interface IModelSelector
{
    VirtualModelBackend? SelectBackend(
        VirtualModel virtualModel,
        Func<VirtualModelBackend, bool>? eligibility = null);
    void ReportSuccess(int backendId);
    void ReportFailure(int backendId);
    void ReportImmediateFailure(int backendId, TimeSpan? retryAfter = null);
    void UnbanBackend(int backendId);
    DateTime? GetBanUntil(int backendId);
}
