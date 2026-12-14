using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Entities;

namespace Aiursoft.OllamaGateway.Gateway.Chat;

/// <summary>
/// Shared post-build wire-format hygiene gate applied to outgoing upstream JSON payloads
/// regardless of whether they came from same-dialect passthrough or cross-dialect IR translation.
/// Vendor extension fields are intentionally preserved; only invalid protocol structures,
/// leaked foreign-dialect envelope keys, configured backend system-prompt policies, and
/// opt-in provider compatibility policies are applied.
/// </summary>
public static class GatewayOutboundRequestSanitizer
{
    public static void Sanitize(
        BackendProtocol protocol,
        JsonObject body,
        SystemPromptPolicy systemPromptPolicy = SystemPromptPolicy.Passthrough,
        bool stripEncryptedContent = false)
    {
        if (systemPromptPolicy != SystemPromptPolicy.Passthrough)
            ApplySystemPromptPolicy(protocol, body, systemPromptPolicy);

        switch (protocol)
        {
            case BackendProtocol.OllamaNative:
                SanitizeOllamaChat(body);
                break;
            case BackendProtocol.OpenAiChatCompletions:
                SanitizeOpenAiChat(body);
                break;
            case BackendProtocol.OpenAiResponses:
                SanitizeOpenAiResponses(body, stripEncryptedContent);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(protocol), protocol, null);
        }
    }

    private static void ApplySystemPromptPolicy(
        BackendProtocol protocol,
        JsonObject body,
        SystemPromptPolicy policy)
    {
        switch (protocol)
        {
            case BackendProtocol.OllamaNative:
                ApplyMessagesSystemPromptPolicy(body, policy, allowPartArrays: false);
                break;
            case BackendProtocol.OpenAiChatCompletions:
                ApplyMessagesSystemPromptPolicy(body, policy, allowPartArrays: true);
                break;
            case BackendProtocol.OpenAiResponses:
                ApplyResponsesSystemPromptPolicy(body, policy);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(protocol), protocol, null);
        }
    }

    private static void ApplyMessagesSystemPromptPolicy(
        JsonObject body,
        SystemPromptPolicy policy,
        bool allowPartArrays)
    {
        var pending = ExtractAndRemoveTopLevelSystemPrompts(body);

        if (policy == SystemPromptPolicy.Strip)
        {
            if (body["messages"] is not JsonArray stripMessages) return;
            for (var i = stripMessages.Count - 1; i >= 0; i--)
            {
                if (stripMessages[i] is JsonObject item &&
                    IsSystemOrDeveloperRole(ChatRequestDecoding.StringValue(item["role"])))
                {
                    stripMessages.RemoveAt(i);
                }
            }
            return;
        }

        if (body["messages"] is not JsonArray messages)
        {
            if (pending.Count == 0) return;
            messages = new JsonArray();
            body["messages"] = messages;
        }

        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i] is not JsonObject message) continue;
            var role = ChatRequestDecoding.StringValue(message["role"]);
            if (IsSystemOrDeveloperRole(role))
            {
                var extracted = ExtractMessageText(message["content"]);
                if (!string.IsNullOrWhiteSpace(extracted))
                    pending.Add(extracted);
                messages.RemoveAt(i);
                i--;
                continue;
            }

            if (pending.Count == 0) continue;

            var combined = string.Join("\n\n", pending);
            pending.Clear();

            if (IsUserRole(role))
            {
                PrependTextToChatMessage(message, combined, allowPartArrays);
            }
            else if (i > 0 &&
                     messages[i - 1] is JsonObject prev &&
                     IsUserRole(ChatRequestDecoding.StringValue(prev["role"])))
            {
                AppendTextToChatMessage(prev, combined, allowPartArrays);
            }
            else
            {
                messages.Insert(i, new JsonObject { ["role"] = "user", ["content"] = combined });
                i++;
            }
        }

        if (pending.Count == 0) return;

        var trailing = string.Join("\n\n", pending);
        if (messages.Count > 0 &&
            messages[^1] is JsonObject last &&
            IsUserRole(ChatRequestDecoding.StringValue(last["role"])))
        {
            AppendTextToChatMessage(last, trailing, allowPartArrays);
        }
        else
        {
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = trailing });
        }
    }

    private static void ApplyResponsesSystemPromptPolicy(JsonObject body, SystemPromptPolicy policy)
    {
        var pending = ExtractAndRemoveTopLevelSystemPrompts(body);

        if (policy == SystemPromptPolicy.Strip)
        {
            if (body["input"] is not JsonArray stripInput) return;
            for (var i = stripInput.Count - 1; i >= 0; i--)
            {
                if (stripInput[i] is JsonObject item &&
                    IsResponsesMessageItem(item) &&
                    IsSystemOrDeveloperRole(ChatRequestDecoding.StringValue(item["role"])))
                {
                    stripInput.RemoveAt(i);
                }
            }
            return;
        }

        if (body["input"] is JsonValue inputValue)
        {
            if (pending.Count > 0)
            {
                body["input"] = CombinePromptText(
                    string.Join("\n\n", pending),
                    ChatRequestDecoding.StringValue(inputValue));
            }
            return;
        }

        if (body["input"] is not JsonArray input)
        {
            if (pending.Count == 0) return;
            input = new JsonArray();
            body["input"] = input;
        }

        for (var i = 0; i < input.Count; i++)
        {
            if (input[i] is not JsonObject item) continue;
            if (IsResponsesMessageItem(item) &&
                IsSystemOrDeveloperRole(ChatRequestDecoding.StringValue(item["role"])))
            {
                var extracted = ExtractMessageText(item["content"]);
                if (!string.IsNullOrWhiteSpace(extracted))
                    pending.Add(extracted);
                input.RemoveAt(i);
                i--;
                continue;
            }

            if (pending.Count == 0) continue;

            var combined = string.Join("\n\n", pending);
            pending.Clear();

            if (IsResponsesUserMessage(item))
            {
                PrependTextToResponsesUserItem(item, combined);
            }
            else if (i > 0 &&
                     input[i - 1] is JsonObject prev &&
                     IsResponsesUserMessage(prev))
            {
                AppendTextToResponsesUserItem(prev, combined);
            }
            else
            {
                input.Insert(i, new JsonObject
                {
                    ["type"] = "message",
                    ["role"] = "user",
                    ["content"] = combined
                });
                i++;
            }
        }

        if (pending.Count == 0) return;

        var trailing = string.Join("\n\n", pending);
        if (input.Count > 0 &&
            input[^1] is JsonObject last &&
            IsResponsesUserMessage(last))
        {
            AppendTextToResponsesUserItem(last, trailing);
        }
        else
        {
            input.Add(new JsonObject
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = trailing
            });
        }
    }

    private static List<string> ExtractAndRemoveTopLevelSystemPrompts(JsonObject body)
    {
        var result = new List<string>();
        foreach (var key in new[] { "instructions", "system" })
        {
            if (!body.TryGetPropertyValue(key, out var node)) continue;
            var extracted = ExtractMessageText(node);
            if (!string.IsNullOrWhiteSpace(extracted))
                result.Add(extracted);
            body.Remove(key);
        }
        return result;
    }

    private static string ExtractMessageText(JsonNode? node)
    {
        if (node is null) return string.Empty;
        if (node is JsonValue) return ChatRequestDecoding.StringValue(node);
        if (node is not JsonArray array) return string.Empty;

        var segments = new List<string>();
        foreach (var element in array)
        {
            if (element is JsonValue)
            {
                var value = ChatRequestDecoding.StringValue(element);
                if (!string.IsNullOrWhiteSpace(value)) segments.Add(value);
                continue;
            }

            if (element is not JsonObject part) continue;
            var partType = ChatRequestDecoding.StringValue(part["type"]);
            if (string.IsNullOrEmpty(partType) || partType is "text" or "input_text" or "output_text")
            {
                var text = ChatRequestDecoding.StringValue(part["text"]);
                if (!string.IsNullOrWhiteSpace(text)) segments.Add(text);
            }
        }

        return string.Join("\n", segments);
    }

    private static void PrependTextToChatMessage(JsonObject message, string text, bool allowPartArrays)
    {
        if (allowPartArrays && message["content"] is JsonArray parts)
        {
            var firstText = parts.OfType<JsonObject>()
                .FirstOrDefault(part => ChatRequestDecoding.StringValue(part["type"]) == "text");
            if (firstText != null)
            {
                firstText["text"] = CombinePromptText(text, ChatRequestDecoding.StringValue(firstText["text"]));
            }
            else
            {
                parts.Insert(0, new JsonObject { ["type"] = "text", ["text"] = text });
            }
            return;
        }

        message["content"] = CombinePromptText(text, ChatRequestDecoding.StringValue(message["content"]));
    }

    private static void AppendTextToChatMessage(JsonObject message, string text, bool allowPartArrays)
    {
        if (allowPartArrays && message["content"] is JsonArray parts)
        {
            var lastText = parts.OfType<JsonObject>()
                .LastOrDefault(part => ChatRequestDecoding.StringValue(part["type"]) == "text");
            if (lastText != null)
            {
                lastText["text"] = CombinePromptText(ChatRequestDecoding.StringValue(lastText["text"]), text);
            }
            else
            {
                parts.Add(new JsonObject { ["type"] = "text", ["text"] = text });
            }
            return;
        }

        message["content"] = CombinePromptText(ChatRequestDecoding.StringValue(message["content"]), text);
    }

    private static void PrependTextToResponsesUserItem(JsonObject item, string text)
    {
        if (item["content"] is JsonArray parts)
        {
            var firstText = parts.OfType<JsonObject>()
                .FirstOrDefault(part => ChatRequestDecoding.StringValue(part["type"]) is "input_text" or "text");
            if (firstText != null)
            {
                firstText["text"] = CombinePromptText(text, ChatRequestDecoding.StringValue(firstText["text"]));
            }
            else
            {
                parts.Insert(0, new JsonObject { ["type"] = "input_text", ["text"] = text });
            }
            return;
        }

        item["content"] = CombinePromptText(text, ChatRequestDecoding.StringValue(item["content"]));
    }

    private static void AppendTextToResponsesUserItem(JsonObject item, string text)
    {
        if (item["content"] is JsonArray parts)
        {
            var lastText = parts.OfType<JsonObject>()
                .LastOrDefault(part => ChatRequestDecoding.StringValue(part["type"]) is "input_text" or "text");
            if (lastText != null)
            {
                lastText["text"] = CombinePromptText(ChatRequestDecoding.StringValue(lastText["text"]), text);
            }
            else
            {
                parts.Add(new JsonObject { ["type"] = "input_text", ["text"] = text });
            }
            return;
        }

        item["content"] = CombinePromptText(ChatRequestDecoding.StringValue(item["content"]), text);
    }

    private static string CombinePromptText(string first, string second)
    {
        if (string.IsNullOrWhiteSpace(first)) return second;
        if (string.IsNullOrWhiteSpace(second)) return first;
        return $"{first}\n\n{second}";
    }

    private static bool IsSystemOrDeveloperRole(string role) =>
        string.Equals(role, "system", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, "developer", StringComparison.OrdinalIgnoreCase);

    private static bool IsUserRole(string role) =>
        string.Equals(role, "user", StringComparison.OrdinalIgnoreCase);

    private static bool IsResponsesMessageItem(JsonObject item)
    {
        var type = ChatRequestDecoding.StringValue(item["type"], "message");
        return (string.IsNullOrEmpty(type) || type is "message" or "easy_input_message") &&
               !string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(item["role"]));
    }

    private static bool IsResponsesUserMessage(JsonObject item) =>
        IsResponsesMessageItem(item) &&
        IsUserRole(ChatRequestDecoding.StringValue(item["role"]));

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

    private static void SanitizeOpenAiResponses(JsonObject body, bool stripEncryptedContent)
    {
        body.Remove("messages");
        body.Remove("options");
        body.Remove("keep_alive");
        body.Remove("think");
        body.Remove("reasoning_effort");

        if (stripEncryptedContent)
            StripResponsesEncryptedInclude(body);

        if (body["input"] is not JsonArray input) return;

        if (stripEncryptedContent)
        {
            foreach (var item in input.OfType<JsonObject>())
                item.Remove("encrypted_content");

            if (input.Count > 1)
            {
                for (var i = input.Count - 1; i >= 0 && input.Count > 1; i--)
                {
                    if (input[i] is JsonObject item && IsEmptyReasoningResponsesItem(item))
                        input.RemoveAt(i);
                }
            }
        }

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

    private static void StripResponsesEncryptedInclude(JsonObject body)
    {
        if (body["include"] is not JsonArray include) return;

        for (var i = include.Count - 1; i >= 0; i--)
        {
            if (string.Equals(
                    ChatRequestDecoding.StringValue(include[i]),
                    "reasoning.encrypted_content",
                    StringComparison.OrdinalIgnoreCase))
            {
                include.RemoveAt(i);
            }
        }

        if (include.Count == 0)
            body.Remove("include");
    }

    private static bool IsEmptyReasoningResponsesItem(JsonObject item)
    {
        if (ChatRequestDecoding.StringValue(item["type"]) != "reasoning")
            return false;

        return !HasNonEmptyResponsesReasoningText(item["summary"]) &&
               !HasNonEmptyResponsesReasoningText(item["content"]);
    }

    private static bool HasNonEmptyResponsesReasoningText(JsonNode? node)
    {
        if (node is null) return false;
        if (node is JsonValue val)
            return !string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(val));
        if (node is JsonArray arr)
        {
            return arr.Any(part => part switch
            {
                JsonValue partVal => !string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(partVal)),
                JsonObject partObj => !string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(partObj["text"])),
                _ => false
            });
        }

        if (node is JsonObject obj)
            return !string.IsNullOrWhiteSpace(ChatRequestDecoding.StringValue(obj["text"]));

        return false;
    }
}
