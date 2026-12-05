using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Gateway.Execution;
using Aiursoft.OllamaGateway.Models;
using Aiursoft.OllamaGateway.Services;

namespace Aiursoft.OllamaGateway.Gateway.Chat;

/// <summary>
/// Unified end-to-end execution pipeline for all four chat ingress dialects
/// (<see cref="ProtocolDialect.OllamaNative"/>, <see cref="ProtocolDialect.OpenAiChatCompletions"/>,
/// <see cref="ProtocolDialect.OpenAiResponses"/>, and <see cref="ProtocolDialect.AnthropicMessages"/>).
/// Centralizes single-pass JSON decoding, model resolution, capability preflight, active request
/// tracking, upstream invocation, response dispatch, client-cancellation detection, and mid-stream
/// connection abort safety.
/// </summary>
public sealed class ChatGatewayService(
    RequestLogContext logContext,
    ILogger<ChatGatewayService> logger,
    GatewayRequestTracker requestTracker,
    IBackendInvoker backendInvoker,
    IGatewayModelResolver modelResolver,
    IBackendCapabilityPlanner capabilityPlanner,
    IChatRequestCompiler chatRequestCompiler,
    IChatResponseDispatcher chatResponseDispatcher) : IChatGatewayService
{
    public async Task ExecuteAsync(ProtocolDialect clientDialect, HttpContext httpContext)
    {
        GatewayHttpHeaders.SetRequestLogIdentity(logContext, httpContext.User);

        try
        {
            if (httpContext.Request.Body.CanSeek)
                httpContext.Request.Body.Position = 0;

            using var bodyReader = new StreamReader(httpContext.Request.Body, Encoding.UTF8, leaveOpen: true);
            var rawBody = await bodyReader.ReadToEndAsync(httpContext.RequestAborted);

            DecodedChatRequest decoded;
            try
            {
                decoded = chatRequestCompiler.Decode(clientDialect, rawBody);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                await WriteGatewayErrorAsync(
                    httpContext,
                    clientDialect,
                    StatusCodes.Status400BadRequest,
                    "invalid_request_error",
                    "invalid_json",
                    ex.Message);
                return;
            }

            var resolution = await modelResolver.ResolveChatAsync(
                decoded.RequestedModel,
                httpContext.User,
                httpContext.RequestAborted);
            if (!resolution.IsSuccess)
            {
                await WriteGatewayErrorAsync(
                    httpContext,
                    clientDialect,
                    resolution.Error!.StatusCode,
                    "invalid_request_error",
                    resolution.Error.StatusCode == StatusCodes.Status404NotFound ? "model_not_found" : "model_unavailable",
                    resolution.Error.Message);
                return;
            }

            var virtualModel = resolution.VirtualModel!;
            var initialBackend = resolution.Backend!;
            if (initialBackend.Provider == null)
                throw new InvalidOperationException("Resolved backend has no provider.");

            var required = decoded.Request.RequiredCapabilities;
            if (clientDialect == ProtocolDialect.OpenAiResponses)
            {
                var hasPersistedPool = virtualModel.VirtualModelBackends.Count > 0;
                var candidateBackends = hasPersistedPool ? virtualModel.VirtualModelBackends : [initialBackend];
                if (!candidateBackends.Any(candidate =>
                        (!hasPersistedPool || (candidate.Enabled && (candidate.IsHealthy || candidate.IsReady))) &&
                        capabilityPlanner.Supports(candidate, required)))
                {
                    await WriteGatewayErrorAsync(
                        httpContext,
                        clientDialect,
                        StatusCodes.Status400BadRequest,
                        "invalid_request_error",
                        "unsupported_feature",
                        $"No backend of virtual model '{virtualModel.Name}' supports all features requested by this Responses call.");
                    return;
                }
            }

            var rawMessages = decoded.OriginalBody["messages"] as JsonArray;
            var messageCount = rawMessages?.Count ?? decoded.Request.Messages.Count;
            var lastQuestion = !string.IsNullOrEmpty(decoded.Request.LastUserText)
                ? decoded.Request.LastUserText
                : rawMessages?.LastOrDefault()?["content"]?.ToString() ?? string.Empty;

            requestTracker.Begin(
                virtualModel,
                lastQuestion,
                messageCount,
                httpContext,
                decoded.Request.LastUserText,
                decoded.Request.Stream);

            var result = await backendInvoker.SendAsync(
                virtualModel,
                initialBackend,
                required,
                candidate => chatRequestCompiler.CreateProviderRequest(decoded, virtualModel, candidate),
                httpContext.RequestAborted,
                decoded.Request.PreferredCapabilities);

            if (result == null)
            {
                await WriteGatewayErrorAsync(
                    httpContext,
                    clientDialect,
                    StatusCodes.Status503ServiceUnavailable,
                    "server_error",
                    "backend_unavailable",
                    $"No available backend for model '{virtualModel.Name}' supports the required request capabilities.");
                return;
            }

            await using (result)
            {
                var upstreamResponse = result.Response;
                logContext.Log.BackendId = result.Backend.Id;
                httpContext.Response.StatusCode = (int)upstreamResponse.StatusCode;
                if (clientDialect == ProtocolDialect.OllamaNative)
                    GatewayHttpHeaders.CopySafeHeaders(upstreamResponse, httpContext.Response);

                logContext.Log.StatusCode = httpContext.Response.StatusCode;
                logContext.Log.Success = upstreamResponse.IsSuccessStatusCode;

                logger.LogInformation(
                    "[{TraceId}] Received response from upstream: {StatusCode} for {Dialect} chat request for model {Model}",
                    httpContext.TraceIdentifier,
                    (int)upstreamResponse.StatusCode,
                    clientDialect,
                    virtualModel.Name);

                if (!upstreamResponse.IsSuccessStatusCode)
                {
                    var upstreamError = await upstreamResponse.Content.ReadAsStringAsync(httpContext.RequestAborted);
                    logContext.Log.Answer = upstreamError;
                    if (clientDialect == ProtocolDialect.OpenAiResponses)
                    {
                        await WriteOpenAiErrorEnvelopeAsync(
                            httpContext,
                            httpContext.Response.StatusCode,
                            "server_error",
                            "upstream_error",
                            ExtractUpstreamMessage(upstreamError));
                    }
                    else
                    {
                        if (clientDialect != ProtocolDialect.OllamaNative)
                            httpContext.Response.ContentType = "application/json";
                        await httpContext.Response.WriteAsync(upstreamError, httpContext.RequestAborted);
                    }
                    return;
                }

                await chatResponseDispatcher.WriteAsync(
                    clientDialect,
                    upstreamResponse,
                    virtualModel,
                    result.Backend,
                    decoded.Request.Stream,
                    httpContext);
            }
        }
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            logger.LogDebug("{Dialect} chat request canceled by the client", clientDialect);
            logContext.Log.Success = false;
            logContext.Log.Answer = "Client canceled the request.";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing {Dialect} chat request", clientDialect);
            logContext.Log.Success = false;
            logContext.Log.Answer = ex.Message;

            if (httpContext.RequestAborted.IsCancellationRequested || httpContext.Response.HasStarted)
            {
                // Started streaming responses cannot rewrite status codes or append error JSON without
                // corrupting SSE/NDJSON framing; aborting signals an incomplete stream to the client.
                httpContext.Abort();
                return;
            }

            await WriteUnhandledServerErrorAsync(httpContext, clientDialect, ex.Message);
        }
        finally
        {
            requestTracker.Complete();
        }
    }

    private async Task WriteGatewayErrorAsync(
        HttpContext httpContext,
        ProtocolDialect dialect,
        int statusCode,
        string type,
        string code,
        string message)
    {
        httpContext.Response.StatusCode = statusCode;
        logContext.Log.StatusCode = statusCode;
        logContext.Log.Success = false;
        logContext.Log.Answer = message;

        switch (dialect)
        {
            case ProtocolDialect.OpenAiResponses:
                await WriteOpenAiErrorEnvelopeAsync(httpContext, statusCode, type, code, message);
                break;
            case ProtocolDialect.AnthropicMessages:
                httpContext.Response.ContentType = "application/json";
                var anthropicError = new JsonObject
                {
                    ["type"] = "error",
                    ["error"] = new JsonObject
                    {
                        ["type"] = code,
                        ["message"] = message
                    }
                };
                await httpContext.Response.WriteAsync(anthropicError.ToJsonString(), httpContext.RequestAborted);
                break;
            default:
                await httpContext.Response.WriteAsync(message, httpContext.RequestAborted);
                break;
        }
    }

    private static async Task WriteOpenAiErrorEnvelopeAsync(
        HttpContext httpContext,
        int statusCode,
        string type,
        string code,
        string message)
    {
        httpContext.Response.StatusCode = statusCode;
        httpContext.Response.ContentType = "application/json";
        var error = new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["message"] = message,
                ["type"] = type,
                ["param"] = null,
                ["code"] = code
            }
        };
        await httpContext.Response.WriteAsync(error.ToJsonString(), httpContext.RequestAborted);
    }

    private async Task WriteUnhandledServerErrorAsync(HttpContext httpContext, ProtocolDialect dialect, string detailMessage)
    {
        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
        logContext.Log.StatusCode = StatusCodes.Status500InternalServerError;

        switch (dialect)
        {
            case ProtocolDialect.OpenAiResponses:
                await WriteOpenAiErrorEnvelopeAsync(
                    httpContext,
                    StatusCodes.Status500InternalServerError,
                    "server_error",
                    "internal_error",
                    "Internal Server Error in Gateway.");
                break;
            case ProtocolDialect.AnthropicMessages:
                httpContext.Response.ContentType = "application/json";
                var errObj = new JsonObject
                {
                    ["type"] = "error",
                    ["error"] = new JsonObject
                    {
                        ["type"] = "internal_error",
                        ["message"] = detailMessage
                    }
                };
                await httpContext.Response.WriteAsync(errObj.ToJsonString());
                break;
            default:
                await httpContext.Response.WriteAsync("Internal Server Error in Gateway.");
                break;
        }
    }

    private static string ExtractUpstreamMessage(string body)
    {
        try
        {
            var root = JsonNode.Parse(body);
            return ChatRequestDecoding.StringValue(root?["error"]?["message"] ?? root?["message"], body);
        }
        catch (JsonException)
        {
            return body;
        }
    }
}
