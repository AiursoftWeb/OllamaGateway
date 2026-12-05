using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Entities;

namespace Aiursoft.OllamaGateway.Gateway.Chat;

/// <summary>
/// Shared post-build wire-format hygiene gate applied to outgoing upstream JSON payloads
/// regardless of whether they came from same-dialect passthrough or cross-dialect IR translation.
/// Vendor extension fields are intentionally preserved; only invalid protocol structures and
/// leaked foreign-dialect envelope keys are repaired.
/// </summary>
public static class GatewayOutboundRequestSanitizer
{
    public static void Sanitize(BackendProtocol protocol, JsonObject body)
    {
        switch (protocol)
        {
            case BackendProtocol.OllamaNative:
                SanitizeOllamaChat(body);
                break;
            case BackendProtocol.OpenAiChatCompletions:
                SanitizeOpenAiChat(body);
                break;
            case BackendProtocol.OpenAiResponses:
                SanitizeOpenAiResponses(body);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(protocol), protocol, null);
        }
    }

    private static void SanitizeOllamaChat(JsonObject body)
    {
        body.Remove("input");
        body.Remove("response_format");
        body.Remove("reasoning_effort");
        body.Remove("stream_options");

        if (body["messages"] is not JsonArray messages) return;
        foreach (var message in messages.OfType<JsonObject>())
        {
            if (string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(message["role"])))
                message["role"] = "user";

            if (message["images"] is not JsonArray images) continue;
            for (var i = 0; i < images.Count; i++)
            {
                var raw = ChatRequestDecoding.StringValue(images[i]);
                if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    images[i] = ChatRequestDecoding.DecodeImage(raw).Data;
            }
        }
    }

    private static void SanitizeOpenAiChat(JsonObject body)
    {
        body.Remove("options");
        body.Remove("keep_alive");
        body.Remove("think");
        body.Remove("format");
        body.Remove("input");

        if (body["messages"] is not JsonArray messages) return;
        foreach (var node in messages)
        {
            if (node is not JsonObject message) continue;
            message["content"] ??= string.Empty;
            if (string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(message["role"])))
                message["role"] = "user";

            if (message["content"] is not JsonArray parts) continue;

            // Strict upstreams reject empty {"type":"text","text":""} blocks alongside images or other parts.
            if (parts.OfType<JsonObject>().Any(part => !IsEmptyOpenAiTextPart(part)))
            {
                for (var i = parts.Count - 1; i >= 0; i--)
                {
                    if (parts[i] is JsonObject part && IsEmptyOpenAiTextPart(part))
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
                        normalized["detail"] = NormalizeImageDetail(detail);
                        part.Remove("detail");
                    }
                    part["image_url"] = normalized;
                }
            }
        }
    }

    private static void SanitizeOpenAiResponses(JsonObject body)
    {
        body.Remove("messages");
        body.Remove("options");
        body.Remove("keep_alive");
        body.Remove("think");
        body.Remove("reasoning_effort");

        if (body["input"] is not JsonArray input) return;

        // Drop empty/whitespace assistant message items when accompanied by function_call or other items
        // (protects both same-dialect passthrough and cross-dialect translation against Vertex/Claude 400).
        if (input.Count > 1)
        {
            for (var i = input.Count - 1; i >= 0 && input.Count > 1; i--)
            {
                if (input[i] is JsonObject item && IsEmptyAssistantResponsesMessage(item))
                    input.RemoveAt(i);
            }
        }

        foreach (var item in input.OfType<JsonObject>())
        {
            var itemType = ChatRequestDecoding.StringValue(item["type"]);
            if (itemType == "function_call")
            {
                if (item["arguments"] is null)
                    item["arguments"] = "{}";
                else if (item["arguments"] is not JsonValue)
                    item["arguments"] = item["arguments"]!.ToJsonString();
            }
            else if (itemType == "function_call_output")
            {
                if (item["output"] is JsonObject outputObj)
                    item["output"] = outputObj.ToJsonString();
            }

            SanitizeResponsesParts(item["content"]);
            SanitizeResponsesParts(item["output"]);
        }
    }

    private static void SanitizeResponsesParts(JsonNode? node)
    {
        if (node is not JsonArray parts) return;

        if (parts.OfType<JsonObject>().Any(part => !IsEmptyResponsesTextPart(part)))
        {
            for (var i = parts.Count - 1; i >= 0; i--)
            {
                if (parts[i] is JsonObject part && IsEmptyResponsesTextPart(part))
                    parts.RemoveAt(i);
            }
        }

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

            part["detail"] = NormalizeImageDetail(ChatRequestDecoding.StringValue(part["detail"], null!));
        }
    }

    private static string NormalizeImageDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return "auto";
        var normalized = detail.Trim().ToLowerInvariant();
        return normalized is "low" or "high" or "auto" ? normalized : "auto";
    }

    private static bool IsEmptyOpenAiTextPart(JsonObject part) =>
        ChatRequestDecoding.StringValue(part["type"]) == "text" &&
        string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(part["text"]));

    private static bool IsEmptyResponsesTextPart(JsonObject part) =>
        ChatRequestDecoding.StringValue(part["type"]) is "input_text" or "output_text" or "text" &&
        string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(part["text"]));

    private static bool IsEmptyAssistantResponsesMessage(JsonObject item)
    {
        if (ChatRequestDecoding.StringValue(item["type"]) != "message" ||
            ChatRequestDecoding.StringValue(item["role"]) != "assistant")
        {
            return false;
        }

        var content = item["content"];
        if (content is null)
            return true;
        if (content is JsonValue val)
            return string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(val));
        if (content is JsonArray arr)
            return arr.Count == 0 || arr.All(part => part is JsonObject obj && IsEmptyResponsesTextPart(obj));
        return false;
    }
}
