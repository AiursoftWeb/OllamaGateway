using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Gateway;
using Aiursoft.OllamaGateway.Gateway.Chat;

namespace Aiursoft.OllamaGateway.Tests.Gateway.Chat;

[TestClass]
public class StripEncryptedContentTests
{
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

    private const string MultiTurnResponsesPayload = """
    {
      "model": "aiursoft-codex:latest",
      "stream": false,
      "store": false,
      "include": ["reasoning.encrypted_content", "message.output_text.logprobs"],
      "input": [
        {
          "type": "message",
          "role": "user",
          "content": [{ "type": "input_text", "text": "Check the failing test" }]
        },
        {
          "type": "reasoning",
          "id": "rs_empty_shell",
          "summary": [],
          "encrypted_content": "gAAAAAB_empty_shell_blob"
        },
        {
          "type": "reasoning",
          "id": "rs_blank_summary",
          "summary": [{ "type": "summary_text", "text": "   " }],
          "encrypted_content": "gAAAAAB_blank_summary_blob"
        },
        {
          "type": "reasoning",
          "id": "rs_with_summary",
          "summary": [{ "type": "summary_text", "text": "Read test output first." }],
          "encrypted_content": "gAAAAAB_summary_blob"
        },
        {
          "type": "reasoning",
          "id": "rs_with_content",
          "summary": [],
          "content": [{ "type": "reasoning_text", "text": "Step 1: inspect assertion." }],
          "encrypted_content": "gAAAAAB_content_blob"
        },
        {
          "type": "message",
          "role": "assistant",
          "content": [{ "type": "output_text", "text": "Looking into it." }]
        }
      ]
    }
    """;

    [TestMethod]
    public async Task StripEncryptedContentDisabled_PreservesEncryptedContentEmptyReasoningAndInclude()
    {
        var decoded = _compiler.Decode(ProtocolDialect.OpenAiResponses, MultiTurnResponsesPayload);
        var backend = CreateResponsesBackend(stripEncryptedContent: false);

        using var request = _compiler.CreateProviderRequest(decoded, CreateModel(), backend);
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        var include = body["include"]!.AsArray();
        Assert.HasCount(2, include);
        Assert.AreEqual("reasoning.encrypted_content", include[0]!.ToString());
        Assert.AreEqual("message.output_text.logprobs", include[1]!.ToString());

        var input = body["input"]!.AsArray();
        Assert.HasCount(6, input);
        Assert.AreEqual("gAAAAAB_empty_shell_blob", input[1]!["encrypted_content"]?.ToString());
        Assert.AreEqual("gAAAAAB_blank_summary_blob", input[2]!["encrypted_content"]?.ToString());
        Assert.AreEqual("gAAAAAB_summary_blob", input[3]!["encrypted_content"]?.ToString());
        Assert.AreEqual("gAAAAAB_content_blob", input[4]!["encrypted_content"]?.ToString());
    }

    [TestMethod]
    public async Task StripEncryptedContentEnabled_RemovesEncryptedContentDropsEmptyReasoningAndPreservesReadableReasoning()
    {
        var decoded = _compiler.Decode(ProtocolDialect.OpenAiResponses, MultiTurnResponsesPayload);
        var backend = CreateResponsesBackend(stripEncryptedContent: true);

        using var request = _compiler.CreateProviderRequest(decoded, CreateModel(), backend);
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        var include = body["include"]!.AsArray();
        Assert.HasCount(1, include);
        Assert.AreEqual("message.output_text.logprobs", include[0]!.ToString());

        var input = body["input"]!.AsArray();
        Assert.HasCount(4, input);
        Assert.AreEqual("message", input[0]!["type"]?.ToString());
        Assert.AreEqual("user", input[0]!["role"]?.ToString());

        Assert.AreEqual("reasoning", input[1]!["type"]?.ToString());
        Assert.AreEqual("rs_with_summary", input[1]!["id"]?.ToString());
        Assert.IsNull(input[1]!["encrypted_content"]);
        Assert.AreEqual("Read test output first.", input[1]!["summary"]?[0]?["text"]?.ToString());

        Assert.AreEqual("reasoning", input[2]!["type"]?.ToString());
        Assert.AreEqual("rs_with_content", input[2]!["id"]?.ToString());
        Assert.IsNull(input[2]!["encrypted_content"]);
        Assert.AreEqual("Step 1: inspect assertion.", input[2]!["content"]?[0]?["text"]?.ToString());

        Assert.AreEqual("message", input[3]!["type"]?.ToString());
        Assert.AreEqual("assistant", input[3]!["role"]?.ToString());
    }

