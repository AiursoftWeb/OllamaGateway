using System.Diagnostics.CodeAnalysis;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.OllamaGateway.Models.ApiKeysViewModels;

[ExcludeFromCodeCoverage]
public class DeleteViewModel : UiStackLayoutViewModel
{
    public DeleteViewModel()
    {
        PageTitle = "Revoke API Key";
    }

    public int Id { get; set; }
    public required string Name { get; set; }
    public required string KeyPrefix { get; set; }
    public string? CreatorDisplayName { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpirationTime { get; set; }
    public DateTime? LastUsed { get; set; }
    public long TotalCalls { get; set; }
}
