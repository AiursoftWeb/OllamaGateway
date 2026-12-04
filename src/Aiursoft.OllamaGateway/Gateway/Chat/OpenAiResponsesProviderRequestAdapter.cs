using System.Text;
using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Entities;

namespace Aiursoft.OllamaGateway.Gateway.Chat;

public sealed class OpenAiResponsesProviderRequestAdapter : IChatProviderRequestAdapter
{
    public BackendProtocol Protocol => BackendProtocol.OpenAiResponses;

    public HttpRequestMessage CreateRequest(
        DecodedChatRequest decoded,
        VirtualModel virtualModel,
        VirtualModelBackend backend)
    {
        var sameDialect = decoded.SourceDialect == ProtocolDialect.OpenAiResponses;
        var body = sameDialect
            ? decoded.OriginalBody.DeepClone().AsObject()
            : BuildCrossDialectBody(decoded);

        body["model"] = backend.UnderlyingModelName;
        body["stream"] = decoded.Request.Stream;
        // Cross-dialect requests cannot preserve Responses server-side state.
        // Same-dialect requests retain the client's exact storage semantics.
        if (!sameDialect) body["store"] = false;
        if (sameDialect)
        {
            ApplyVirtualModelOptions(body, virtualModel);
            EnsureInputImageDetail(body);
        }
        else
            ApplyOptions(body, decoded.Request.Options, virtualModel);

        ApplyReasoningEffort(body, backend);

        if (backend.OpenAiThinkOverride.HasValue)
        {
            var templateArguments = body["chat_template_kwargs"] as JsonObject ?? new JsonObject();
            templateArguments["enable_thinking"] = backend.OpenAiThinkOverride.Value;
            body["chat_template_kwargs"] = templateArguments;
        }

        if (!sameDialect)
            EnsureCrossDialectReasoningSummary(body, decoded.Request.Options, backend);

        return new HttpRequestMessage(
            HttpMethod.Post,
            $"{backend.Provider!.BaseUrl.TrimEnd('/')}/v1/responses")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
    }

    private static void ApplyReasoningEffort(JsonObject body, VirtualModelBackend backend)
    {
        if (string.IsNullOrWhiteSpace(backend.ReasoningEffortOverride)) return;

        if (backend.ReasoningEffortMode == ReasoningEffortOverrideMode.DefaultWhenUnset)
        {
            if (!HasClientReasoningEffort(body))
            {
                var reasoning = body["reasoning"] as JsonObject ?? new JsonObject();
                reasoning["effort"] = backend.ReasoningEffortOverride;
                body["reasoning"] = reasoning;
            }
            return;
        }

        var overrideReasoning = body["reasoning"] as JsonObject ?? new JsonObject();
        overrideReasoning["effort"] = backend.ReasoningEffortOverride;
        body["reasoning"] = overrideReasoning;
        // Explicit template effort otherwise takes precedence over the standard API field in vLLM.
        if (body["chat_template_kwargs"] is JsonObject arguments && arguments.ContainsKey("reasoning_effort"))
            arguments["reasoning_effort"] = backend.ReasoningEffortOverride;
    }

