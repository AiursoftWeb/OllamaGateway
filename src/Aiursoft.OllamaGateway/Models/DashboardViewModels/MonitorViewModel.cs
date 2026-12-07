using Aiursoft.OllamaGateway.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.OllamaGateway.Models.DashboardViewModels;

public class MonitorViewModel : UiStackLayoutViewModel
{
    public MonitorViewModel()
    {
        PageTitle = "Health Monitor";
    }

    public List<VirtualModel> VirtualModels { get; set; } = [];
    public List<OllamaProvider> Providers { get; set; } = [];

    /// <summary>
    /// Whether the topology diagram includes non-primary fallback paths for Priority Fallback virtual models.
    /// </summary>
    public bool IncludeFallback { get; set; }

    /// <summary>
    /// Set of virtual model names that currently have at least one active inference request.
    /// </summary>
    public HashSet<string> BusyModels { get; set; } = [];

    /// <summary>
    /// Set of physical model (providerId, modelName) that currently have at least one active inference request.
    /// </summary>
    public HashSet<(int providerId, string modelName)> BusyPhysicalModels { get; set; } = [];

    public Dictionary<int, DateTime?> BackendBanStatuses { get; set; } = [];
}
