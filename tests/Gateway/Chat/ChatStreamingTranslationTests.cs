using System.Text;
using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Gateway.Chat;
using Aiursoft.OllamaGateway.Models;
using Aiursoft.OllamaGateway.Services;

namespace Aiursoft.OllamaGateway.Tests.Gateway.Chat;

[TestClass]
public class ChatStreamingTranslationTests
{
    [TestMethod]
    [DataRow("reasoning")]
    [DataRow("reasoning_content")]
    public async Task OpenAiThinkingOnlyStream_ReachesOllamaBeforeFinalAnswer(string field)
    {
        var sse = $"data: {{\"choices\":[{{\"delta\":{{\"{field}\":\"thinking\"}}}}]}}\n\n" +
                  "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\n" +
                  "data: [DONE]\n\n";
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var context = Context();
        await new OllamaChatClientResponseWriter().WriteTranslatedAsync(
            new OpenAiChatProviderResponseDecoder().DecodeAsync(source, true, CancellationToken.None),
            Model(), true, context.Response, CancellationToken.None);

        var frames = (await Body(context)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!).ToList();
        Assert.AreEqual("thinking", frames[0]["message"]?["thinking"]?.ToString());
        Assert.AreEqual(false, frames[0]["done"]?.GetValue<bool>());
        Assert.AreEqual("answer", frames[1]["message"]?["content"]?.ToString());
        Assert.AreEqual(true, frames[2]["done"]?.GetValue<bool>());
    }

