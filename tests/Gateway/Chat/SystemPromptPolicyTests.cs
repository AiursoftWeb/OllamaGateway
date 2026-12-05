using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Gateway;
using Aiursoft.OllamaGateway.Gateway.Chat;

namespace Aiursoft.OllamaGateway.Tests.Gateway.Chat;

[TestClass]
public class SystemPromptPolicyTests
{
    private const string SystemIdentity = "You are Claude Code, Anthropic's official CLI for Claude.";
    private const string DeveloperRule = "Workspace: /srv/app. Follow AGENTS.md strictly.";
    private const string UserPrompt = "Fix the failing unit test";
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

    [TestMethod]
    [DynamicData(nameof(AllDialectPairs))]
    public async Task Passthrough_AllDialectsToAllBackends_PreservesSystemPrompt(
        ProtocolDialect source,
        BackendProtocol target)
    {
        var decoded = _compiler.Decode(source, BuildPayloadWithSystemAndMultiTurn(source));
        var backend = CreateBackend(target, SystemPromptPolicy.Passthrough);

        using var request = _compiler.CreateProviderRequest(decoded, CreateModel(), backend);
        var rawJson = await request.Content!.ReadAsStringAsync();
        var allText = CollectAllStrings(JsonNode.Parse(rawJson));

        StringAssert.Contains(allText, SystemIdentity);
        StringAssert.Contains(allText, DeveloperRule);
        StringAssert.Contains(allText, UserPrompt);
    }

    [TestMethod]
    [DynamicData(nameof(AllDialectPairs))]
    public async Task Strip_AllDialectsToAllBackends_RemovesAllSystemDeveloperAndInstructions(
        ProtocolDialect source,
        BackendProtocol target)
    {
        var decoded = _compiler.Decode(source, BuildPayloadWithSystemAndMultiTurn(source));
        var backend = CreateBackend(target, SystemPromptPolicy.Strip);

        using var request = _compiler.CreateProviderRequest(decoded, CreateModel(), backend);
        var rawJson = await request.Content!.ReadAsStringAsync();
        var body = JsonNode.Parse(rawJson)!.AsObject();

        var allText = CollectAllStrings(body);
        Assert.IsNull(body["instructions"], rawJson);
        Assert.IsNull(body["system"], rawJson);
        Assert.IsFalse(allText.Contains(SystemIdentity, StringComparison.Ordinal), rawJson);
        Assert.IsFalse(allText.Contains("Claude Code", StringComparison.Ordinal), rawJson);
        Assert.IsFalse(allText.Contains(DeveloperRule, StringComparison.Ordinal), rawJson);
        StringAssert.Contains(allText, UserPrompt);

        var roles = ExtractRoles(target, body);
        CollectionAssert.AreEqual(new[] { "user", "assistant", "user" }, roles, rawJson);
    }

    [TestMethod]
    [DynamicData(nameof(AllDialectPairs))]
    public async Task ConvertToUser_AllDialectsToAllBackends_MergesIntoFirstUserWithoutConsecutiveUsers(
        ProtocolDialect source,
        BackendProtocol target)
    {
        var decoded = _compiler.Decode(source, BuildPayloadWithSystemAndMultiTurn(source));
        var backend = CreateBackend(target, SystemPromptPolicy.ConvertToUser);

        using var request = _compiler.CreateProviderRequest(decoded, CreateModel(), backend);
        var rawJson = await request.Content!.ReadAsStringAsync();
        var body = JsonNode.Parse(rawJson)!.AsObject();

        Assert.IsNull(body["instructions"], rawJson);
        Assert.IsNull(body["system"], rawJson);

        var roles = ExtractRoles(target, body);
        CollectionAssert.AreEqual(new[] { "user", "assistant", "user" }, roles, rawJson);
        AssertNoConsecutiveUsers(roles, rawJson);

        var firstUserText = ExtractMessageTextAt(target, body, 0);
        StringAssert.Contains(firstUserText, SystemIdentity);
        StringAssert.Contains(firstUserText, DeveloperRule);
        StringAssert.Contains(firstUserText, UserPrompt);

        var secondUserText = ExtractMessageTextAt(target, body, 2);
        Assert.AreEqual("Run test suite now", secondUserText);
    }

