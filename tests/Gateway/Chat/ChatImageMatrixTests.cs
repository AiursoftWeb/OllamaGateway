using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Gateway;
using Aiursoft.OllamaGateway.Gateway.Chat;

namespace Aiursoft.OllamaGateway.Tests.Gateway.Chat;

[TestClass]
public class ChatImageMatrixTests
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

    // Real minimal valid magic-byte prefixes for MIME sniffing tests.
    private const string PngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    private const string JpegBase64 = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAACf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AVN//2Q==";
    private const string WebpBase64 = "UklGRh4AAABXRUJQVlA4TBEAAAAvAAAAAAfQ//73v/+BiOh/AAA=";
    private const string GifBase64 = "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";

    private static VirtualModel Model() => new() { Id = 1, Name = "vision-model:latest" };

    private static VirtualModelBackend Backend(BackendProtocol protocol)
    {
        var providerType = protocol == BackendProtocol.OllamaNative ? ProviderType.Ollama : ProviderType.OpenAI;
        return new VirtualModelBackend
        {
            Id = 1,
            ProviderId = 1,
            UnderlyingModelName = "upstream-vision",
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

    private static string BuildClientPayload(
        ProtocolDialect dialect,
        string? text,
        IReadOnlyList<(string Base64, string MediaType)> images,
        bool includeFollowUpTurn = false)
    {
        switch (dialect)
        {
            case ProtocolDialect.OllamaNative:
            {
                var firstMessage = new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = text ?? string.Empty,
                    ["images"] = new JsonArray(images.Select(img => JsonValue.Create(img.Base64)).ToArray<JsonNode?>())
                };
                var messages = new JsonArray { firstMessage };
                if (includeFollowUpTurn)
                {
                    messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = "Got it." });
                    messages.Add(new JsonObject { ["role"] = "user", ["content"] = "And the color?" });
                }
                return new JsonObject { ["model"] = "vision-model:latest", ["stream"] = false, ["messages"] = messages }.ToJsonString();
            }
            case ProtocolDialect.OpenAiChatCompletions:
            {
                var content = new JsonArray();
                if (!string.IsNullOrEmpty(text))
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = text });
                foreach (var img in images)
                {
                    content.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = $"data:{img.MediaType};base64,{img.Base64}" }
                    });
                }
                var messages = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = content } };
                if (includeFollowUpTurn)
                {
                    messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = "Got it." });
                    messages.Add(new JsonObject { ["role"] = "user", ["content"] = "And the color?" });
                }
                return new JsonObject { ["model"] = "vision-model:latest", ["stream"] = false, ["messages"] = messages }.ToJsonString();
            }
            case ProtocolDialect.OpenAiResponses:
            {
                var content = new JsonArray();
                if (!string.IsNullOrEmpty(text))
                    content.Add(new JsonObject { ["type"] = "input_text", ["text"] = text });
                foreach (var img in images)
                {
                    content.Add(new JsonObject
                    {
                        ["type"] = "input_image",
                        ["image_url"] = $"data:{img.MediaType};base64,{img.Base64}"
                    });
                }
                var input = new JsonArray { new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = content } };
                if (includeFollowUpTurn)
                {
                    input.Add(new JsonObject { ["type"] = "message", ["role"] = "assistant", ["content"] = "Got it." });
                    input.Add(new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = "And the color?" });
                }
                return new JsonObject { ["model"] = "vision-model:latest", ["stream"] = false, ["input"] = input }.ToJsonString();
            }
            case ProtocolDialect.AnthropicMessages:
            {
                var content = new JsonArray();
                if (!string.IsNullOrEmpty(text))
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = text });
                foreach (var img in images)
                {
                    content.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["source"] = new JsonObject
                        {
                            ["type"] = "base64",
                            ["media_type"] = img.MediaType,
                            ["data"] = img.Base64
                        }
                    });
                }
                var messages = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = content } };
                if (includeFollowUpTurn)
                {
                    messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = "Got it." });
                    messages.Add(new JsonObject { ["role"] = "user", ["content"] = "And the color?" });
                }
                return new JsonObject { ["model"] = "vision-model:latest", ["stream"] = false, ["max_tokens"] = 128, ["messages"] = messages }.ToJsonString();
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(dialect), dialect, null);
        }
    }

    private static void AssertUpstreamContainsImages(
        BackendProtocol backendProtocol,
        JsonObject upstream,
        IReadOnlyList<(string Base64, string ExpectedMediaType)> expectedImages,
        string? expectedText,
        bool expectFollowUpTurn = false)
    {
        switch (backendProtocol)
        {
            case BackendProtocol.OllamaNative:
            {
                var messages = upstream["messages"]?.AsArray();
                Assert.IsNotNull(messages);
                Assert.AreEqual(expectFollowUpTurn ? 3 : 1, messages.Count);
                Assert.AreEqual(expectedText ?? string.Empty, messages[0]?["content"]?.ToString());
                var images = messages[0]?["images"]?.AsArray();
                Assert.IsNotNull(images, "Ollama backend must receive images array.");
                Assert.AreEqual(expectedImages.Count, images.Count);
                for (var i = 0; i < expectedImages.Count; i++)
                {
                    Assert.AreEqual(expectedImages[i].Base64, images[i]?.ToString());
                }
                break;
            }
            case BackendProtocol.OpenAiChatCompletions:
            {
                var messages = upstream["messages"]?.AsArray();
                Assert.IsNotNull(messages);
                Assert.AreEqual(expectFollowUpTurn ? 3 : 1, messages.Count);
                var content = messages[0]?["content"]?.AsArray();
                Assert.IsNotNull(content, "OpenAI Chat backend must receive multimodal content array.");
                var imageParts = content
                    .OfType<JsonObject>()
                    .Where(part => part["type"]?.ToString() == "image_url")
                    .ToList();
                Assert.AreEqual(expectedImages.Count, imageParts.Count);
                for (var i = 0; i < expectedImages.Count; i++)
                {
                    var expectedUrl = $"data:{expectedImages[i].ExpectedMediaType};base64,{expectedImages[i].Base64}";
                    Assert.AreEqual(expectedUrl, imageParts[i]["image_url"]?["url"]?.ToString());
                }
                if (!string.IsNullOrEmpty(expectedText))
                {
                    var textParts = content
                        .OfType<JsonObject>()
                        .Where(part => part["type"]?.ToString() == "text")
                        .Select(part => part["text"]?.ToString())
                        .ToList();
                    Assert.AreEqual(expectedText, string.Concat(textParts));
                }
                break;
            }
            case BackendProtocol.OpenAiResponses:
            {
                var input = upstream["input"]?.AsArray();
                Assert.IsNotNull(input);
                Assert.AreEqual(expectFollowUpTurn ? 3 : 1, input.Count);
                var content = input[0]?["content"]?.AsArray();
                Assert.IsNotNull(content, "OpenAI Responses backend must receive multimodal content array.");
                var imageParts = content
                    .OfType<JsonObject>()
                    .Where(part => part["type"]?.ToString() == "input_image")
                    .ToList();
                Assert.AreEqual(expectedImages.Count, imageParts.Count);
                for (var i = 0; i < expectedImages.Count; i++)
                {
                    var expectedUrl = $"data:{expectedImages[i].ExpectedMediaType};base64,{expectedImages[i].Base64}";
                    Assert.AreEqual(expectedUrl, imageParts[i]["image_url"]?.ToString());
                    var detail = imageParts[i]["detail"]?.ToString();
                    Assert.IsTrue(detail is "auto" or "low" or "high",
                        $"Responses input_image must include valid detail, got '{detail}'.");
                }
                if (!string.IsNullOrEmpty(expectedText))
                {
                    var textParts = content
                        .OfType<JsonObject>()
                        .Where(part => part["type"]?.ToString() == "input_text")
                        .Select(part => part["text"]?.ToString())
                        .ToList();
                    Assert.AreEqual(expectedText, string.Concat(textParts));
                }
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(backendProtocol), backendProtocol, null);
        }
    }

    public static IEnumerable<object[]> AllDialectBackendCombinations()
    {
        var dialects = new[]
        {
            ProtocolDialect.OllamaNative,
            ProtocolDialect.OpenAiChatCompletions,
            ProtocolDialect.OpenAiResponses,
            ProtocolDialect.AnthropicMessages
        };
        var backends = new[]
        {
            BackendProtocol.OllamaNative,
            BackendProtocol.OpenAiChatCompletions,
            BackendProtocol.OpenAiResponses
        };

        foreach (var dialect in dialects)
        {
            foreach (var backend in backends)
            {
                yield return [dialect, backend];
            }
        }
    }

    [TestMethod]
    [DynamicData(nameof(AllDialectBackendCombinations))]
    public async Task AllCombinations_SingleJpegWithText_PreservesJpegMediaTypeAndPayload(
        ProtocolDialect clientDialect,
        BackendProtocol backendProtocol)
    {
        var body = BuildClientPayload(clientDialect, "Describe this photo", [(JpegBase64, "image/jpeg")]);
        var decoded = _compiler.Decode(clientDialect, body);

        using var request = _compiler.CreateProviderRequest(decoded, Model(), Backend(backendProtocol));
        var upstream = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        AssertUpstreamContainsImages(
            backendProtocol,
            upstream,
            [(JpegBase64, "image/jpeg")],
            "Describe this photo");
    }

    [TestMethod]
    [DynamicData(nameof(AllDialectBackendCombinations))]
    public async Task AllCombinations_MultipleImagesAndFormats_PreservesOrderAndMediaTypes(
        ProtocolDialect clientDialect,
        BackendProtocol backendProtocol)
    {
        var images = new (string Base64, string MediaType)[]
        {
            (PngBase64, "image/png"),
            (JpegBase64, "image/jpeg"),
            (WebpBase64, "image/webp"),
            (GifBase64, "image/gif")
        };
        var body = BuildClientPayload(clientDialect, "Compare these four images", images);
        var decoded = _compiler.Decode(clientDialect, body);

        using var request = _compiler.CreateProviderRequest(decoded, Model(), Backend(backendProtocol));
        var upstream = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        AssertUpstreamContainsImages(backendProtocol, upstream, images, "Compare these four images");
    }

    [TestMethod]
    [DynamicData(nameof(AllDialectBackendCombinations))]
    public async Task AllCombinations_ImageOnlyMessage_CompilesValidPayload(
        ProtocolDialect clientDialect,
        BackendProtocol backendProtocol)
    {
        var body = BuildClientPayload(clientDialect, null, [(PngBase64, "image/png")]);
        var decoded = _compiler.Decode(clientDialect, body);

        using var request = _compiler.CreateProviderRequest(decoded, Model(), Backend(backendProtocol));
        var upstream = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        AssertUpstreamContainsImages(backendProtocol, upstream, [(PngBase64, "image/png")], null);
    }

    [TestMethod]
    [DynamicData(nameof(AllDialectBackendCombinations))]
    public async Task AllCombinations_MultiTurnHistoryWithImage_PreservesEarlierImage(
        ProtocolDialect clientDialect,
        BackendProtocol backendProtocol)
    {
        var body = BuildClientPayload(clientDialect, "What is this?", [(PngBase64, "image/png")], includeFollowUpTurn: true);
        var decoded = _compiler.Decode(clientDialect, body);

        using var request = _compiler.CreateProviderRequest(decoded, Model(), Backend(backendProtocol));
        var upstream = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();

        AssertUpstreamContainsImages(
            backendProtocol,
            upstream,
            [(PngBase64, "image/png")],
            "What is this?",
            expectFollowUpTurn: true);
    }

    [TestMethod]
    public async Task OllamaDataUriInImages_DoesNotDoubleWrapAndStripsPrefixForOllamaBackend()
    {
        var body = $$$"""
        {
          "model":"vision-model:latest",
          "stream":false,
          "messages":[{"role":"user","content":"Check","images":["data:image/jpeg;base64,{{{JpegBase64}}}","https://images.example.test/dog.webp"]}]
        }
        """;
        var decoded = _compiler.Decode(ProtocolDialect.OllamaNative, body);

        // Ollama -> Ollama passthrough must strip data: prefix to raw base64.
        using var ollamaReq = _compiler.CreateProviderRequest(decoded, Model(), Backend(BackendProtocol.OllamaNative));
        var ollamaJson = JsonNode.Parse(await ollamaReq.Content!.ReadAsStringAsync())!;
        Assert.AreEqual(JpegBase64, ollamaJson["messages"]?[0]?["images"]?[0]?.ToString());

        // Ollama -> OpenAI Chat must not double-wrap data URI and must preserve https URL.
        using var chatReq = _compiler.CreateProviderRequest(decoded, Model(), Backend(BackendProtocol.OpenAiChatCompletions));
        var chatContent = JsonNode.Parse(await chatReq.Content!.ReadAsStringAsync())?["messages"]?[0]?["content"]?.AsArray();
        Assert.AreEqual($"data:image/jpeg;base64,{JpegBase64}", chatContent?[1]?["image_url"]?["url"]?.ToString());
        Assert.AreEqual("https://images.example.test/dog.webp", chatContent?[2]?["image_url"]?["url"]?.ToString());

        // Ollama -> OpenAI Responses must not double-wrap data URI, preserve https URL, and include detail.
        using var responsesReq = _compiler.CreateProviderRequest(decoded, Model(), Backend(BackendProtocol.OpenAiResponses));
        var responsesContent = JsonNode.Parse(await responsesReq.Content!.ReadAsStringAsync())?["input"]?[0]?["content"]?.AsArray();
        Assert.AreEqual($"data:image/jpeg;base64,{JpegBase64}", responsesContent?[1]?["image_url"]?.ToString());
        Assert.AreEqual("auto", responsesContent?[1]?["detail"]?.ToString());
        Assert.AreEqual("https://images.example.test/dog.webp", responsesContent?[2]?["image_url"]?.ToString());
        Assert.AreEqual("auto", responsesContent?[2]?["detail"]?.ToString());
    }

    [TestMethod]
    public async Task AnthropicDataUriOrMissingMediaType_NormalizesAcrossAllBackends()
    {
        var body = $$$"""
        {
          "model":"vision-model:latest",
          "stream":false,
          "messages":[{"role":"user","content":[
            {"type":"text","text":"Check"},
            {"type":"image","source":{"type":"base64","data":"data:image/jpeg;base64,{{{JpegBase64}}}"}},
            {"type":"image","source":{"type":"base64","data":"{{{WebpBase64}}}"}}
          ]}]
        }
        """;
        var decoded = _compiler.Decode(ProtocolDialect.AnthropicMessages, body);

        using var ollamaReq = _compiler.CreateProviderRequest(decoded, Model(), Backend(BackendProtocol.OllamaNative));
        var ollamaImages = JsonNode.Parse(await ollamaReq.Content!.ReadAsStringAsync())?["messages"]?[0]?["images"]?.AsArray();
        Assert.AreEqual(JpegBase64, ollamaImages?[0]?.ToString());
        Assert.AreEqual(WebpBase64, ollamaImages?[1]?.ToString());

        using var chatReq = _compiler.CreateProviderRequest(decoded, Model(), Backend(BackendProtocol.OpenAiChatCompletions));
        var chatContent = JsonNode.Parse(await chatReq.Content!.ReadAsStringAsync())?["messages"]?[0]?["content"]?.AsArray();
        Assert.AreEqual($"data:image/jpeg;base64,{JpegBase64}", chatContent?[1]?["image_url"]?["url"]?.ToString());
        Assert.AreEqual($"data:image/webp;base64,{WebpBase64}", chatContent?[2]?["image_url"]?["url"]?.ToString());

        using var responsesReq = _compiler.CreateProviderRequest(decoded, Model(), Backend(BackendProtocol.OpenAiResponses));
        var responsesContent = JsonNode.Parse(await responsesReq.Content!.ReadAsStringAsync())?["input"]?[0]?["content"]?.AsArray();
        Assert.AreEqual($"data:image/jpeg;base64,{JpegBase64}", responsesContent?[1]?["image_url"]?.ToString());
        Assert.AreEqual("auto", responsesContent?[1]?["detail"]?.ToString());
        Assert.AreEqual($"data:image/webp;base64,{WebpBase64}", responsesContent?[2]?["image_url"]?.ToString());
        Assert.AreEqual("auto", responsesContent?[2]?["detail"]?.ToString());
    }

    [TestMethod]
    public async Task OpenAiResponsesObjectImageUrl_NormalizesAcrossAllBackends()
    {
        var body = $$$"""
        {
          "model":"vision-model:latest",
          "stream":false,
          "input":[{
            "type":"message",
            "role":"user",
            "content":[
              {"type":"input_text","text":"Inspect"},
              {"type":"input_image","image_url":{"url":"data:image/jpeg;base64,{{{JpegBase64}}}","detail":"high"}}
            ]
          }]
        }
        """;
        var decoded = _compiler.Decode(ProtocolDialect.OpenAiResponses, body);

        using var ollamaReq = _compiler.CreateProviderRequest(decoded, Model(), Backend(BackendProtocol.OllamaNative));
        var ollamaImages = JsonNode.Parse(await ollamaReq.Content!.ReadAsStringAsync())?["messages"]?[0]?["images"]?.AsArray();
        Assert.AreEqual(JpegBase64, ollamaImages?[0]?.ToString());

        using var chatReq = _compiler.CreateProviderRequest(decoded, Model(), Backend(BackendProtocol.OpenAiChatCompletions));
        var chatImage = JsonNode.Parse(await chatReq.Content!.ReadAsStringAsync())?["messages"]?[0]?["content"]?[1]?["image_url"];
        Assert.AreEqual($"data:image/jpeg;base64,{JpegBase64}", chatImage?["url"]?.ToString());
        Assert.AreEqual("high", chatImage?["detail"]?.ToString());

        using var responsesReq = _compiler.CreateProviderRequest(decoded, Model(), Backend(BackendProtocol.OpenAiResponses));
        var responsesImage = JsonNode.Parse(await responsesReq.Content!.ReadAsStringAsync())?["input"]?[0]?["content"]?[1];
        Assert.AreEqual($"data:image/jpeg;base64,{JpegBase64}", responsesImage?["image_url"]?.ToString());
        Assert.AreEqual("high", responsesImage?["detail"]?.ToString());
    }

    [TestMethod]
    public async Task OpenAiChatStringImageUrl_NormalizesOnSameDialectPassthrough()
    {
        var body = $$$"""
        {
          "model":"vision-model:latest",
          "stream":false,
          "messages":[{
            "role":"user",
            "content":[
              {"type":"text","text":"Inspect"},
              {"type":"image_url","image_url":"data:image/png;base64,{{{PngBase64}}}"}
            ]
          }]
        }
        """;
        var decoded = _compiler.Decode(ProtocolDialect.OpenAiChatCompletions, body);

        using var chatReq = _compiler.CreateProviderRequest(decoded, Model(), Backend(BackendProtocol.OpenAiChatCompletions));
        var chatImage = JsonNode.Parse(await chatReq.Content!.ReadAsStringAsync())?["messages"]?[0]?["content"]?[1]?["image_url"];
        Assert.IsInstanceOfType<JsonObject>(chatImage);
        Assert.AreEqual($"data:image/png;base64,{PngBase64}", chatImage["url"]?.ToString());
    }
}
