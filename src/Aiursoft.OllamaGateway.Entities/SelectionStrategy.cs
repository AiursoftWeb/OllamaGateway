namespace Aiursoft.OllamaGateway.Entities;

public enum SelectionStrategy
{
    PriorityFallback,
    WeightedRandom,
    RoundRobin,
    IfBusyFallback
}
