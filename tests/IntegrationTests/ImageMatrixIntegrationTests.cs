using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Gateway;
using Aiursoft.OllamaGateway.Services;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.OllamaGateway.Tests.IntegrationTests;

[TestClass]
public class ImageMatrixIntegrationTests : TestBase
{
    private const string VirtualModelName = "image-matrix:latest";
    private const string PhysicalModelName = "upstream-vision-model";
    private const string JpegBase64 = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAACf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AVN//2Q==";

    [TestInitialize]
    public override async Task CreateServer()
    {
        TestStartup.ClickhouseStub.Reset();
        TestStartup.ClickhouseStub.IsEnabled = false;
        TestStartup.OllamaStub.Reset();
        TestStartup.OllamaStub.UnderlyingModels = [PhysicalModelName];
        MockUpstreamState.Reset();

        await base.CreateServer();

        using var scope = Server!.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        await settings.UpdateSettingAsync(Configuration.SettingsMap.AllowAnonymousApiCall, "True");
    }

    public static IEnumerable<object[]> MatrixCases()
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
                yield return [dialect, backend, false];
                yield return [dialect, backend, true];
            }
        }
    }

    [TestMethod]
    [DynamicData(nameof(MatrixCases))]
    public async Task AllClientAndBackendCombinations_WithJpegImage_SucceedWithStrictUpstreamValidation(
        ProtocolDialect clientDialect,
        BackendProtocol backendProtocol,
        bool stream)
    {
        await ConfigureVirtualModelAsync(backendProtocol);
        ConfigureStrictMockUpstream(backendProtocol, stream);

        var (endpoint, payload) = BuildClientRequest(clientDialect, stream);
        using var response = await Http.PostAsync(
            endpoint,
            new StringContent(payload, Encoding.UTF8, "application/json"));
        var responseText = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(
            HttpStatusCode.OK,
            response.StatusCode,
            $"Combination {clientDialect} -> {backendProtocol} (stream={stream}) failed: {responseText}");
        StringAssert.Contains(
            responseText,
            "Saw JPEG image",
            $"Expected assistant text in response for {clientDialect} -> {backendProtocol} (stream={stream}), got: {responseText}");
    }

    private async Task ConfigureVirtualModelAsync(BackendProtocol backendProtocol)
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var stale = await db.VirtualModels
            .Include(m => m.VirtualModelBackends)
            .Where(m => m.Name == VirtualModelName)
            .ToListAsync();
        db.VirtualModels.RemoveRange(stale);
        await db.SaveChangesAsync();

        var provider = new OllamaProvider
        {
            Name = $"Matrix-{backendProtocol}-{Guid.NewGuid():N}",
            BaseUrl = "http://fake-upstream:11434",
            ProviderType = backendProtocol == BackendProtocol.OllamaNative ? ProviderType.Ollama : ProviderType.OpenAI,
            SupportsOpenAiChatCompletions = backendProtocol == BackendProtocol.OpenAiChatCompletions,
            SupportsOpenAiResponses = backendProtocol == BackendProtocol.OpenAiResponses
        };
        db.OllamaProviders.Add(provider);
        await db.SaveChangesAsync();

        var model = new VirtualModel { Name = VirtualModelName, Type = ModelType.Chat };
        model.VirtualModelBackends.Add(new VirtualModelBackend
        {
            ProviderId = provider.Id,
            UnderlyingModelName = PhysicalModelName,
            Protocol = backendProtocol,
            Enabled = true,
            IsHealthy = true,
            Priority = 1,
            Weight = 1
        });
        db.VirtualModels.Add(model);
        await db.SaveChangesAsync();
    }

    private static void ConfigureStrictMockUpstream(BackendProtocol backendProtocol, bool stream)
    {
        MockUpstreamState.Handler = async (req, ct) =>
        {
            var body = req.Content == null ? string.Empty : await req.Content.ReadAsStringAsync(ct);
            var json = JsonNode.Parse(body)?.AsObject();
            if (json == null)
            {
                return BadRequest("Upstream body must be JSON object.");
            }

            var validationError = ValidateUpstreamImagePayload(backendProtocol, json);
            if (validationError != null)
            {
                return BadRequest(validationError);
            }

            return BuildUpstreamOkResponse(backendProtocol, stream);
        };
    }

    private static string? ValidateUpstreamImagePayload(BackendProtocol backendProtocol, JsonObject json)
    {
        var expectedDataUri = $"data:image/jpeg;base64,{JpegBase64}";
        switch (backendProtocol)
        {
            case BackendProtocol.OllamaNative:
            {
                var images = json["messages"]?[0]?["images"]?.AsArray();
                if (images == null || images.Count != 1)
                    return "Ollama upstream expected 1 image in messages[0].images.";
                if (images[0]?.ToString() != JpegBase64)
                    return $"Ollama upstream expected raw base64 JPEG, got: {images[0]}";
                return null;
            }
            case BackendProtocol.OpenAiChatCompletions:
            {
                var content = json["messages"]?[0]?["content"]?.AsArray();
                var imagePart = content?.OfType<JsonObject>().FirstOrDefault(p => p["type"]?.ToString() == "image_url");
                if (imagePart == null)
                    return "OpenAI Chat upstream expected an image_url content part.";
                if (imagePart["image_url"] is not JsonObject imgObj)
                    return "OpenAI Chat upstream expected image_url to be an object.";
                if (imgObj["url"]?.ToString() != expectedDataUri)
                    return $"OpenAI Chat upstream expected {expectedDataUri}, got: {imgObj["url"]}";
                return null;
            }
            case BackendProtocol.OpenAiResponses:
            {
                var content = json["input"]?[0]?["content"]?.AsArray();
                var imagePart = content?.OfType<JsonObject>().FirstOrDefault(p => p["type"]?.ToString() == "input_image");
                if (imagePart == null)
                    return "OpenAI Responses upstream expected an input_image content part.";
                if (imagePart["image_url"] is not JsonValue)
                    return "OpenAI Responses upstream expected image_url to be a string.";
                if (imagePart["image_url"]?.ToString() != expectedDataUri)
                    return $"OpenAI Responses upstream expected {expectedDataUri}, got: {imagePart["image_url"]}";
                var detail = imagePart["detail"]?.ToString();
                if (detail is not ("auto" or "low" or "high"))
                    return "ResponseInputImageParam.detail: Field required";
                return null;
            }
            default:
                return $"Unexpected backend protocol {backendProtocol}.";
        }
    }

    private static HttpResponseMessage BadRequest(string error) => new(HttpStatusCode.BadRequest)
    {
        Content = new StringContent(
            new JsonObject { ["error"] = new JsonObject { ["message"] = error } }.ToJsonString(),
            Encoding.UTF8,
            "application/json")
    };

    private static HttpResponseMessage BuildUpstreamOkResponse(BackendProtocol backendProtocol, bool stream)
    {
        return backendProtocol switch
        {
            BackendProtocol.OllamaNative => stream
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$$"""
                        {"model":"{{{PhysicalModelName}}}","message":{"role":"assistant","content":"Saw JPEG image"},"done":false}
                        {"model":"{{{PhysicalModelName}}}","message":{"role":"assistant","content":""},"done":true,"prompt_eval_count":10,"eval_count":4}
                        """,
                        Encoding.UTF8,
                        "application/x-ndjson")
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$$"""{"model":"{{{PhysicalModelName}}}","message":{"role":"assistant","content":"Saw JPEG image"},"done":true,"prompt_eval_count":10,"eval_count":4}""",
                        Encoding.UTF8,
                        "application/json")
                },
            BackendProtocol.OpenAiChatCompletions => stream
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        data: {"id":"chatcmpl-1","object":"chat.completion.chunk","model":"upstream-vision-model","choices":[{"index":0,"delta":{"role":"assistant","content":"Saw JPEG image"},"finish_reason":null}]}

                        data: {"id":"chatcmpl-1","object":"chat.completion.chunk","model":"upstream-vision-model","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14}}

                        data: [DONE]

                        """,
                        Encoding.UTF8,
                        "text/event-stream")
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"id":"chatcmpl-1","object":"chat.completion","model":"upstream-vision-model","choices":[{"index":0,"message":{"role":"assistant","content":"Saw JPEG image"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14}}""",
                        Encoding.UTF8,
                        "application/json")
                },
            BackendProtocol.OpenAiResponses => stream
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        event: response.created
                        data: {"type":"response.created","response":{"id":"resp_1","object":"response","status":"in_progress","model":"upstream-vision-model","output":[]}}

                        event: response.output_text.delta
                        data: {"type":"response.output_text.delta","delta":"Saw JPEG image"}

                        event: response.completed
                        data: {"type":"response.completed","response":{"id":"resp_1","object":"response","status":"completed","model":"upstream-vision-model","output":[{"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"Saw JPEG image","annotations":[]}]}],"usage":{"input_tokens":10,"output_tokens":4,"total_tokens":14}}}

                        """,
                        Encoding.UTF8,
                        "text/event-stream")
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"id":"resp_1","object":"response","status":"completed","model":"upstream-vision-model","output":[{"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"Saw JPEG image","annotations":[]}]}],"usage":{"input_tokens":10,"output_tokens":4,"total_tokens":14}}""",
                        Encoding.UTF8,
                        "application/json")
                },
            _ => throw new ArgumentOutOfRangeException(nameof(backendProtocol), backendProtocol, null)
        };
    }

    private static (string Endpoint, string Payload) BuildClientRequest(ProtocolDialect dialect, bool stream)
    {
        var streamLiteral = stream ? "true" : "false";
        return dialect switch
        {
            ProtocolDialect.OllamaNative => ("/api/chat", $$$"""
                {"model":"{{{VirtualModelName}}}","stream":{{{streamLiteral}}},"messages":[{"role":"user","content":"What is this?","images":["{{{JpegBase64}}}"]}]}
                """),
            ProtocolDialect.OpenAiChatCompletions => ("/v1/chat/completions", $$$"""
                {"model":"{{{VirtualModelName}}}","stream":{{{streamLiteral}}},"messages":[{"role":"user","content":[{"type":"text","text":"What is this?"},{"type":"image_url","image_url":{"url":"data:image/jpeg;base64,{{{JpegBase64}}}"}}]}]}
                """),
            ProtocolDialect.OpenAiResponses => ("/v1/responses", $$$"""
                {"model":"{{{VirtualModelName}}}","stream":{{{streamLiteral}}},"input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"What is this?"},{"type":"input_image","image_url":"data:image/jpeg;base64,{{{JpegBase64}}}"}]}]}
                """),
            ProtocolDialect.AnthropicMessages => ("/v1/messages", $$$"""
                {"model":"{{{VirtualModelName}}}","stream":{{{streamLiteral}}},"max_tokens":64,"messages":[{"role":"user","content":[{"type":"text","text":"What is this?"},{"type":"image","source":{"type":"base64","media_type":"image/jpeg","data":"{{{JpegBase64}}}"}}]}]}
                """),
            _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, null)
        };
    }
}
