using System.Diagnostics;

namespace Aiursoft.OllamaGateway.Tests.Frontend;

[TestClass]
public class ChatPlaygroundPayloadTests
{
    private static string GetRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !directory.EnumerateFiles("*.sln").Any())
        {
            directory = directory.Parent;
        }

        return directory?.FullName
               ?? throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    private static string RunNodeScript(string script)
    {
        var startInfo = new ProcessStartInfo("node", "-")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("Failed to start node process.");
        process.StandardInput.Write(script);
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, $"Node script failed:\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        return stdout;
    }

    [TestMethod]
    public void ChatPlaygroundPayloadModule_EncodesImagesAcrossAllFourApiModes()
    {
        var repoRoot = GetRepositoryRoot();
        var modulePath = Path.Combine(
            repoRoot,
            "src",
            "Aiursoft.OllamaGateway",
            "wwwroot",
            "js",
            "chat-playground-payload.js");
        Assert.IsTrue(File.Exists(modulePath), $"Expected frontend payload module at {modulePath}");

        var escapedPath = modulePath.Replace("\\", "\\\\").Replace("'", "\\'");
        var script = $$"""
            const assert = require('assert');
            const payload = require('{{escapedPath}}');

            const png = payload.parseImageDataUrl('data:image/png;base64,iVBORw0KGgo=', 'image/jpeg');
            assert.deepStrictEqual(png, { mediaType: 'image/png', base64: 'iVBORw0KGgo=' });
            assert.strictEqual(payload.toImageDataUrl(png), 'data:image/png;base64,iVBORw0KGgo=');

            const jpeg = payload.parseImageDataUrl('data:image/jpeg;base64,/9j/4AAQ', '');
            assert.deepStrictEqual(jpeg, { mediaType: 'image/jpeg', base64: '/9j/4AAQ' });

            const history = [
                { role: 'user', content: 'Describe these', images: [png, jpeg] },
                { role: 'assistant', content: 'A PNG and a JPEG.' },
                { role: 'user', content: '', images: [png] }
            ];

            // 1. Ollama API (/api/chat)
            const ollamaReq = payload.buildChatRequest('ollama', 'aiursoft-super:latest', history, true);
            assert.strictEqual(ollamaReq.endpoint, '/api/chat');
            assert.strictEqual(ollamaReq.body.model, 'aiursoft-super:latest');
            assert.strictEqual(ollamaReq.body.stream, true);
            assert.deepStrictEqual(ollamaReq.body.messages[0], {
                role: 'user',
                content: 'Describe these',
                images: ['iVBORw0KGgo=', '/9j/4AAQ']
            });
            assert.deepStrictEqual(ollamaReq.body.messages[1], {
                role: 'assistant',
                content: 'A PNG and a JPEG.'
            });
            assert.deepStrictEqual(ollamaReq.body.messages[2], {
                role: 'user',
                content: '',
                images: ['iVBORw0KGgo=']
            });

            // 2. OpenAI Chat Completions API (/v1/chat/completions)
            const openaiReq = payload.buildChatRequest('openai', 'aiursoft-background-jobs:latest', history, true);
            assert.strictEqual(openaiReq.endpoint, '/v1/chat/completions');
            assert.deepStrictEqual(openaiReq.body.messages[0], {
                role: 'user',
                content: [
                    { type: 'text', text: 'Describe these' },
                    { type: 'image_url', image_url: { url: 'data:image/png;base64,iVBORw0KGgo=' } },
                    { type: 'image_url', image_url: { url: 'data:image/jpeg;base64,/9j/4AAQ' } }
                ]
            });
            assert.deepStrictEqual(openaiReq.body.messages[1], {
                role: 'assistant',
                content: 'A PNG and a JPEG.'
            });
            assert.deepStrictEqual(openaiReq.body.messages[2], {
                role: 'user',
                content: [
                    { type: 'image_url', image_url: { url: 'data:image/png;base64,iVBORw0KGgo=' } }
                ]
            });

            // 3. Anthropic Messages API (/v1/messages)
            const anthropicReq = payload.buildChatRequest('anthropic', 'aiursoft-super:latest', history, true);
            assert.strictEqual(anthropicReq.endpoint, '/v1/messages');
            assert.deepStrictEqual(anthropicReq.body.messages[0], {
                role: 'user',
                content: [
                    { type: 'text', text: 'Describe these' },
                    { type: 'image', source: { type: 'base64', media_type: 'image/png', data: 'iVBORw0KGgo=' } },
                    { type: 'image', source: { type: 'base64', media_type: 'image/jpeg', data: '/9j/4AAQ' } }
                ]
            });
            assert.deepStrictEqual(anthropicReq.body.messages[2], {
                role: 'user',
                content: [
                    { type: 'image', source: { type: 'base64', media_type: 'image/png', data: 'iVBORw0KGgo=' } }
                ]
            });

            // 4. OpenAI Responses API (/v1/responses)
            const responsesReq = payload.buildChatRequest('openai-responses', 'aiursoft-super:latest', history, true);
            assert.strictEqual(responsesReq.endpoint, '/v1/responses');
            assert.deepStrictEqual(responsesReq.body.input[0], {
                type: 'message',
                role: 'user',
                content: [
                    { type: 'input_text', text: 'Describe these' },
                    { type: 'input_image', image_url: 'data:image/png;base64,iVBORw0KGgo=', detail: 'auto' },
                    { type: 'input_image', image_url: 'data:image/jpeg;base64,/9j/4AAQ', detail: 'auto' }
                ]
            });
            assert.deepStrictEqual(responsesReq.body.input[1], {
                type: 'message',
                role: 'assistant',
                content: 'A PNG and a JPEG.'
            });
            assert.deepStrictEqual(responsesReq.body.input[2], {
                type: 'message',
                role: 'user',
                content: [
                    { type: 'input_image', image_url: 'data:image/png;base64,iVBORw0KGgo=', detail: 'auto' }
                ]
            });

            console.log('ALL_MODES_OK');
            """;

        var output = RunNodeScript(script);
        StringAssert.Contains(output, "ALL_MODES_OK");
    }

    [TestMethod]
    public void ChatPlaygroundViews_UseSharedPayloadHelperAndDoNotHardcodeJpegMimeType()
    {
        var repoRoot = GetRepositoryRoot();
        var indexView = File.ReadAllText(Path.Combine(
            repoRoot, "src", "Aiursoft.OllamaGateway", "Views", "ChatPlayground", "Index.cshtml"));
        var physicalView = File.ReadAllText(Path.Combine(
            repoRoot, "src", "Aiursoft.OllamaGateway", "Views", "ChatPlayground", "PhysicalChat.cshtml"));

        StringAssert.Contains(indexView, "chat-playground-payload.js");
        StringAssert.Contains(indexView, "value=\"openai-responses\"");
        Assert.IsFalse(indexView.Contains("data:image/jpeg;base64,", StringComparison.Ordinal),
            "ChatPlayground/Index.cshtml must preserve real image MIME types instead of hardcoding image/jpeg.");

        StringAssert.Contains(physicalView, "chat-playground-payload.js");
        Assert.IsFalse(physicalView.Contains("data:image/jpeg;base64,", StringComparison.Ordinal),
            "ChatPlayground/PhysicalChat.cshtml must preserve real image MIME types instead of hardcoding image/jpeg.");
    }
}
