using System.Text.Json;
using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Gateway;
using Aiursoft.OllamaGateway.Gateway.Chat;

namespace Aiursoft.OllamaGateway.Tests.Gateway.Chat;

/// <summary>
/// Full 4 source dialects x 3 target backend protocols matrix with strict outgoing wire-schema
/// assertions. Catches cross-dialect protocol regressions (such as empty assistant message items
/// before function_call, missing input_image.detail, leaked vLLM chat_template_kwargs, or invalid
/// tool arguments) before they reach strict upstreams like OpenAI/Codex, Vertex/Claude, or vLLM.
/// </summary>
[TestClass]
public class ChatProtocolMatrixTests
{
    private const string PngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    private readonly ChatRequestCompiler _compiler = new(
        [
            new OllamaChatRequestDecoder(),
            new OpenAiChatRequestDecoder(),
            new OpenAiResponsesRequestDecoder(),
            new AnthropicChatRequestDecoder()
        ],
        [
            new OllamaChatProviderRequestAdapter(),
            new OpenAiChatProviderRequestAdapter(),
            new OpenAiResponsesProviderRequestAdapter()
        ]);

    public static IEnumerable<object[]> AllDialectPairs()
    {
        foreach (var source in Enum.GetValues<ProtocolDialect>())
        foreach (var target in Enum.GetValues<BackendProtocol>())
        {
            yield return [source, target];
        }
    }

    public static IEnumerable<object[]> StructuredOutputDialectPairs()
    {
        ProtocolDialect[] structuredSources =
        [
            ProtocolDialect.OllamaNative,
            ProtocolDialect.OpenAiChatCompletions,
            ProtocolDialect.OpenAiResponses
        ];
        foreach (var source in structuredSources)
        foreach (var target in Enum.GetValues<BackendProtocol>())
        {
            yield return [source, target];
        }
    }

    [TestMethod]
    [DynamicData(nameof(AllDialectPairs))]
    public async Task PlainConversation_AllDialectsToAllBackends_SatisfiesStrictSchema(
        ProtocolDialect source,
        BackendProtocol target)
    {
        var raw = BuildPlainPayload(source);
        var decoded = _compiler.Decode(source, raw);
        using var request = _compiler.CreateProviderRequest(decoded, Model(), Backend(target));
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        AssertValidUpstreamSchema(target, body);
        Assert.AreEqual("upstream-physical", body["model"]?.ToString());
    }

