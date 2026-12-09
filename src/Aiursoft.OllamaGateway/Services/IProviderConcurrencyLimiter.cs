namespace Aiursoft.OllamaGateway.Services;

public interface IProviderConcurrencyLimiter
{
    Task<IAsyncDisposable> AcquireAsync(int providerId, int maxParallelism, CancellationToken cancellationToken);
    IAsyncDisposable? TryAcquire(int providerId, int maxParallelism);
    int GetWaitingCount(int providerId);
    int GetActiveCount(int providerId);
}