    [TestMethod]
    [DataRow("reasoning")]
    [DataRow("reasoning_content")]
    public async Task OpenAiBufferedThinkingOnly_PreservesReasoning(string field)
    {
        var json = $"{{\"choices\":[{{\"message\":{{\"{field}\":\"thinking\",\"content\":\"\"}},\"finish_reason\":\"stop\"}}]}}";
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var context = Context();
        await new OllamaChatClientResponseWriter().WriteTranslatedAsync(
            new OpenAiChatProviderResponseDecoder().DecodeAsync(source, false, CancellationToken.None),
            Model(), false, context.Response, CancellationToken.None);

        var response = JsonNode.Parse(await Body(context));
        Assert.AreEqual("thinking", response?["message"]?["thinking"]?.ToString());
        Assert.AreEqual(string.Empty, response?["message"]?["content"]?.ToString());
        Assert.AreEqual(true, response?["done"]?.GetValue<bool>());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OpenAiBothReasoningFields_EmitsOnlyOneCopy(bool streaming)
    {
        var json = streaming
            ? "data: {\"choices\":[{\"delta\":{\"reasoning\":\"duplicate\",\"reasoning_content\":\"preferred\"}}]}\n\ndata: [DONE]\n\n"
            : "{\"choices\":[{\"message\":{\"reasoning\":\"duplicate\",\"reasoning_content\":\"preferred\"}}]}";
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var events = new List<GatewayChatEvent>();
        await foreach (var item in new OpenAiChatProviderResponseDecoder().DecodeAsync(source, streaming, CancellationToken.None))
            events.Add(item);

        Assert.AreEqual("preferred", events.OfType<GatewayReasoningDelta>().Single().Text);
        Assert.AreEqual(1, events.OfType<GatewayResponseCompleted>().Count());
    }

    [TestMethod]
    public async Task OpenAiReasoningOnlyStream_CompletesWithoutInventingAnswer()
    {
        const string sse =
            "data: {\"choices\":[{\"delta\":{\"reasoning\":\"thinking\"},\"finish_reason\":null}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}]}\n\n" +
            "data: [DONE]\n\n";
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var context = Context();
        await new OllamaChatClientResponseWriter().WriteTranslatedAsync(
            new OpenAiChatProviderResponseDecoder().DecodeAsync(source, true, CancellationToken.None),
            Model(), true, context.Response, CancellationToken.None);

        var frames = (await Body(context)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!).ToList();
        Assert.AreEqual("thinking", frames[0]["message"]?["thinking"]?.ToString());
        Assert.AreEqual(string.Empty, frames[0]["message"]?["content"]?.ToString());
        Assert.AreEqual(true, frames[1]["done"]?.GetValue<bool>());
        Assert.AreEqual("length", frames[1]["done_reason"]?.ToString());
    }

    [TestMethod]
    public async Task OpenAiReasoningAlias_ToOpenAiSseReachesPlayground()
    {
        const string sse =
            "data: {\"choices\":[{\"delta\":{\"reasoning\":\"thinking\"},\"finish_reason\":null}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: [DONE]\n\n";
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var context = Context();
        await new OpenAiChatClientResponseWriter().WriteTranslatedAsync(
            new OpenAiChatProviderResponseDecoder().DecodeAsync(source, true, CancellationToken.None),
            Model(), true, context.Response, CancellationToken.None);

        var output = await Body(context);
        StringAssert.Contains(output, "\"reasoning_content\":\"thinking\"");
        StringAssert.Contains(output, "\"content\":\"answer\"");
        Assert.IsTrue(output.IndexOf("reasoning_content", StringComparison.Ordinal) < output.IndexOf("\"content\":\"answer\"", StringComparison.Ordinal));
        Assert.IsTrue(output.EndsWith("data: [DONE]\n\n", StringComparison.Ordinal));
    }

    private const string OpenAiSseWithSeparateUsage =
        "data: {\"id\":\"r-usage\",\"model\":\"physical\",\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":null}]}\n\n" +
        "data: {\"id\":\"r-usage\",\"model\":\"physical\",\"choices\":[{\"delta\":{},\"finish_reason\":\"length\"}]}\n\n" +
        "data: {\"id\":\"r-usage\",\"model\":\"physical\",\"choices\":[],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":3,\"total_tokens\":8}}\n\n" +
        "data: [DONE]\n\n";

    [TestMethod]
    public async Task OpenAiSseWithSeparateUsage_EmitsUsageBeforeSingleCompletion()
    {
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(OpenAiSseWithSeparateUsage));
        var decoder = new OpenAiChatProviderResponseDecoder();
        var events = new List<GatewayChatEvent>();

        await foreach (var item in decoder.DecodeAsync(source, true, CancellationToken.None))
            events.Add(item);

        Assert.AreEqual("answer", string.Concat(events.OfType<GatewayTextDelta>().Select(item => item.Text)));
        Assert.AreEqual(1, events.OfType<GatewayUsageUpdated>().Count());
        Assert.AreEqual(1, events.OfType<GatewayResponseCompleted>().Count());

        var usageIndex = events.FindIndex(item => item is GatewayUsageUpdated);
        var completionIndex = events.FindIndex(item => item is GatewayResponseCompleted);
        Assert.IsTrue(usageIndex >= 0 && usageIndex < completionIndex);

        var usage = events.OfType<GatewayUsageUpdated>().Single();
        Assert.AreEqual(5L, usage.PromptTokens);
        Assert.AreEqual(3L, usage.CompletionTokens);
        Assert.AreEqual(GatewayFinishReason.Length, events.OfType<GatewayResponseCompleted>().Single().FinishReason);
    }

    [TestMethod]
    public async Task OpenAiSseWithSeparateUsage_ToOllamaNdjsonIncludesTokenCounts()
    {
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(OpenAiSseWithSeparateUsage));
        var decoder = new OpenAiChatProviderResponseDecoder();
        var writer = new OllamaChatClientResponseWriter();
        var context = Context();

        await writer.WriteTranslatedAsync(
            decoder.DecodeAsync(source, true, CancellationToken.None),
            Model(),
            true,
            context.Response,
            CancellationToken.None);

        var lines = (await Body(context)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var completed = lines
            .Select(line => JsonNode.Parse(line))
            .Where(item => item?["done"]?.GetValue<bool>() == true)
            .ToList();

        Assert.AreEqual(1, completed.Count);
        Assert.AreEqual("answer", string.Concat(lines.Select(line => JsonNode.Parse(line)?["message"]?["content"]?.ToString())));
        Assert.AreEqual(string.Empty, completed[0]?["message"]?["content"]?.ToString());
        Assert.AreEqual("length", completed[0]?["done_reason"]?.ToString());
        Assert.AreEqual(5L, completed[0]?["prompt_eval_count"]?.GetValue<long>());
        Assert.AreEqual(3L, completed[0]?["eval_count"]?.GetValue<long>());
    }

    [TestMethod]
    public async Task OpenAiSseToAnthropicSse_PreservesSemanticEventOrder()
    {
        const string sse =
            "data: {\"id\":\"r1\",\"model\":\"physical\",\"choices\":[{\"delta\":{\"reasoning_content\":\"think\"},\"finish_reason\":null}]}\n\n" +
            "data:{\"id\":\"r1\",\"model\":\"physical\",\"choices\":[{\"delta\":{\"content\":\"answer\"},\"finish_reason\":null}]}\n\n" +
            "data: {\"id\":\"r1\",\"model\":\"physical\",\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"lookup\",\"arguments\":\"{\\\"q\\\":\"}}]},\"finish_reason\":null}]}\n\n" +
            "data: {\"id\":\"r1\",\"model\":\"physical\",\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\"x\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":3}}\n\n" +
            "data: [DONE]\n\n";
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var decoder = new OpenAiChatProviderResponseDecoder();
        var writer = new AnthropicChatClientResponseWriter();
        var context = Context();

        await writer.WriteTranslatedAsync(
            decoder.DecodeAsync(source, true, CancellationToken.None),
            Model(),
            true,
            context.Response,
            CancellationToken.None);

        var output = await Body(context);
        StringAssert.Contains(output, "event: message_start");
        StringAssert.Contains(output, "\"type\":\"thinking_delta\",\"thinking\":\"think\"");
        StringAssert.Contains(output, "\"type\":\"text_delta\",\"text\":\"answer\"");
        StringAssert.Contains(output, "\"type\":\"tool_use\"");
        StringAssert.Contains(output, "\"type\":\"input_json_delta\"");
        StringAssert.Contains(output, "\"stop_reason\":\"tool_use\"");
        StringAssert.Contains(output, "\"output_tokens\":3");
        StringAssert.Contains(output, "event: message_stop");
        Assert.IsTrue(output.IndexOf("thinking_delta", StringComparison.Ordinal) < output.IndexOf("text_delta", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task OllamaNdjsonToOpenAiSse_EmitsUsageFinishAndDone()
    {
        const string ndjson =
            "{\"model\":\"physical\",\"message\":{\"role\":\"assistant\",\"thinking\":\"why\",\"content\":\"\"},\"done\":false}\n" +
            "{\"model\":\"physical\",\"message\":{\"role\":\"assistant\",\"content\":\"hello\"},\"done\":false}\n" +
            "{\"model\":\"physical\",\"message\":{\"role\":\"assistant\",\"content\":\"\"},\"done\":true,\"done_reason\":\"stop\",\"prompt_eval_count\":7,\"eval_count\":2}\n";
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(ndjson));
        var decoder = new OllamaChatProviderResponseDecoder();
        var writer = new OpenAiChatClientResponseWriter();
        var context = Context();

        await writer.WriteTranslatedAsync(
            decoder.DecodeAsync(source, true, CancellationToken.None),
            Model(),
            true,
            context.Response,
            CancellationToken.None);

        var output = await Body(context);
        StringAssert.Contains(output, "\"model\":\"virtual\"");
        StringAssert.Contains(output, "\"reasoning_content\":\"why\"");
        StringAssert.Contains(output, "\"content\":\"hello\"");
        StringAssert.Contains(output, "\"prompt_tokens\":7");
        StringAssert.Contains(output, "\"completion_tokens\":2");
        StringAssert.Contains(output, "\"finish_reason\":\"stop\"");
        Assert.IsTrue(output.EndsWith("data: [DONE]\n\n", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OpenAiSseToOllama_PreservesContentReasoningAndToolsWithoutDuplication(bool streaming)
    {
        const string sse =
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"think\",\"content\":\"hello\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\" more\",\"content\":\" world\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"lookup\",\"arguments\":\"{\\\"q\\\":\"}}]}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\"x\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":3}}\n\n" +
            "data: [DONE]\n\n";
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var decoder = new OpenAiChatProviderResponseDecoder();
        var writer = new OllamaChatClientResponseWriter();
        var context = Context();

        await writer.WriteTranslatedAsync(
            decoder.DecodeAsync(source, true, CancellationToken.None),
            Model(),
            streaming,
            context.Response,
            CancellationToken.None);

        var frames = (await Body(context)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!).ToList();
        Assert.AreEqual("hello world", string.Concat(frames.Select(frame => frame["message"]?["content"]?.ToString())));
        Assert.AreEqual("think more", string.Concat(frames.Select(frame => frame["message"]?["thinking"]?.ToString())));
        var completed = frames.Single(frame => frame["done"]!.GetValue<bool>());
        Assert.AreEqual(streaming ? string.Empty : "hello world", completed["message"]?["content"]?.ToString());
        Assert.AreEqual(streaming ? null : "think more", completed["message"]?["thinking"]?.ToString());
        Assert.AreEqual(1, frames.Sum(frame => frame["message"]?["tool_calls"]?.AsArray().Count ?? 0));
        Assert.AreEqual("lookup", completed["message"]?["tool_calls"]?[0]?["function"]?["name"]?.ToString());
        Assert.AreEqual("x", completed["message"]?["tool_calls"]?[0]?["function"]?["arguments"]?["q"]?.ToString());
        Assert.AreEqual("stop", completed["done_reason"]?.ToString());
        Assert.AreEqual(5L, completed["prompt_eval_count"]?.GetValue<long>());
        Assert.AreEqual(3L, completed["eval_count"]?.GetValue<long>());
        if (!streaming) Assert.AreEqual(1, frames.Count);
    }

    [TestMethod]
    [DataRow("response.reasoning_part.added", "response.reasoning_summary_part.added")]
    [DataRow("response.reasoning_part.done", "response.reasoning_summary_part.done")]
    [DataRow("response.reasoning_text.delta", "response.reasoning_summary_text.delta")]
    [DataRow("response.reasoning_text.done", "response.reasoning_summary_text.done")]
    public async Task ResponsesWire_RequestedSummaryStreamsRawReasoningAsStandardEvents(string sourceType, string expectedType)
    {
        var source = new JsonObject
        {
            ["type"] = sourceType, ["sequence_number"] = 7, ["output_index"] = 2,
            ["content_index"] = 1, ["item_id"] = "rs_local", ["delta"] = "checking",
            ["part"] = new JsonObject { ["type"] = "reasoning_text", ["text"] = "checking" },
            ["vendor_field"] = "keep"
        };
        using var response = ResponsesWireResponse($"event: {sourceType}\ndata: {source.ToJsonString()}\n\n", true);
        var context = Context(summaryCompatibility: true);
        var log = new RequestLogContext();
        await new OpenAiResponsesWireResponseWriter(new GatewayRequestTracker(log, null!, null!, null!), log)
            .WriteAsync(response, Model(), true, context);

        var output = await Body(context);
        StringAssert.Contains(output, $"event: {expectedType}\n");
        var data = JsonNode.Parse(output.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..])!;
        Assert.AreEqual(expectedType, data["type"]?.ToString());
        Assert.AreEqual(1, data["summary_index"]?.GetValue<int>());
        Assert.AreEqual(7, data["sequence_number"]?.GetValue<int>());
        Assert.AreEqual("keep", data["vendor_field"]?.ToString());
        Assert.AreEqual("summary_text", data["part"]?["type"]?.ToString());
    }

    [TestMethod]
    [DataRow(true, true, true)]
    [DataRow(true, false, true)]
    [DataRow(false, true, true)]
    [DataRow(false, false, true)]
    [DataRow(true, true, false)]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(false, false, false)]
    public async Task ResponsesWire_SummaryRetainsRawReasoningAndOpaqueItems(bool streaming, bool requested, bool compatibility)
    {
        const string json = """
            {"model":"physical","output":[
              {"type":"reasoning","id":"rs_local","summary":[],"content":[{"type":"reasoning_text","text":"checking"}],"encrypted_content":"opaque"},
              {"type":"function_call","id":"fc_1","call_id":"call_1","name":"inspect","arguments":"{}"},
              {"type":"vendor_item","payload":{"unchanged":true}}]}
            """;
        var content = streaming ? $"event: response.completed\ndata: {{\"type\":\"response.completed\",\"response\":{JsonNode.Parse(json)!.ToJsonString()}}}\n\n" : json;
        using var response = ResponsesWireResponse(content, requested);
        var context = Context(summaryCompatibility: compatibility);
        var log = new RequestLogContext();
        await new OpenAiResponsesWireResponseWriter(new GatewayRequestTracker(log, null!, null!, null!), log)
            .WriteAsync(response, Model(), streaming, context);
        var body = await Body(context);
        var root = streaming
            ? JsonNode.Parse(body.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..])!["response"]!
            : JsonNode.Parse(body)!;
        Assert.AreEqual("virtual", root["model"]?.ToString());
        var item = root["output"]![0]!;
        Assert.AreEqual("checking", item["content"]?[0]?["text"]?.ToString());
        Assert.AreEqual("opaque", item["encrypted_content"]?.ToString());
        Assert.AreEqual(requested && compatibility ? 1 : 0, item["summary"]?.AsArray().Count);
        if (requested && compatibility) Assert.AreEqual("checking", item["summary"]?[0]?["text"]?.ToString());
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(json)!["output"]![1], root["output"]![1]));
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(json)!["output"]![2], root["output"]![2]));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ResponsesWire_NativeSummaryAndUnrequestedRawEventsRemainUnchanged(bool native)
    {
        var type = native ? "response.reasoning_summary_text.delta" : "response.reasoning_text.delta";
        var data = new JsonObject { ["type"] = type, ["delta"] = "checking", ["summary_index"] = 0 };
        using var response = ResponsesWireResponse($"event: {type}\ndata: {data.ToJsonString()}\n\n", native);
        var context = Context(summaryCompatibility: true);
        var log = new RequestLogContext();
        await new OpenAiResponsesWireResponseWriter(new GatewayRequestTracker(log, null!, null!, null!), log)
            .WriteAsync(response, Model(), true, context);
        var output = await Body(context);
        StringAssert.Contains(output, $"event: {type}\n");
        Assert.IsTrue(JsonNode.DeepEquals(data, JsonNode.Parse(output.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..])));
    }

    private static HttpResponseMessage ResponsesWireResponse(string content, bool requested) => new()
    {
        Content = new StringContent(content),
        RequestMessage = new HttpRequestMessage(HttpMethod.Post, "http://local/v1/responses")
        {
            Content = new StringContent(requested ? """{"reasoning":{"effort":"xhigh","summary":"auto"}}""" : "{}")
        }
    };

    [TestMethod]
    public async Task ResponsesWire_DefaultPassThroughDoesNotChangeRawReasoningEvents()
    {
        const string data = """{"type":"response.reasoning_text.delta","delta":"checking","content_index":0,"vendor_field":"keep"}""";
        using var response = ResponsesWireResponse($"event: response.reasoning_text.delta\ndata: {data}\n\n", true);
        var context = Context();
        var log = new RequestLogContext();
        await new OpenAiResponsesWireResponseWriter(new GatewayRequestTracker(log, null!, null!, null!), log)
            .WriteAsync(response, Model(), true, context);
        var output = await Body(context);
        StringAssert.Contains(output, "event: response.reasoning_text.delta\n");
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse(data), JsonNode.Parse(output.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..])));
    }

    [TestMethod]
    public async Task OpenAiResponsesBuffered_FallsBackToReasoningTextContent_WhenSummaryEmpty()
    {
        const string json = """
            {
              "id": "resp_1",
              "model": "glm-local",
              "status": "completed",
              "output": [
                {
                  "type": "reasoning",
                  "summary": [],
                  "content": [
                    { "type": "reasoning_text", "text": "step 1 " },
                    { "type": "reasoning_text", "text": "step 2" }
                  ]
                },
                {
                  "type": "message",
                  "role": "assistant",
                  "content": [{ "type": "output_text", "text": "26" }]
                }
              ],
              "usage": { "input_tokens": 10, "output_tokens": 20 }
            }
            """;
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var context = Context();
        await new OllamaChatClientResponseWriter().WriteTranslatedAsync(
            new OpenAiResponsesProviderResponseDecoder().DecodeAsync(source, false, CancellationToken.None),
            Model(), false, context.Response, CancellationToken.None);

        var response = JsonNode.Parse(await Body(context));
        Assert.AreEqual("step 1 step 2", response?["message"]?["thinking"]?.ToString());
        Assert.AreEqual("26", response?["message"]?["content"]?.ToString());
    }

    [TestMethod]
    public async Task OpenAiResponsesBuffered_PrefersSummaryOverReasoningTextWithoutDuplication()
    {
        const string json = """
            {
              "id": "resp_2",
              "model": "glm-local",
              "status": "completed",
              "output": [
                {
                  "type": "reasoning",
                  "summary": [{ "type": "summary_text", "text": "clean summary" }],
                  "content": [{ "type": "reasoning_text", "text": "raw duplicate" }]
                },
                {
                  "type": "message",
                  "role": "assistant",
                  "content": [{ "type": "output_text", "text": "ok" }]
                }
              ]
            }
            """;
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var events = new List<GatewayChatEvent>();
        await foreach (var item in new OpenAiResponsesProviderResponseDecoder().DecodeAsync(source, false, CancellationToken.None))
            events.Add(item);

        Assert.AreEqual("clean summary", string.Concat(events.OfType<GatewayReasoningDelta>().Select(e => e.Text)));
    }

    [TestMethod]
    public async Task ResponsesWire_Buffered_LogsReasoningTextWhenSummaryEmpty()
    {
        const string json = """{"id":"resp_3","model":"physical","output":[{"type":"reasoning","summary":[],"content":[{"type":"reasoning_text","text":"deep thought"}]},{"type":"message","content":[{"type":"output_text","text":"42"}]}]}""";
        using var response = ResponsesWireResponse(json, false);
        var context = Context();
        var log = new RequestLogContext();
        await new OpenAiResponsesWireResponseWriter(new GatewayRequestTracker(log, null!, null!, null!), log)
            .WriteAsync(response, Model(), false, context);

        Assert.AreEqual("deep thought", log.Log.Thinking);
        Assert.AreEqual("42", log.Log.Answer);
    }

    [TestMethod]
    public async Task OpenAiResponsesIncompleteMaxOutputTokens_ToAnthropicSse_EmitsMaxTokensStopReasonAndUsage()
    {
        const string sse =
            "event: response.created\n" +
            "data: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_inc\",\"model\":\"gemini-4-neon-high\"}}\n\n" +
            "event: response.reasoning_summary_text.delta\n" +
            "data: {\"type\":\"response.reasoning_summary_text.delta\",\"delta\":\"Evaluating command...\"}\n\n" +
            "event: response.incomplete\n" +
            "data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_inc\",\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"},\"usage\":{\"input_tokens\":44431,\"output_tokens\":2112}}}\n\n";

        await using var decodeSource = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var events = new List<GatewayChatEvent>();
        await foreach (var item in new OpenAiResponsesProviderResponseDecoder().DecodeAsync(decodeSource, true, CancellationToken.None))
            events.Add(item);

        Assert.AreEqual(0, events.OfType<GatewayStreamError>().Count(), "max_output_tokens truncation is not a stream error.");
        var usage = events.OfType<GatewayUsageUpdated>().Single();
        Assert.AreEqual(44431L, usage.PromptTokens);
        Assert.AreEqual(2112L, usage.CompletionTokens);
        Assert.AreEqual(GatewayFinishReason.Length, events.OfType<GatewayResponseCompleted>().Single().FinishReason);

        await using var writeSource = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var context = Context();
        await new AnthropicChatClientResponseWriter().WriteTranslatedAsync(
            new OpenAiResponsesProviderResponseDecoder().DecodeAsync(writeSource, true, CancellationToken.None),
            Model(), true, context.Response, CancellationToken.None);

        var output = await Body(context);
        StringAssert.Contains(output, "\"stop_reason\":\"max_tokens\"");
        StringAssert.Contains(output, "\"output_tokens\":2112");
    }

    [TestMethod]
    public async Task OpenAiResponsesIncompleteNonLengthReason_StillEmitsStreamError()
    {
        const string sse =
            "event: response.incomplete\n" +
            "data: {\"type\":\"response.incomplete\",\"response\":{\"id\":\"resp_cf\",\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"content_filter\"},\"usage\":{\"input_tokens\":10,\"output_tokens\":5}}}\n\n";

        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        var events = new List<GatewayChatEvent>();
        await foreach (var item in new OpenAiResponsesProviderResponseDecoder().DecodeAsync(source, true, CancellationToken.None))
            events.Add(item);

        Assert.AreEqual(1, events.OfType<GatewayStreamError>().Count());
        Assert.AreEqual("content_filter", events.OfType<GatewayStreamError>().Single().Message);
        Assert.AreEqual(GatewayFinishReason.Error, events.OfType<GatewayResponseCompleted>().Single().FinishReason);
        Assert.AreEqual(5L, events.OfType<GatewayUsageUpdated>().Single().CompletionTokens);
    }

    private static DefaultHttpContext Context(bool summaryCompatibility = false)
    {
        var context = new DefaultHttpContext();
        if (summaryCompatibility)
            context.Request.Headers["X-OllamaGateway-Responses-Compatibility"] = "reasoning-summary";
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static VirtualModel Model() => new() { Name = "virtual", Type = ModelType.Chat };

    private static async Task<string> Body(DefaultHttpContext context)
    {
        context.Response.Body.Position = 0;
        return await new StreamReader(context.Response.Body).ReadToEndAsync();
    }
}
