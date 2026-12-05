using Aiursoft.OllamaGateway.Authorization;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Gateway;
using Aiursoft.OllamaGateway.Models.VirtualModelsViewModels;
using Aiursoft.OllamaGateway.Services;
using Aiursoft.UiStack.Navigation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.OllamaGateway.Controllers;

[Authorize(Policy = AppPermissionNames.CanManageModels)]
public class VirtualModelsController(
    TemplateDbContext dbContext,
    OllamaService ollamaService,
    IModelSelector modelSelector) : Controller
{
    private async Task<Dictionary<int, string>> GetModelWarningsAsync(List<VirtualModel> models)
    {
        var warnings = new Dictionary<int, string>();
        var providerCache = new Dictionary<string, List<string>?>();

        foreach (var model in models)
        {
            if (!model.VirtualModelBackends.Any())
            {
                warnings[model.Id] = "No backends configured.";
                continue;
            }

            var modelWarnings = new List<string>();
            foreach (var backend in model.VirtualModelBackends)
            {
                if (backend.Provider == null)
                {
                    modelWarnings.Add($"Backend {backend.Id}: Provider not found.");
                    continue;
                }

                if (!providerCache.TryGetValue($"{backend.Provider.BaseUrl}_{backend.Provider.BearerToken}", out var underlyingModels))
                {
                    underlyingModels = backend.Provider.ProviderType == ProviderType.OpenAI
                        ? await ollamaService.GetOpenAIAvailableModelsAsync(backend.Provider.BaseUrl, backend.Provider.BearerToken)
                        : await ollamaService.GetUnderlyingModelsAsync(backend.Provider.BaseUrl, backend.Provider.BearerToken);
                    providerCache[$"{backend.Provider.BaseUrl}_{backend.Provider.BearerToken}"] = underlyingModels;
                }

                if (underlyingModels == null)
                {
                    modelWarnings.Add($"Backend {backend.Id}: Provider offline or unreachable.");
                }
                else if (!underlyingModels.Contains(backend.UnderlyingModelName))
                {
                    modelWarnings.Add($"Backend {backend.Id}: Underlying model '{backend.UnderlyingModelName}' missing.");
                }
            }

            if (modelWarnings.Any())
            {
                warnings[model.Id] = string.Join(" ", modelWarnings);
            }
        }

        return warnings;
    }

    [RenderInNavBar(
        NavGroupName = "Ollama Gateway",
        NavGroupOrder = 9000,
        CascadedLinksGroupName = "Gateway",
        CascadedLinksIcon = "layers",
        CascadedLinksOrder = 1,
        LinkText = "Chat Models",
        LinkOrder = 1)]
    [HttpGet]
    public async Task<IActionResult> Index()
    {
        var models = await dbContext.VirtualModels
            .Include(m => m.VirtualModelBackends)
            .ThenInclude(b => b.Provider)
            .Where(m => m.Type == ModelType.Chat)
            .OrderByDescending(m => m.CreatedAt)
            .ToListAsync();

        var viewModel = new IndexViewModel
        {
            Models = models,
            ModelWarnings = await GetModelWarningsAsync(models),
            BackendBanStatuses = models.SelectMany(m => m.VirtualModelBackends).ToDictionary(b => b.Id, b => modelSelector.GetBanUntil(b.Id)),
            PageTitle = "Chat Models",
            CurrentType = ModelType.Chat
        };
        return this.StackView(viewModel, nameof(Index));
    }

    [RenderInNavBar(
        NavGroupName = "Ollama Gateway",
        NavGroupOrder = 9000,
        CascadedLinksGroupName = "Gateway",
        CascadedLinksIcon = "layers",
        CascadedLinksOrder = 1,
        LinkText = "Embedding Models",
        LinkOrder = 2)]
    [HttpGet]
    public async Task<IActionResult> EmbeddingIndex()
    {
        var models = await dbContext.VirtualModels
            .Include(m => m.VirtualModelBackends)
            .ThenInclude(b => b.Provider)
            .Where(m => m.Type == ModelType.Embedding)
            .OrderByDescending(m => m.CreatedAt)
            .ToListAsync();

        var viewModel = new IndexViewModel
        {
            Models = models,
            ModelWarnings = await GetModelWarningsAsync(models),
            BackendBanStatuses = models.SelectMany(m => m.VirtualModelBackends).ToDictionary(b => b.Id, b => modelSelector.GetBanUntil(b.Id)),
            PageTitle = "Embedding Models",
            CurrentType = ModelType.Embedding
        };
        return this.StackView(viewModel, viewName: nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Create(ModelType type = ModelType.Chat, int? providerId = null)
    {
        var providers = await dbContext.OllamaProviders.Include(provider => provider.VirtualModelBackends).ToListAsync();
        var underlyingModels = new List<string>();
        if (providerId.HasValue)
        {
            var provider = providers.FirstOrDefault(p => p.Id == providerId);
            if (provider != null)
            {
                underlyingModels = await GetModelsForProviderAsync(provider);
            }
        }
        else if (providers.Any())
        {
            var firstProvider = providers.First();
            providerId = firstProvider.Id;
            underlyingModels = await GetModelsForProviderAsync(firstProvider);
        }

        var model = new CreateViewModel
        {
            Type = type,
            ProviderId = providerId ?? 0,
            Protocol = providers.FirstOrDefault(provider => provider.Id == providerId) is { } selectedProvider
                ? DefaultProtocol(selectedProvider)
                : null,
            AvailableUnderlyingModels = underlyingModels,
            AvailableProviders = providers
        };
        return this.StackView(model, nameof(Create));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CreateViewModel model)
    {
        var selectedProvider = model.ProviderId == 0
            ? null
            : await dbContext.OllamaProviders.AsNoTracking().Include(provider => provider.VirtualModelBackends).FirstOrDefaultAsync(provider => provider.Id == model.ProviderId);
        if (!model.Protocol.HasValue && selectedProvider != null)
        {
            model.Protocol = DefaultProtocol(selectedProvider);
        }

        if (!ModelState.IsValid ||
            string.IsNullOrEmpty(model.UnderlyingModel) ||
            selectedProvider == null ||
            !Enum.IsDefined(model.SystemPromptPolicy) ||
            (model.Protocol.HasValue && !Enum.IsDefined(model.Protocol.Value)))
        {
            if (string.IsNullOrEmpty(model.UnderlyingModel)) ModelState.AddModelError(nameof(model.UnderlyingModel), "The Underlying Model field is required.");
            if (selectedProvider == null) ModelState.AddModelError(nameof(model.ProviderId), "A valid provider is required.");
            if (!Enum.IsDefined(model.SystemPromptPolicy))
                ModelState.AddModelError(nameof(model.SystemPromptPolicy), "A valid system prompt policy is required.");
            if (model.Protocol.HasValue && !Enum.IsDefined(model.Protocol.Value))
                ModelState.AddModelError(nameof(model.Protocol), "The backend protocol is invalid.");

            model.AvailableProviders = await dbContext.OllamaProviders.ToListAsync();
            var provider = model.AvailableProviders.FirstOrDefault(p => p.Id == model.ProviderId);
            if (provider != null)
            {
                model.AvailableUnderlyingModels = await GetModelsForProviderAsync(provider);
            }
            return this.StackView(model, nameof(Create));
        }

        // Validate name format: lowercase, numbers, dots, hyphens, underscores and strictly one colon for tag
        if (!System.Text.RegularExpressions.Regex.IsMatch(model.Name, @"^[a-z0-9\.\-_]+:[a-zA-Z0-9\.\-_]+$"))
        {
            ModelState.AddModelError(nameof(model.Name), "The name must be lowercase and follow the pattern 'name:tag'. Only alphanumeric, dots, hyphens and underscores are allowed with exactly one colon.");
            model.AvailableProviders = await dbContext.OllamaProviders.ToListAsync();
            var provider = model.AvailableProviders.FirstOrDefault(p => p.Id == model.ProviderId);
            if (provider != null)
            {
                model.AvailableUnderlyingModels = await GetModelsForProviderAsync(provider);
            }
            return this.StackView(model, nameof(Create));
        }
        var virtualModel = new VirtualModel
        {
            Name = model.Name,
            Type = model.Type,
            SelectionStrategy = model.SelectionStrategy,
            MaxRetries = model.MaxRetries,
            RequestTimeoutSeconds = model.RequestTimeoutSeconds,
            NumCtx = model.NumCtx,
            Temperature = model.Temperature,
            TopP = model.TopP,
            TopK = model.TopK,
            NumPredict = model.NumPredict,
            RepeatPenalty = model.RepeatPenalty,
            UseRawOutput = model.UseRawOutput,
            VirtualModelBackends =
            [
                new VirtualModelBackend
                {
                    UnderlyingModelName = model.UnderlyingModel,
                    ProviderId = model.ProviderId,
                    Protocol = model.Protocol,
                    OllamaThinkOverride = model.Protocol == BackendProtocol.OllamaNative ? model.OllamaThinkOverride : null,
                    OpenAiThinkOverride = model.Protocol == BackendProtocol.OllamaNative ? null : model.OpenAiThinkOverride,
                    ReasoningEffortOverride = model.Protocol == BackendProtocol.OllamaNative ? null : NormalizeEffort(model.ReasoningEffortOverride),
                    ReasoningEffortMode = model.Protocol == BackendProtocol.OllamaNative || !Enum.IsDefined(model.ReasoningEffortMode) ? ReasoningEffortOverrideMode.ForceOverride : model.ReasoningEffortMode,
                    SystemPromptPolicy = model.SystemPromptPolicy,
                    Enabled = true,
                    IsHealthy = true,
                    Priority = 1,
                    Weight = 1
                }
            ]
        };

        dbContext.VirtualModels.Add(virtualModel);
        await dbContext.SaveChangesAsync();

        return virtualModel.Type == ModelType.Chat ? RedirectToAction(nameof(Index)) : RedirectToAction(nameof(EmbeddingIndex));
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int id, int? providerId = null)
    {
        var virtualModel = await dbContext.VirtualModels
            .Include(m => m.VirtualModelBackends)
            .ThenInclude(b => b.Provider)
            .FirstOrDefaultAsync(m => m.Id == id);

        if (virtualModel == null)
        {
            return NotFound();
        }

        var firstBackend = virtualModel.VirtualModelBackends.FirstOrDefault();

        var providers = await dbContext.OllamaProviders.Include(provider => provider.VirtualModelBackends).ToListAsync();
        providerId ??= firstBackend?.ProviderId;

        var provider = providers.FirstOrDefault(p => p.Id == providerId);
        var underlyingModels = provider != null ? await GetModelsForProviderAsync(provider) : new List<string>();

        var model = new CreateViewModel // Use same for edit for simplicity
        {
            Name = virtualModel.Name,
            UnderlyingModel = firstBackend?.UnderlyingModelName ?? string.Empty,
            ProviderId = providerId ?? 0,
            Protocol = firstBackend == null
                ? (provider == null ? null : DefaultProtocol(provider))
                : BackendProtocolResolver.Resolve(firstBackend),
            SystemPromptPolicy = firstBackend?.SystemPromptPolicy ?? SystemPromptPolicy.Passthrough,
            Type = virtualModel.Type,
            SelectionStrategy = virtualModel.SelectionStrategy,
            MaxRetries = virtualModel.MaxRetries,
            RequestTimeoutSeconds = virtualModel.RequestTimeoutSeconds,
            NumCtx = virtualModel.NumCtx,
            Temperature = virtualModel.Temperature,
            TopP = virtualModel.TopP,
            TopK = virtualModel.TopK,
            NumPredict = virtualModel.NumPredict,
            RepeatPenalty = virtualModel.RepeatPenalty,
            UseRawOutput = virtualModel.UseRawOutput,
            AvailableUnderlyingModels = underlyingModels,
            AvailableProviders = providers,
            BackendBanStatuses = virtualModel.VirtualModelBackends.ToDictionary(b => b.Id, b => modelSelector.GetBanUntil(b.Id))
        };
        ViewData["Id"] = id;
        ViewData["Backends"] = virtualModel.VirtualModelBackends;
        return this.StackView(model, nameof(Edit));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, CreateViewModel model)
    {
        if (!ModelState.IsValid)
        {
            model.AvailableProviders = await dbContext.OllamaProviders.ToListAsync();
            var provider = model.AvailableProviders.FirstOrDefault(p => p.Id == model.ProviderId);
            if (provider != null)
            {
                model.AvailableUnderlyingModels = await GetModelsForProviderAsync(provider);
            }
            ViewData["Id"] = id;
            var vm = await dbContext.VirtualModels.Include(m => m.VirtualModelBackends).FirstOrDefaultAsync(m => m.Id == id);
            ViewData["Backends"] = vm?.VirtualModelBackends;
            return this.StackView(model, nameof(Edit));
        }

        if (!System.Text.RegularExpressions.Regex.IsMatch(model.Name, @"^[a-z0-9\.\-_]+:[a-zA-Z0-9\.\-_]+$"))
        {
            ModelState.AddModelError(nameof(model.Name), "The name must be lowercase and follow the pattern 'name:tag'. Only alphanumeric, dots, hyphens and underscores are allowed with exactly one colon.");
            model.AvailableProviders = await dbContext.OllamaProviders.ToListAsync();
            var provider = model.AvailableProviders.FirstOrDefault(p => p.Id == model.ProviderId);
            if (provider != null)
            {
                model.AvailableUnderlyingModels = await GetModelsForProviderAsync(provider);
            }
            ViewData["Id"] = id;
            var vm = await dbContext.VirtualModels.Include(m => m.VirtualModelBackends).FirstOrDefaultAsync(m => m.Id == id);
            ViewData["Backends"] = vm?.VirtualModelBackends;
            return this.StackView(model, nameof(Edit));
        }
        var virtualModel = await dbContext.VirtualModels
            .Include(m => m.VirtualModelBackends)
            .FirstOrDefaultAsync(m => m.Id == id);

        if (virtualModel == null)
        {
            return NotFound();
        }

        virtualModel.Name = model.Name;
        virtualModel.Type = model.Type;
        virtualModel.SelectionStrategy = model.SelectionStrategy;
        virtualModel.MaxRetries = model.MaxRetries;
        virtualModel.RequestTimeoutSeconds = model.RequestTimeoutSeconds;
        virtualModel.NumCtx = model.NumCtx;
        virtualModel.Temperature = model.Temperature;
        virtualModel.TopP = model.TopP;
        virtualModel.TopK = model.TopK;
        virtualModel.NumPredict = model.NumPredict;
        virtualModel.RepeatPenalty = model.RepeatPenalty;
        virtualModel.UseRawOutput = model.UseRawOutput;

        await dbContext.SaveChangesAsync();

        return virtualModel.Type == ModelType.Chat ? RedirectToAction(nameof(Index)) : RedirectToAction(nameof(EmbeddingIndex));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddBackend(
        int id,
        int providerId,
        string underlyingModel,
        BackendProtocol? protocol,
        int priority = 1,
        int weight = 1,
        bool? ollamaThinkOverride = null,
        string? reasoningEffortOverride = null,
        bool? openAiThinkOverride = null,
        ReasoningEffortOverrideMode reasoningEffortMode = ReasoningEffortOverrideMode.ForceOverride,
        SystemPromptPolicy systemPromptPolicy = SystemPromptPolicy.Passthrough)
    {
        var virtualModel = await dbContext.VirtualModels.FindAsync(id);
        if (virtualModel == null) return NotFound();

        var provider = providerId <= 0
            ? null
            : await dbContext.OllamaProviders.AsNoTracking().Include(item => item.VirtualModelBackends).FirstOrDefaultAsync(item => item.Id == providerId);
        protocol ??= provider == null ? null : DefaultProtocol(provider);

        if (!ModelState.IsValid ||
            reasoningEffortOverride?.Length > 100 ||
            !Enum.IsDefined(reasoningEffortMode) ||
            !Enum.IsDefined(systemPromptPolicy) ||
            string.IsNullOrEmpty(underlyingModel) ||
            provider == null ||
            !protocol.HasValue ||
            !Enum.IsDefined(protocol.Value))
        {
            if (string.IsNullOrEmpty(underlyingModel))
            {
                ModelState.AddModelError(nameof(underlyingModel), "The underlying model is required.");
            }
            if (provider == null)
            {
                ModelState.AddModelError(nameof(providerId), "A valid provider is required.");
            }
            if (!protocol.HasValue || !Enum.IsDefined(protocol.Value))
            {
                ModelState.AddModelError(nameof(protocol), "A valid backend protocol is required.");
            }
            if (reasoningEffortOverride?.Length > 100)
                ModelState.AddModelError(nameof(reasoningEffortOverride), "Reasoning effort must be at most 100 characters.");
            if (!Enum.IsDefined(reasoningEffortMode))
                ModelState.AddModelError(nameof(reasoningEffortMode), "A valid reasoning effort mode is required.");
            if (!Enum.IsDefined(systemPromptPolicy))
                ModelState.AddModelError(nameof(systemPromptPolicy), "A valid system prompt policy is required.");
            return await Edit(id, providerId);
        }

        dbContext.VirtualModelBackends.Add(new VirtualModelBackend
        {
            VirtualModelId = id,
            ProviderId = providerId,
            UnderlyingModelName = underlyingModel,
            Protocol = protocol.Value,
            OllamaThinkOverride = protocol == BackendProtocol.OllamaNative ? ollamaThinkOverride : null,
            OpenAiThinkOverride = protocol == BackendProtocol.OllamaNative ? null : openAiThinkOverride,
            ReasoningEffortOverride = protocol == BackendProtocol.OllamaNative ? null : NormalizeEffort(reasoningEffortOverride),
            ReasoningEffortMode = protocol == BackendProtocol.OllamaNative ? ReasoningEffortOverrideMode.ForceOverride : reasoningEffortMode,
            SystemPromptPolicy = systemPromptPolicy,
            Priority = priority,
            Weight = weight,
            Enabled = true,
            IsHealthy = true
        });

        await dbContext.SaveChangesAsync();
        return RedirectToAction(nameof(Edit), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateBackend(
        int id,
        BackendProtocol? protocol,
        int priority,
        int weight,
        bool? ollamaThinkOverride = null,
        string? reasoningEffortOverride = null,
        bool? openAiThinkOverride = null,
        ReasoningEffortOverrideMode reasoningEffortMode = ReasoningEffortOverrideMode.ForceOverride,
        SystemPromptPolicy systemPromptPolicy = SystemPromptPolicy.Passthrough)
    {
        var backend = await dbContext.VirtualModelBackends.Include(item => item.Provider).FirstOrDefaultAsync(item => item.Id == id);
        if (backend == null) return NotFound();
        if (!ModelState.IsValid) return BadRequest(ModelState);
        if (protocol.HasValue && !Enum.IsDefined(protocol.Value)) return BadRequest("A valid backend protocol is required.");

        if (reasoningEffortOverride?.Length > 100) return BadRequest("Reasoning effort must be at most 100 characters.");
        if (!Enum.IsDefined(reasoningEffortMode)) return BadRequest("A valid reasoning effort mode is required.");
        if (!Enum.IsDefined(systemPromptPolicy)) return BadRequest("A valid system prompt policy is required.");

        backend.Priority = priority;
        backend.Weight = weight;
        if (protocol.HasValue) backend.Protocol = protocol.Value;
        backend.OllamaThinkOverride = BackendProtocolResolver.Resolve(backend) == BackendProtocol.OllamaNative
            ? ollamaThinkOverride
            : null;
        backend.OpenAiThinkOverride = BackendProtocolResolver.Resolve(backend) == BackendProtocol.OllamaNative
            ? null
            : openAiThinkOverride;
        backend.ReasoningEffortOverride = BackendProtocolResolver.Resolve(backend) == BackendProtocol.OllamaNative
            ? null
            : NormalizeEffort(reasoningEffortOverride);
        backend.ReasoningEffortMode = BackendProtocolResolver.Resolve(backend) == BackendProtocol.OllamaNative
            ? ReasoningEffortOverrideMode.ForceOverride
            : reasoningEffortMode;
        backend.SystemPromptPolicy = systemPromptPolicy;
        await dbContext.SaveChangesAsync();
        return RedirectToAction(nameof(Edit), new { id = backend.VirtualModelId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleBackend(int id)
    {
        var backend = await dbContext.VirtualModelBackends.FindAsync(id);
        if (backend == null) return NotFound();

        backend.Enabled = !backend.Enabled;
        await dbContext.SaveChangesAsync();
        return RedirectToAction(nameof(Edit), new { id = backend.VirtualModelId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteBackend(int id)
    {
        var backend = await dbContext.VirtualModelBackends.FindAsync(id);
        if (backend != null)
        {
            var modelId = backend.VirtualModelId;
            dbContext.VirtualModelBackends.Remove(backend);
            await dbContext.SaveChangesAsync();
            return RedirectToAction(nameof(Edit), new { id = modelId });
        }
        return BadRequest();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult UnbanBackend(int id)
    {
        modelSelector.UnbanBackend(id);
        var backend = dbContext.VirtualModelBackends.Find(id);
        var virtualModelId = backend?.VirtualModelId ?? 0;
        return RedirectToAction(nameof(Edit), new { id = virtualModelId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var virtualModel = await dbContext.VirtualModels.FindAsync(id);
        if (virtualModel != null)
        {
            var type = virtualModel.Type;
            dbContext.VirtualModels.Remove(virtualModel);
            await dbContext.SaveChangesAsync();
            return type == ModelType.Chat ? RedirectToAction(nameof(Index)) : RedirectToAction(nameof(EmbeddingIndex));
        }
        return RedirectToAction(nameof(Index));
    }

    [Authorize(Policy = AppPermissionNames.CanChatWithVirtualModels)]
    [HttpGet]
    public async Task<IActionResult> Chat(int id)
    {
        var virtualModel = await dbContext.VirtualModels
            .Include(m => m.VirtualModelBackends)
            .ThenInclude(b => b.Provider)
            .FirstOrDefaultAsync(m => m.Id == id);

        if (virtualModel == null || virtualModel.Type != ModelType.Chat)
        {
            return NotFound();
        }

        var firstBackend = virtualModel.VirtualModelBackends.FirstOrDefault();

        var viewModel = new CreateViewModel // Reuse this for model info
        {
            Name = virtualModel.Name,
            UnderlyingModel = firstBackend?.UnderlyingModelName ?? string.Empty,
            PageTitle = $"Chat with {virtualModel.Name}"
        };
        ViewData["ModelId"] = id;
        return this.StackView(viewModel, nameof(Index));
    }

    private async Task<List<string>> GetModelsForProviderAsync(OllamaProvider provider)
    {
        return provider.ProviderType == ProviderType.OpenAI
            ? await ollamaService.GetOpenAIAvailableModelsAsync(provider.BaseUrl, provider.BearerToken) ?? new List<string>()
            : await ollamaService.GetUnderlyingModelsAsync(provider.BaseUrl, provider.BearerToken) ?? new List<string>();
    }

    private static string? NormalizeEffort(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static BackendProtocol DefaultProtocol(OllamaProvider provider)
    {
        var supportedProtocols = BackendProtocolResolver.GetProviderSupportedProtocols(provider);
        return supportedProtocols.Contains(BackendProtocol.OpenAiChatCompletions)
            ? BackendProtocol.OpenAiChatCompletions
            : supportedProtocols[0];
    }
}
