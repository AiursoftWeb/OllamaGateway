using System.Diagnostics.CodeAnalysis;
using System.ComponentModel.DataAnnotations;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.OllamaGateway.Models.ApiKeysViewModels;

[ExcludeFromCodeCoverage]
public class CreateViewModel : UiStackLayoutViewModel
{
    public const int MaxExpirationDays = 36500;

    public CreateViewModel()
    {
        PageTitle = "Create API Key";
    }

    [Required]
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    [Range(1, MaxExpirationDays)]
    public int ExpirationDays { get; set; } = 365;

    public int MaxRequests { get; set; } = 10;
    public int TimeWindowSeconds { get; set; } = 15;
    public bool RateLimitEnabled { get; set; }
    public bool RateLimitHang { get; set; } = true;
}
