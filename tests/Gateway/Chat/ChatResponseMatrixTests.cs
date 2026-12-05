using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Gateway;
using Aiursoft.OllamaGateway.Gateway.Chat;
using Aiursoft.OllamaGateway.Models;
using Aiursoft.OllamaGateway.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.OllamaGateway.Tests.Gateway.Chat;

/// <summary>
/// Full 3 upstream BackendProtocols x 4 client ProtocolDialects x {Buffered, Streaming} response
/// matrix tests through <see cref="ChatResponseDispatcher"/>, covering both same-dialect wire
/// fast paths (<see cref="IChatWireResponseWriter"/>) and cross-dialect event translation
/// (<see cref="ChatCrossDialectResponseWriter"/>), plus same-dialect outbound request hygiene.
/// </summary>
[TestClass]
public class ChatResponseMatrixTests
{
    private const string PhysicalModel = "physical-upstream-v1";
    private const string VirtualModelName = "virtual-gateway-model";

    public static IEnumerable<object[]> AllResponseMatrixCases()
    {
        foreach (var backendProtocol in Enum.GetValues<BackendProtocol>())
        foreach (var clientDialect in Enum.GetValues<ProtocolDialect>())
        foreach (var streaming in new[] { false, true })
        {
            yield return [backendProtocol, clientDialect, streaming];
        }
    }

    [TestMethod]
    [DynamicData(nameof(AllResponseMatrixCases))]
    public async Task PlainAndThinking_AllBackendsToAllClientDialects_PreservesTextThinkingModelAndUsage(
        BackendProtocol backendProtocol,
        ProtocolDialect clientDialect,
        bool streaming)
    {
        var (dispatcher, logContext) = CreateDispatcher();
        var context = CreateHttpContext();
        using var upstreamResponse = BuildPlainThinkingUpstreamResponse(
            backendProtocol,
            streaming,
            thinking: "let me calculate",
            text: "42",
            promptTokens: 11,
            completionTokens: 7);

        await dispatcher.WriteAsync(
            clientDialect,
            upstreamResponse,
            CreateVirtualModel(),
            CreateBackend(backendProtocol),
            streaming,
            context);

        var body = await ReadBodyAsync(context);
        Assert.IsFalse(body.Contains(PhysicalModel, StringComparison.Ordinal),
            $"Physical model leaked in {backendProtocol} -> {clientDialect} (streaming={streaming}): {body}");
        Assert.AreEqual("42", logContext.Log.Answer, body);
        Assert.AreEqual("let me calculate", logContext.Log.Thinking, body);
        Assert.AreEqual(11, logContext.Log.PromptTokens, body);
        Assert.AreEqual(7, logContext.Log.CompletionTokens, body);
        Assert.AreEqual(18, logContext.Log.TotalTokens, body);

        AssertPlainThinkingClientWireSchema(clientDialect, streaming, body, expectedThinking: "let me calculate", expectedText: "42");
    }

    [TestMethod]
    [DynamicData(nameof(AllResponseMatrixCases))]
    public async Task ToolCalls_AllBackendsToAllClientDialects_PreservesToolNameArgumentsAndStopReason(
        BackendProtocol backendProtocol,
        ProtocolDialect clientDialect,
        bool streaming)
    {
        var (dispatcher, logContext) = CreateDispatcher();
        var context = CreateHttpContext();
        using var upstreamResponse = BuildToolCallUpstreamResponse(
            backendProtocol,
            streaming,
            thinking: "checking weather tool",
            text: "Calling weather",
            toolId: "call_w1",
            toolName: "get_weather",
            toolArgsJson: "{\"city\":\"Tokyo\"}");

        await dispatcher.WriteAsync(
            clientDialect,
            upstreamResponse,
            CreateVirtualModel(),
            CreateBackend(backendProtocol),
            streaming,
            context);

        var body = await ReadBodyAsync(context);
        Assert.IsFalse(body.Contains(PhysicalModel, StringComparison.Ordinal),
            $"Physical model leaked in {backendProtocol} -> {clientDialect} (streaming={streaming}): {body}");
        Assert.AreEqual("Calling weather", logContext.Log.Answer, body);
        Assert.AreEqual("checking weather tool", logContext.Log.Thinking, body);

        AssertToolCallClientWireSchema(
            clientDialect,
            streaming,
            body,
            expectedThinking: "checking weather tool",
            expectedText: "Calling weather",
            expectedToolName: "get_weather",
            expectedCity: "Tokyo");
    }

