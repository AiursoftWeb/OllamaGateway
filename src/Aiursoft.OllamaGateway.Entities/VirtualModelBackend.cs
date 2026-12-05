using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;

namespace Aiursoft.OllamaGateway.Entities;

/// <summary>
/// The preferred HTTP protocol for one physical model. OpenAI client requests
/// first use their matching protocol when the provider supports it; this value
/// controls the fallback for other client dialects. Null retains legacy inference.
/// </summary>
public enum BackendProtocol
{
    OllamaNative = 0,
    OpenAiChatCompletions = 1,
    OpenAiResponses = 2
}

/// <summary>
/// Controls how <see cref="VirtualModelBackend.ReasoningEffortOverride"/> is applied
/// when dispatching requests to OpenAI Chat Completions or Responses backends.
/// </summary>
public enum ReasoningEffortOverrideMode
{
    /// <summary>
    /// Always overwrite the client's reasoning effort (including same-dialect requests).
    /// </summary>
    ForceOverride = 0,

    /// <summary>
    /// Only inject the configured reasoning effort when the client did not specify one.
    /// Ideal for giving Open WebUI a high default while preserving Copilot CLI's explicit --effort=xhigh.
    /// </summary>
    DefaultWhenUnset = 1
}

/// <summary>
/// Controls how incoming system prompts (<c>system</c>, <c>developer</c>, and Responses <c>instructions</c>)
/// are handled when dispatching requests to this physical backend.
/// </summary>
public enum SystemPromptPolicy
{
    /// <summary>
    /// Forward system/developer prompts and instructions untouched (default).
    /// </summary>
    Passthrough = 0,

    /// <summary>
    /// Remove all system/developer messages and top-level instructions before sending upstream.
    /// </summary>
    Strip = 1,

    /// <summary>
    /// Extract system/developer prompts and top-level instructions and merge them into user messages
    /// so upstream OAuth/subscription filters on system fields are bypassed while preserving agent context.
    /// </summary>
    ConvertToUser = 2
}

[ExcludeFromCodeCoverage]
public class VirtualModelBackend
{
    [Key]
    public int Id { get; set; }

    public int VirtualModelId { get; set; }
    public VirtualModel? VirtualModel { get; set; }

    public int ProviderId { get; set; }
    public OllamaProvider? Provider { get; set; }

    [MaxLength(100)]
    public required string UnderlyingModelName { get; set; }

    public BackendProtocol? Protocol { get; set; }

    public bool? OllamaThinkOverride { get; set; }

    public bool? OpenAiThinkOverride { get; set; }

    [MaxLength(100)]
    public string? ReasoningEffortOverride { get; set; }

    public ReasoningEffortOverrideMode ReasoningEffortMode { get; set; } = ReasoningEffortOverrideMode.ForceOverride;

    public SystemPromptPolicy SystemPromptPolicy { get; set; } = SystemPromptPolicy.Passthrough;

    public int Priority { get; set; }

    public int Weight { get; set; }

    public bool Enabled { get; set; }

    public bool IsHealthy { get; set; }

    public bool IsReady { get; set; }

    [MaxLength(100)]
    public string? KeepAlive { get; set; }

    public DateTime LastCheckedAt { get; set; }
}
