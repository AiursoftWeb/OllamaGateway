using System.Globalization;
using System.Text.Json;
using Aiursoft.OllamaGateway.Services.Monitoring;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Gateway.Execution;

namespace Aiursoft.OllamaGateway.Services;

public class BackendInvoker(
    IHttpClientFactory httpClientFactory,
    IModelSelector modelSelector,
    IBackendCapabilityPlanner capabilityPlanner,
    IProviderConcurrencyLimiter concurrencyLimiter,
    GatewayRequestTracker requestTracker,
    ILogger<BackendInvoker> logger,
    BackendMonitor monitor,
    TimeProvider? timeProvider = null) : IBackendInvoker
{
    private const long MaxRetryMetadataBodyBytes = 65536;
    private const string TransientNotFoundMessage = "Requested entity was not found";

    private static readonly TimeSpan[] TransientNotFoundRetryDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4)
    ];

    public async Task<BackendInvocationResult?> SendAsync(
        VirtualModel virtualModel,
        VirtualModelBackend initialBackend,
        GatewayCapability requiredCapabilities,
        Func<VirtualModelBackend, HttpRequestMessage> requestFactory,
        CancellationToken clientCancellation,
        GatewayCapability preferredCapabilities = GatewayCapability.None)
    {
        bool SupportsRequired(VirtualModelBackend candidate) =>
            capabilityPlanner.Supports(candidate, requiredCapabilities);
        bool SupportsPreferred(VirtualModelBackend candidate) =>
            preferredCapabilities == GatewayCapability.None ||
            capabilityPlanner.Supports(candidate, preferredCapabilities);

        var attemptedBackendIds = new HashSet<int>();

        VirtualModelBackend? SelectNextBackend()
        {
            var next = modelSelector.SelectBackend(
                virtualModel,
                candidate => SupportsRequired(candidate) &&
                             !attemptedBackendIds.Contains(candidate.Id));
            if (next != null)
                return next;

            // All currently eligible backends have been attempted. If the retry budget is
            // larger than the backend pool, begin another pass rather than stopping early.
            attemptedBackendIds.Clear();
            return modelSelector.SelectBackend(virtualModel, SupportsRequired);
        }

        async Task<IAsyncDisposable> AcquireBlockingSlotAsync(VirtualModelBackend target)
        {
            var provider = target.Provider!;
            // Queue for a concurrency slot — waiting here does NOT count toward the request timeout
            logger.LogInformation("[Trace] Acquiring concurrency slot for provider {ProviderId} (MaxParallelism={MaxParallelism})",
                provider.Id, provider.MaxParallelism);
            try
            {
                var acquisition = concurrencyLimiter.AcquireAsync(
                    provider.Id, provider.MaxParallelism, clientCancellation);
                if (!acquisition.IsCompleted) requestTracker.WaitingForSlot();
                var acquiredSlot = await acquisition;
                logger.LogInformation("[Trace] Concurrency slot acquired for provider {ProviderId}", provider.Id);
                return acquiredSlot;
            }
            catch (OperationCanceledException)
            {
                logger.LogWarning("[Trace] Concurrency slot acquisition canceled for provider {ProviderId}", provider.Id);
                throw;
            }
        }

        async Task<(VirtualModelBackend Backend, IAsyncDisposable Slot)?> AcquireBackendAndSlotAsync(
            VirtualModelBackend startingCandidate,
            int attemptNumber,
            bool forceTargetBackend = false)
        {
            if (forceTargetBackend || virtualModel.SelectionStrategy != SelectionStrategy.IfBusyFallback)
            {
                if (startingCandidate.Provider == null)
                    return null;

                requestTracker.SelectAttempt(startingCandidate, attemptNumber);
                var slot = await AcquireBlockingSlotAsync(startingCandidate);
                return (startingCandidate, slot);
            }

            var busySkippedProviderIds = new HashSet<int>();
            var candidate = startingCandidate;

            while (candidate.Provider != null)
            {
                var currentProviderId = candidate.Provider.Id;
                var immediateSlot = concurrencyLimiter.TryAcquire(
                    currentProviderId,
                    candidate.Provider.MaxParallelism);
                if (immediateSlot != null)
                {
                    logger.LogInformation(
                        "[Trace] Concurrency slot acquired immediately for provider {ProviderId} (IfBusyFallback)",
                        currentProviderId);
                    requestTracker.SelectAttempt(candidate, attemptNumber);
                    return (candidate, immediateSlot);
                }

                // Provider is saturated: skip to the next eligible backend on a different,
                // non-skipped provider if one exists without recording a failure or consuming a retry.
                var nextAvailable = modelSelector.SelectBackend(
                    virtualModel,
                    c => c.Provider != null &&
                         SupportsRequired(c) &&
                         !attemptedBackendIds.Contains(c.Id) &&
                         c.Provider.Id != currentProviderId &&
                         !busySkippedProviderIds.Contains(c.Provider.Id));

                if (nextAvailable != null)
                {
                    busySkippedProviderIds.Add(currentProviderId);
                    logger.LogInformation(
                        "[Trace] Provider {ProviderId} ({ProviderName}) is busy (MaxParallelism={MaxParallelism}); skipping backend {BackendId} ({Model}) to fallback backend {NextBackendId} ({NextProvider}/{NextModel})",
                        currentProviderId,
                        candidate.Provider.Name,
                        candidate.Provider.MaxParallelism,
                        candidate.Id,
                        candidate.UnderlyingModelName,
                        nextAvailable.Id,
                        nextAvailable.Provider!.Name,
                        nextAvailable.UnderlyingModelName);
                    candidate = nextAvailable;
                    continue;
                }

                // Last eligible provider in the fallback chain: allow queuing so transient collisions
                // wait gracefully (bounded by clientCancellation) instead of immediately failing.
                logger.LogInformation(
                    "[Trace] All higher-priority providers are busy; queuing on last eligible backend {BackendId} (provider {ProviderId}, MaxParallelism={MaxParallelism})",
                    candidate.Id,
                    currentProviderId,
                    candidate.Provider.MaxParallelism);
                requestTracker.SelectAttempt(candidate, attemptNumber);
                var queuedSlot = await AcquireBlockingSlotAsync(candidate);
                return (candidate, queuedSlot);
            }

            return null;
        }

        // The administrator's selection strategy chooses the physical backend. A matching
        // wire dialect only determines whether that selected route is direct or translated;
        // it must never override priority, weight, or round-robin selection.
        var backend = SupportsRequired(initialBackend)
            ? initialBackend
            : SelectNextBackend();
        if (backend != null && preferredCapabilities != GatewayCapability.None && !SupportsPreferred(backend))
        {
            logger.LogInformation(
                "Selected backend {BackendId} does not support preferred capabilities {PreferredCapabilities}; " +
                "honoring {SelectionStrategy} and using semantic translation",
                backend.Id,
                preferredCapabilities,
                virtualModel.SelectionStrategy);
        }
        IAsyncDisposable? concurrencySlot = null;
        var retryClock = timeProvider ?? TimeProvider.System;
        var transientNotFoundRetries = 0;
        var retrySameBackend = false;

        for (var i = 0; i < virtualModel.MaxRetries; i++)
        {
            if (backend?.Provider == null)
                break;

            var acquired = await AcquireBackendAndSlotAsync(backend, i + 1, retrySameBackend);
            retrySameBackend = false;
            if (acquired == null)
                break;

            (backend, concurrencySlot) = acquired.Value;
            attemptedBackendIds.Add(backend.Id);

            var underlyingUrl = backend.Provider!.BaseUrl.TrimEnd('/');

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(clientCancellation);
            cts.CancelAfter(TimeSpan.FromSeconds(virtualModel.RequestTimeoutSeconds));

            try
            {
                var client = httpClientFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(virtualModel.RequestTimeoutSeconds);
                if (!string.IsNullOrWhiteSpace(backend.Provider.BearerToken))
                {
                    client.DefaultRequestHeaders.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", backend.Provider.BearerToken);
                }

                var request = requestFactory(backend);
                requestTracker.BeginBackendAttempt(backend);

                logger.LogInformation("Backend request to {Url}, attempt {Attempt}, timeout={Timeout}s",
                    underlyingUrl, i + 1, virtualModel.RequestTimeoutSeconds);

                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                stopwatch.Stop();
                requestTracker.UpstreamResponded();
                logger.LogInformation("[Trace] Backend response received in {Elapsed}ms, status={Status}",
                    stopwatch.ElapsedMilliseconds, (int)response.StatusCode);
                if (response.IsSuccessStatusCode)
                {
                    modelSelector.ReportSuccess(backend.Id);
                    var actualBackend = backend;
                    response.Content = FailureTrackingContent.Wrap(response.Content,
                        () =>
                        {
                            requestTracker.UpstreamBodyFailed();
                            monitor.Failure(actualBackend);
                        }, clientCancellation,
                        requiredCapabilities.HasFlag(GatewayCapability.Streaming)
                            ? request.RequestUri!.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal)
                                ? BackendProtocol.OpenAiResponses
                                : request.RequestUri.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal)
                                    ? BackendProtocol.OpenAiChatCompletions : BackendProtocol.OllamaNative
                            : null);
                    return new BackendInvocationResult(response, backend, concurrencySlot);
                }

                var statusCode = (int)response.StatusCode;
                var isImmediateFailoverStatus = statusCode is 401 or 402 or 403 or 429;
                if (statusCode >= 500 || isImmediateFailoverStatus)
                {
                    monitor.Failure(backend);
                    if (isImmediateFailoverStatus)
                    {
                        var retryAfter = await TryExtractRetryAfterAsync(response, statusCode, clientCancellation, cts.Token);
                        modelSelector.ReportImmediateFailure(backend.Id, retryAfter);
                        logger.LogWarning(
                            "Backend {BackendId} ({Provider}/{Model}) attempt {Attempt} returned {StatusCode}; circuit-broken until {BanUntil:O}",
                            backend.Id,
                            backend.Provider.Name,
                            backend.UnderlyingModelName,
                            i + 1,
                            statusCode,
                            modelSelector.GetBanUntil(backend.Id));
                    }
                    else
                    {
                        modelSelector.ReportFailure(backend.Id);
                        logger.LogWarning("Backend request attempt {Attempt} returned {StatusCode}", i + 1, statusCode);
                    }

                    if (i == virtualModel.MaxRetries - 1)
                        return new BackendInvocationResult(response, backend, concurrencySlot);

                    var nextBackend = SelectNextBackend();
                    if (nextBackend?.Provider == null)
                        return new BackendInvocationResult(response, backend, concurrencySlot);

                    logger.LogWarning(
                        "Failing over virtual model {VirtualModel} from backend {FailedBackendId} ({FailedProvider}/{FailedModel}) to backend {NextBackendId} ({NextProvider}/{NextModel})",
                        virtualModel.Name,
                        backend.Id,
                        backend.Provider.Name,
                        backend.UnderlyingModelName,
                        nextBackend.Id,
                        nextBackend.Provider.Name,
                        nextBackend.UnderlyingModelName);

                    requestTracker.AttemptFailed();
                    requestTracker.EndBackendAttempt();
                    await concurrencySlot.DisposeAsync();
                    concurrencySlot = null;
                    response.Dispose();
                    backend = nextBackend;
                    continue;
                }
                if (statusCode == 404 &&
                    await IsTransientNotFoundResponseAsync(response, clientCancellation, cts.Token))
                {
                    if (i < virtualModel.MaxRetries - 1)
                    {
                        var delay = TransientNotFoundRetryDelays[
                            Math.Min(transientNotFoundRetries, TransientNotFoundRetryDelays.Length - 1)];
                        transientNotFoundRetries++;

                        logger.LogWarning(
                            "Backend {BackendId} ({Provider}/{Model}) attempt {Attempt} returned transient 404 (Requested entity was not found); retrying same backend in {DelayMs}ms",
                            backend.Id,
                            backend.Provider.Name,
                            backend.UnderlyingModelName,
                            i + 1,
                            (int)delay.TotalMilliseconds);

                        requestTracker.AttemptFailed();
                        requestTracker.EndBackendAttempt();
                        await concurrencySlot.DisposeAsync();
                        concurrencySlot = null;
                        response.Dispose();

                        await Task.Delay(delay, retryClock, clientCancellation);
                        retrySameBackend = true;
                        continue;
                    }

                    logger.LogWarning(
                        "Backend {BackendId} ({Provider}/{Model}) attempt {Attempt} returned transient 404 (Requested entity was not found); retry budget exhausted",
                        backend.Id,
                        backend.Provider.Name,
                        backend.UnderlyingModelName,
                        i + 1);
                }

                // Client-level 4xx (e.g. 400, 404, 422): treat backend as healthy, don't retry
                modelSelector.ReportSuccess(backend.Id);
                return new BackendInvocationResult(response, backend, concurrencySlot);
            }
            catch (OperationCanceledException) when (clientCancellation.IsCancellationRequested)
            {
                // Client disconnected — release the concurrency slot but do NOT report
                // a failure to the circuit breaker (the backend is not at fault).
                if (concurrencySlot != null)
                {
                    await concurrencySlot.DisposeAsync();
                }
                requestTracker.EndBackendAttempt();
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[Trace] Backend request attempt {Attempt} FAILED after {RetryCount} retries: {ErrorType}",
                    i + 1, i, ex.GetType().Name);
                if (concurrencySlot != null)
                {
                    await concurrencySlot.DisposeAsync();
                    concurrencySlot = null;
                }
                requestTracker.EndBackendAttempt();
                requestTracker.AttemptFailed();
                if (ex is HttpRequestException or IOException or OperationCanceledException)
                    monitor.Failure(backend);
                modelSelector.ReportFailure(backend.Id);
                logger.LogWarning(ex, "Backend request attempt {Attempt} failed", i + 1);

                if (i == virtualModel.MaxRetries - 1)
                    break;

                backend = SelectNextBackend();
                if (backend?.Provider == null)
                    break;
            }
        }

        if (concurrencySlot != null)
            await concurrencySlot.DisposeAsync();

        return null;
    }

    private static async Task<TimeSpan?> TryExtractRetryAfterAsync(
        HttpResponseMessage response,
        int statusCode,
        CancellationToken clientCancellation,
        CancellationToken requestCancellation)
    {
        TimeSpan? retryAfter = null;
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            retryAfter = delta;
        }
        else if (header?.Date is { } date)
        {
            var untilDate = date - DateTimeOffset.UtcNow;
            if (untilDate > TimeSpan.Zero)
                retryAfter = untilDate;
        }

        if (statusCode is not (402 or 429))
            return retryAfter;

        if (response.Content.Headers.ContentLength is > MaxRetryMetadataBodyBytes)
            return retryAfter;

        try
        {
            await response.Content.LoadIntoBufferAsync(MaxRetryMetadataBodyBytes, requestCancellation);
            var body = await response.Content.ReadAsStringAsync(requestCancellation);
            var bodyRetryAfter = TryParseQuotaResetFromJson(body, DateTimeOffset.UtcNow);
            if (bodyRetryAfter.HasValue && (!retryAfter.HasValue || bodyRetryAfter.Value > retryAfter.Value))
                retryAfter = bodyRetryAfter;
        }
        catch (OperationCanceledException) when (clientCancellation.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore malformed, non-JSON, or oversized error payloads.
        }

        return retryAfter;
    }

    private static async Task<bool> IsTransientNotFoundResponseAsync(
        HttpResponseMessage response,
        CancellationToken clientCancellation,
        CancellationToken requestCancellation)
    {
        if (response.Content.Headers.ContentLength is > MaxRetryMetadataBodyBytes)
            return false;

        try
        {
            await response.Content.LoadIntoBufferAsync(MaxRetryMetadataBodyBytes, requestCancellation);
            var body = await response.Content.ReadAsStringAsync(requestCancellation);
            return IsTransientNotFoundBody(body);
        }
        catch (OperationCanceledException) when (clientCancellation.IsCancellationRequested)
        {
            response.Dispose();
            throw;
        }
        catch
        {
            // Ignore malformed, non-JSON, or oversized error payloads.
            return false;
        }
    }

    public static bool IsTransientNotFoundBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            var errorObj = root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;

            if (!errorObj.TryGetProperty("message", out var messageProp) ||
                messageProp.ValueKind != JsonValueKind.String)
                return false;

            var normalizedMessage = messageProp.GetString()?.Trim().TrimEnd('.');
            if (!string.Equals(normalizedMessage, TransientNotFoundMessage, StringComparison.OrdinalIgnoreCase))
                return false;

            if (errorObj.TryGetProperty("status", out var statusProp) &&
                statusProp.ValueKind == JsonValueKind.String &&
                !string.Equals(statusProp.GetString()?.Trim(), "NOT_FOUND", StringComparison.OrdinalIgnoreCase))
                return false;

            if (errorObj.TryGetProperty("code", out var codeProp) &&
                codeProp.ValueKind == JsonValueKind.Number &&
                (!codeProp.TryGetInt32(out var code) || code != 404))
                return false;

            // Structured Google RPC details (e.g. ErrorInfo reason=MODEL_NOT_FOUND) indicate
            // a permanent resource/model error rather than an opaque transient upstream 404.
            if (errorObj.TryGetProperty("details", out var detailsProp) &&
                detailsProp.ValueKind == JsonValueKind.Array &&
                detailsProp.GetArrayLength() > 0)
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static TimeSpan? TryParseQuotaResetFromJson(string? body, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var fromRoot = TryExtractResetDuration(root, nowUtc);
            if (fromRoot.HasValue)
                return fromRoot;

            if (root.TryGetProperty("error", out var errorObj) && errorObj.ValueKind == JsonValueKind.Object)
                return TryExtractResetDuration(errorObj, nowUtc);
        }
        catch
        {
            // Ignore non-JSON bodies.
        }

        return null;
    }

    private static TimeSpan? TryExtractResetDuration(JsonElement obj, DateTimeOffset nowUtc)
    {
        if (obj.TryGetProperty("resets_in_seconds", out var resetsInProp) &&
            resetsInProp.ValueKind == JsonValueKind.Number &&
            resetsInProp.TryGetDouble(out var resetsInSeconds) &&
            resetsInSeconds > 0 &&
            resetsInSeconds <= 86400 * 7)
        {
            return TimeSpan.FromSeconds(resetsInSeconds);
        }

        if (obj.TryGetProperty("resets_at", out var resetsAtProp))
        {
            if (resetsAtProp.ValueKind == JsonValueKind.Number &&
                resetsAtProp.TryGetInt64(out var unixSeconds) &&
                unixSeconds > 0)
            {
                var delta = DateTimeOffset.FromUnixTimeSeconds(unixSeconds) - nowUtc;
                if (delta > TimeSpan.Zero)
                    return delta;
            }
            else if (resetsAtProp.ValueKind == JsonValueKind.String &&
                     DateTimeOffset.TryParse(resetsAtProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDate))
            {
                var delta = parsedDate.ToUniversalTime() - nowUtc;
                if (delta > TimeSpan.Zero)
                    return delta;
            }
        }

        return null;
    }
}
