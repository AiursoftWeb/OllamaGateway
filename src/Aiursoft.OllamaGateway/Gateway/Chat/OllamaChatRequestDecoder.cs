using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Gateway.Execution;

namespace Aiursoft.OllamaGateway.Gateway.Chat;

public sealed class OllamaChatRequestDecoder : IChatRequestDecoder
{
    public ProtocolDialect Dialect => ProtocolDialect.OllamaNative;

    public DecodedChatRequest Decode(string body)
    {
        var root = ChatRequestDecoding.ParseBody(body);
        var messages = new List<GatewayChatMessage>();
        if (root["messages"] is JsonArray messageArray)
        {
            foreach (var node in messageArray)
            {
                if (node is not JsonObject message) continue;
                var parts = new List<GatewayContentPart>();
                var role = ChatRequestDecoding.StringValue(message["role"], "user");
                var text = ChatRequestDecoding.StringValue(message["content"]);
                if (role == "tool")
                {
                    parts.Add(new GatewayToolResultContent(
                        ChatRequestDecoding.StringValue(message["tool_call_id"]),
                        text));
                }
                else
                {
                    parts.Add(new GatewayTextContent(text));
                }

                if (message["images"] is JsonArray images)
                {
                    foreach (var image in images)
                    {
                        var (data, mediaType, isUrl) = ChatRequestDecoding.DecodeBase64OrDataUriImage(
                            ChatRequestDecoding.StringValue(image));
                        parts.Add(new GatewayImageContent(data, mediaType, isUrl));
                    }
                }

                var reasoning = ChatRequestDecoding.StringValue(message["thinking"] ?? message["think"] ?? message["reasoning_content"]);
                if (!string.IsNullOrEmpty(reasoning)) parts.Add(new GatewayReasoningContent(reasoning));

                if (message["tool_calls"] is JsonArray toolCalls)
                {
                    foreach (var toolCall in toolCalls)
                    {
                        var function = toolCall?["function"];
                        parts.Add(new GatewayToolCallContent(
                            ChatRequestDecoding.StringValue(toolCall?["id"]),
                            ChatRequestDecoding.StringValue(function?["name"]),
                            function?["arguments"]?.ToJsonString() ?? "{}"));
                    }
                }

                messages.Add(new GatewayChatMessage(role, parts));
            }
        }

        var options = root["options"];
        var streaming = ChatRequestDecoding.BoolValue(root["stream"]) ?? false;
        var tools = ChatRequestDecoding.DecodeOpenAiTools(root["tools"]);
        var requiredCapabilities = ChatRequestCapabilities.Infer(
            streaming,
            messages,
            tools,
            structuredOutput: root["format"] != null);
        if (messages.SelectMany(message => message.Content).Any(part => part is GatewayOpaqueContent))
            requiredCapabilities |= GatewayCapability.OllamaNativePassthrough;
        var preferredCapabilities = HasUntranslatedFields(root, options)
            ? GatewayCapability.OllamaNativePassthrough
            : GatewayCapability.None;
        var request = new GatewayChatRequest(
            streaming,
            messages,
            new GatewayChatOptions(
                Temperature: ChatRequestDecoding.DoubleValue(options?["temperature"]),
                TopP: ChatRequestDecoding.DoubleValue(options?["top_p"]),
                TopK: ChatRequestDecoding.IntValue(options?["top_k"]),
                MaxTokens: ChatRequestDecoding.IntValue(options?["num_predict"]),
                ContextSize: ChatRequestDecoding.IntValue(options?["num_ctx"]),
                RepeatPenalty: ChatRequestDecoding.DoubleValue(options?["repeat_penalty"]),
                Thinking: ChatRequestDecoding.BoolValue(root["think"]),
                ReasoningEffort: root["think"] is JsonValue thinkValue && thinkValue.TryGetValue<string>(out var effort)
                    ? effort
                    : null,
                KeepAlive: ChatRequestDecoding.StringValue(root["keep_alive"], null!),
                StructuredOutputJson: NormalizeFormat(root["format"])),
            tools,
            ChatProviderEncoding.DecodeOpenAiToolChoice(root["tool_choice"]),
            RequiredCapabilities: requiredCapabilities,
            PreferredCapabilities: preferredCapabilities);

        return new DecodedChatRequest(Dialect, request, root);
    }

    private static string? NormalizeFormat(JsonNode? format)
    {
        if (format is JsonValue value && value.TryGetValue<string>(out var mode) && mode == "json")
            return new JsonObject { ["type"] = "json_object" }.ToJsonString();
        if (format is not JsonObject) return format?.ToJsonString();

        // Ollama accepts the schema itself, while the shared representation uses
        // the Responses format envelope. Keep every schema keyword inside it.
        return new JsonObject
        {
            ["type"] = "json_schema",
            ["name"] = "response",
            ["schema"] = format.DeepClone()
        }.ToJsonString();
    }

    private static bool HasUntranslatedFields(JsonObject root, JsonNode? options)
    {
        var translatedTopLevel = new HashSet<string>(StringComparer.Ordinal)
        {
            "model", "messages", "stream", "keep_alive", "options", "think",
            "tools", "tool_choice", "format"
        };
        if (root.Any(property => !translatedTopLevel.Contains(property.Key))) return true;
        if (options is not JsonObject optionObject) return false;

        var translatedOptions = new HashSet<string>(StringComparer.Ordinal)
        {
            "temperature", "top_p", "top_k", "num_predict", "num_ctx", "repeat_penalty"
        };
        return optionObject.Any(property => !translatedOptions.Contains(property.Key));
    }
}