    [TestMethod]
    public async Task StripEncryptedContentEnabled_RemovesIncludeKeyWhenOnlyEncryptedContentPresent()
    {
        const string stringInputPayload = """
        {
          "model": "aiursoft-codex:latest",
          "stream": false,
          "store": false,
          "include": ["reasoning.encrypted_content"],
          "input": "Hello"
        }
        """;
        var decoded = _compiler.Decode(ProtocolDialect.OpenAiResponses, stringInputPayload);
        var backend = CreateResponsesBackend(stripEncryptedContent: true);

        using var request = _compiler.CreateProviderRequest(decoded, CreateModel(), backend);
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        Assert.IsNull(body["include"]);
        Assert.AreEqual("Hello", body["input"]?.ToString());
    }

    [TestMethod]
    public async Task StripEncryptedContentEnabled_KeepsSingleReasoningItemWhenOnlyInputEntry()
    {
        const string singleReasoningPayload = """
        {
          "model": "aiursoft-codex:latest",
          "stream": false,
          "store": false,
          "include": ["reasoning.encrypted_content"],
          "input": [
            {
              "type": "reasoning",
              "id": "rs_only",
              "summary": [],
              "encrypted_content": "gAAAAAB_only"
            }
          ]
        }
        """;
        var decoded = _compiler.Decode(ProtocolDialect.OpenAiResponses, singleReasoningPayload);
        var backend = CreateResponsesBackend(stripEncryptedContent: true);

        using var request = _compiler.CreateProviderRequest(decoded, CreateModel(), backend);
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        Assert.IsNull(body["include"]);
        var input = body["input"]!.AsArray();
        Assert.HasCount(1, input);
        Assert.AreEqual("reasoning", input[0]!["type"]?.ToString());
        Assert.IsNull(input[0]!["encrypted_content"]);
    }

    [TestMethod]
    public async Task StripEncryptedContent_DoesNotMutateOriginalBodyAcrossBackendAttempts()
    {
        var decoded = _compiler.Decode(ProtocolDialect.OpenAiResponses, MultiTurnResponsesPayload);
        var snapshotBefore = decoded.OriginalBody.ToJsonString();

        var primary = CreateResponsesBackend(stripEncryptedContent: false, baseUrl: "http://primary-codex.test");
        var fallback = CreateResponsesBackend(stripEncryptedContent: true, baseUrl: "http://fallback-vllm.test");

        using var primaryRequest = _compiler.CreateProviderRequest(decoded, CreateModel(), primary);
        var primaryBody = JsonNode.Parse(await primaryRequest.Content!.ReadAsStringAsync())!.AsObject();
        Assert.HasCount(6, primaryBody["input"]!.AsArray());
        Assert.IsNotNull(primaryBody["input"]![1]!["encrypted_content"]);

        using var fallbackRequest = _compiler.CreateProviderRequest(decoded, CreateModel(), fallback);
        var fallbackBody = JsonNode.Parse(await fallbackRequest.Content!.ReadAsStringAsync())!.AsObject();
        Assert.HasCount(4, fallbackBody["input"]!.AsArray());
        Assert.IsFalse(fallbackBody.ToJsonString().Contains("encrypted_content", StringComparison.Ordinal));

        using var primaryAgain = _compiler.CreateProviderRequest(decoded, CreateModel(), primary);
        var primaryAgainBody = JsonNode.Parse(await primaryAgain.Content!.ReadAsStringAsync())!.AsObject();
        Assert.HasCount(6, primaryAgainBody["input"]!.AsArray());
        Assert.IsNotNull(primaryAgainBody["input"]![1]!["encrypted_content"]);
        Assert.AreEqual(snapshotBefore, decoded.OriginalBody.ToJsonString());
    }

    private static VirtualModel CreateModel() => new()
    {
        Name = "aiursoft-codex:latest",
        Type = ModelType.Chat
    };

    private static VirtualModelBackend CreateResponsesBackend(
        bool stripEncryptedContent,
        string baseUrl = "http://fake-openai.test") => new()
    {
        UnderlyingModelName = "physical-responses",
        Protocol = BackendProtocol.OpenAiResponses,
        Provider = new OllamaProvider
        {
            Name = "Provider",
            BaseUrl = baseUrl,
            ProviderType = ProviderType.OpenAI,
            SupportsOpenAiChatCompletions = false,
            SupportsOpenAiResponses = true,
            StripEncryptedContent = stripEncryptedContent
        }
    };
}
