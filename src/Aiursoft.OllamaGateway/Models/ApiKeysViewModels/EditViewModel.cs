using System.Diagnostics.CodeAnalysis;
using System.ComponentModel.DataAnnotations;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.OllamaGateway.Models.ApiKeysViewModels;

[ExcludeFromCodeCoverage]
public class EditViewModel : UiStackLayoutViewModel
{
    public EditViewModel()
    {
        PageTitle = "Edit API Key";
    }

    [Required]
    public int Id { get; set; }

    public string KeyPrefix { get; set; } = string.Empty;
    public string? CreatorDisplayName { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastUsed { get; set; }
    public long TotalCalls { get; set; }

    [Required]
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    [Required]
    public DateTime ExpirationTime { get; set; }

    public int MaxRequests { get; set; }
    public int TimeWindowSeconds { get; set; }
    public bool RateLimitEnabled { get; set; }
    public bool RateLimitHang { get; set; }
}
