using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aiursoft.OllamaGateway.Gateway.Chat;

/// <summary>
/// Enforces canonical invariants on a decoded <see cref="GatewayChatRequest"/> once, right after
/// dialect decoding, so downstream protocol adapters translate clean IR instead of each adapter
/// independently patching source-dialect quirks.
/// </summary>
public static class GatewayChatRequestNormalizer
{
    public static DecodedChatRequest Normalize(DecodedChatRequest decoded)
    {
        var normalized = Normalize(decoded.Request);
        return decoded with { Request = normalized };
    }

    public static GatewayChatRequest Normalize(GatewayChatRequest request)
    {
        var normalizedMessages = NormalizeMessages(request.Messages);
        var normalizedTools = NormalizeTools(request.Tools);
        var normalizedInstructions = string.IsNullOrWhiteSpace(request.Instructions)
            ? null
            : request.Instructions;
        var normalizedReasoningEffort = string.IsNullOrWhiteSpace(request.Options.ReasoningEffort)
            ? null
            : request.Options.ReasoningEffort.Trim();
        var normalizedOptions = request.Options with { ReasoningEffort = normalizedReasoningEffort };

        return request with
        {
            Messages = normalizedMessages,
            Tools = normalizedTools,
            Instructions = normalizedInstructions,
            Options = normalizedOptions
        };
    }

    private static List<GatewayChatMessage> NormalizeMessages(IReadOnlyList<GatewayChatMessage> messages)
    {
        var result = new List<GatewayChatMessage>(messages.Count);
        foreach (var message in messages)
        {
            var role = string.IsNullOrWhiteSpace(message.Role) ? "user" : message.Role.Trim();
            var normalizedParts = NormalizeParts(role, message.Content);
            if (normalizedParts.Count == 0)
            {
                // Preserve standalone empty user turns so a single-turn empty prompt does not collapse
                // into an empty message list; drop empty assistant/system/developer shells.
                if (role == "user")
                    result.Add(new GatewayChatMessage(role, [new GatewayTextContent(string.Empty)]));
                continue;
            }

            result.Add(new GatewayChatMessage(role, normalizedParts));
        }

        return result;
    }

    private static List<GatewayContentPart> NormalizeParts(
        string role,
        IReadOnlyList<GatewayContentPart> parts)
    {
        var candidates = new List<GatewayContentPart>(parts.Count);
        var hasNonTextPart = false;
        var hasNonEmptyText = false;

        foreach (var part in parts)
        {
            switch (part)
            {
                case GatewayTextContent text:
                    if (!string.IsNullOrEmpty(text.Text))
                        hasNonEmptyText = true;
                    candidates.Add(text);
                    break;
                case GatewayImageContent image:
                    hasNonTextPart = true;
                    candidates.Add(NormalizeImage(image));
                    break;
                case GatewayReasoningContent reasoning:
                    if (string.IsNullOrEmpty(reasoning.Text) && string.IsNullOrEmpty(reasoning.Signature))
                        continue;
                    hasNonTextPart = true;
                    candidates.Add(reasoning);
                    break;
                case GatewayToolCallContent toolCall:
                    hasNonTextPart = true;
                    candidates.Add(toolCall with { ArgumentsJson = NormalizeJsonObjectOrValue(toolCall.ArgumentsJson) });
                    break;
                case GatewayToolResultContent toolResult:
                    hasNonTextPart = true;
                    candidates.Add(toolResult);
                    break;
                default:
                    hasNonTextPart = true;
                    candidates.Add(part);
                    break;
            }
        }

        var dropEmptyText = hasNonTextPart
            || hasNonEmptyText
            || role is "assistant" or "system" or "developer";

        if (!dropEmptyText)
            return candidates;

        var filtered = new List<GatewayContentPart>(candidates.Count);
        foreach (var part in candidates)
        {
            if (part is GatewayTextContent text && string.IsNullOrEmpty(text.Text))
                continue;
            filtered.Add(part);
        }

        return filtered;
    }

    private static GatewayImageContent NormalizeImage(GatewayImageContent image)
    {
        var mediaType = image.IsUrl
            ? (string.IsNullOrWhiteSpace(image.MediaType) ? null : image.MediaType.Trim())
            : (!string.IsNullOrWhiteSpace(image.MediaType)
                ? image.MediaType.Trim()
                : ChatRequestDecoding.SniffImageMediaType(image.Data) ?? "image/png");
        var detail = string.IsNullOrWhiteSpace(image.Detail) ? null : image.Detail.Trim();
        return image with { MediaType = mediaType, Detail = detail };
    }

    private static List<GatewayToolDefinition> NormalizeTools(IReadOnlyList<GatewayToolDefinition> tools)
    {
        var result = new List<GatewayToolDefinition>(tools.Count);
        foreach (var tool in tools)
        {
            result.Add(tool with { InputSchemaJson = NormalizeJsonObjectOrValue(tool.InputSchemaJson) });
        }

        return result;
    }

    private static string NormalizeJsonObjectOrValue(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return "{}";

        try
        {
            return JsonNode.Parse(rawJson) != null ? rawJson : "{}";
        }
        catch (JsonException)
        {
            return "{}";
        }
    }
}
