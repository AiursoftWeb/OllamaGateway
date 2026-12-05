using System.Text.Json;
using System.Text.Json.Nodes;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Gateway.Execution;
using Aiursoft.OllamaGateway.Models;
using Aiursoft.OllamaGateway.Services;

namespace Aiursoft.OllamaGateway.Gateway.Embeddings;

public sealed class EmbeddingGatewayService(
    IEnumerable<IEmbeddingClientAdapter> clientAdapters,
    IEnumerable<IEmbeddingProviderAdapter> providerAdapters,
    IGatewayModelResolver modelResolver,
    GatewayRequestTracker requestTracker,
    IBackendInvoker backendInvoker,
    RequestLogContext logContext,
    ILogger<EmbeddingGatewayService> logger) : IEmbeddingGatewayService
{
    public async Task ExecuteAsync(ProtocolDialect clientDialect, HttpContext httpContext)
    {
        GatewayHttpHeaders.SetRequestLogIdentity(logContext, httpContext.User);

        try
        {
            JsonObject? clientBody;
            try
            {
                if (httpContext.Request.Body.CanSeek)
                    httpContext.Request.Body.Position = 0;
                clientBody = (await JsonNode.ParseAsync(httpContext.Request.Body, cancellationToken: httpContext.RequestAborted))?.AsObject();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                clientBody = null;
            }

            if (clientBody == null)
            {
                httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
                logContext.Log.StatusCode = StatusCodes.Status400BadRequest;
                logContext.Log.Success = false;
                const string invalidBody = "Request body is empty or invalid JSON.";
                logContext.Log.Answer = invalidBody;
                await httpContext.Response.WriteAsync(invalidBody, httpContext.RequestAborted);
                return;
            }

            var requestedModel = clientBody["model"]?.ToString() ?? string.Empty;
            var resolution = await modelResolver.ResolveEmbeddingAsync(
                requestedModel,
                httpContext.User,
                httpContext.RequestAborted);
            if (!resolution.IsSuccess)
            {
                httpContext.Response.StatusCode = resolution.Error!.StatusCode;
                logContext.Log.StatusCode = resolution.Error.StatusCode;
                logContext.Log.Success = false;
                logContext.Log.Answer = resolution.Error.Message;
                await httpContext.Response.WriteAsync(resolution.Error.Message, httpContext.RequestAborted);
                return;
            }

            var virtualModel = resolution.VirtualModel!;
            var backend = resolution.Backend!;
            if (backend.Provider == null)
                throw new InvalidOperationException("Resolved backend has no provider.");

            var inputSummary = clientBody["input"]?.ToString()
                               ?? clientBody["prompt"]?.ToString()
                               ?? string.Empty;
            requestTracker.Begin(virtualModel, inputSummary, 1, httpContext);

            await ExecuteAsync(clientDialect, clientBody, virtualModel, backend, httpContext);
        }
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            logger.LogDebug("{Dialect} embedding request canceled by the client", clientDialect);
            logContext.Log.Success = false;
            logContext.Log.Answer = "Client canceled the request.";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing {Dialect} embedding request", clientDialect);
            logContext.Log.Success = false;
            logContext.Log.Answer = ex.Message;
            if (httpContext.RequestAborted.IsCancellationRequested || httpContext.Response.HasStarted)
            {
                httpContext.Abort();
                return;
            }

            httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
            logContext.Log.StatusCode = StatusCodes.Status500InternalServerError;
            await httpContext.Response.WriteAsync("Internal Server Error in Gateway.");
        }
        finally
        {
            requestTracker.Complete();
        }
    }

    public async Task ExecuteAsync(
        ProtocolDialect clientDialect,
        JsonObject clientBody,
        VirtualModel virtualModel,
        VirtualModelBackend initialBackend,
        HttpContext httpContext)
    {
        var clientAdapter = clientAdapters.Single(adapter => adapter.Dialect == clientDialect);
        var decodedRequest = clientAdapter.Decode(clientBody);

        var result = await backendInvoker.SendAsync(
            virtualModel,
            initialBackend,
            GatewayCapability.Embedding,
            backend => GetProviderAdapter(backend).CreateRequest(decodedRequest, virtualModel, backend),
            httpContext.RequestAborted);

        if (result == null)
        {
            httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            logContext.Log.StatusCode = StatusCodes.Status503ServiceUnavailable;
            logContext.Log.Success = false;
            var msg = $"No available backend for model '{virtualModel.Name}'.";
            logContext.Log.Answer = msg;
            await httpContext.Response.WriteAsync(msg, httpContext.RequestAborted);
            return;
        }

        await using (result)
        {
            var upstreamResponse = result.Response;
            var providerAdapter = GetProviderAdapter(result.Backend);
            logContext.Log.BackendId = result.Backend.Id;
            httpContext.Response.StatusCode = (int)upstreamResponse.StatusCode;
            logContext.Log.StatusCode = httpContext.Response.StatusCode;
            logContext.Log.Success = upstreamResponse.IsSuccessStatusCode;

            if (clientDialect == ProtocolDialect.OllamaNative &&
                providerAdapter.Dialect == ProtocolDialect.OllamaNative)
            {
                GatewayHttpHeaders.CopySafeHeaders(upstreamResponse, httpContext.Response);
            }

            var responseBody = await upstreamResponse.Content.ReadAsStringAsync(httpContext.RequestAborted);
            if (!upstreamResponse.IsSuccessStatusCode)
            {
                logContext.Log.Answer = responseBody;
                if (clientDialect == ProtocolDialect.OpenAiChatCompletions)
                {
                    httpContext.Response.ContentType = "application/json";
                }

                await httpContext.Response.WriteAsync(responseBody, httpContext.RequestAborted);
                return;
            }

            try
            {
                var providerResponse = providerAdapter.DecodeResponse(responseBody);
                logContext.Log.PromptTokens = (int)providerResponse.PromptTokens;
                logContext.Log.TotalTokens = (int)providerResponse.PromptTokens;
                await clientAdapter.WriteResponseAsync(
                    providerResponse,
                    virtualModel,
                    httpContext.Response,
                    httpContext.RequestAborted);
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException)
            {
                await httpContext.Response.WriteAsync(responseBody, httpContext.RequestAborted);
            }
        }
    }

    private IEmbeddingProviderAdapter GetProviderAdapter(VirtualModelBackend backend)
    {
        var providerType = backend.Provider?.ProviderType
                           ?? throw new InvalidOperationException("Cannot encode an embedding request without a provider.");
        return providerAdapters.Single(adapter => adapter.ProviderType == providerType);
    }
}