    [TestMethod]
    [DynamicData(nameof(AllDialectPairs))]
    public async Task ThinkingEnabled_AllDialectsToAllBackends_SatisfiesStrictSchemaWithoutVllmLeak(
        ProtocolDialect source,
        BackendProtocol target)
    {
        var raw = BuildThinkingPayload(source);
        var decoded = _compiler.Decode(source, raw);
        var backend = Backend(target);
        backend.ReasoningEffortOverride = "high";
        backend.ReasoningEffortMode = ReasoningEffortOverrideMode.DefaultWhenUnset;

        using var request = _compiler.CreateProviderRequest(decoded, Model(), backend);
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        // Standard OpenAI/Codex backends (OpenAiThinkOverride == null) must never acquire vLLM chat_template_kwargs.
        AssertValidUpstreamSchema(target, body);

        switch (target)
        {
            case BackendProtocol.OllamaNative:
                Assert.IsNotNull(body["think"], body.ToJsonString());
                break;
            case BackendProtocol.OpenAiChatCompletions:
                Assert.AreEqual("high", body["reasoning_effort"]?.ToString());
                Assert.IsNull(body["chat_template_kwargs"], body.ToJsonString());
                break;
            case BackendProtocol.OpenAiResponses:
                Assert.AreEqual("high", body["reasoning"]?["effort"]?.ToString());
                Assert.AreEqual("auto", body["reasoning"]?["summary"]?.ToString());
                Assert.IsNull(body["chat_template_kwargs"], body.ToJsonString());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(target), target, null);
        }
    }

    [TestMethod]
    [DynamicData(nameof(AllDialectPairs))]
    public async Task ToolCallContinuationWithEmptyAssistantText_AllDialectsToAllBackends_SatisfiesStrictSchema(
        ProtocolDialect source,
        BackendProtocol target)
    {
        var raw = BuildToolContinuationPayload(source, assistantPreamble: string.Empty);
        var decoded = _compiler.Decode(source, raw);
        using var request = _compiler.CreateProviderRequest(decoded, Model(), Backend(target));
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        AssertValidUpstreamSchema(target, body);

        if (target == BackendProtocol.OpenAiResponses)
        {
            var input = body["input"]?.AsArray();
            Assert.IsNotNull(input, body.ToJsonString());
            Assert.IsTrue(input.OfType<JsonObject>().Any(i => i["type"]?.ToString() == "function_call" && i["call_id"]?.ToString() == "call_mem_1"), body.ToJsonString());
            Assert.IsTrue(input.OfType<JsonObject>().Any(i => i["type"]?.ToString() == "function_call_output" && i["call_id"]?.ToString() == "call_mem_1"), body.ToJsonString());
            Assert.IsFalse(
                input.OfType<JsonObject>().Any(i => i["type"]?.ToString() == "message" && i["role"]?.ToString() == "assistant"),
                $"Empty assistant message must not be emitted before function_call: {body.ToJsonString()}");
        }
        else
        {
            var messages = body["messages"]?.AsArray();
            Assert.IsNotNull(messages, body.ToJsonString());
            var assistant = messages.OfType<JsonObject>().FirstOrDefault(m => m["role"]?.ToString() == "assistant");
            var tool = messages.OfType<JsonObject>().FirstOrDefault(m => m["role"]?.ToString() == "tool");
            Assert.IsNotNull(assistant, body.ToJsonString());
            Assert.IsNotNull(tool, body.ToJsonString());
            Assert.AreEqual("search_memory", assistant["tool_calls"]?[0]?["function"]?["name"]?.ToString());
            Assert.AreEqual("call_mem_1", tool["tool_call_id"]?.ToString());
        }
    }

    [TestMethod]
    [DynamicData(nameof(AllDialectPairs))]
    public async Task ToolCallContinuationWithAssistantPreamble_AllDialectsToAllBackends_PreservesPreambleAndSchema(
        ProtocolDialect source,
        BackendProtocol target)
    {
        const string preamble = "Checking your saved memory.";
        var raw = BuildToolContinuationPayload(source, assistantPreamble: preamble);
        var decoded = _compiler.Decode(source, raw);
        using var request = _compiler.CreateProviderRequest(decoded, Model(), Backend(target));
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        AssertValidUpstreamSchema(target, body);

        if (target == BackendProtocol.OpenAiResponses)
        {
            var input = body["input"]?.AsArray();
            Assert.IsNotNull(input, body.ToJsonString());
            var assistantMsg = input.OfType<JsonObject>().FirstOrDefault(i => i["type"]?.ToString() == "message" && i["role"]?.ToString() == "assistant");
            Assert.IsNotNull(assistantMsg, body.ToJsonString());
            Assert.IsTrue(assistantMsg.ToJsonString().Contains(preamble, StringComparison.Ordinal), body.ToJsonString());
        }
        else
        {
            var messages = body["messages"]?.AsArray();
            Assert.IsNotNull(messages, body.ToJsonString());
            var assistant = messages.OfType<JsonObject>().FirstOrDefault(m => m["role"]?.ToString() == "assistant");
            Assert.IsNotNull(assistant, body.ToJsonString());
            Assert.AreEqual(preamble, assistant["content"]?.ToString());
        }
    }

    [TestMethod]
    [DynamicData(nameof(AllDialectPairs))]
    public async Task MultimodalImageWithEmptyText_AllDialectsToAllBackends_SatisfiesStrictSchema(
        ProtocolDialect source,
        BackendProtocol target)
    {
        var raw = BuildImageOnlyPayload(source);
        var decoded = _compiler.Decode(source, raw);
        using var request = _compiler.CreateProviderRequest(decoded, Model(), Backend(target));
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        AssertValidUpstreamSchema(target, body);
    }

    [TestMethod]
    [DynamicData(nameof(AllDialectPairs))]
    public async Task ReasoningDefaultWhenUnset_AllDialectsToAllBackends_SatisfiesStrictSchema(
        ProtocolDialect source,
        BackendProtocol target)
    {
        var raw = BuildPlainPayload(source);
        var decoded = _compiler.Decode(source, raw);
        var backend = Backend(target);
        backend.ReasoningEffortOverride = "high";
        backend.ReasoningEffortMode = ReasoningEffortOverrideMode.DefaultWhenUnset;

        using var request = _compiler.CreateProviderRequest(decoded, Model(), backend);
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        AssertValidUpstreamSchema(target, body);

        if (target == BackendProtocol.OpenAiResponses)
        {
            Assert.AreEqual("high", body["reasoning"]?["effort"]?.ToString());
            if (source != ProtocolDialect.OpenAiResponses)
                Assert.AreEqual("auto", body["reasoning"]?["summary"]?.ToString());
        }
        else if (target == BackendProtocol.OpenAiChatCompletions)
        {
            Assert.AreEqual("high", body["reasoning_effort"]?.ToString());
        }
    }

    [TestMethod]
    [DynamicData(nameof(StructuredOutputDialectPairs))]
    public async Task StructuredOutputJsonSchema_StructuredDialectsToAllBackends_SatisfiesStrictSchema(
        ProtocolDialect source,
        BackendProtocol target)
    {
        var raw = BuildStructuredOutputPayload(source);
        var decoded = _compiler.Decode(source, raw);
        using var request = _compiler.CreateProviderRequest(decoded, Model(), Backend(target));
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        AssertValidUpstreamSchema(target, body);
        switch (target)
        {
            case BackendProtocol.OllamaNative:
                Assert.IsNotNull(body["format"]);
                break;
            case BackendProtocol.OpenAiChatCompletions:
                Assert.AreEqual("json_schema", body["response_format"]?["type"]?.ToString());
                break;
            case BackendProtocol.OpenAiResponses:
                Assert.AreEqual("json_schema", body["text"]?["format"]?["type"]?.ToString());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(target), target, null);
        }
    }

    [TestMethod]
    public void Normalizer_EnforcesCanonicalIrInvariantsWithoutMutatingOriginalBody()
    {
        var original = JsonNode.Parse("""{"model":"virtual","messages":[{"role":"assistant","content":""}]}""")!.AsObject();
        var originalSnapshot = original.ToJsonString();

        var dirty = new DecodedChatRequest(
            ProtocolDialect.OllamaNative,
            new GatewayChatRequest(
                Stream: false,
                Messages:
                [
                    new GatewayChatMessage("  ", [new GatewayTextContent("")]),
                    new GatewayChatMessage("system", [new GatewayTextContent("")]),
                    new GatewayChatMessage("assistant", [new GatewayTextContent("")]),
                    new GatewayChatMessage("user", [new GatewayTextContent(""), new GatewayImageContent(PngBase64, null, false, "  high  ")]),
                    new GatewayChatMessage("assistant", [
                        new GatewayTextContent(""),
                        new GatewayReasoningContent(""),
                        new GatewayToolCallContent("call_1", "ls", "not-valid-json")
                    ]),
                    new GatewayChatMessage("user", [new GatewayTextContent(""), new GatewayToolResultContent("call_1", "ok")])
                ],
                Options: new GatewayChatOptions(ReasoningEffort: "  high  "),
                Tools: [new GatewayToolDefinition("ls", "List files", "  ")],
                Instructions: "   "),
            original);

        var normalized = GatewayChatRequestNormalizer.Normalize(dirty);

        // OriginalBody stays strictly immutable.
        Assert.AreEqual(originalSnapshot, normalized.OriginalBody.ToJsonString());

        // Blank instructions trimmed to null, reasoning effort trimmed.
        Assert.IsNull(normalized.Request.Instructions);
        Assert.AreEqual("high", normalized.Request.Options.ReasoningEffort);

        // Blank system and empty assistant turns dropped; standalone empty user preserved.
        Assert.AreEqual(4, normalized.Request.Messages.Count);

        // 0: standalone empty user turn preserved with normalized "user" role.
        Assert.AreEqual("user", normalized.Request.Messages[0].Role);
        Assert.AreEqual(1, normalized.Request.Messages[0].Content.Count);
        Assert.AreEqual(string.Empty, ((GatewayTextContent)normalized.Request.Messages[0].Content[0]).Text);

        // 1: image-only user turn has empty text stripped, MIME sniffed, detail trimmed.
        Assert.AreEqual(1, normalized.Request.Messages[1].Content.Count);
        var image = (GatewayImageContent)normalized.Request.Messages[1].Content[0];
        Assert.AreEqual("image/png", image.MediaType);
        Assert.AreEqual("high", image.Detail);

        // 2: assistant tool_call turn has empty text and empty reasoning stripped, invalid arguments normalized to "{}".
        Assert.AreEqual(1, normalized.Request.Messages[2].Content.Count);
        var call = (GatewayToolCallContent)normalized.Request.Messages[2].Content[0];
        Assert.AreEqual("{}", call.ArgumentsJson);

        // 3: tool_result user turn has empty text stripped.
        Assert.AreEqual(1, normalized.Request.Messages[3].Content.Count);
        Assert.IsInstanceOfType<GatewayToolResultContent>(normalized.Request.Messages[3].Content[0]);

        // Tool schema normalized to "{}".
        Assert.AreEqual("{}", normalized.Request.Tools[0].InputSchemaJson);
    }

    [TestMethod]
    public async Task AnthropicUserToolResultWithEmptyText_ToOpenAiChatAndResponses_EmitsNoEmptyUserTurn()
    {
        const string body = """
        {
          "model":"virtual",
          "max_tokens":256,
          "messages":[
            {"role":"user","content":"list files"},
            {"role":"assistant","content":[{"type":"tool_use","id":"tool_1","name":"ls","input":{"path":"."}}]},
            {"role":"user","content":[{"type":"text","text":""},{"type":"tool_result","tool_use_id":"tool_1","content":"a.txt"}]}
          ]
        }
        """;
        var decoded = _compiler.Decode(ProtocolDialect.AnthropicMessages, body);

        using (var chatReq = _compiler.CreateProviderRequest(decoded, Model(), Backend(BackendProtocol.OpenAiChatCompletions)))
        {
            var chatJson = JsonNode.Parse(await chatReq.Content!.ReadAsStringAsync())!.AsObject();
            AssertValidUpstreamSchema(BackendProtocol.OpenAiChatCompletions, chatJson);
            var messages = chatJson["messages"]!.AsArray();
            Assert.AreEqual(3, messages.Count, chatJson.ToJsonString());
            Assert.AreEqual("tool", messages[2]?["role"]?.ToString());
        }

        using (var respReq = _compiler.CreateProviderRequest(decoded, Model(), Backend(BackendProtocol.OpenAiResponses)))
        {
            var respJson = JsonNode.Parse(await respReq.Content!.ReadAsStringAsync())!.AsObject();
            AssertValidUpstreamSchema(BackendProtocol.OpenAiResponses, respJson);
            var input = respJson["input"]!.AsArray();
            Assert.AreEqual(3, input.Count, respJson.ToJsonString());
            Assert.AreEqual("function_call_output", input[2]?["type"]?.ToString());
        }
    }

    private static void AssertValidUpstreamSchema(BackendProtocol target, JsonObject body, bool allowVendorTemplateKwargs = false)
    {
        Assert.IsFalse(string.IsNullOrWhiteSpace(body["model"]?.ToString()), $"Missing model: {body.ToJsonString()}");
        Assert.IsNotNull(body["stream"], $"Missing stream: {body.ToJsonString()}");

        switch (target)
        {
            case BackendProtocol.OllamaNative:
                AssertValidOllamaChatSchema(body);
                break;
            case BackendProtocol.OpenAiChatCompletions:
                AssertValidOpenAiChatSchema(body, allowVendorTemplateKwargs);
                break;
            case BackendProtocol.OpenAiResponses:
                AssertValidOpenAiResponsesSchema(body, allowVendorTemplateKwargs);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(target), target, null);
        }
    }

    private static void AssertValidOllamaChatSchema(JsonObject body)
    {
        Assert.IsNull(body["response_format"], body.ToJsonString());
        Assert.IsNull(body["reasoning_effort"], body.ToJsonString());
        Assert.IsNull(body["input"], body.ToJsonString());
        Assert.IsNull(body["thinking"], body.ToJsonString());

        var messages = body["messages"]?.AsArray();
        Assert.IsNotNull(messages, body.ToJsonString());
        Assert.IsTrue(messages.Count > 0, body.ToJsonString());

        foreach (var msg in messages.OfType<JsonObject>())
        {
            var role = msg["role"]?.ToString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(role), body.ToJsonString());
            if (role == "tool")
            {
                Assert.IsFalse(string.IsNullOrWhiteSpace(msg["tool_call_id"]?.ToString()), body.ToJsonString());
            }

            if (msg["images"] is JsonArray images)
            {
                foreach (var image in images)
                {
                    var b64 = image?.ToString() ?? string.Empty;
                    Assert.IsFalse(string.IsNullOrWhiteSpace(b64), body.ToJsonString());
                    Assert.IsFalse(b64.StartsWith("data:", StringComparison.OrdinalIgnoreCase), $"Ollama images must be raw base64: {body.ToJsonString()}");
                }
            }

            if (msg["tool_calls"] is JsonArray toolCalls)
            {
                foreach (var tc in toolCalls.OfType<JsonObject>())
                {
                    var fn = tc["function"] as JsonObject;
                    Assert.IsNotNull(fn, body.ToJsonString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(fn["name"]?.ToString()), body.ToJsonString());
                    Assert.IsInstanceOfType<JsonObject>(fn["arguments"], $"Ollama tool arguments must be a JSON object: {body.ToJsonString()}");
                }
            }
        }
    }

    private static void AssertValidOpenAiChatSchema(JsonObject body, bool allowVendorTemplateKwargs)
    {
        Assert.IsNull(body["options"], body.ToJsonString());
        Assert.IsNull(body["keep_alive"], body.ToJsonString());
        Assert.IsNull(body["think"], body.ToJsonString());
        Assert.IsNull(body["thinking"], body.ToJsonString());
        Assert.IsNull(body["format"], body.ToJsonString());
        Assert.IsNull(body["input"], body.ToJsonString());
        if (!allowVendorTemplateKwargs)
            Assert.IsNull(body["chat_template_kwargs"], $"Unexpected vLLM chat_template_kwargs on standard OpenAI Chat request: {body.ToJsonString()}");

        var messages = body["messages"]?.AsArray();
        Assert.IsNotNull(messages, body.ToJsonString());
        Assert.IsTrue(messages.Count > 0, body.ToJsonString());

        foreach (var msg in messages.OfType<JsonObject>())
        {
            var role = msg["role"]?.ToString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(role), body.ToJsonString());
            Assert.IsNotNull(msg["content"], body.ToJsonString());

            if (msg["content"] is JsonArray parts)
            {
                Assert.IsTrue(parts.Count > 0, body.ToJsonString());
                foreach (var part in parts.OfType<JsonObject>())
                {
                    var type = part["type"]?.ToString();
                    if (type == "text")
                        Assert.IsFalse(string.IsNullOrEmpty(part["text"]?.ToString()), $"Empty text part in multimodal OpenAI chat message: {body.ToJsonString()}");
                    if (type == "image_url")
                    {
                        var imgObj = part["image_url"] as JsonObject;
                        Assert.IsNotNull(imgObj, $"OpenAI Chat image_url must be an object: {body.ToJsonString()}");
                        Assert.IsFalse(string.IsNullOrWhiteSpace(imgObj["url"]?.ToString()), body.ToJsonString());
                    }
                }
            }

            if (role == "tool")
                Assert.IsFalse(string.IsNullOrWhiteSpace(msg["tool_call_id"]?.ToString()), body.ToJsonString());

            if (msg["tool_calls"] is JsonArray toolCalls)
            {
                foreach (var tc in toolCalls.OfType<JsonObject>())
                {
                    Assert.AreEqual("function", tc["type"]?.ToString(), body.ToJsonString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(tc["id"]?.ToString()), body.ToJsonString());
                    var fn = tc["function"] as JsonObject;
                    Assert.IsNotNull(fn, body.ToJsonString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(fn["name"]?.ToString()), body.ToJsonString());
                    AssertValidJsonString(fn["arguments"], body);
                }
            }
        }

        if (body["tools"] is JsonArray tools)
        {
            foreach (var tool in tools.OfType<JsonObject>())
            {
                Assert.AreEqual("function", tool["type"]?.ToString(), body.ToJsonString());
                Assert.IsFalse(string.IsNullOrWhiteSpace(tool["function"]?["name"]?.ToString()), body.ToJsonString());
                Assert.IsNotNull(tool["function"]?["parameters"], body.ToJsonString());
            }
        }
    }

    private static void AssertValidOpenAiResponsesSchema(JsonObject body, bool allowVendorTemplateKwargs)
    {
        Assert.IsNull(body["messages"], body.ToJsonString());
        Assert.IsNull(body["options"], body.ToJsonString());
        Assert.IsNull(body["keep_alive"], body.ToJsonString());
        Assert.IsNull(body["think"], body.ToJsonString());
        Assert.IsNull(body["thinking"], body.ToJsonString());
        Assert.IsNull(body["reasoning_effort"], body.ToJsonString());
        if (!allowVendorTemplateKwargs)
            Assert.IsNull(body["chat_template_kwargs"], $"Unexpected vLLM chat_template_kwargs on standard OpenAI Responses request: {body.ToJsonString()}");

        var input = body["input"];
        Assert.IsNotNull(input, body.ToJsonString());
        if (input is JsonValue strInput)
        {
            Assert.IsFalse(string.IsNullOrEmpty(strInput.ToString()), body.ToJsonString());
            return;
        }

        var items = input.AsArray();
        Assert.IsTrue(items.Count > 0, body.ToJsonString());

        foreach (var item in items.OfType<JsonObject>())
        {
            var type = item["type"]?.ToString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(type), body.ToJsonString());

            switch (type)
            {
                case "message":
                {
                    var role = item["role"]?.ToString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(role), body.ToJsonString());
                    var content = item["content"];
                    Assert.IsNotNull(content, body.ToJsonString());

                    if (content is JsonValue contentValue)
                    {
                        if (role == "assistant")
                            Assert.IsFalse(string.IsNullOrEmpty(contentValue.ToString()), $"Empty assistant message violates strict Claude/Vertex schema: {body.ToJsonString()}");
                    }
                    else if (content is JsonArray contentParts)
                    {
                        Assert.IsTrue(contentParts.Count > 0, body.ToJsonString());
                        foreach (var part in contentParts.OfType<JsonObject>())
                        {
                            var partType = part["type"]?.ToString();
                            if (partType is "input_text" or "output_text" or "text")
                                Assert.IsFalse(string.IsNullOrEmpty(part["text"]?.ToString()), $"Empty text block in Responses content: {body.ToJsonString()}");
                            if (partType == "input_image")
                            {
                                Assert.IsInstanceOfType<JsonValue>(part["image_url"], $"Responses input_image.image_url must be string: {body.ToJsonString()}");
                                Assert.IsFalse(string.IsNullOrWhiteSpace(part["image_url"]?.ToString()), body.ToJsonString());
                                Assert.IsFalse(string.IsNullOrWhiteSpace(part["detail"]?.ToString()), $"Responses input_image must include detail: {body.ToJsonString()}");
                            }
                        }
                    }
                    break;
                }
                case "function_call":
                    Assert.IsFalse(string.IsNullOrWhiteSpace(item["call_id"]?.ToString()), body.ToJsonString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(item["name"]?.ToString()), body.ToJsonString());
                    AssertValidJsonString(item["arguments"], body);
                    break;
                case "function_call_output":
                    Assert.IsFalse(string.IsNullOrWhiteSpace(item["call_id"]?.ToString()), body.ToJsonString());
                    Assert.IsNotNull(item["output"], body.ToJsonString());
                    break;
            }
        }

        if (body["tools"] is JsonArray tools)
        {
            foreach (var tool in tools.OfType<JsonObject>())
            {
                if (tool["type"]?.ToString() != "function") continue;
                Assert.IsFalse(string.IsNullOrWhiteSpace(tool["name"]?.ToString()), body.ToJsonString());
                Assert.IsNotNull(tool["parameters"], body.ToJsonString());
            }
        }
    }

    private static void AssertValidJsonString(JsonNode? node, JsonObject contextBody)
    {
        Assert.IsInstanceOfType<JsonValue>(node, $"Expected JSON string node: {contextBody.ToJsonString()}");
        var text = node.GetValue<string>();
        Assert.IsFalse(string.IsNullOrWhiteSpace(text), $"Expected non-empty JSON string: {contextBody.ToJsonString()}");
        try
        {
            Assert.IsNotNull(JsonNode.Parse(text), contextBody.ToJsonString());
        }
        catch (JsonException ex)
        {
            Assert.Fail($"Invalid JSON string '{text}' in {contextBody.ToJsonString()}: {ex.Message}");
        }
    }

    private static string BuildPlainPayload(ProtocolDialect source) => source switch
    {
        ProtocolDialect.OllamaNative =>
            """{"model":"virtual","stream":false,"messages":[{"role":"system","content":"Be concise."},{"role":"user","content":"hi"}]}""",
        ProtocolDialect.OpenAiChatCompletions =>
            """{"model":"virtual","stream":false,"messages":[{"role":"system","content":"Be concise."},{"role":"user","content":"hi"}]}""",
        ProtocolDialect.OpenAiResponses =>
            """{"model":"virtual","stream":false,"instructions":"Be concise.","input":[{"type":"message","role":"user","content":"hi"}]}""",
        ProtocolDialect.AnthropicMessages =>
            """{"model":"virtual","stream":false,"max_tokens":128,"system":"Be concise.","messages":[{"role":"user","content":"hi"}]}""",
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
    };

    private static string BuildThinkingPayload(ProtocolDialect source) => source switch
    {
        ProtocolDialect.OllamaNative =>
            """{"model":"virtual","stream":false,"think":true,"messages":[{"role":"system","content":"Be concise."},{"role":"user","content":"hi"}]}""",
        ProtocolDialect.OpenAiChatCompletions =>
            """{"model":"virtual","stream":false,"reasoning_effort":"high","messages":[{"role":"system","content":"Be concise."},{"role":"user","content":"hi"}]}""",
        ProtocolDialect.OpenAiResponses =>
            """{"model":"virtual","stream":false,"reasoning":{"effort":"high","summary":"auto"},"instructions":"Be concise.","input":[{"type":"message","role":"user","content":"hi"}]}""",
        ProtocolDialect.AnthropicMessages =>
            """{"model":"virtual","stream":false,"max_tokens":4096,"thinking":{"type":"enabled","budget_tokens":2048},"system":"Be concise.","messages":[{"role":"user","content":"hi"}]}""",
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
    };

    private static string BuildToolContinuationPayload(ProtocolDialect source, string assistantPreamble)
    {
        switch (source)
        {
            case ProtocolDialect.OllamaNative:
                return new JsonObject
                {
                    ["model"] = "virtual",
                    ["stream"] = false,
                    ["messages"] = new JsonArray
                    {
                        new JsonObject { ["role"] = "system", ["content"] = "Be concise." },
                        new JsonObject { ["role"] = "user", ["content"] = "hi" },
                        new JsonObject
                        {
                            ["role"] = "assistant",
                            ["content"] = assistantPreamble,
                            ["tool_calls"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["id"] = "call_mem_1",
                                    ["function"] = new JsonObject
                                    {
                                        ["name"] = "search_memory",
                                        ["arguments"] = new JsonObject { ["query"] = "hi" }
                                    }
                                }
                            }
                        },
                        new JsonObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = "call_mem_1",
                            ["content"] = "<memory_context>concise</memory_context>"
                        }
                    },
                    ["tools"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = "search_memory",
                                ["description"] = "Search memory",
                                ["parameters"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["properties"] = new JsonObject { ["query"] = new JsonObject { ["type"] = "string" } }
                                }
                            }
                        }
                    }
                }.ToJsonString();

            case ProtocolDialect.OpenAiChatCompletions:
                return new JsonObject
                {
                    ["model"] = "virtual",
                    ["stream"] = false,
                    ["messages"] = new JsonArray
                    {
                        new JsonObject { ["role"] = "system", ["content"] = "Be concise." },
                        new JsonObject { ["role"] = "user", ["content"] = "hi" },
                        new JsonObject
                        {
                            ["role"] = "assistant",
                            ["content"] = assistantPreamble,
                            ["tool_calls"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["id"] = "call_mem_1",
                                    ["type"] = "function",
                                    ["function"] = new JsonObject
                                    {
                                        ["name"] = "search_memory",
                                        ["arguments"] = "{\"query\":\"hi\"}"
                                    }
                                }
                            }
                        },
                        new JsonObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = "call_mem_1",
                            ["content"] = "<memory_context>concise</memory_context>"
                        }
                    },
                    ["tools"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = "search_memory",
                                ["description"] = "Search memory",
                                ["parameters"] = new JsonObject
                                {
                                    ["type"] = "object",
                                    ["properties"] = new JsonObject { ["query"] = new JsonObject { ["type"] = "string" } }
                                }
                            }
                        }
                    }
                }.ToJsonString();

            case ProtocolDialect.OpenAiResponses:
            {
                var input = new JsonArray
                {
                    new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = "hi" }
                };
                if (!string.IsNullOrEmpty(assistantPreamble))
                    input.Add(new JsonObject { ["type"] = "message", ["role"] = "assistant", ["content"] = assistantPreamble });
                input.Add(new JsonObject
                {
                    ["type"] = "function_call",
                    ["call_id"] = "call_mem_1",
                    ["name"] = "search_memory",
                    ["arguments"] = "{\"query\":\"hi\"}"
                });
                input.Add(new JsonObject
                {
                    ["type"] = "function_call_output",
                    ["call_id"] = "call_mem_1",
                    ["output"] = "<memory_context>concise</memory_context>"
                });
                return new JsonObject
                {
                    ["model"] = "virtual",
                    ["stream"] = false,
                    ["instructions"] = "Be concise.",
                    ["input"] = input,
                    ["tools"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "function",
                            ["name"] = "search_memory",
                            ["description"] = "Search memory",
                            ["parameters"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject { ["query"] = new JsonObject { ["type"] = "string" } }
                            }
                        }
                    }
                }.ToJsonString();
            }

            case ProtocolDialect.AnthropicMessages:
            {
                var assistantContent = new JsonArray();
                if (!string.IsNullOrEmpty(assistantPreamble))
                    assistantContent.Add(new JsonObject { ["type"] = "text", ["text"] = assistantPreamble });
                assistantContent.Add(new JsonObject
                {
                    ["type"] = "tool_use",
                    ["id"] = "call_mem_1",
                    ["name"] = "search_memory",
                    ["input"] = new JsonObject { ["query"] = "hi" }
                });
                return new JsonObject
                {
                    ["model"] = "virtual",
                    ["stream"] = false,
                    ["max_tokens"] = 128,
                    ["system"] = "Be concise.",
                    ["messages"] = new JsonArray
                    {
                        new JsonObject { ["role"] = "user", ["content"] = "hi" },
                        new JsonObject { ["role"] = "assistant", ["content"] = assistantContent },
                        new JsonObject
                        {
                            ["role"] = "user",
                            ["content"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["type"] = "tool_result",
                                    ["tool_use_id"] = "call_mem_1",
                                    ["content"] = "<memory_context>concise</memory_context>"
                                }
                            }
                        }
                    },
                    ["tools"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["name"] = "search_memory",
                            ["description"] = "Search memory",
                            ["input_schema"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject { ["query"] = new JsonObject { ["type"] = "string" } }
                            }
                        }
                    }
                }.ToJsonString();
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(source), source, null);
        }
    }

    private static string BuildImageOnlyPayload(ProtocolDialect source) => source switch
    {
        ProtocolDialect.OllamaNative => new JsonObject
        {
            ["model"] = "virtual",
            ["stream"] = false,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = "",
                    ["images"] = new JsonArray { PngBase64 }
                }
            }
        }.ToJsonString(),
        ProtocolDialect.OpenAiChatCompletions => new JsonObject
        {
            ["model"] = "virtual",
            ["stream"] = false,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = "" },
                        new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject { ["url"] = $"data:image/png;base64,{PngBase64}" }
                        }
                    }
                }
            }
        }.ToJsonString(),
        ProtocolDialect.OpenAiResponses => new JsonObject
        {
            ["model"] = "virtual",
            ["stream"] = false,
            ["input"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "message",
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "input_image",
                            ["image_url"] = $"data:image/png;base64,{PngBase64}"
                        }
                    }
                }
            }
        }.ToJsonString(),
        ProtocolDialect.AnthropicMessages => new JsonObject
        {
            ["model"] = "virtual",
            ["stream"] = false,
            ["max_tokens"] = 128,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = "" },
                        new JsonObject
                        {
                            ["type"] = "image",
                            ["source"] = new JsonObject
                            {
                                ["type"] = "base64",
                                ["media_type"] = "image/png",
                                ["data"] = PngBase64
                            }
                        }
                    }
                }
            }
        }.ToJsonString(),
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
    };

    private static string BuildStructuredOutputPayload(ProtocolDialect source)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["ok"] = new JsonObject { ["type"] = "boolean" } },
            ["required"] = new JsonArray { "ok" },
            ["additionalProperties"] = false
        };
        return source switch
        {
            ProtocolDialect.OllamaNative => new JsonObject
            {
                ["model"] = "virtual",
                ["stream"] = false,
                ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "Return JSON." } },
                ["format"] = schema
            }.ToJsonString(),
            ProtocolDialect.OpenAiChatCompletions => new JsonObject
            {
                ["model"] = "virtual",
                ["stream"] = false,
                ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "Return JSON." } },
                ["response_format"] = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new JsonObject
                    {
                        ["name"] = "result",
                        ["schema"] = schema,
                        ["strict"] = true
                    }
                }
            }.ToJsonString(),
            ProtocolDialect.OpenAiResponses => new JsonObject
            {
                ["model"] = "virtual",
                ["stream"] = false,
                ["input"] = new JsonArray
                {
                    new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = "Return JSON." }
                },
                ["text"] = new JsonObject
                {
                    ["format"] = new JsonObject
                    {
                        ["type"] = "json_schema",
                        ["name"] = "result",
                        ["schema"] = schema,
                        ["strict"] = true
                    }
                }
            }.ToJsonString(),
            _ => throw new ArgumentOutOfRangeException(nameof(source), source, null)
        };
    }

    private static VirtualModel Model() => new() { Id = 1, Name = "virtual:latest", Type = ModelType.Chat };

    private static VirtualModelBackend Backend(BackendProtocol protocol)
    {
        var providerType = protocol == BackendProtocol.OllamaNative ? ProviderType.Ollama : ProviderType.OpenAI;
        return new VirtualModelBackend
        {
            Id = 1,
            ProviderId = 1,
            UnderlyingModelName = "upstream-physical",
            Protocol = protocol,
            Provider = new OllamaProvider
            {
                Id = 1,
                Name = $"provider-{protocol}",
                BaseUrl = "http://upstream.test",
                ProviderType = providerType,
                SupportsOpenAiChatCompletions = protocol == BackendProtocol.OpenAiChatCompletions,
                SupportsOpenAiResponses = protocol == BackendProtocol.OpenAiResponses
            }
        };
    }
}
