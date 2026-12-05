using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Controllers;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Gateway;
using Aiursoft.OllamaGateway.Gateway.Chat;
using Aiursoft.OllamaGateway.Models;
using Aiursoft.OllamaGateway.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.OllamaGateway.Tests;

[TestClass]
public class AnthropicErrorHandlingTests
{
    private static readonly ProtocolDialect[] AllDialects =
    [
        ProtocolDialect.OllamaNative,
        ProtocolDialect.OpenAiChatCompletions,
        ProtocolDialect.OpenAiResponses,
        ProtocolDialect.AnthropicMessages
    ];

    public static IEnumerable<object[]> CancellationCases()
    {
        foreach (var dialect in AllDialects)
        {
            yield return [dialect, false];
            yield return [dialect, true];
        }
    }

    public static IEnumerable<object[]> StartedFailureCases()
    {
        foreach (var dialect in AllDialects)
        {
            yield return [dialect, false];
            yield return [dialect, true];
        }
    }

    public static IEnumerable<object[]> DialectCases() =>
        AllDialects.Select(d => new object[] { d });

    [TestMethod]
    [DynamicData(nameof(CancellationCases))]
    public async Task ClientCancellation_DoesNotWriteErrorResponse(ProtocolDialect dialect, bool started)
    {
        var (gateway, context, log, lifetime) = CreateGateway(started, true, new TaskCanceledException());

        if (dialect == ProtocolDialect.AnthropicMessages)
        {
            var controller = new AnthropicController(gateway)
            {
                ControllerContext = new ControllerContext { HttpContext = context }
            };
            await controller.Messages();
        }
        else
        {
            await gateway.ExecuteAsync(dialect, context);
        }

        Assert.AreEqual(200, context.Response.StatusCode);
        Assert.AreEqual(0L, context.Response.Body.Length);
        Assert.IsFalse(log.Log.Success);
        Assert.AreEqual("Client canceled the request.", log.Log.Answer);
        Assert.IsFalse(lifetime.Aborted);
    }

    [TestMethod]
    [DynamicData(nameof(StartedFailureCases))]
    public async Task StartedResponseFailure_AbortsWithoutChangingStatusOrAppendingJson(ProtocolDialect dialect, bool timeout)
    {
        Exception error = timeout ? new TaskCanceledException("upstream failed") : new IOException("upstream failed");
        var (gateway, context, log, lifetime) = CreateGateway(true, false, error);
        await context.Response.WriteAsync("data: {\"partial\":true}\n\n");
        var length = context.Response.Body.Length;

        await gateway.ExecuteAsync(dialect, context);

        Assert.AreEqual(200, context.Response.StatusCode);
        Assert.AreEqual(length, context.Response.Body.Length);
        Assert.IsTrue(lifetime.Aborted);
        Assert.IsFalse(log.Log.Success);
        Assert.AreEqual("upstream failed", log.Log.Answer);
    }

    [TestMethod]
    [DynamicData(nameof(DialectCases))]
    public async Task UnstartedFailure_Returns500(ProtocolDialect dialect)
    {
        // Uncanceled upstream timeouts before headers are sent must be surfaced as 500 server errors, never 200 OK.
        var (gateway, context, log, lifetime) = CreateGateway(false, false, new TaskCanceledException("upstream timeout"));

        await gateway.ExecuteAsync(dialect, context);

        Assert.AreEqual(500, context.Response.StatusCode);
        Assert.AreEqual(500, log.Log.StatusCode);
        Assert.IsFalse(log.Log.Success);
        Assert.IsFalse(lifetime.Aborted);
        context.Response.Body.Position = 0;

        if (dialect == ProtocolDialect.AnthropicMessages)
        {
            Assert.AreEqual("application/json", context.Response.ContentType);
            var json = await JsonNode.ParseAsync(context.Response.Body);
            Assert.AreEqual("error", json!["type"]!.GetValue<string>());
            Assert.AreEqual("internal_error", json["error"]!["type"]!.GetValue<string>());
        }
        else if (dialect == ProtocolDialect.OpenAiResponses)
        {
            Assert.AreEqual("application/json", context.Response.ContentType);
            var json = await JsonNode.ParseAsync(context.Response.Body);
            Assert.AreEqual("internal_error", json!["error"]!["code"]!.GetValue<string>());
        }
        else
        {
            using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
            var text = await reader.ReadToEndAsync();
            StringAssert.Contains(text, "Internal Server Error");
        }
    }

    [TestMethod]
    [DynamicData(nameof(DialectCases))]
    public async Task MalformedJson_Returns400(ProtocolDialect dialect)
    {
        var (gateway, context, log, lifetime) = CreateGateway(false, false, new JsonException("Malformed payload"));

        await gateway.ExecuteAsync(dialect, context);

        Assert.AreEqual(400, context.Response.StatusCode);
        Assert.AreEqual(400, log.Log.StatusCode);
        Assert.IsFalse(log.Log.Success);
        Assert.IsFalse(lifetime.Aborted);
    }

    private static (ChatGatewayService Gateway, DefaultHttpContext Context, RequestLogContext Log, TestLifetimeFeature Lifetime)
        CreateGateway(bool started, bool canceled, Exception error)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(new TestResponseFeature(started));
        var lifetime = new TestLifetimeFeature { RequestAborted = new CancellationToken(canceled) };
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        context.Response.Body = new MemoryStream();
        var log = new RequestLogContext();
        var tracker = new GatewayRequestTracker(log, null!, null!, null!);
        var gateway = new ChatGatewayService(
            log,
            NullLogger<ChatGatewayService>.Instance,
            tracker,
            null!,
            null!,
            null!,
            new ThrowingCompiler(error),
            null!);
        return (gateway, context, log, lifetime);
    }

    private sealed class TestResponseFeature(bool started) : HttpResponseFeature, IHttpResponseFeature
    {
        public override bool HasStarted => started;
        int IHttpResponseFeature.StatusCode
        {
            get => StatusCode;
            set
            {
                if (started)
                    throw new InvalidOperationException("StatusCode cannot be set because the response has already started.");
                StatusCode = value;
            }
        }
    }

    private sealed class TestLifetimeFeature : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        public bool Aborted { get; private set; }
        public void Abort() => Aborted = true;
    }

    private sealed class ThrowingCompiler(Exception error) : IChatRequestCompiler
    {
        public DecodedChatRequest Decode(ProtocolDialect clientDialect, string body) => throw error;
        public HttpRequestMessage CreateProviderRequest(DecodedChatRequest request, VirtualModel virtualModel,
            VirtualModelBackend backend) => throw new NotSupportedException();
    }
}