    [TestMethod]
    public async Task SameDialectResponsesPassthrough_SanitizesEmptyAssistantMessagesAndPreservesVendorFields()
    {
        var compiler = new ChatRequestCompiler(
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

        const string rawPayload = """
            {
              "model": "virtual-gateway-model",
              "store": false,
              "vendor_custom_flag": "keep-me",
              "input": [
                {
                  "type": "message",
                  "role": "user",
                  "content": [
                    { "type": "input_text", "text": "Inspect image and run tool" },
                    { "type": "input_image", "image_url": "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=", "detail": "invalid_detail" }
                  ]
                },
                {
                  "type": "message",
                  "role": "assistant",
                  "content": [
                    { "type": "output_text", "text": "   " }
                  ]
                },
                {
                  "type": "function_call",
                  "call_id": "call_1",
                  "name": "lookup",
                  "arguments": { "q": "tokyo" }
                },
                {
                  "type": "function_call_output",
                  "call_id": "call_1",
                  "output": { "ok": true }
                }
              ]
            }
            """;

        var decoded = compiler.Decode(ProtocolDialect.OpenAiResponses, rawPayload);
        using var outbound = compiler.CreateProviderRequest(
            decoded,
            CreateVirtualModel(),
            CreateBackend(BackendProtocol.OpenAiResponses));
        var body = JsonNode.Parse(await outbound.Content!.ReadAsStringAsync())!.AsObject();

        // Unknown vendor extension fields must survive same-dialect passthrough untouched.
        Assert.IsFalse(body["store"]!.GetValue<bool>());
        Assert.AreEqual("keep-me", body["vendor_custom_flag"]!.GetValue<string>());
        Assert.AreEqual(PhysicalModel, body["model"]!.GetValue<string>());

        var input = body["input"]!.AsArray();
        Assert.IsFalse(
            input.OfType<JsonObject>().Any(i => i["type"]?.ToString() == "message" && i["role"]?.ToString() == "assistant"),
            $"Empty assistant message should be stripped even on same-dialect passthrough: {body.ToJsonString()}");

        var userImage = input.OfType<JsonObject>()
            .First(i => i["type"]?.ToString() == "message" && i["role"]?.ToString() == "user")["content"]!
            .AsArray()
            .OfType<JsonObject>()
            .First(p => p["type"]?.ToString() == "input_image");
        Assert.AreEqual("auto", userImage["detail"]?.ToString());

        var fnCall = input.OfType<JsonObject>().First(i => i["type"]?.ToString() == "function_call");
        Assert.AreEqual("{\"q\":\"tokyo\"}", fnCall["arguments"]?.GetValue<string>());

        var fnOut = input.OfType<JsonObject>().First(i => i["type"]?.ToString() == "function_call_output");
        Assert.AreEqual("{\"ok\":true}", fnOut["output"]?.GetValue<string>());
    }

    private static void AssertPlainThinkingClientWireSchema(
        ProtocolDialect clientDialect,
        bool streaming,
        string body,
        string expectedThinking,
        string expectedText)
    {
        switch (clientDialect)
        {
            case ProtocolDialect.OllamaNative:
                if (!streaming)
                {
                    var json = JsonNode.Parse(body)!.AsObject();
                    Assert.AreEqual(VirtualModelName, json["model"]?.ToString());
                    Assert.IsTrue(json["done"]!.GetValue<bool>());
                    Assert.AreEqual(expectedText, json["message"]?["content"]?.ToString());
                    Assert.AreEqual(expectedThinking, json["message"]?["thinking"]?.ToString());
                }
                else
                {
                    var lines = ParseNdjson(body);
                    Assert.IsTrue(lines.Count >= 2, body);
                    Assert.IsTrue(lines.All(l => l["model"]?.ToString() == VirtualModelName), body);
                    Assert.IsTrue(lines[^1]["done"]!.GetValue<bool>(), body);
                    var text = string.Concat(lines.Select(l => l["message"]?["content"]?.ToString()));
                    var thinking = string.Concat(lines.Select(l => l["message"]?["thinking"]?.ToString()));
                    Assert.AreEqual(expectedText, text, body);
                    StringAssert.Contains(thinking, expectedThinking, body);
                }
                break;

            case ProtocolDialect.OpenAiChatCompletions:
                if (!streaming)
                {
                    var json = JsonNode.Parse(body)!.AsObject();
                    Assert.AreEqual("chat.completion", json["object"]?.ToString());
                    Assert.AreEqual(VirtualModelName, json["model"]?.ToString());
                    Assert.AreEqual("stop", json["choices"]?[0]?["finish_reason"]?.ToString());
                    Assert.AreEqual(expectedText, json["choices"]?[0]?["message"]?["content"]?.ToString());
                    Assert.AreEqual(expectedThinking, json["choices"]?[0]?["message"]?["reasoning_content"]?.ToString());
                }
                else
                {
                    var frames = ParseSseFrames(body);
                    Assert.AreEqual("[DONE]", frames[^1].Data, body);
                    var dataChunks = frames.Where(f => f.Data != "[DONE]").Select(f => JsonNode.Parse(f.Data)!.AsObject()).ToList();
                    Assert.IsTrue(dataChunks.All(c => c["model"]?.ToString() == VirtualModelName), body);
                    var text = string.Concat(dataChunks.Select(c => c["choices"]?[0]?["delta"]?["content"]?.ToString()));
                    var thinking = string.Concat(dataChunks.Select(c => c["choices"]?[0]?["delta"]?["reasoning_content"]?.ToString()));
                    Assert.AreEqual(expectedText, text, body);
                    Assert.AreEqual(expectedThinking, thinking, body);
                }
                break;

            case ProtocolDialect.OpenAiResponses:
                if (!streaming)
                {
                    var json = JsonNode.Parse(body)!.AsObject();
                    Assert.AreEqual("response", json["object"]?.ToString());
                    Assert.AreEqual(VirtualModelName, json["model"]?.ToString());
                    Assert.AreEqual("completed", json["status"]?.ToString());
                    var output = json["output"]!.AsArray().OfType<JsonObject>().ToList();
                    var msg = output.First(o => o["type"]?.ToString() == "message");
                    Assert.AreEqual(expectedText, msg["content"]?[0]?["text"]?.ToString());
                    var reasoning = output.First(o => o["type"]?.ToString() == "reasoning");
                    Assert.AreEqual(expectedThinking, reasoning["summary"]?[0]?["text"]?.ToString());
                }
                else
                {
                    var frames = ParseSseFrames(body);
                    Assert.IsTrue(frames.Any(f => f.Event == "response.completed"), body);
                    var deltas = frames
                        .Select(f => JsonNode.Parse(f.Data)!.AsObject())
                        .ToList();
                    var text = string.Concat(deltas
                        .Where(d => d["type"]?.ToString() == "response.output_text.delta")
                        .Select(d => d["delta"]?.ToString()));
                    var thinking = string.Concat(deltas
                        .Where(d => d["type"]?.ToString() is "response.reasoning_summary_text.delta" or "response.reasoning_text.delta")
                        .Select(d => d["delta"]?.ToString()));
                    Assert.AreEqual(expectedText, text, body);
                    Assert.AreEqual(expectedThinking, thinking, body);
                    var completed = deltas.Last(d => d["type"]?.ToString() == "response.completed");
                    Assert.AreEqual(VirtualModelName, completed["response"]?["model"]?.ToString());
                }
                break;

            case ProtocolDialect.AnthropicMessages:
                if (!streaming)
                {
                    var json = JsonNode.Parse(body)!.AsObject();
                    Assert.AreEqual("message", json["type"]?.ToString());
                    Assert.AreEqual("assistant", json["role"]?.ToString());
                    Assert.AreEqual(VirtualModelName, json["model"]?.ToString());
                    Assert.AreEqual("end_turn", json["stop_reason"]?.ToString());
                    var content = json["content"]!.AsArray().OfType<JsonObject>().ToList();
                    Assert.AreEqual(expectedThinking, content.First(b => b["type"]?.ToString() == "thinking")["thinking"]?.ToString());
                    Assert.AreEqual(expectedText, content.First(b => b["type"]?.ToString() == "text")["text"]?.ToString());
                }
                else
                {
                    var frames = ParseSseFrames(body);
                    AssertSequentialAnthropicBlocks(frames, body);
                    var objs = frames.Select(f => JsonNode.Parse(f.Data)!.AsObject()).ToList();
                    Assert.AreEqual("message_start", objs[0]["type"]?.ToString());
                    Assert.AreEqual(VirtualModelName, objs[0]["message"]?["model"]?.ToString());
                    Assert.AreEqual("message_stop", objs[^1]["type"]?.ToString());
                    var msgDelta = objs.Single(o => o["type"]?.ToString() == "message_delta");
                    Assert.AreEqual("end_turn", msgDelta["delta"]?["stop_reason"]?.ToString());
                }
                break;
        }
    }

    private static void AssertToolCallClientWireSchema(
        ProtocolDialect clientDialect,
        bool streaming,
        string body,
        string expectedThinking,
        string expectedText,
        string expectedToolName,
        string expectedCity)
    {
        switch (clientDialect)
        {
            case ProtocolDialect.OllamaNative:
                if (!streaming)
                {
                    var json = JsonNode.Parse(body)!.AsObject();
                    Assert.AreEqual(VirtualModelName, json["model"]?.ToString());
                    var toolCall = json["message"]?["tool_calls"]?[0]?.AsObject();
                    Assert.IsNotNull(toolCall, body);
                    Assert.AreEqual(expectedToolName, toolCall["function"]?["name"]?.ToString());
                    Assert.AreEqual(expectedCity, toolCall["function"]?["arguments"]?["city"]?.ToString());
                }
                else
                {
                    var lines = ParseNdjson(body);
                    Assert.IsTrue(lines[^1]["done"]!.GetValue<bool>(), body);
                    var toolLine = lines.FirstOrDefault(l => l["message"]?["tool_calls"] is JsonArray { Count: > 0 });
                    Assert.IsNotNull(toolLine, body);
                    var toolCall = toolLine["message"]!["tool_calls"]![0]!.AsObject();
                    Assert.AreEqual(expectedToolName, toolCall["function"]?["name"]?.ToString());
                    Assert.AreEqual(expectedCity, toolCall["function"]?["arguments"]?["city"]?.ToString());
                }
                break;

            case ProtocolDialect.OpenAiChatCompletions:
                if (!streaming)
                {
                    var json = JsonNode.Parse(body)!.AsObject();
                    Assert.AreEqual(VirtualModelName, json["model"]?.ToString());
                    Assert.AreEqual("tool_calls", json["choices"]?[0]?["finish_reason"]?.ToString(), body);
                    var toolCall = json["choices"]?[0]?["message"]?["tool_calls"]?[0]?.AsObject();
                    Assert.IsNotNull(toolCall, body);
                    Assert.AreEqual(expectedToolName, toolCall["function"]?["name"]?.ToString());
                    var args = JsonNode.Parse(toolCall["function"]!["arguments"]!.GetValue<string>())!;
                    Assert.AreEqual(expectedCity, args["city"]?.ToString());
                }
                else
                {
                    var frames = ParseSseFrames(body);
                    Assert.AreEqual("[DONE]", frames[^1].Data, body);
                    var chunks = frames.Where(f => f.Data != "[DONE]").Select(f => JsonNode.Parse(f.Data)!.AsObject()).ToList();
                    var finishChunk = chunks.Last(c => c["choices"]?[0]?["finish_reason"] != null);
                    Assert.AreEqual("tool_calls", finishChunk["choices"]![0]!["finish_reason"]!.ToString(), body);

                    var nameBuilder = new StringBuilder();
                    var argsBuilder = new StringBuilder();
                    foreach (var tc in chunks
                                 .Select(c => c["choices"]?[0]?["delta"]?["tool_calls"]?[0]?.AsObject())
                                 .Where(tc => tc != null))
                    {
                        nameBuilder.Append(tc!["function"]?["name"]?.GetValue<string>());
                        argsBuilder.Append(tc["function"]?["arguments"]?.GetValue<string>());
                    }
                    Assert.AreEqual(expectedToolName, nameBuilder.ToString(), body);
                    var parsedArgs = JsonNode.Parse(argsBuilder.ToString())!;
                    Assert.AreEqual(expectedCity, parsedArgs["city"]?.ToString(), body);
                }
                break;

            case ProtocolDialect.OpenAiResponses:
                if (!streaming)
                {
                    var json = JsonNode.Parse(body)!.AsObject();
                    Assert.AreEqual(VirtualModelName, json["model"]?.ToString());
                    var output = json["output"]!.AsArray().OfType<JsonObject>().ToList();
                    var fn = output.FirstOrDefault(o => o["type"]?.ToString() == "function_call");
                    Assert.IsNotNull(fn, body);
                    Assert.AreEqual(expectedToolName, fn["name"]?.ToString());
                    var parsedArgs = JsonNode.Parse(fn["arguments"]!.GetValue<string>())!;
                    Assert.AreEqual(expectedCity, parsedArgs["city"]?.ToString());
                }
                else
                {
                    var frames = ParseSseFrames(body);
                    var objs = frames.Select(f => JsonNode.Parse(f.Data)!.AsObject()).ToList();
                    var completed = objs.Last(o => o["type"]?.ToString() == "response.completed");
                    Assert.AreEqual(VirtualModelName, completed["response"]?["model"]?.ToString());
                    var output = completed["response"]!["output"]!.AsArray().OfType<JsonObject>().ToList();
                    var fn = output.FirstOrDefault(o => o["type"]?.ToString() == "function_call");
                    Assert.IsNotNull(fn, body);
                    Assert.AreEqual(expectedToolName, fn["name"]?.ToString());
                    var parsedArgs = JsonNode.Parse(fn["arguments"]!.GetValue<string>())!;
                    Assert.AreEqual(expectedCity, parsedArgs["city"]?.ToString());
                }
                break;

            case ProtocolDialect.AnthropicMessages:
                if (!streaming)
                {
                    var json = JsonNode.Parse(body)!.AsObject();
                    Assert.AreEqual(VirtualModelName, json["model"]?.ToString());
                    Assert.AreEqual("tool_use", json["stop_reason"]?.ToString(), body);
                    var content = json["content"]!.AsArray().OfType<JsonObject>().ToList();
                    Assert.AreEqual(expectedThinking, content.First(b => b["type"]?.ToString() == "thinking")["thinking"]?.ToString());
                    Assert.AreEqual(expectedText, content.First(b => b["type"]?.ToString() == "text")["text"]?.ToString());
                    var toolBlock = content.FirstOrDefault(b => b["type"]?.ToString() == "tool_use");
                    Assert.IsNotNull(toolBlock, body);
                    Assert.AreEqual(expectedToolName, toolBlock["name"]?.ToString());
                    Assert.AreEqual(expectedCity, toolBlock["input"]?["city"]?.ToString());
                }
                else
                {
                    var frames = ParseSseFrames(body);
                    AssertSequentialAnthropicBlocks(frames, body);
                    var objs = frames.Select(f => JsonNode.Parse(f.Data)!.AsObject()).ToList();
                    var msgDelta = objs.Single(o => o["type"]?.ToString() == "message_delta");
                    Assert.AreEqual("tool_use", msgDelta["delta"]?["stop_reason"]?.ToString(), body);

                    var toolStart = objs.FirstOrDefault(o =>
                        o["type"]?.ToString() == "content_block_start" &&
                        o["content_block"]?["type"]?.ToString() == "tool_use");
                    Assert.IsNotNull(toolStart, body);
                    Assert.AreEqual(expectedToolName, toolStart["content_block"]?["name"]?.ToString());
                    var toolIdx = toolStart["index"]!.GetValue<int>();
                    var partialJson = string.Concat(objs
                        .Where(o => o["type"]?.ToString() == "content_block_delta" && o["index"]?.GetValue<int>() == toolIdx)
                        .Select(o => o["delta"]?["partial_json"]?.ToString()));
                    var parsedInput = JsonNode.Parse(partialJson)!;
                    Assert.AreEqual(expectedCity, parsedInput["city"]?.ToString(), body);
                }
                break;
        }
    }

    private static void AssertSequentialAnthropicBlocks(List<(string? Event, string Data)> frames, string rawBody)
    {
        int? activeBlock = null;
        var closedBlocks = new HashSet<int>();
        foreach (var (_, data) in frames)
        {
            var obj = JsonNode.Parse(data)!.AsObject();
            var type = obj["type"]?.ToString();
            switch (type)
            {
                case "content_block_start":
                    Assert.IsNull(activeBlock, $"Anthropic content_block_start emitted while block {activeBlock} was still open: {rawBody}");
                    var startIdx = obj["index"]!.GetValue<int>();
                    Assert.IsFalse(closedBlocks.Contains(startIdx), $"Block index {startIdx} reused: {rawBody}");
                    activeBlock = startIdx;
                    break;
                case "content_block_delta":
                    var deltaIdx = obj["index"]!.GetValue<int>();
                    Assert.AreEqual(activeBlock, deltaIdx, $"Delta written to block {deltaIdx} while active block is {activeBlock}: {rawBody}");
                    break;
                case "content_block_stop":
                    var stopIdx = obj["index"]!.GetValue<int>();
                    Assert.AreEqual(activeBlock, stopIdx, $"Stopped block {stopIdx} while active block is {activeBlock}: {rawBody}");
                    closedBlocks.Add(stopIdx);
                    activeBlock = null;
                    break;
            }
        }
        Assert.IsNull(activeBlock, $"Anthropic stream ended with block {activeBlock} still open: {rawBody}");
    }

    private static HttpResponseMessage BuildPlainThinkingUpstreamResponse(
        BackendProtocol protocol,
        bool streaming,
        string thinking,
        string text,
        int promptTokens,
        int completionTokens)
    {
        var payload = (protocol, streaming) switch
        {
            (BackendProtocol.OllamaNative, false) => new JsonObject
            {
                ["model"] = PhysicalModel,
                ["message"] = new JsonObject { ["role"] = "assistant", ["thinking"] = thinking, ["content"] = text },
                ["done"] = true,
                ["done_reason"] = "stop",
                ["prompt_eval_count"] = promptTokens,
                ["eval_count"] = completionTokens
            }.ToJsonString(),

            (BackendProtocol.OllamaNative, true) => Ndjson(
                new JsonObject
                {
                    ["model"] = PhysicalModel,
                    ["message"] = new JsonObject { ["role"] = "assistant", ["thinking"] = thinking, ["content"] = "" },
                    ["done"] = false
                },
                new JsonObject
                {
                    ["model"] = PhysicalModel,
                    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text },
                    ["done"] = false
                },
                new JsonObject
                {
                    ["model"] = PhysicalModel,
                    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = "" },
                    ["done"] = true,
                    ["done_reason"] = "stop",
                    ["prompt_eval_count"] = promptTokens,
                    ["eval_count"] = completionTokens
                }),

            (BackendProtocol.OpenAiChatCompletions, false) => new JsonObject
            {
                ["id"] = "chatcmpl-1",
                ["object"] = "chat.completion",
                ["created"] = 1700000000,
                ["model"] = PhysicalModel,
                ["choices"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["index"] = 0,
                        ["message"] = new JsonObject { ["role"] = "assistant", ["reasoning_content"] = thinking, ["content"] = text },
                        ["finish_reason"] = "stop"
                    }
                },
                ["usage"] = new JsonObject
                {
                    ["prompt_tokens"] = promptTokens,
                    ["completion_tokens"] = completionTokens,
                    ["total_tokens"] = promptTokens + completionTokens
                }
            }.ToJsonString(),

