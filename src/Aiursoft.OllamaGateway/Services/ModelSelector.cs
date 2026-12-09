using System.Collections.Concurrent;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.Scanner.Abstractions;

namespace Aiursoft.OllamaGateway.Services;

public class ModelSelector(TimeProvider? clock = null) : IModelSelector, ISingletonDependency
{
    private const int MaxBanMinutes = 1440;
    private const int ImmediateBanInitialFailureCount = 4; // 5^(4-3) = 5 minutes
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<int, int> _roundRobinStates = new();
    private readonly ConcurrentDictionary<int, (int FailureCount, DateTime? BanUntil)> _circuitBreakerStates = new();

    private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    public VirtualModelBackend? SelectBackend(
        VirtualModel virtualModel,
        Func<VirtualModelBackend, bool>? eligibility = null)
    {
        var utcNow = UtcNow;
        var backends = virtualModel.VirtualModelBackends
            .Where(b => b.Enabled && (b.IsHealthy || b.IsReady))
            .Where(b => !_circuitBreakerStates.TryGetValue(b.Id, out var state) || state.BanUntil == null || state.BanUntil < utcNow)
            .Where(b => eligibility == null || eligibility(b))
            .ToList();

        if (backends.Count == 0) return null;

        return virtualModel.SelectionStrategy switch
        {
            SelectionStrategy.PriorityFallback => PriorityFallback(backends),
            SelectionStrategy.IfBusyFallback => PriorityFallback(backends),
            SelectionStrategy.WeightedRandom => GetWeightedRandom(backends),
            SelectionStrategy.RoundRobin => GetRoundRobin(virtualModel.Id, backends),
            _ => PriorityFallback(backends)
        };
    }

    private static VirtualModelBackend? PriorityFallback(List<VirtualModelBackend> backends)
    {
        VirtualModelBackend? best = null;
        foreach (var b in backends)
        {
            if (best == null ||
                b.Priority < best.Priority ||
                (b.Priority == best.Priority && b.Id < best.Id))
            {
                best = b;
            }
        }
        return best;
    }

    public void ReportSuccess(int backendId)
    {
        _circuitBreakerStates.TryRemove(backendId, out _);
    }

    public void ReportFailure(int backendId)
    {
        var utcNow = UtcNow;
        _circuitBreakerStates.AddOrUpdate(
            backendId,
            _ => (1, null),
            (_, current) =>
            {
                var newCount = current.FailureCount + 1;
                DateTime? banUntil = current.BanUntil;

                if (newCount >= 3)
                {
                    var minutesToBan = ComputeBackoffMinutes(newCount);
                    banUntil = utcNow.AddMinutes(minutesToBan);
                }

                return (newCount, banUntil);
            }
        );
    }

    public void ReportImmediateFailure(int backendId, TimeSpan? retryAfter = null)
    {
        var utcNow = UtcNow;
        TimeSpan? boundedRetryAfter = null;
        if (retryAfter.HasValue && retryAfter.Value > TimeSpan.Zero)
        {
            var maxDuration = TimeSpan.FromMinutes(MaxBanMinutes);
            boundedRetryAfter = retryAfter.Value > maxDuration ? maxDuration : retryAfter.Value;
        }

        _circuitBreakerStates.AddOrUpdate(
            backendId,
            _ =>
            {
                var defaultBan = TimeSpan.FromMinutes(ComputeBackoffMinutes(ImmediateBanInitialFailureCount));
                var duration = boundedRetryAfter.HasValue && boundedRetryAfter.Value > defaultBan
                    ? boundedRetryAfter.Value
                    : defaultBan;
                return (ImmediateBanInitialFailureCount, utcNow.Add(duration));
            },
            (_, current) =>
            {
                // If already banned (e.g. concurrent in-flight requests from the same burst),
                // avoid double-escalating backoff; only extend if upstream gave a later reset time.
                if (current.BanUntil.HasValue && current.BanUntil.Value > utcNow)
                {
                    if (boundedRetryAfter.HasValue)
                    {
                        var candidateBanUntil = utcNow.Add(boundedRetryAfter.Value);
                        if (candidateBanUntil > current.BanUntil.Value)
                            return (current.FailureCount, candidateBanUntil);
                    }
                    return current;
                }

                var newCount = Math.Max(current.FailureCount + 1, ImmediateBanInitialFailureCount);
                var defaultBan = TimeSpan.FromMinutes(ComputeBackoffMinutes(newCount));
                var duration = boundedRetryAfter.HasValue && boundedRetryAfter.Value > defaultBan
                    ? boundedRetryAfter.Value
                    : defaultBan;
                return (newCount, utcNow.Add(duration));
            }
        );
    }

    private static int ComputeBackoffMinutes(int failureCount)
    {
        // Stepped exponential backoff: 5^(n-3) minutes, capped at 24 hours (1440 minutes).
        // n=3 -> 1 min, n=4 -> 5 min, n=5 -> 25 min, n=6 -> 125 min, n=7 -> 625 min, n>=8 -> 1440 min.
        var exponent = Math.Min(Math.Max(failureCount - 3, 0), 5);
        var minutesToBan = (int)Math.Pow(5, exponent);
        return Math.Min(minutesToBan, MaxBanMinutes);
    }

    public void UnbanBackend(int backendId)
    {
        _circuitBreakerStates.TryRemove(backendId, out _);
    }

    public DateTime? GetBanUntil(int backendId)
    {
        if (_circuitBreakerStates.TryGetValue(backendId, out var state))
        {
            if (state.BanUntil > UtcNow)
            {
                return state.BanUntil;
            }
        }
        return null;
    }

    private VirtualModelBackend GetWeightedRandom(List<VirtualModelBackend> backends)
    {
        var totalWeight = backends.Sum(b => b.Weight);
        if (totalWeight <= 0) return backends.First();

        var random = Random.Shared.Next(0, totalWeight);
        var current = 0;
        foreach (var backend in backends)
        {
            current += backend.Weight;
            if (random < current)
            {
                return backend;
            }
        }

        return backends.First();
    }

    private VirtualModelBackend GetRoundRobin(int virtualModelId, List<VirtualModelBackend> backends)
    {
        var index = _roundRobinStates.AddOrUpdate(
            virtualModelId,
            _ => 0,
            (_, current) => (current + 1) % backends.Count
        );

        if (index >= backends.Count)
        {
            index = 0;
            _roundRobinStates[virtualModelId] = 0;
        }

        return backends[index];
    }
}