    private static bool HasClientReasoningEffort(JsonObject body)
    {
        if (!string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(body["reasoning"]?["effort"])))
            return true;
        return body["chat_template_kwargs"] is JsonObject arguments
            && !string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(arguments["reasoning_effort"]));
    }

    private static void EnsureCrossDialectReasoningSummary(
        JsonObject body,
        GatewayChatOptions options,
        VirtualModelBackend backend)
    {
        var thinkingDisabled = backend.OpenAiThinkOverride == false
            || (!backend.OpenAiThinkOverride.HasValue && options.Thinking == false);
        if (thinkingDisabled) return;

        var effort = ChatRequestDecoding.StringValue(body["reasoning"]?["effort"]);
        if (string.Equals(effort, "none", StringComparison.OrdinalIgnoreCase)) return;

        // Cross-dialect clients (such as Open WebUI over /api/chat or /v1/chat/completions)
        // cannot pass Responses-specific reasoning.summary. Request "auto" whenever reasoning
        // is active so upstream Responses endpoints emit thought summaries instead of silence.
        if (body["reasoning"] is JsonObject reasoningObj)
        {
            if (string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(reasoningObj["summary"])))
                reasoningObj["summary"] = "auto";
        }
        else if (options.Thinking == true || backend.OpenAiThinkOverride == true)
        {
            body["reasoning"] = new JsonObject { ["summary"] = "auto" };
        }
    }

    private static JsonObject BuildCrossDialectBody(DecodedChatRequest decoded)
    {
        var body = new JsonObject
        {
            ["input"] = BuildInput(decoded.Request.Messages)
        };

        var instructions = decoded.Request.Instructions;
        if (string.IsNullOrWhiteSpace(instructions))
        {
            instructions = string.Join("\n\n", decoded.Request.Messages
                .Where(message => message.Role is "system" or "developer")
                .SelectMany(message => message.Content.OfType<GatewayTextContent>())
                .Select(part => part.Text));
        }
        if (!string.IsNullOrWhiteSpace(instructions)) body["instructions"] = instructions;

        if (decoded.Request.Tools.Count > 0)
            body["tools"] = BuildTools(decoded.Request.Tools);
        if (decoded.Request.ToolChoice != null)
            body["tool_choice"] = ChatProviderEncoding.EncodeResponsesToolChoice(decoded.Request.ToolChoice);
        return body;
    }

    private static JsonArray BuildInput(IReadOnlyList<GatewayChatMessage> messages)
    {
        var result = new JsonArray();
        foreach (var message in messages)
        {
            if (message.Role is "system" or "developer") continue;

            var ordinary = message.Content
                .Where(part => part is GatewayTextContent or GatewayImageContent)
                .ToList();
            // GatewayChatRequestNormalizer guarantees empty text parts are already stripped from
            // assistant turns, multimodal turns, and tool-call/result turns.
            if (ordinary.Count > 0)
            {
                var item = new JsonObject
                {
                    ["type"] = "message",
                    ["role"] = message.Role,
                    ["content"] = BuildContent(ordinary, message.Role)
                };
                result.Add(item);
            }

            foreach (var call in message.Content.OfType<GatewayToolCallContent>())
            {
                result.Add(new JsonObject
                {
                    ["type"] = "function_call",
                    ["call_id"] = call.Id,
                    ["name"] = call.Name,
                    ["arguments"] = call.ArgumentsJson
                });
            }

            foreach (var output in message.Content.OfType<GatewayToolResultContent>())
            {
                result.Add(new JsonObject
                {
                    ["type"] = "function_call_output",
                    ["call_id"] = output.ToolCallId,
                    ["output"] = output.IsError ? $"Error: {output.Content}" : output.Content
                });
            }
        }
        return result;
    }

    private static JsonNode BuildContent(IReadOnlyList<GatewayContentPart> parts, string role)
    {
        var images = parts.OfType<GatewayImageContent>().ToList();
        var text = string.Concat(parts.OfType<GatewayTextContent>().Select(part => part.Text));
        if (images.Count == 0) return JsonValue.Create(text);

        var content = new JsonArray();
        if (!string.IsNullOrEmpty(text))
        {
            content.Add(new JsonObject
            {
                ["type"] = role == "assistant" ? "output_text" : "input_text",
                ["text"] = text
            });
        }
        foreach (var image in images)
        {
            var mediaType = string.IsNullOrWhiteSpace(image.MediaType) ? "image/png" : image.MediaType;
            content.Add(new JsonObject
            {
                ["type"] = "input_image",
                ["image_url"] = image.IsUrl
                    ? image.Data
                    : $"data:{mediaType};base64,{image.Data}",
                // Responses schemas (including vLLM's OpenAI TypedDict validation) require detail on input_image.
                ["detail"] = string.IsNullOrWhiteSpace(image.Detail) ? "auto" : image.Detail
            });
        }
        return content;
    }

    private static void EnsureInputImageDetail(JsonObject body)
    {
        if (body["input"] is not JsonArray input) return;
        foreach (var item in input.OfType<JsonObject>())
        {
            EnsureInputImageDetailInParts(item["content"]);
            EnsureInputImageDetailInParts(item["output"]);
        }
    }

    private static void EnsureInputImageDetailInParts(JsonNode? node)
    {
        if (node is not JsonArray parts) return;
        foreach (var part in parts.OfType<JsonObject>())
        {
            if (ChatRequestDecoding.StringValue(part["type"]) != "input_image") continue;

            if (part["image_url"] is JsonObject imageUrlObject)
            {
                var url = ChatRequestDecoding.StringValue(imageUrlObject["url"]);
                var nestedDetail = ChatRequestDecoding.StringValue(imageUrlObject["detail"], null!);
                part["image_url"] = url;
                if (string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(part["detail"], null!)) &&
                    !string.IsNullOrWhiteSpace(nestedDetail))
                {
                    part["detail"] = nestedDetail;
                }
            }

            if (string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(part["detail"], null!)))
            {
                part["detail"] = "auto";
            }
        }
    }

    private static JsonArray BuildTools(IReadOnlyList<GatewayToolDefinition> tools)
    {
        var result = new JsonArray();
        foreach (var tool in tools)
        {
            JsonNode? schema;
            try { schema = JsonNode.Parse(tool.InputSchemaJson); }
            catch (System.Text.Json.JsonException) { schema = new JsonObject(); }
            result.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = schema ?? new JsonObject()
            });
        }
        return result;
    }

    private static void ApplyOptions(JsonObject body, GatewayChatOptions options, VirtualModel virtualModel)
    {
        if (options.Temperature.HasValue) body["temperature"] = options.Temperature.Value;
        if (options.TopP.HasValue) body["top_p"] = options.TopP.Value;
        if (options.MaxTokens.HasValue) body["max_output_tokens"] = options.MaxTokens.Value;
        if (virtualModel.Temperature.HasValue) body["temperature"] = virtualModel.Temperature.Value;
        if (virtualModel.TopP.HasValue) body["top_p"] = virtualModel.TopP.Value;
        if (virtualModel.NumPredict.HasValue) body["max_output_tokens"] = virtualModel.NumPredict.Value;
        if (options.Thinking.HasValue)
            body["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = options.Thinking.Value };
        if (!string.IsNullOrWhiteSpace(options.ReasoningEffort))
            body["reasoning"] = new JsonObject { ["effort"] = options.ReasoningEffort };
        if (!string.IsNullOrWhiteSpace(options.StructuredOutputJson))
        {
            try
            {
                body["text"] = new JsonObject { ["format"] = JsonNode.Parse(options.StructuredOutputJson) };
            }
            catch (System.Text.Json.JsonException) { /* Invalid optional format was already unusable. */ }
        }
    }

    private static void ApplyVirtualModelOptions(JsonObject body, VirtualModel virtualModel)
    {
        if (virtualModel.Temperature.HasValue) body["temperature"] = virtualModel.Temperature.Value;
        if (virtualModel.TopP.HasValue) body["top_p"] = virtualModel.TopP.Value;
        if (virtualModel.NumPredict.HasValue) body["max_output_tokens"] = virtualModel.NumPredict.Value;
    }
}