            (BackendProtocol.OpenAiChatCompletions, true) => OpenAiChatSse(
                ChatChunk(new JsonObject { ["role"] = "assistant", ["reasoning_content"] = thinking }, null),
                ChatChunk(new JsonObject { ["content"] = text }, null),
                ChatChunk(new JsonObject(), "stop", promptTokens, completionTokens)),

            (BackendProtocol.OpenAiResponses, false) => ResponsesObject("resp_1", thinking, text, null, promptTokens, completionTokens).ToJsonString(),

            (BackendProtocol.OpenAiResponses, true) => ResponsesSse(
                ("response.created", new JsonObject
                {
                    ["type"] = "response.created",
                    ["response"] = new JsonObject
                    {
                        ["id"] = "resp_1",
                        ["object"] = "response",
                        ["created_at"] = 1700000000,
                        ["status"] = "in_progress",
                        ["model"] = PhysicalModel,
                        ["output"] = new JsonArray()
                    }
                }),
                ("response.reasoning_summary_text.delta", new JsonObject
                {
                    ["type"] = "response.reasoning_summary_text.delta",
                    ["output_index"] = 0,
                    ["summary_index"] = 0,
                    ["delta"] = thinking
                }),
                ("response.output_text.delta", new JsonObject
                {
                    ["type"] = "response.output_text.delta",
                    ["output_index"] = 1,
                    ["content_index"] = 0,
                    ["delta"] = text
                }),
                ("response.completed", new JsonObject
                {
                    ["type"] = "response.completed",
                    ["response"] = ResponsesObject("resp_1", thinking, text, null, promptTokens, completionTokens)
                })),