    [TestMethod]
    public async Task ConvertToUser_CodexSameDialectWithMidTurnDeveloper_PreservesTurn1PrefixAndMergesMidTurn()
    {
        const string payload = """
        {
          "model": "aiursoft-codex:latest",
          "stream": false,
          "instructions": "You are Codex CLI.",
          "input": [
            { "role": "developer", "content": [{ "type": "input_text", "text": "Permissions: read-only" }] },
            { "type": "message", "role": "user", "content": [{ "type": "input_text", "text": "Inspect repo" }] },
            { "type": "message", "role": "assistant", "content": [{ "type": "output_text", "text": "Checked." }] },
            { "role": "developer", "content": [{ "type": "input_text", "text": "Permissions updated: workspace-write" }] },
            { "type": "message", "role": "user", "content": [{ "type": "input_text", "text": "Apply fix" }] }
          ]
        }
        """;

        var decoded = _compiler.Decode(ProtocolDialect.OpenAiResponses, payload);
        var backend = CreateBackend(BackendProtocol.OpenAiResponses, SystemPromptPolicy.ConvertToUser);

        using var request = _compiler.CreateProviderRequest(decoded, CreateModel(), backend);
        var rawJson = await request.Content!.ReadAsStringAsync();
        var body = JsonNode.Parse(rawJson)!.AsObject();

        Assert.IsNull(body["instructions"], rawJson);
        var roles = ExtractRoles(BackendProtocol.OpenAiResponses, body);
        CollectionAssert.AreEqual(new[] { "user", "assistant", "user" }, roles, rawJson);

        var turn1User = ExtractMessageTextAt(BackendProtocol.OpenAiResponses, body, 0);
        Assert.AreEqual("You are Codex CLI.\n\nPermissions: read-only\n\nInspect repo", turn1User);

        var turn2User = ExtractMessageTextAt(BackendProtocol.OpenAiResponses, body, 2);
        Assert.AreEqual("Permissions updated: workspace-write\n\nApply fix", turn2User);
    }

    [TestMethod]
    public async Task ResponsesStringShorthand_StripAndConvertToUser_HandleTopLevelInstructions()
    {
        const string payload = """
        {
          "model": "aiursoft-codex:latest",
          "stream": false,
          "instructions": "You are Codex.",
          "input": "Hello world"
        }
        """;

        var decoded = _compiler.Decode(ProtocolDialect.OpenAiResponses, payload);

        using (var strippedReq = _compiler.CreateProviderRequest(
                   decoded,
                   CreateModel(),
                   CreateBackend(BackendProtocol.OpenAiResponses, SystemPromptPolicy.Strip)))
        {
            var stripped = JsonNode.Parse(await strippedReq.Content!.ReadAsStringAsync())!.AsObject();
            Assert.IsNull(stripped["instructions"]);
            Assert.AreEqual("Hello world", stripped["input"]?.ToString());
        }

        using (var convertedReq = _compiler.CreateProviderRequest(
                   decoded,
                   CreateModel(),
                   CreateBackend(BackendProtocol.OpenAiResponses, SystemPromptPolicy.ConvertToUser)))
        {
            var converted = JsonNode.Parse(await convertedReq.Content!.ReadAsStringAsync())!.AsObject();
            Assert.IsNull(converted["instructions"]);
            Assert.AreEqual("You are Codex.\n\nHello world", converted["input"]?.ToString());
        }
    }

