using System.Text;
using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Entities;

namespace Aiursoft.OllamaGateway.Gateway.Chat;

public sealed class OpenAiChatProviderRequestAdapter : IChatProviderRequestAdapter
{
    public BackendProtocol Protocol => BackendProtocol.OpenAiChatCompletions;

    private const ProtocolDialect Dialect = ProtocolDialect.OpenAiChatCompletions;

    public HttpRequestMessage CreateRequest(
        DecodedChatRequest decoded,
        VirtualModel virtualModel,
        VirtualModelBackend backend)
    {
        var sameDialect = decoded.SourceDialect == Dialect;
        var body = sameDialect
            ? decoded.OriginalBody.DeepClone().AsObject()
            : BuildCrossDialectBody(decoded);

        body["model"] = backend.UnderlyingModelName;
        body["stream"] = decoded.Request.Stream;
        if (decoded.Request.Stream)
        {
            var streamOptions = body["stream_options"] as JsonObject ?? new JsonObject();
            streamOptions["include_usage"] = true;
            body["stream_options"] = streamOptions;
        }

        if (sameDialect)
            ApplyVirtualModelOptions(body, virtualModel);
        else
            ApplyOptions(body, decoded.Request.Options, virtualModel);

        ApplyReasoningEffort(body, backend);

        if (backend.OpenAiThinkOverride.HasValue)
        {
            var templateArguments = body["chat_template_kwargs"] as JsonObject ?? new JsonObject();
            templateArguments["enable_thinking"] = backend.OpenAiThinkOverride.Value;
            body["chat_template_kwargs"] = templateArguments;
        }

        NormalizeMessages(body);

        return new HttpRequestMessage(
            HttpMethod.Post,
            $"{backend.Provider!.BaseUrl.TrimEnd('/')}/v1/chat/completions")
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
                body["reasoning_effort"] = backend.ReasoningEffortOverride;
            return;
        }

        body["reasoning_effort"] = backend.ReasoningEffortOverride;
        // Explicit template effort otherwise takes precedence over the standard API field in vLLM.
        if (body["chat_template_kwargs"] is JsonObject arguments && arguments.ContainsKey("reasoning_effort"))
            arguments["reasoning_effort"] = backend.ReasoningEffortOverride;
    }

    private static bool HasClientReasoningEffort(JsonObject body)
    {
        if (!string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(body["reasoning_effort"])))
            return true;
        return body["chat_template_kwargs"] is JsonObject arguments
            && !string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(arguments["reasoning_effort"]));
    }

    private static JsonObject BuildCrossDialectBody(DecodedChatRequest decoded)
    {
        var body = new JsonObject
        {
            ["messages"] = ChatProviderEncoding.BuildOpenAiMessages(decoded)
        };
        if (decoded.Request.Tools.Count > 0)
            body["tools"] = ChatProviderEncoding.BuildOpenAiTools(decoded.Request.Tools);
        if (decoded.Request.ToolChoice != null)
            body["tool_choice"] = ChatProviderEncoding.EncodeOpenAiToolChoice(decoded.Request.ToolChoice);
        return body;
    }

    private static void ApplyOptions(JsonObject body, GatewayChatOptions options, VirtualModel virtualModel)
    {
        if (options.Temperature.HasValue) body["temperature"] = options.Temperature.Value;
        if (options.TopP.HasValue) body["top_p"] = options.TopP.Value;
        if (options.MaxTokens.HasValue) body["max_tokens"] = options.MaxTokens.Value;
        if (virtualModel.Temperature.HasValue) body["temperature"] = virtualModel.Temperature.Value;
        if (virtualModel.TopP.HasValue) body["top_p"] = virtualModel.TopP.Value;
        if (virtualModel.NumPredict.HasValue) body["max_tokens"] = virtualModel.NumPredict.Value;
        if (!string.IsNullOrWhiteSpace(options.ReasoningEffort))
            body["reasoning_effort"] = options.ReasoningEffort;
        if (!string.IsNullOrWhiteSpace(options.StructuredOutputJson))
        {
            try
            {
                var format = JsonNode.Parse(options.StructuredOutputJson);
                if (format?["type"]?.ToString() == "json_schema")
                {
                    body["response_format"] = new JsonObject
                    {
                        ["type"] = "json_schema",
                        ["json_schema"] = new JsonObject
                        {
                            ["name"] = format["name"]?.DeepClone() ?? JsonValue.Create("response"),
                            ["schema"] = format["schema"]?.DeepClone() ?? new JsonObject(),
                            ["strict"] = format["strict"]?.DeepClone()
                        }
                    };
                }
                else if (format != null)
                {
                    body["response_format"] = format;
                }
            }
            catch (System.Text.Json.JsonException) { /* Ignore an invalid optional format. */ }
        }

        var thinking = options.Thinking;
        if (thinking.HasValue)
            body["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = thinking.Value };
    }

    private static void NormalizeMessages(JsonObject body)
    {
        if (body["messages"] is not JsonArray messages) return;
        foreach (var node in messages)
        {
            if (node is not JsonObject message) continue;
            message["content"] ??= string.Empty;
            message["role"] ??= "user";
            if (message["content"] is not JsonArray parts) continue;

            // Strict upstreams reject empty {"type":"text","text":""} blocks alongside images or other parts.
            if (parts.OfType<JsonObject>().Any(part => !IsEmptyTextPart(part)))
            {
                for (var i = parts.Count - 1; i >= 0; i--)
                {
                    if (parts[i] is JsonObject part && IsEmptyTextPart(part))
                        parts.RemoveAt(i);
                }
            }

            foreach (var part in parts.OfType<JsonObject>())
            {
                if (ChatRequestDecoding.StringValue(part["type"]) == "image_url" &&
                    part["image_url"] is JsonValue urlValue)
                {
                    var normalized = new JsonObject { ["url"] = ChatRequestDecoding.StringValue(urlValue) };
                    var detail = ChatRequestDecoding.StringValue(part["detail"], null!);
                    if (!string.IsNullOrWhiteSpace(detail))
                    {
                        normalized["detail"] = detail;
                        part.Remove("detail");
                    }
                    part["image_url"] = normalized;
                }
            }
        }
    }

    private static bool IsEmptyTextPart(JsonObject part) =>
        ChatRequestDecoding.StringValue(part["type"]) == "text" &&
        string.IsNullOrEmpty(ChatRequestDecoding.StringValue(part["text"]));

    private static void ApplyVirtualModelOptions(JsonObject body, VirtualModel virtualModel)
    {
        if (virtualModel.Temperature.HasValue) body["temperature"] = virtualModel.Temperature.Value;
        if (virtualModel.TopP.HasValue) body["top_p"] = virtualModel.TopP.Value;
        if (virtualModel.NumPredict.HasValue)
        {
            if (body.ContainsKey("max_completion_tokens")) body["max_completion_tokens"] = virtualModel.NumPredict.Value;
            else body["max_tokens"] = virtualModel.NumPredict.Value;
        }
    }
}