            _ => throw new ArgumentOutOfRangeException(nameof(protocol))
        };

        return BuildHttpResponse(protocol, streaming, payload);
    }

    private static HttpResponseMessage BuildToolCallUpstreamResponse(
        BackendProtocol protocol,
        bool streaming,
        string thinking,
        string text,
        string toolId,
        string toolName,
        string toolArgsJson)
    {
        var toolObj = new JsonObject
        {
            ["id"] = toolId,
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = toolName,
                ["arguments"] = toolArgsJson
            }
        };
        var ollamaToolObj = new JsonObject
        {
            ["id"] = toolId,
            ["function"] = new JsonObject
            {
                ["name"] = toolName,
                ["arguments"] = JsonNode.Parse(toolArgsJson)
            }
        };
        var responsesToolItem = new JsonObject
        {
            ["id"] = "fc_2",
            ["type"] = "function_call",
            ["status"] = "completed",
            ["call_id"] = toolId,
            ["name"] = toolName,
            ["arguments"] = toolArgsJson
        };

        var payload = (protocol, streaming) switch
        {
            (BackendProtocol.OllamaNative, false) => new JsonObject
            {
                ["model"] = PhysicalModel,
                ["message"] = new JsonObject
                {
                    ["role"] = "assistant",
                    ["thinking"] = thinking,
                    ["content"] = text,
                    ["tool_calls"] = new JsonArray { ollamaToolObj.DeepClone() }
                },
                ["done"] = true,
                ["done_reason"] = "stop",
                ["prompt_eval_count"] = 10,
                ["eval_count"] = 8
            }.ToJsonString(),

            (BackendProtocol.OllamaNative, true) => Ndjson(
                new JsonObject
                {
                    ["model"] = PhysicalModel,
                    ["message"] = new JsonObject { ["role"] = "assistant", ["thinking"] = thinking, ["content"] = text },
                    ["done"] = false
                },
                new JsonObject
                {
                    ["model"] = PhysicalModel,
                    ["message"] = new JsonObject
                    {
                        ["role"] = "assistant",
                        ["content"] = "",
                        ["tool_calls"] = new JsonArray { ollamaToolObj.DeepClone() }
                    },
                    ["done"] = false
                },
                new JsonObject
                {
                    ["model"] = PhysicalModel,
                    ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = "" },
                    ["done"] = true,
                    ["done_reason"] = "stop",
                    ["prompt_eval_count"] = 10,
                    ["eval_count"] = 8
                }),

            (BackendProtocol.OpenAiChatCompletions, false) => new JsonObject
            {
                ["id"] = "chatcmpl-2",
                ["object"] = "chat.completion",
                ["created"] = 1700000000,
                ["model"] = PhysicalModel,
                ["choices"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["index"] = 0,
                        ["message"] = new JsonObject
                        {
                            ["role"] = "assistant",
                            ["reasoning_content"] = thinking,
                            ["content"] = text,
                            ["tool_calls"] = new JsonArray { toolObj.DeepClone() }
                        },
                        ["finish_reason"] = "tool_calls"
                    }
                },
                ["usage"] = new JsonObject { ["prompt_tokens"] = 10, ["completion_tokens"] = 8, ["total_tokens"] = 18 }
            }.ToJsonString(),

            (BackendProtocol.OpenAiChatCompletions, true) => OpenAiChatSse(
                ChatChunk(new JsonObject { ["role"] = "assistant", ["reasoning_content"] = thinking }, null),
                ChatChunk(new JsonObject { ["content"] = text }, null),
                ChatChunk(new JsonObject
                {
                    ["tool_calls"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["index"] = 0,
                            ["id"] = toolId,
                            ["type"] = "function",
                            ["function"] = new JsonObject { ["name"] = toolName, ["arguments"] = toolArgsJson }
                        }
                    }
                }, null),
                ChatChunk(new JsonObject(), "tool_calls", 10, 8)),

            (BackendProtocol.OpenAiResponses, false) => ResponsesObject("resp_2", thinking, text, responsesToolItem, 10, 8).ToJsonString(),

            (BackendProtocol.OpenAiResponses, true) => ResponsesSse(
                ("response.created", new JsonObject
                {
                    ["type"] = "response.created",
                    ["response"] = new JsonObject
                    {
                        ["id"] = "resp_2",
                        ["object"] = "response",
                        ["created_at"] = 1700000000,
                        ["status"] = "in_progress",
                        ["model"] = PhysicalModel,
                        ["output"] = new JsonArray()
                    }
                }),
                ("response.reasoning_summary_text.delta", new JsonObject
                {
                    ["type"] = "response.reasoning_summary_text.delta",
                    ["output_index"] = 0,
                    ["summary_index"] = 0,
                    ["delta"] = thinking
                }),
                ("response.output_text.delta", new JsonObject
                {
                    ["type"] = "response.output_text.delta",
                    ["output_index"] = 1,
                    ["content_index"] = 0,
                    ["delta"] = text
                }),
                ("response.output_item.added", new JsonObject
                {
                    ["type"] = "response.output_item.added",
                    ["output_index"] = 2,
                    ["item"] = new JsonObject
                    {
                        ["id"] = "fc_2",
                        ["type"] = "function_call",
                        ["status"] = "in_progress",
                        ["call_id"] = toolId,
                        ["name"] = toolName,
                        ["arguments"] = ""
                    }
                }),
                ("response.function_call_arguments.delta", new JsonObject
                {
                    ["type"] = "response.function_call_arguments.delta",
                    ["output_index"] = 2,
                    ["call_id"] = toolId,
                    ["name"] = toolName,
                    ["delta"] = toolArgsJson
                }),
                ("response.function_call_arguments.done", new JsonObject
                {
                    ["type"] = "response.function_call_arguments.done",
                    ["output_index"] = 2,
                    ["call_id"] = toolId,
                    ["name"] = toolName,
                    ["arguments"] = toolArgsJson
                }),
                ("response.completed", new JsonObject
                {
                    ["type"] = "response.completed",
                    ["response"] = ResponsesObject("resp_2", thinking, text, responsesToolItem, 10, 8)
                })),

            _ => throw new ArgumentOutOfRangeException(nameof(protocol))
        };

        return BuildHttpResponse(protocol, streaming, payload);
    }

    private static HttpResponseMessage BuildHttpResponse(BackendProtocol protocol, bool streaming, string payload)
    {
        var mediaType = streaming
            ? (protocol == BackendProtocol.OllamaNative ? "application/x-ndjson" : "text/event-stream")
            : "application/json";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, mediaType)
        };
    }

    private static string Ndjson(params JsonObject[] lines) =>
        string.Join("\n", lines.Select(l => l.ToJsonString())) + "\n";

    private static JsonObject ChatChunk(JsonObject delta, string? finishReason, int? promptTokens = null, int? completionTokens = null)
    {
        var chunk = new JsonObject
        {
            ["id"] = "chatcmpl-stream",
            ["object"] = "chat.completion.chunk",
            ["created"] = 1700000000,
            ["model"] = PhysicalModel,
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["index"] = 0,
                    ["delta"] = delta,
                    ["finish_reason"] = finishReason
                }
            }
        };
        if (promptTokens.HasValue && completionTokens.HasValue)
        {
            chunk["usage"] = new JsonObject
            {
                ["prompt_tokens"] = promptTokens.Value,
                ["completion_tokens"] = completionTokens.Value,
                ["total_tokens"] = promptTokens.Value + completionTokens.Value
            };
        }
        return chunk;
    }

    private static string OpenAiChatSse(params JsonObject[] chunks) =>
        string.Concat(chunks.Select(c => $"data: {c.ToJsonString()}\n\n")) + "data: [DONE]\n\n";

    private static JsonObject ResponsesObject(string id, string thinking, string text, JsonObject? toolItem, int inputTokens, int outputTokens)
    {
        var output = new JsonArray
        {
            new JsonObject
            {
                ["id"] = "rs_1",
                ["type"] = "reasoning",
                ["summary"] = new JsonArray { new JsonObject { ["type"] = "summary_text", ["text"] = thinking } }
            },
            new JsonObject
            {
                ["id"] = "msg_1",
                ["type"] = "message",
                ["role"] = "assistant",
                ["content"] = new JsonArray { new JsonObject { ["type"] = "output_text", ["text"] = text } }
            }
        };
        if (toolItem != null)
            output.Add(toolItem.DeepClone());

        return new JsonObject
        {
            ["id"] = id,
            ["object"] = "response",
            ["created_at"] = 1700000000,
            ["status"] = "completed",
            ["model"] = PhysicalModel,
            ["output"] = output,
            ["usage"] = new JsonObject
            {
                ["input_tokens"] = inputTokens,
                ["output_tokens"] = outputTokens,
                ["total_tokens"] = inputTokens + outputTokens
            }
        };
    }

    private static string ResponsesSse(params (string Event, JsonObject Data)[] events) =>
        string.Concat(events.Select(e => $"event: {e.Event}\ndata: {e.Data.ToJsonString()}\n\n"));

    private static (ChatResponseDispatcher Dispatcher, RequestLogContext LogContext) CreateDispatcher()
    {
        var logContext = new RequestLogContext();
        var tracker = new GatewayRequestTracker(logContext, null!, null!, null!);
        var crossDialect = new ChatCrossDialectResponseWriter(
            [
                new OllamaChatProviderResponseDecoder(),
                new OpenAiChatProviderResponseDecoder(),
                new OpenAiResponsesProviderResponseDecoder()
            ],
            [
                new OllamaChatClientResponseWriter(),
                new OpenAiChatClientResponseWriter(),
                new OpenAiResponsesClientResponseWriter(),
                new AnthropicChatClientResponseWriter()
            ],
            tracker,
            logContext);
        var dispatcher = new ChatResponseDispatcher(
            [
                new OllamaChatWireResponseWriter(tracker, logContext),
                new OpenAiChatWireResponseWriter(tracker, logContext, NullLogger<OpenAiChatWireResponseWriter>.Instance),
                new OpenAiResponsesWireResponseWriter(tracker, logContext)
            ],
            crossDialect);
        return (dispatcher, logContext);
    }

    private static DefaultHttpContext CreateHttpContext()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    private static List<JsonObject> ParseNdjson(string raw) =>
        raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => JsonNode.Parse(line)!.AsObject())
            .ToList();

    private static List<(string? Event, string Data)> ParseSseFrames(string raw)
    {
        var frames = new List<(string? Event, string Data)>();
        foreach (var block in raw.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            string? evt = null;
            var dataLines = new List<string>();
            foreach (var line in block.Split('\n'))
            {
                if (line.StartsWith("event:", StringComparison.Ordinal))
                    evt = line["event:".Length..].Trim();
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                    dataLines.Add(line["data:".Length..].TrimStart());
            }
            if (dataLines.Count > 0)
                frames.Add((evt, string.Join("\n", dataLines)));
        }
        return frames;
    }

    private static VirtualModel CreateVirtualModel() => new()
    {
        Id = 1,
        Name = VirtualModelName,
        Type = ModelType.Chat
    };

    private static VirtualModelBackend CreateBackend(BackendProtocol protocol) => new()
    {
        Id = 10,
        UnderlyingModelName = PhysicalModel,
        Protocol = protocol,
        Provider = new OllamaProvider
        {
            Id = 20,
            Name = "test-provider",
            BaseUrl = "http://upstream.local",
            ProviderType = protocol == BackendProtocol.OllamaNative ? ProviderType.Ollama : ProviderType.OpenAI,
            SupportsOpenAiChatCompletions = protocol == BackendProtocol.OpenAiChatCompletions,
            SupportsOpenAiResponses = protocol == BackendProtocol.OpenAiResponses
        }
    };
}
