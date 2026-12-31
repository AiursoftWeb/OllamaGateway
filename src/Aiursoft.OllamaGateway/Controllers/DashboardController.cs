using System.Text.Json;
using System.Threading.Channels;
using Aiursoft.AiurObserver;
using Aiursoft.AiurObserver.WebSocket.Server;
using Aiursoft.OllamaGateway.Views.Shared.Components.LiveInference;
using Aiursoft.OllamaGateway.Authorization;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Models.DashboardViewModels;
using Aiursoft.OllamaGateway.Services;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.OllamaGateway.Controllers;

[Authorize(Policy = AppPermissionNames.CanViewSystemContext)]
[LimitPerMin]
public class DashboardController(
    TemplateDbContext dbContext,
    MemoryUsageTracker memoryUsageTracker,
    ActiveRequestTracker activeRequestTracker,
    IModelSelector modelSelector,
    GlobalSettingsService globalSettingsService) : Controller
{
    [HttpGet("Dashboard/traffic-events")]
    public IResult TrafficEvents([FromServices] TrafficJournal journal)
    {
        Response.Headers["X-Accel-Buffering"] = "no";
        return TypedResults.ServerSentEvents(journal.Read(Request.Headers["Last-Event-ID"], HttpContext.RequestAborted));
    }

    [HttpGet("Dashboard/traffic-question")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult TrafficQuestion(Guid requestId, [FromServices] TrafficJournal journal)
    {
        var question = journal.GetQuestion(requestId);
        return question == null ? NotFound() : Json(question);
    }

    [HttpGet("Dashboard/traffic-answer")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IResult TrafficAnswer(Guid requestId, [FromServices] TrafficJournal journal)
    {
        var answer = journal.GetAnswer(requestId);
        return answer == null ? TypedResults.NotFound() : TypedResults.Json(answer, JsonSerializerOptions.Web);
    }

    // NEVER use HostString.FromUriComponent(Uri) here: on .NET 10 it appends explicit :443/:80
    // for default ports and breaks reverse-proxied same-origin comparisons with 403.
    // Always compare exact host, normalized default port (443/80), and non-downgradeable scheme / X-Forwarded-Proto.
    public static bool IsAllowedWebSocketOrigin(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Origin", out var originValues))
        {
            // Non-browser WebSocket clients (e.g. CLI/SDK) may omit Origin.
            return true;
        }

        var rawOrigin = originValues.ToString().Trim();
        if (string.IsNullOrEmpty(rawOrigin))
        {
            return true;
        }

        if (!Uri.TryCreate(rawOrigin, UriKind.Absolute, out var originUri))
        {
            return false;
        }

        var originIsHttps = string.Equals(originUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var originIsHttp = string.Equals(originUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!originIsHttps && !originIsHttp)
        {
            return false;
        }

        if (!request.Host.HasValue ||
            !string.Equals(originUri.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var requestIsSecure = IsRequestSecure(request);
        if (originIsHttps != requestIsSecure)
        {
            return false;
        }

        var defaultPort = requestIsSecure ? 443 : 80;
        var originPort = originUri.IsDefaultPort ? (int?)null : originUri.Port;
        var requestPort = request.Host.Port is { } port && port != defaultPort ? port : (int?)null;
        return originPort == requestPort;
    }

    private static bool IsRequestSecure(HttpRequest request)
    {
        if (string.Equals(request.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(request.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (request.Headers.TryGetValue("X-Forwarded-Proto", out var forwardedProto))
        {
            foreach (var rawValue in forwardedProto)
            {
                if (string.IsNullOrWhiteSpace(rawValue))
                {
                    continue;
                }

                foreach (var segment in rawValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (string.Equals(segment, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(segment, "wss", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    [HttpGet("Dashboard/live-inference.ws")]
    [EnforceWebSocket]
    public async Task LiveInferenceSocket()
    {
        if (!IsAllowedWebSocketOrigin(Request))
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var pusher = await HttpContext.AcceptWebSocketClient();
        // A slow viewer only retains one pending refresh and never delays inference.
        var pending = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        var subscription = activeRequestTracker.Changes.Subscribe(_ =>
        {
            pending.Writer.TryWrite(true);
            return Task.CompletedTask;
        });
        // Subscribe before reading the initial snapshot so concurrent changes are not missed.
        pending.Writer.TryWrite(true);
        var listener = ListenAsync(stop);
        try
        {
            await foreach (var _ in pending.Reader.ReadAllAsync(stop.Token))
            {
                var snapshot = LiveInferenceViewModel.Create(activeRequestTracker);
                await pusher.Send(JsonSerializer.Serialize(snapshot, JsonSerializerOptions.Web), stop.Token);
                if (!pusher.Connected)
                    break;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The viewer disconnected or the server is shutting down.
        }
        finally
        {
            subscription.Unsubscribe();
            pending.Writer.TryComplete();
            await stop.CancelAsync();
            await listener;
        }
        return;

        async Task ListenAsync(CancellationTokenSource lifetime)
        {
            try
            {
                await pusher.Listen(lifetime.Token);
            }
            finally
            {
                await lifetime.CancelAsync();
            }
        }
    }

    [Authorize(Policy = AppPermissionNames.CanViewSystemContext)]
    [RenderInNavBar(
        NavGroupName = "Dashboard",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Monitor",
        CascadedLinksIcon = "monitor",
        CascadedLinksOrder = 1,
        LinkText = "Admin Center",
        LinkOrder = 1)]
    public async Task<IActionResult> Index()
    {
        var activeThreshold = DateTime.UtcNow.AddDays(-30);
        var model = new IndexViewModel
        {
            TotalUsers = await dbContext.Users.CountAsync(),
            ActiveUsers = await dbContext.Users.CountAsync(u => u.CreationTime >= activeThreshold),
            TotalApiKeys = await dbContext.ApiKeys.CountAsync(),
            TotalOllamaProviders = await dbContext.OllamaProviders.CountAsync(),
            TotalVirtualModels = await dbContext.VirtualModels.CountAsync(),
            ChatModelsCount = await dbContext.VirtualModels.CountAsync(m => m.Type == ModelType.Chat),
            EmbeddingModelsCount = await dbContext.VirtualModels.CountAsync(m => m.Type == ModelType.Embedding),

            RecentUsers = await dbContext.Users
                .OrderByDescending(u => u.CreationTime)
                .Take(5)
                .Select(u => new RecentUserStats
                {
                    Email = u.DisplayName,
                    CreationTime = u.CreationTime
                })
                .ToListAsync()
        };

        var providers = await dbContext.OllamaProviders
            .Include(p => p.VirtualModelBackends)
            .ToListAsync();

        model.ProviderStats = providers.Select(p => new ProviderStats
        {
            Name = p.Name,
            ModelCount = p.VirtualModelBackends.Count
        }).ToList();

        // API Key Stats from memory
        var allApiKeyStats = memoryUsageTracker.GetAllApiKeyStats();
        if (allApiKeyStats.Any())
        {
            var topKeyIds = allApiKeyStats.OrderByDescending(x => x.Value.TotalCalls)
                .Take(9)
                .Select(x => x.Key)
                .ToList();

            var topKeysFromDb = await dbContext.ApiKeys
                .Include(a => a.User)
                .Where(a => topKeyIds.Contains(a.Id))
                .ToListAsync();

            model.TopApiKeys = topKeysFromDb.Select(k => new TopApiKeyStats
            {
                Name = k.Name,
                UserName = k.User?.UserName ?? "Unknown",
                UsageCount = allApiKeyStats.TryGetValue(k.Id, out var stat) ? stat.TotalCalls : 0,
                LastUsed = allApiKeyStats.TryGetValue(k.Id, out var stat2) ? stat2.LastUsed : null
            })
            .OrderByDescending(x => x.UsageCount)
            .ToList();
        }

        // Top Virtual Model Stats from DB
        model.TopVirtualModels = await dbContext.VirtualModels
            .Where(v => v.UsageCount > 0)
            .OrderByDescending(v => v.UsageCount)
            .Take(9)
            .Select(v => new TopVirtualModelStats
            {
                ModelName = v.Name,
                UsageCount = v.UsageCount
            })
            .ToListAsync();

        // Physical model call stats from DB
        var physicalUsages = await dbContext.UnderlyingModelUsages
            .Include(u => u.Provider)
            .OrderByDescending(u => u.UsageCount)
            .ToListAsync();

        model.PhysicalModelStats = physicalUsages.Select(u => new PhysicalModelCallStats
        {
            ModelName = u.ModelName,
            ProviderName = u.Provider?.Name ?? "Unknown",
            UsageCount = u.UsageCount
        }).ToList();

        return this.StackView(model);
    }

    [Authorize(Policy = AppPermissionNames.CanViewSystemContext)]
    [RenderInNavBar(
        NavGroupName = "Dashboard",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Monitor",
        CascadedLinksIcon = "monitor",
        CascadedLinksOrder = 1,
        LinkText = "Traffic Visualization",
        LinkOrder = 2)]
    public async Task<IActionResult> Monitor(bool includeFallback = false)
    {
        var virtualModels = await dbContext.VirtualModels
                .Include(v => v.VirtualModelBackends)
                .ThenInclude(b => b.Provider)
                .ToListAsync();

        var model = new MonitorViewModel
        {
            VirtualModels = virtualModels,
            Providers = await dbContext.OllamaProviders.ToListAsync(),
            IncludeFallback = includeFallback,
            BusyModels = activeRequestTracker.GetAll()
                .Where(kv => kv.Value.ActiveCount > 0)
                .Select(kv => kv.Key)
                .ToHashSet(),
            BusyPhysicalModels = activeRequestTracker.GetBusyPhysicalModels(),
            BackendBanStatuses = virtualModels
                .SelectMany(m => m.VirtualModelBackends)
                .ToDictionary(b => b.Id, b => modelSelector.GetBanUntil(b.Id))
        };

        return this.StackView(model);
    }

    [Authorize(Policy = AppPermissionNames.CanViewSystemContext)]
    [RenderInNavBar(
        NavGroupName = "Dashboard",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Monitor",
        CascadedLinksIcon = "monitor",
        CascadedLinksOrder = 1,
        LinkText = "Architecture Guide",
        LinkOrder = 3)]
    public async Task<IActionResult> Guide()
    {
        var defaultChatModelName = await globalSettingsService.GetDefaultChatModelAsync();

        var virtualModel = await dbContext.VirtualModels
            .Include(v => v.VirtualModelBackends)
            .ThenInclude(b => b.Provider)
            .FirstOrDefaultAsync(v => v.Name == defaultChatModelName && v.Type == ModelType.Chat);

        var providers = await dbContext.OllamaProviders
            .OrderBy(p => p.Name)
            .ToListAsync();

        var model = new GuideViewModel
        {
            DefaultChatModelName = defaultChatModelName,
            DefaultVirtualModel = virtualModel,
            Providers = providers,
            TotalApiKeys = await dbContext.ApiKeys.CountAsync(),
            TotalProviders = providers.Count,
            AnonymousApiAccessEnabled = await globalSettingsService.GetAllowAnonymousApiCallAsync()
        };

        return this.StackView(model);
    }
}
