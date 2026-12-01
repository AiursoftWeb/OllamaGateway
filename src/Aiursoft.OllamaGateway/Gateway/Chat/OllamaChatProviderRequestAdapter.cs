using System.Text;
using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Entities;

namespace Aiursoft.OllamaGateway.Gateway.Chat;

public sealed class OllamaChatProviderRequestAdapter : IChatProviderRequestAdapter
{
    public BackendProtocol Protocol => BackendProtocol.OllamaNative;

    private const ProtocolDialect Dialect = ProtocolDialect.OllamaNative;

    public HttpRequestMessage CreateRequest(
        DecodedChatRequest decoded,
        VirtualModel virtualModel,
        VirtualModelBackend backend)
    {
        var sameDialect = decoded.SourceDialect == Dialect;
        var body = sameDialect
            ? decoded.OriginalBody.DeepClone().AsObject()
            : BuildCrossDialectBody(decoded);

        if (sameDialect) NormalizeOllamaImages(body);

        body["model"] = backend.UnderlyingModelName;
        body["stream"] = decoded.Request.Stream;
        // Selected warmup models stay resident even when normal traffic arrives.
        if (backend.Provider!.KeepsModelLoaded(backend.UnderlyingModelName))
            body["keep_alive"] = "-1s";
        else if (sameDialect)
            body["keep_alive"] ??= decoded.Request.Options.KeepAlive ?? backend.Provider!.KeepAlive;
        ApplyOptions(body, decoded.Request.Options, virtualModel, backend);

        return new HttpRequestMessage(
            HttpMethod.Post,
            $"{backend.Provider!.BaseUrl.TrimEnd('/')}/api/chat")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
    }

    private static void NormalizeOllamaImages(JsonObject body)
    {
        if (body["messages"] is not JsonArray messages) return;
        foreach (var message in messages.OfType<JsonObject>())
        {
            if (message["images"] is not JsonArray images) continue;
            for (var i = 0; i < images.Count; i++)
            {
                var raw = ChatRequestDecoding.StringValue(images[i]);
                if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    images[i] = ChatRequestDecoding.DecodeImage(raw).Data;
                }
            }
        }
    }

    private static JsonObject BuildCrossDialectBody(DecodedChatRequest decoded)
    {
        var body = new JsonObject
        {
            ["messages"] = ChatProviderEncoding.BuildOllamaMessages(decoded)
        };
        if (decoded.Request.Tools.Count > 0)
            body["tools"] = ChatProviderEncoding.BuildOpenAiTools(decoded.Request.Tools);
        if (decoded.Request.ToolChoice != null)
            body["tool_choice"] = ChatProviderEncoding.EncodeOpenAiToolChoice(decoded.Request.ToolChoice);
        return body;
    }

    private static void ApplyOptions(JsonObject body, GatewayChatOptions options, VirtualModel virtualModel, VirtualModelBackend backend)
    {
        JsonObject optionBody;
        try
        {
            optionBody = body["options"]?.AsObject() ?? new JsonObject();
        }
        catch (InvalidOperationException)
        {
            optionBody = new JsonObject();
        }

        if (options.Temperature.HasValue) optionBody["temperature"] = options.Temperature.Value;
        if (options.TopP.HasValue) optionBody["top_p"] = options.TopP.Value;
        if (options.TopK.HasValue) optionBody["top_k"] = options.TopK.Value;
        if (options.MaxTokens.HasValue) optionBody["num_predict"] = options.MaxTokens.Value;
        if (options.ContextSize.HasValue) optionBody["num_ctx"] = options.ContextSize.Value;
        if (options.RepeatPenalty.HasValue) optionBody["repeat_penalty"] = options.RepeatPenalty.Value;

        if (virtualModel.Temperature.HasValue) optionBody["temperature"] = virtualModel.Temperature.Value;
        if (virtualModel.TopP.HasValue) optionBody["top_p"] = virtualModel.TopP.Value;
        if (virtualModel.TopK.HasValue) optionBody["top_k"] = virtualModel.TopK.Value;
        if (virtualModel.NumPredict.HasValue) optionBody["num_predict"] = virtualModel.NumPredict.Value;
        if (virtualModel.NumCtx.HasValue) optionBody["num_ctx"] = virtualModel.NumCtx.Value;
        if (virtualModel.RepeatPenalty.HasValue) optionBody["repeat_penalty"] = virtualModel.RepeatPenalty.Value;
        if (optionBody.Count > 0) body["options"] = optionBody;

        if (backend.OllamaThinkOverride.HasValue)
            body["think"] = backend.OllamaThinkOverride.Value;
        else if (!body.ContainsKey("think"))
        {
            if (options.Thinking.HasValue)
                body["think"] = options.Thinking.Value;
            else if (!string.IsNullOrWhiteSpace(options.ReasoningEffort))
                body["think"] = string.Equals(options.ReasoningEffort, "none", StringComparison.OrdinalIgnoreCase)
                    ? JsonValue.Create(false)
                    : JsonValue.Create(options.ReasoningEffort);
        }

        if (!string.IsNullOrWhiteSpace(options.StructuredOutputJson))
        {
            try
            {
                var format = JsonNode.Parse(options.StructuredOutputJson);
                body["format"] = format is JsonObject formatObject
                    ? formatObject["type"]?.ToString() switch
                    {
                        "json_object" => JsonValue.Create("json"),
                        "json_schema" => formatObject["schema"]?.DeepClone(),
                        _ => format
                    }
                    : format;
            }
            catch (System.Text.Json.JsonException) { /* Ignore an invalid optional format. */ }
        }
    }
}
