using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Models.ApiKeysViewModels;
using Aiursoft.OllamaGateway.Services;
using Aiursoft.UiStack.Navigation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Aiursoft.OllamaGateway.Authorization;

namespace Aiursoft.OllamaGateway.Controllers;

[Authorize(Policy = AppPermissionNames.CanManageApiKeys)]
public class ApiKeysController(
    TemplateDbContext dbContext,
    UserManager<User> userManager,
    MemoryUsageTracker memoryUsageTracker,
    GlobalSettingsService globalSettingsService,
    IStringLocalizer<ApiKeysController> localizer) : Controller
{
    [RenderInNavBar(
        NavGroupName = "Settings",
        NavGroupOrder = 9998,
        CascadedLinksGroupName = "Personal",
        CascadedLinksIcon = "user",
        CascadedLinksOrder = 1,
        LinkText = "API Keys",
        LinkOrder = 2)]
    [HttpGet]
    public async Task<IActionResult> Index()
    {
        var user = await userManager.GetUserAsync(User);
        var keys = await dbContext.ApiKeys
            .Where(k => k.UserId == user!.Id)
            .OrderByDescending(k => k.CreatedAt)
            .ToListAsync();

        var model = new IndexViewModel
        {
            ApiKeys = keys,
            NewKey = TempData["NewKey"] as string
        };

        foreach (var key in keys)
        {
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
        var user = await userManager.GetUserAsync(User);
        var key = await dbContext.ApiKeys
            .FirstOrDefaultAsync(k => k.Id == id && k.UserId == user!.Id);

        if (key == null)
        {
            return NotFound();
        }

        var model = new UsageViewModel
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
    public IActionResult Create()
    {
        return this.StackView(new CreateViewModel());
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CreateViewModel model)
    {
        if (!ModelState.IsValid)
        {
            return this.StackView(model);
        }

        var user = await userManager.GetUserAsync(User);
        var keyStr = Guid.NewGuid().ToString("N");
        var key = new ApiKey
        {
            Name = model.Name.Trim(),
            Key = keyStr,
            UserId = user!.Id,
            ExpirationTime = DateTime.UtcNow.AddDays(model.ExpirationDays),
            MaxRequests = model.MaxRequests,
            TimeWindowSeconds = model.TimeWindowSeconds,
            RateLimitEnabled = model.RateLimitEnabled,
            RateLimitHang = model.RateLimitHang
        };

        dbContext.ApiKeys.Add(key);
        await dbContext.SaveChangesAsync();

        TempData["NewKey"] = keyStr;
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int id)
    {
        var user = await userManager.GetUserAsync(User);
        var key = await dbContext.ApiKeys
            .FirstOrDefaultAsync(k => k.Id == id && k.UserId == user!.Id);

        if (key == null)
        {
            return NotFound();
        }

        var stats = memoryUsageTracker.GetApiKeyStats(key.Id);
        return this.StackView(new EditViewModel
        {
            Id = key.Id,
            KeyPrefix = key.Key[..Math.Min(4, key.Key.Length)],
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
    public async Task<IActionResult> Edit(EditViewModel model)
    {
        var user = await userManager.GetUserAsync(User);
        var key = await dbContext.ApiKeys
            .FirstOrDefaultAsync(k => k.Id == model.Id && k.UserId == user!.Id);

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
        var user = await userManager.GetUserAsync(User);
        var key = await dbContext.ApiKeys
            .FirstOrDefaultAsync(k => k.Id == id && k.UserId == user!.Id);

        if (key == null)
        {
            return NotFound();
        }

        var stats = memoryUsageTracker.GetApiKeyStats(key.Id);
        return this.StackView(new DeleteViewModel
        {
            Id = key.Id,
            Name = key.Name,
            KeyPrefix = key.Key[..Math.Min(4, key.Key.Length)],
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
        var user = await userManager.GetUserAsync(User);
        var key = await dbContext.ApiKeys
            .FirstOrDefaultAsync(k => k.Id == id && k.UserId == user!.Id);

        if (key != null)
        {
            dbContext.ApiKeys.Remove(key);
            await dbContext.SaveChangesAsync();
            TempData["SuccessMessage"] = "API key revoked.";
        }

        return RedirectToAction(nameof(Index));
    }
}