    [TestMethod]
    public async Task ConvertToUser_ImageOnlyMultimodalUserTurn_InsertsTextPartBeforeImage()
    {
        var openAiPayload = new JsonObject
        {
            ["model"] = "virtual:latest",
            ["stream"] = false,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = "Describe diagrams accurately." },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject { ["url"] = $"data:image/png;base64,{PngBase64}" }
                        }
                    }
                }
            }
        }.ToJsonString();

        var decoded = _compiler.Decode(ProtocolDialect.OpenAiChatCompletions, openAiPayload);

        using (var chatReq = _compiler.CreateProviderRequest(
                   decoded,
                   CreateModel(),
                   CreateBackend(BackendProtocol.OpenAiChatCompletions, SystemPromptPolicy.ConvertToUser)))
        {
            var body = JsonNode.Parse(await chatReq.Content!.ReadAsStringAsync())!.AsObject();
            var messages = body["messages"]!.AsArray();
            Assert.AreEqual(1, messages.Count);
            Assert.AreEqual("user", messages[0]?["role"]?.ToString());
            var parts = messages[0]?["content"]?.AsArray();
            Assert.IsNotNull(parts);
            Assert.AreEqual(2, parts.Count);
            Assert.AreEqual("text", parts[0]?["type"]?.ToString());
            Assert.AreEqual("Describe diagrams accurately.", parts[0]?["text"]?.ToString());
            Assert.AreEqual("image_url", parts[1]?["type"]?.ToString());
        }

        using (var respReq = _compiler.CreateProviderRequest(
                   decoded,
                   CreateModel(),
                   CreateBackend(BackendProtocol.OpenAiResponses, SystemPromptPolicy.ConvertToUser)))
        {
            var body = JsonNode.Parse(await respReq.Content!.ReadAsStringAsync())!.AsObject();
            Assert.IsNull(body["instructions"]);
            var input = body["input"]!.AsArray();
            Assert.AreEqual(1, input.Count);
            Assert.AreEqual("user", input[0]?["role"]?.ToString());
            var parts = input[0]?["content"]?.AsArray();
            Assert.IsNotNull(parts);
            Assert.AreEqual(2, parts.Count);
            Assert.AreEqual("input_text", parts[0]?["type"]?.ToString());
            Assert.AreEqual("Describe diagrams accurately.", parts[0]?["text"]?.ToString());
            Assert.AreEqual("input_image", parts[1]?["type"]?.ToString());
        }
    }

    [TestMethod]
    public async Task ConvertToUser_AssistantPrefillAndMidTurnSystemBeforeAssistant_NeverEmitsConsecutiveUsers()
    {
        const string prefillPayload = """
        {
          "model": "virtual:latest",
          "stream": false,
          "messages": [
            { "role": "system", "content": "System seed" },
            { "role": "assistant", "content": "Ready." },
            { "role": "user", "content": "Question" },
            { "role": "system", "content": "Mid-turn reminder" },
            { "role": "assistant", "content": "Done." },
            { "role": "system", "content": "Trailing note" }
          ]
        }
        """;

        var decoded = _compiler.Decode(ProtocolDialect.OpenAiChatCompletions, prefillPayload);
        using var req = _compiler.CreateProviderRequest(
            decoded,
            CreateModel(),
            CreateBackend(BackendProtocol.OpenAiChatCompletions, SystemPromptPolicy.ConvertToUser));
        var rawJson = await req.Content!.ReadAsStringAsync();
        var body = JsonNode.Parse(rawJson)!.AsObject();

        var roles = ExtractRoles(BackendProtocol.OpenAiChatCompletions, body);
        CollectionAssert.AreEqual(new[] { "user", "assistant", "user", "assistant", "user" }, roles, rawJson);
        AssertNoConsecutiveUsers(roles, rawJson);
        Assert.AreEqual("System seed", ExtractMessageTextAt(BackendProtocol.OpenAiChatCompletions, body, 0));
        Assert.AreEqual("Question\n\nMid-turn reminder", ExtractMessageTextAt(BackendProtocol.OpenAiChatCompletions, body, 2));
        Assert.AreEqual("Trailing note", ExtractMessageTextAt(BackendProtocol.OpenAiChatCompletions, body, 4));
    }

    private static string BuildPayloadWithSystemAndMultiTurn(ProtocolDialect dialect) => dialect switch
    {
        ProtocolDialect.OllamaNative => new JsonObject
        {
            ["model"] = "virtual:latest",
            ["stream"] = false,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = SystemIdentity },
                new JsonObject { ["role"] = "developer", ["content"] = DeveloperRule },
                new JsonObject { ["role"] = "user", ["content"] = UserPrompt },
                new JsonObject { ["role"] = "assistant", ["content"] = "Investigating." },
                new JsonObject { ["role"] = "user", ["content"] = "Run test suite now" }
            }
        }.ToJsonString(),

        ProtocolDialect.OpenAiChatCompletions => new JsonObject
        {
            ["model"] = "virtual:latest",
            ["stream"] = false,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = SystemIdentity },
                new JsonObject { ["role"] = "developer", ["content"] = DeveloperRule },
                new JsonObject { ["role"] = "user", ["content"] = UserPrompt },
                new JsonObject { ["role"] = "assistant", ["content"] = "Investigating." },
                new JsonObject { ["role"] = "user", ["content"] = "Run test suite now" }
            }
        }.ToJsonString(),

        ProtocolDialect.OpenAiResponses => new JsonObject
        {
            ["model"] = "virtual:latest",
            ["stream"] = false,
            ["instructions"] = SystemIdentity,
            ["input"] = new JsonArray
            {
                new JsonObject { ["type"] = "message", ["role"] = "developer", ["content"] = DeveloperRule },
                new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = UserPrompt },
                new JsonObject { ["type"] = "message", ["role"] = "assistant", ["content"] = "Investigating." },
                new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = "Run test suite now" }
            }
        }.ToJsonString(),

        ProtocolDialect.AnthropicMessages => new JsonObject
        {
            ["model"] = "virtual:latest",
            ["stream"] = false,
            ["max_tokens"] = 1024,
            ["system"] = new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = SystemIdentity },
                new JsonObject { ["type"] = "text", ["text"] = DeveloperRule }
            },
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["content"] = UserPrompt },
                new JsonObject { ["role"] = "assistant", ["content"] = "Investigating." },
                new JsonObject { ["role"] = "user", ["content"] = "Run test suite now" }
            }
        }.ToJsonString(),

        _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, null)
    };

    private static string[] ExtractRoles(BackendProtocol target, JsonObject body)
    {
        if (target == BackendProtocol.OpenAiResponses)
        {
            return body["input"]!.AsArray()
                .OfType<JsonObject>()
                .Select(item => item["role"]?.ToString() ?? item["type"]?.ToString() ?? string.Empty)
                .ToArray();
        }

        return body["messages"]!.AsArray()
            .OfType<JsonObject>()
            .Select(msg => msg["role"]?.ToString() ?? string.Empty)
            .ToArray();
    }

    private static string ExtractMessageTextAt(BackendProtocol target, JsonObject body, int index)
    {
        var item = target == BackendProtocol.OpenAiResponses
            ? body["input"]!.AsArray()[index]!.AsObject()
            : body["messages"]!.AsArray()[index]!.AsObject();

        var content = item["content"];
        if (content is JsonValue val)
            return val.ToString();
        if (content is JsonArray arr)
            return string.Join("\n", arr.OfType<JsonObject>().Select(part => part["text"]?.ToString() ?? string.Empty));
        return string.Empty;
    }

    private static void AssertNoConsecutiveUsers(IReadOnlyList<string> roles, string rawJson)
    {
        for (var i = 1; i < roles.Count; i++)
        {
            Assert.IsFalse(
                roles[i - 1] == "user" && roles[i] == "user",
                $"Consecutive user roles at index {i - 1}..{i} violate strict alternation: {rawJson}");
        }
    }

    private static VirtualModel CreateModel() => new() { Id = 1, Name = "virtual:latest", Type = ModelType.Chat };

    private static VirtualModelBackend CreateBackend(BackendProtocol protocol, SystemPromptPolicy policy)
    {
        var providerType = protocol == BackendProtocol.OllamaNative ? ProviderType.Ollama : ProviderType.OpenAI;
        return new VirtualModelBackend
        {
            Id = 1,
            ProviderId = 1,
            UnderlyingModelName = "upstream-physical",
            Protocol = protocol,
            SystemPromptPolicy = policy,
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

    private static string CollectAllStrings(JsonNode? node)
    {
        var values = new List<string>();
        Visit(node);
        return string.Join("\n", values);

        void Visit(JsonNode? current)
        {
            switch (current)
            {
                case JsonValue value when value.TryGetValue<string>(out var text):
                    values.Add(text);
                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        Visit(item);
                    }
                    break;
                case JsonObject obj:
                    foreach (var kv in obj)
                    {
                        Visit(kv.Value);
                    }
                    break;
            }
        }
    }
}
