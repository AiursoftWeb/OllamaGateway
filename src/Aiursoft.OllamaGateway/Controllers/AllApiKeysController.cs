using Aiursoft.OllamaGateway.Authorization;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Models.ApiKeysViewModels;
using Aiursoft.OllamaGateway.Services;
using Aiursoft.UiStack.Navigation;
using AllApiKeysIndexViewModel = Aiursoft.OllamaGateway.Models.AllApiKeysViewModels.IndexViewModel;
using ApiKeysDeleteViewModel = Aiursoft.OllamaGateway.Models.ApiKeysViewModels.DeleteViewModel;
using ApiKeysEditViewModel = Aiursoft.OllamaGateway.Models.ApiKeysViewModels.EditViewModel;
using ApiKeysUsageViewModel = Aiursoft.OllamaGateway.Models.ApiKeysViewModels.UsageViewModel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.OllamaGateway.Controllers;

[Authorize(Policy = AppPermissionNames.CanManageAnyApiKey)]
public class AllApiKeysController(
    TemplateDbContext dbContext,
    MemoryUsageTracker memoryUsageTracker,
    GlobalSettingsService globalSettingsService,
    IStringLocalizer<AllApiKeysController> localizer) : Controller
{
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Directory",
        CascadedLinksIcon = "users",
        CascadedLinksOrder = 9998,
        LinkText = "All API Keys",
        LinkOrder = 4)]
    [HttpGet]
    public async Task<IActionResult> Index()
    {
        var keys = await dbContext.ApiKeys
            .Include(k => k.User)
            .OrderByDescending(k => k.CreatedAt)
            .ToListAsync();

        var model = new AllApiKeysIndexViewModel
        {
            ApiKeys = keys
        };

        foreach (var key in keys)
        {
            model.CreatorDisplayNames[key.Id] = key.User?.DisplayName ?? "Unknown";

            var stats = memoryUsageTracker.GetApiKeyStats(key.Id);
            model.LastUsedTimes[key.Id] = stats.LastUsed;
            model.TotalCalls[key.Id] = stats.TotalCalls;

            var breakdown = memoryUsageTracker.GetApiKeyModelBreakdown(key.Id);
            if (breakdown.Count > 0)
            {
                var topModel = breakdown.First();
                model.TopModels[key.Id] = topModel.Key;
                var totalInMemory = breakdown.Values.Sum();
                model.TopModelPercentages[key.Id] = totalInMemory > 0
                    ? (double)topModel.Value / totalInMemory * 100.0
                    : 0;
            }
        }

        return this.StackView(model);
    }

    [HttpGet]
    public async Task<IActionResult> Usage(int id)
    {
        var key = await dbContext.ApiKeys
            .Include(k => k.User)
            .FirstOrDefaultAsync(k => k.Id == id);

        if (key == null)
        {
            return NotFound();
        }

        var model = new ApiKeysUsageViewModel
        {
            ApiKey = key.Key[..4] + "...",
            ApiKeyName = key.Name,
            BaseUrl = $"{Request.Scheme}://{Request.Host}",
            DefaultChatModel = await globalSettingsService.GetDefaultChatModelAsync(),
            DefaultEmbeddingModel = await globalSettingsService.GetDefaultEmbeddingModelAsync()
        };

        return this.StackView(model);
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int id)
    {
        var key = await dbContext.ApiKeys
            .Include(k => k.User)
            .FirstOrDefaultAsync(k => k.Id == id);

        if (key == null)
        {
            return NotFound();
        }

        var stats = memoryUsageTracker.GetApiKeyStats(key.Id);
        return this.StackView(new ApiKeysEditViewModel
        {
            Id = key.Id,
            KeyPrefix = key.Key[..Math.Min(4, key.Key.Length)],
            CreatorDisplayName = key.User?.DisplayName,
            CreatedAt = key.CreatedAt,
            LastUsed = stats.LastUsed ?? key.LastUsed,
            TotalCalls = stats.TotalCalls,
            Name = key.Name,
            ExpirationTime = key.ExpirationTime,
            MaxRequests = key.MaxRequests,
            TimeWindowSeconds = key.TimeWindowSeconds,
            RateLimitEnabled = key.RateLimitEnabled,
            RateLimitHang = key.RateLimitHang
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(ApiKeysEditViewModel model)
    {
        var key = await dbContext.ApiKeys
            .Include(k => k.User)
            .FirstOrDefaultAsync(k => k.Id == model.Id);

        if (key == null)
        {
            return NotFound();
        }

        var utcExpiration = model.ExpirationTime.Kind switch
        {
            DateTimeKind.Utc => model.ExpirationTime,
            DateTimeKind.Local => model.ExpirationTime.ToUniversalTime(),
            _ => DateTime.SpecifyKind(model.ExpirationTime, DateTimeKind.Utc)
        };

        if (model.ExpirationTime != default &&
            utcExpiration > DateTime.UtcNow.AddDays(CreateViewModel.MaxExpirationDays).AddMinutes(5))
        {
            ModelState.AddModelError(nameof(model.ExpirationTime),
                localizer["Expiration cannot be more than 100 years from now."]);
        }

        if (!ModelState.IsValid)
        {
            var stats = memoryUsageTracker.GetApiKeyStats(key.Id);
            model.KeyPrefix = key.Key[..Math.Min(4, key.Key.Length)];
            model.CreatorDisplayName = key.User?.DisplayName;
            model.CreatedAt = key.CreatedAt;
            model.LastUsed = stats.LastUsed ?? key.LastUsed;
            model.TotalCalls = stats.TotalCalls;
            return this.StackView(model);
        }

        key.Name = model.Name.Trim();
        if (model.ExpirationTime != default)
        {
            key.ExpirationTime = utcExpiration;
        }
        key.MaxRequests = model.MaxRequests;
        key.TimeWindowSeconds = model.TimeWindowSeconds;
        key.RateLimitEnabled = model.RateLimitEnabled;
        key.RateLimitHang = model.RateLimitHang;
        await dbContext.SaveChangesAsync();

        TempData["SuccessMessage"] = "API key updated.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Delete(int id)
    {
        var key = await dbContext.ApiKeys
            .Include(k => k.User)
            .FirstOrDefaultAsync(k => k.Id == id);

        if (key == null)
        {
            return NotFound();
        }

        var stats = memoryUsageTracker.GetApiKeyStats(key.Id);
        return this.StackView(new ApiKeysDeleteViewModel
        {
            Id = key.Id,
            Name = key.Name,
            KeyPrefix = key.Key[..Math.Min(4, key.Key.Length)],
            CreatorDisplayName = key.User?.DisplayName,
            CreatedAt = key.CreatedAt,
            ExpirationTime = key.ExpirationTime,
            LastUsed = stats.LastUsed ?? key.LastUsed,
            TotalCalls = stats.TotalCalls
        });
    }

    [HttpPost, ActionName(nameof(Delete))]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteConfirmed(int id)
    {
        var key = await dbContext.ApiKeys
            .FirstOrDefaultAsync(k => k.Id == id);

        if (key != null)
        {
            dbContext.ApiKeys.Remove(key);
            await dbContext.SaveChangesAsync();
            TempData["SuccessMessage"] = "API key revoked.";
        }

        return RedirectToAction(nameof(Index));
    }
}
