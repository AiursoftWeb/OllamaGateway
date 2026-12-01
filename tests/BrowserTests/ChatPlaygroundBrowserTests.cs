using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiursoft.OllamaGateway.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using SkiaSharp;
using static Microsoft.Playwright.Assertions;

namespace Aiursoft.OllamaGateway.Tests.BrowserTests;

[TestClass]
public class ChatPlaygroundBrowserTests : BrowserTestBase
{
    private const string VirtualModelName = "playground-vision:latest";
    private const string PhysicalModelName = "upstream-vision";

    [TestMethod]
    public async Task ChatPlayground_AllApiModes_SendUploadedPngToResponsesBackend()
    {
        var modelId = await SeedVisionModelAsync(BackendProtocol.OpenAiResponses);
        var pngBytes = CreateRedPngBytes();
        var expectedDataUri = $"data:image/png;base64,{Convert.ToBase64String(pngBytes)}";

        await SignInThroughBrowserAsync();
        await NavigateAsync($"/ChatPlayground?id={modelId}");

        foreach (var mode in new[] { "ollama", "openai", "openai-responses", "anthropic" })
        {
            string? capturedBody = null;
            MockUpstreamState.Reset();
            MockUpstreamState.Handler = async (req, ct) =>
            {
                var body = req.Content == null ? string.Empty : await req.Content.ReadAsStringAsync(ct);
                capturedBody = body;
                var json = JsonNode.Parse(body)?.AsObject();
                var content = json?["input"]?[0]?["content"]?.AsArray();
                var imagePart = content?.OfType<JsonObject>()
                    .FirstOrDefault(part => part["type"]?.ToString() == "input_image");
                if (imagePart == null ||
                    imagePart["image_url"]?.ToString() != expectedDataUri ||
                    imagePart["detail"]?.ToString() is not ("auto" or "low" or "high"))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent(
                            """{"error":{"message":"Missing or invalid input_image payload"}}""",
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$$$"""
                        event: response.created
                        data: {"type":"response.created","response":{"id":"resp_1","object":"response","status":"in_progress","model":"{{{{PhysicalModelName}}}}","output":[]}}

                        event: response.output_text.delta
                        data: {"type":"response.output_text.delta","delta":"Mode {{{{mode}}}} received PNG"}

                        event: response.completed
                        data: {"type":"response.completed","response":{"id":"resp_1","object":"response","status":"completed","model":"{{{{PhysicalModelName}}}}","output":[{"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"Mode {{{{mode}}}} received PNG","annotations":[]}]}],"usage":{"input_tokens":10,"output_tokens":5,"total_tokens":15}}}

                        """,
                        Encoding.UTF8,
                        "text/event-stream")
                };
            };

            await Page.Locator("#btnClearChat").ClickAsync();
            await Page.Locator("#apiMode").SelectOptionAsync(mode);
            await Page.Locator("#imageInput").SetInputFilesAsync(new FilePayload
            {
                Name = "sample.png",
                MimeType = "image/png",
                Buffer = pngBytes
            });

            await Expect(Page.Locator("#imagePreviewContainer img[src^='data:image/png;base64,']")).ToBeVisibleAsync();
            await Page.Locator("#userInput").FillAsync($"Inspect in {mode}");
            await Page.Locator("#btnSend").ClickAsync();

            await Expect(Page.Locator(".message-assistant .message-content").Last)
                .ToHaveTextAsync($"Mode {mode} received PNG");
            Assert.IsNotNull(capturedBody, $"Expected upstream request for mode '{mode}'.");
        }
    }

    [TestMethod]
    public async Task ChatPlayground_OpenAiMode_SendsUploadedPngToOpenAiChatBackend()
    {
        var modelId = await SeedVisionModelAsync(BackendProtocol.OpenAiChatCompletions);
        var pngBytes = CreateRedPngBytes();
        var expectedDataUri = $"data:image/png;base64,{Convert.ToBase64String(pngBytes)}";

        MockUpstreamState.Reset();
        MockUpstreamState.Handler = async (req, ct) =>
        {
            var body = req.Content == null ? string.Empty : await req.Content.ReadAsStringAsync(ct);
            var json = JsonNode.Parse(body)?.AsObject();
            var content = json?["messages"]?[0]?["content"]?.AsArray();
            var imagePart = content?.OfType<JsonObject>()
                .FirstOrDefault(part => part["type"]?.ToString() == "image_url");
            if (imagePart?["image_url"]?["url"]?.ToString() != expectedDataUri)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        """{"error":{"message":"No image received in OpenAI Chat payload"}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    data: {"id":"chatcmpl-1","object":"chat.completion.chunk","model":"upstream-vision","choices":[{"index":0,"delta":{"role":"assistant","content":"OpenAI Chat saw the PNG"},"finish_reason":null}]}

                    data: {"id":"chatcmpl-1","object":"chat.completion.chunk","model":"upstream-vision","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}

                    data: [DONE]

                    """,
                    Encoding.UTF8,
                    "text/event-stream")
            };
        };

        await SignInThroughBrowserAsync();
        await NavigateAsync($"/ChatPlayground?id={modelId}");

        await Page.Locator("#apiMode").SelectOptionAsync("openai");
        await Page.Locator("#imageInput").SetInputFilesAsync(new FilePayload
        {
            Name = "screenshot.png",
            MimeType = "image/png",
            Buffer = pngBytes
        });
        await Expect(Page.Locator("#imagePreviewContainer img[src^='data:image/png;base64,']")).ToBeVisibleAsync();
        await Page.Locator("#userInput").FillAsync("What is in this screenshot?");
        await Page.Locator("#btnSend").ClickAsync();

        await Expect(Page.Locator(".message-assistant .message-content").Last)
            .ToHaveTextAsync("OpenAI Chat saw the PNG");
    }

    private async Task<int> SeedVisionModelAsync(BackendProtocol protocol)
    {
        TestStartup.ClickhouseStub.Reset();
        TestStartup.ClickhouseStub.IsEnabled = false;
        TestStartup.OllamaStub.Reset();
        TestStartup.OllamaStub.UnderlyingModels = [PhysicalModelName];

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
            Name = $"BrowserVision-{protocol}-{Guid.NewGuid():N}",
            BaseUrl = "http://fake-browser-upstream:11434",
            ProviderType = protocol == BackendProtocol.OllamaNative ? ProviderType.Ollama : ProviderType.OpenAI,
            SupportsOpenAiChatCompletions = protocol == BackendProtocol.OpenAiChatCompletions,
            SupportsOpenAiResponses = protocol == BackendProtocol.OpenAiResponses
        };
        db.OllamaProviders.Add(provider);
        await db.SaveChangesAsync();

        var model = new VirtualModel { Name = VirtualModelName, Type = ModelType.Chat };
        model.VirtualModelBackends.Add(new VirtualModelBackend
        {
            ProviderId = provider.Id,
            UnderlyingModelName = PhysicalModelName,
            Protocol = protocol,
            Enabled = true,
            IsHealthy = true,
            Priority = 1,
            Weight = 1
        });
        db.VirtualModels.Add(model);
        await db.SaveChangesAsync();
        return model.Id;
    }

    private static byte[] CreateRedPngBytes()
    {
        using var bitmap = new SKBitmap(8, 8);
        bitmap.Erase(SKColors.Red);
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private async Task SignInThroughBrowserAsync()
    {
        await NavigateAsync("/Manage/Index");
        await Expect(Page).ToHaveURLAsync(new Regex("/Account/Login\\?", RegexOptions.IgnoreCase));

        var form = Page.Locator("form").Filter(new() { Has = Page.Locator("#EmailOrUserName") });
        await form.Locator("#EmailOrUserName").FillAsync("admin@default.com");
        await form.Locator("#Password").FillAsync("Admin@123456!");
        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage/Index(?:\\?.*)?$", RegexOptions.IgnoreCase));
    }

    private async Task NavigateAsync(string path)
    {
        var response = await Page.GotoAsync(path);
        Assert.IsNotNull(response);
        Assert.IsTrue(response.Ok, $"{path}: HTTP {response.Status}");
    }
}
