using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Gateway.Execution;
using Aiursoft.OllamaGateway.Services;
using Aiursoft.OllamaGateway.Services.Monitoring;
using Aiursoft.OllamaGateway.Tests.IntegrationTests;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.OllamaGateway.Tests;

[TestClass]
public sealed class BackendInvokerFailoverTests : TestBase
{
    private static (VirtualModel Model, VirtualModelBackend Primary, VirtualModelBackend Fallback) CreatePriorityFallbackModel()
    {
        var primaryProvider = new OllamaProvider
        {
            Id = 19,
            Name = "codex",
            BaseUrl = "https://codex-primary.test",
            ProviderType = ProviderType.OpenAI,
            SupportsOpenAiResponses = true,
            MaxParallelism = 10
        };
        var fallbackProvider = new OllamaProvider
        {
            Id = 24,
            Name = "dgx-spark",
            BaseUrl = "https://dgx-fallback.test",
            ProviderType = ProviderType.OpenAI,
            SupportsOpenAiResponses = true,
            MaxParallelism = 1
        };

        var vm = new VirtualModel
        {
            Id = 17,
            Name = "aiursoft-codex:latest",
            Type = ModelType.Chat,
            SelectionStrategy = SelectionStrategy.PriorityFallback,
            MaxRetries = 3,
            RequestTimeoutSeconds = 60
        };

        var primary = new VirtualModelBackend
        {
            Id = 106,
            VirtualModelId = vm.Id,
            VirtualModel = vm,
            ProviderId = primaryProvider.Id,
            Provider = primaryProvider,
            UnderlyingModelName = "gpt-6.2-sol",
            Protocol = BackendProtocol.OpenAiResponses,
            Priority = 1,
            Weight = 1,
            Enabled = true,
            IsHealthy = true,
            IsReady = true
        };

        var fallback = new VirtualModelBackend
        {
            Id = 206,
            VirtualModelId = vm.Id,
            VirtualModel = vm,
            ProviderId = fallbackProvider.Id,
            Provider = fallbackProvider,
            UnderlyingModelName = "glm-5.3-flash-local",
            Protocol = BackendProtocol.OpenAiResponses,
            Priority = 2,
            Weight = 1,
            Enabled = true,
            IsHealthy = true,
            IsReady = true
        };

        vm.VirtualModelBackends.Add(primary);
        vm.VirtualModelBackends.Add(fallback);
        return (vm, primary, fallback);
    }

    private static (VirtualModel Model, VirtualModelBackend Tier1, VirtualModelBackend Tier2, VirtualModelBackend Tier3) CreateIfBusyFallbackModel(int maxRetries = 3)
    {
        var tier1Provider = new OllamaProvider
        {
            Id = 101,
            Name = "container-vllm-3090",
            BaseUrl = "https://tier1-3090.test",
            ProviderType = ProviderType.OpenAI,
            SupportsOpenAiChatCompletions = true,
            MaxParallelism = 1
        };
        var tier2Provider = new OllamaProvider
        {
            Id = 102,
            Name = "gx10-local",
            BaseUrl = "https://tier2-gx10.test",
            ProviderType = ProviderType.OpenAI,
            SupportsOpenAiChatCompletions = true,
            MaxParallelism = 1
        };
        var tier3Provider = new OllamaProvider
        {
            Id = 103,
            Name = "cloud-overflow",
            BaseUrl = "https://tier3-cloud.test",
            ProviderType = ProviderType.OpenAI,
            SupportsOpenAiChatCompletions = true,
            MaxParallelism = 10
        };

        var vm = new VirtualModel
        {
            Id = 99,
            Name = "aiursoft-instruct:latest",
            Type = ModelType.Chat,
            SelectionStrategy = SelectionStrategy.IfBusyFallback,
            MaxRetries = maxRetries,
            RequestTimeoutSeconds = 60
        };

        var tier1 = new VirtualModelBackend
        {
            Id = 301,
            VirtualModelId = vm.Id,
            VirtualModel = vm,
            ProviderId = tier1Provider.Id,
            Provider = tier1Provider,
            UnderlyingModelName = "qwen3.5-27b",
            Protocol = BackendProtocol.OpenAiChatCompletions,
            Priority = 1,
            Weight = 1,
            Enabled = true,
            IsHealthy = true,
            IsReady = true
        };

        var tier2 = new VirtualModelBackend
        {
            Id = 302,
            VirtualModelId = vm.Id,
            VirtualModel = vm,
            ProviderId = tier2Provider.Id,
            Provider = tier2Provider,
            UnderlyingModelName = "qwen3.5-35b-a3b",
            Protocol = BackendProtocol.OpenAiChatCompletions,
            Priority = 2,
            Weight = 1,
            Enabled = true,
            IsHealthy = true,
            IsReady = true
        };

        var tier3 = new VirtualModelBackend
        {
            Id = 303,
            VirtualModelId = vm.Id,
            VirtualModel = vm,
            ProviderId = tier3Provider.Id,
            Provider = tier3Provider,
            UnderlyingModelName = "cloud-fast",
            Protocol = BackendProtocol.OpenAiChatCompletions,
            Priority = 3,
            Weight = 1,
            Enabled = true,
            IsHealthy = true,
            IsReady = true
        };

        vm.VirtualModelBackends.Add(tier1);
        vm.VirtualModelBackends.Add(tier2);
        vm.VirtualModelBackends.Add(tier3);
        return (vm, tier1, tier2, tier3);
    }

    [TestMethod]
    [DataRow(429)]
    [DataRow(402)]
    [DataRow(401)]
    [DataRow(403)]
    public async Task QuotaOrAuthRejection_FailsOverToFallbackAndBansPrimaryImmediately(int rejectionStatus)
    {
        var (vm, primary, fallback) = CreatePriorityFallbackModel();
        var selector = new ModelSelector();
        var monitor = new BackendMonitor(TimeProvider.System);
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            new ProviderConcurrencyLimiter(),
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor);

        var hostsHit = new List<string>();
        var resetUnix = DateTimeOffset.UtcNow.AddMinutes(90).ToUnixTimeSeconds();
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            if (request.RequestUri.Host == "codex-primary.test")
            {
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)rejectionStatus)
                {
                    Content = new StringContent(
                        $$$"""{"error":{"type":"usage_limit_reached","message":"The usage limit has been reached","resets_at":{{{resetUnix}}}}}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"resp_ok","status":"completed"}""", Encoding.UTF8, "application/json")
            });
        };

        try
        {
            // First request hits primary, gets rejected, immediately bans primary, and seamlessly fails over to fallback.
            await using (var result1 = await invoker.SendAsync(
                vm,
                primary,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/responses"),
                CancellationToken.None))
            {
                Assert.IsNotNull(result1);
                Assert.AreEqual(HttpStatusCode.OK, result1.Response.StatusCode);
                Assert.AreEqual(fallback.Id, result1.Backend.Id);
                CollectionAssert.AreEqual(new[] { "codex-primary.test", "dgx-fallback.test" }, hostsHit);
            }

            var banUntil = selector.GetBanUntil(primary.Id);
            Assert.IsNotNull(banUntil);
            if (rejectionStatus is 429 or 402)
            {
                // Must honor Codex resets_at (~90 minutes) rather than only 5 minutes.
                var remainingMinutes = (banUntil.Value - DateTime.UtcNow).TotalMinutes;
                Assert.IsTrue(remainingMinutes > 85 && remainingMinutes <= 91, $"Unexpected remaining ban minutes: {remainingMinutes}");
            }

            // Subsequent requests must route directly to fallback without touching primary (preventing alert storms).
            for (var n = 0; n < 10; n++)
            {
                var chosen = selector.SelectBackend(vm);
                Assert.AreEqual(fallback.Id, chosen?.Id);

                await using var nextResult = await invoker.SendAsync(
                    vm,
                    chosen!,
                    GatewayCapability.ChatCompletion,
                    b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/responses"),
                    CancellationToken.None);
                Assert.IsNotNull(nextResult);
                Assert.AreEqual(HttpStatusCode.OK, nextResult.Response.StatusCode);
                Assert.AreEqual(fallback.Id, nextResult.Backend.Id);
            }

            // Primary was only hit once total, keeping BackendMonitor well below alert thresholds (>5 in 10 min).
            Assert.AreEqual(1, hostsHit.Count(h => h == "codex-primary.test"));
            Assert.AreEqual(11, hostsHit.Count(h => h == "dgx-fallback.test"));
            var primaryFailures = monitor.Snapshot([]).Single(s => s.Key.ProviderId == primary.ProviderId).FailuresInTenMinutes;
            Assert.AreEqual(1, primaryFailures);
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task TooManyRequests_WithRetryAfterHeader_HonorsHeaderDuration()
    {
        var (vm, primary, fallback) = CreatePriorityFallbackModel();
        var selector = new ModelSelector();
        var monitor = new BackendMonitor(TimeProvider.System);
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            new ProviderConcurrencyLimiter(),
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor);

        MockUpstreamState.Handler = (request, _) =>
        {
            if (request.RequestUri!.Host == "codex-primary.test")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":"rate_limited"}""", Encoding.UTF8, "application/json")
                };
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(45));
                return Task.FromResult(resp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            });
        };

        try
        {
            await using var result = await invoker.SendAsync(
                vm,
                primary,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/responses"),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.OK, result.Response.StatusCode);
            Assert.AreEqual(fallback.Id, result.Backend.Id);

            var banUntil = selector.GetBanUntil(primary.Id);
            Assert.IsNotNull(banUntil);
            var remainingMinutes = (banUntil.Value - DateTime.UtcNow).TotalMinutes;
            Assert.IsTrue(remainingMinutes > 43 && remainingMinutes <= 46, $"Unexpected remaining ban minutes: {remainingMinutes}");
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task TooManyRequests_WithNoFallbackBackend_ReturnsOriginal429ResponseIntact()
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        vm.VirtualModelBackends.RemoveAll(b => b.Id != primary.Id);

        var selector = new ModelSelector();
        var monitor = new BackendMonitor(TimeProvider.System);
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            new ProviderConcurrencyLimiter(),
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor);

        var attempts = 0;
        const string expectedBody = """{"error":{"type":"usage_limit_reached","resets_in_seconds":3600}}""";
        MockUpstreamState.Handler = (_, _) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(expectedBody, Encoding.UTF8, "application/json")
            });
        };

        try
        {
            await using var result = await invoker.SendAsync(
                vm,
                primary,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/responses"),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.TooManyRequests, result.Response.StatusCode);
            Assert.AreEqual(expectedBody, await result.Response.Content.ReadAsStringAsync());
            Assert.AreEqual(1, attempts);

            var banUntil = selector.GetBanUntil(primary.Id);
            Assert.IsNotNull(banUntil);
            var remainingMinutes = (banUntil.Value - DateTime.UtcNow).TotalMinutes;
            Assert.IsTrue(remainingMinutes > 58 && remainingMinutes <= 61, $"Unexpected remaining ban minutes: {remainingMinutes}");
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task ClientBadRequest400_DoesNotFailOverOrBanPrimary()
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        var selector = new ModelSelector();
        var monitor = new BackendMonitor(TimeProvider.System);
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            new ProviderConcurrencyLimiter(),
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor);

        var hostsHit = new List<string>();
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":"invalid_request"}""", Encoding.UTF8, "application/json")
            });
        };

        try
        {
            await using var result = await invoker.SendAsync(
                vm,
                primary,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/responses"),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.BadRequest, result.Response.StatusCode);
            Assert.AreEqual(primary.Id, result.Backend.Id);
            CollectionAssert.AreEqual(new[] { "codex-primary.test" }, hostsHit);
            Assert.IsNull(selector.GetBanUntil(primary.Id));
            Assert.AreEqual(0, monitor.Snapshot([]).SingleOrDefault()?.FailuresInTenMinutes ?? 0);
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task IfBusyFallback_UsesPrimaryWhenIdle()
    {
        var (vm, tier1, _, _) = CreateIfBusyFallbackModel();
        var selector = new ModelSelector();
        var limiter = new ProviderConcurrencyLimiter();
        var monitor = new BackendMonitor(TimeProvider.System);
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            limiter,
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor);

        var hostsHit = new List<string>();
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            });
        };

        try
        {
            await using var result = await invoker.SendAsync(
                vm,
                tier1,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/chat/completions"),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.OK, result.Response.StatusCode);
            Assert.AreEqual(tier1.Id, result.Backend.Id);
            CollectionAssert.AreEqual(new[] { "tier1-3090.test" }, hostsHit);
            Assert.AreEqual(1, limiter.GetActiveCount(tier1.ProviderId));
        }
        finally
        {
            MockUpstreamState.Reset();
        }

        Assert.AreEqual(0, limiter.GetActiveCount(tier1.ProviderId));
    }

    [TestMethod]
    public async Task IfBusyFallback_SkipsBusyHigherPriorityTiersWithoutFailuresBansOrConsumingRetries()
    {
        // Even with MaxRetries = 1, busy skips must NOT burn retry budget.
        var (vm, tier1, tier2, tier3) = CreateIfBusyFallbackModel(maxRetries: 1);
        var selector = new ModelSelector();
        var limiter = new ProviderConcurrencyLimiter();
        var monitor = new BackendMonitor(TimeProvider.System);
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            limiter,
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor);

        var hostsHit = new List<string>();
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            });
        };

        try
        {
            // Simulate external traffic (e.g. another virtual model like aiursoft-localization) saturating Tier 1 and Tier 2.
            await using var heldTier1 = await limiter.AcquireAsync(tier1.ProviderId, tier1.Provider!.MaxParallelism, CancellationToken.None);
            await using var heldTier2 = await limiter.AcquireAsync(tier2.ProviderId, tier2.Provider!.MaxParallelism, CancellationToken.None);

            await using var result = await invoker.SendAsync(
                vm,
                tier1,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/chat/completions"),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.OK, result.Response.StatusCode);
            Assert.AreEqual(tier3.Id, result.Backend.Id);
            CollectionAssert.AreEqual(new[] { "tier3-cloud.test" }, hostsHit);

            // Busy-skipped backends must NEVER be banned, failed, or have waiting count incremented.
            Assert.IsNull(selector.GetBanUntil(tier1.Id));
            Assert.IsNull(selector.GetBanUntil(tier2.Id));
            Assert.AreEqual(0, limiter.GetWaitingCount(tier1.ProviderId));
            Assert.AreEqual(0, limiter.GetWaitingCount(tier2.ProviderId));
            Assert.IsEmpty(monitor.Snapshot([]));
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task IfBusyFallback_QueuesOnLastEligibleTierWhenAllTiersAreBusy()
    {
        var (vm, tier1, tier2, tier3) = CreateIfBusyFallbackModel(maxRetries: 2);
        // Only 2 tiers configured: 3090 (MaxPar=1) -> GX10 (MaxPar=1)
        vm.VirtualModelBackends.Remove(tier3);

        var selector = new ModelSelector();
        var limiter = new ProviderConcurrencyLimiter();
        var monitor = new BackendMonitor(TimeProvider.System);
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            limiter,
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor);

        var hostsHit = new List<string>();
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            });
        };

        try
        {
            await using var heldTier1 = await limiter.AcquireAsync(tier1.ProviderId, tier1.Provider!.MaxParallelism, CancellationToken.None);
            var heldTier2 = await limiter.AcquireAsync(tier2.ProviderId, tier2.Provider!.MaxParallelism, CancellationToken.None);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var sendTask = invoker.SendAsync(
                vm,
                tier1,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/chat/completions"),
                cts.Token);

            // Must skip Tier 1 (0 waiting on Tier 1) and queue on the last eligible Tier 2 (1 waiting on Tier 2).
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (limiter.GetWaitingCount(tier2.ProviderId) == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10, cts.Token);
            }

            Assert.AreEqual(0, limiter.GetWaitingCount(tier1.ProviderId));
            Assert.AreEqual(1, limiter.GetWaitingCount(tier2.ProviderId));
            Assert.IsFalse(sendTask.IsCompleted);

            // Release Tier 2 slot -> queued request proceeds immediately on Tier 2.
            await heldTier2.DisposeAsync();

            await using var result = await sendTask;
            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.OK, result.Response.StatusCode);
            Assert.AreEqual(tier2.Id, result.Backend.Id);
            CollectionAssert.AreEqual(new[] { "tier2-gx10.test" }, hostsHit);
            Assert.IsNull(selector.GetBanUntil(tier1.Id));
            Assert.IsNull(selector.GetBanUntil(tier2.Id));
            Assert.IsEmpty(monitor.Snapshot([]));
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task IfBusyFallback_LastTierQueue_RespectsClientCancellationWithoutLeakingOrBanning()
    {
        var (vm, tier1, tier2, tier3) = CreateIfBusyFallbackModel();
        vm.VirtualModelBackends.Remove(tier3);

        var selector = new ModelSelector();
        var limiter = new ProviderConcurrencyLimiter();
        var monitor = new BackendMonitor(TimeProvider.System);
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            limiter,
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor);

        await using var heldTier1 = await limiter.AcquireAsync(tier1.ProviderId, tier1.Provider!.MaxParallelism, CancellationToken.None);
        await using var heldTier2 = await limiter.AcquireAsync(tier2.ProviderId, tier2.Provider!.MaxParallelism, CancellationToken.None);

        using var clientCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await invoker.SendAsync(
                vm,
                tier1,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/chat/completions"),
                clientCts.Token);
        });

        Assert.AreEqual(0, limiter.GetWaitingCount(tier1.ProviderId));
        Assert.AreEqual(0, limiter.GetWaitingCount(tier2.ProviderId));
        Assert.AreEqual(1, limiter.GetActiveCount(tier1.ProviderId));
        Assert.AreEqual(1, limiter.GetActiveCount(tier2.ProviderId));
        Assert.IsNull(selector.GetBanUntil(tier1.Id));
        Assert.IsNull(selector.GetBanUntil(tier2.Id));
        Assert.IsEmpty(monitor.Snapshot([]));
    }

    [TestMethod]
    public async Task IfBusyFallback_PrimaryFreeButReturns500_FailsOverToNextTier()
    {
        var (vm, tier1, tier2, _) = CreateIfBusyFallbackModel();
        var selector = new ModelSelector();
        var limiter = new ProviderConcurrencyLimiter();
        var monitor = new BackendMonitor(TimeProvider.System);
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            limiter,
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor);

        var hostsHit = new List<string>();
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            if (request.RequestUri.Host == "tier1-3090.test")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"error":"boom"}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            });
        };

        try
        {
            await using var result = await invoker.SendAsync(
                vm,
                tier1,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/chat/completions"),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.OK, result.Response.StatusCode);
            Assert.AreEqual(tier2.Id, result.Backend.Id);
            CollectionAssert.AreEqual(new[] { "tier1-3090.test", "tier2-gx10.test" }, hostsHit);

            // Tier 1 slot must have been released on failover; Tier 1 failure recorded.
            Assert.AreEqual(0, limiter.GetActiveCount(tier1.ProviderId));
            Assert.AreEqual(1, limiter.GetActiveCount(tier2.ProviderId));
            var tier1Failures = monitor.Snapshot([]).Single(s => s.Key.ProviderId == tier1.ProviderId).FailuresInTenMinutes;
            Assert.AreEqual(1, tier1Failures);
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task IfBusyFallback_LastTierFailsWith500_RetriesPreviouslyBusyPrimary()
    {
        var (vm, tier1, _, tier3) = CreateIfBusyFallbackModel(maxRetries: 2);
        vm.VirtualModelBackends.Remove(tier3);

        var selector = new ModelSelector();
        var limiter = new ProviderConcurrencyLimiter();
        var monitor = new BackendMonitor(TimeProvider.System);
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            limiter,
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor);

        var heldTier1 = await limiter.AcquireAsync(tier1.ProviderId, tier1.Provider!.MaxParallelism, CancellationToken.None);
        var hostsHit = new List<string>();
        MockUpstreamState.Handler = async (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            if (request.RequestUri.Host == "tier2-gx10.test")
            {
                // Tier 1 becomes free just as Tier 2 fails.
                await heldTier1.DisposeAsync();
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"error":"tier2_failed"}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            };
        };

        try
        {
            await using var result = await invoker.SendAsync(
                vm,
                tier1,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/chat/completions"),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.OK, result.Response.StatusCode);
            Assert.AreEqual(tier1.Id, result.Backend.Id);
            CollectionAssert.AreEqual(new[] { "tier2-gx10.test", "tier1-3090.test" }, hostsHit);
        }
        finally
        {
            await heldTier1.DisposeAsync();
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task IfBusyFallback_BackendsSharingSameSaturatedProvider_QueueOnHighestPriorityInsteadOfDowngrading()
    {
        var (vm, tier1, tier2, tier3) = CreateIfBusyFallbackModel(maxRetries: 2);
        vm.VirtualModelBackends.Remove(tier3);
        // Put tier2 on the exact same provider as tier1
        tier2.Provider = tier1.Provider;
        tier2.ProviderId = tier1.ProviderId;

        var selector = new ModelSelector();
        var limiter = new ProviderConcurrencyLimiter();
        var monitor = new BackendMonitor(TimeProvider.System);
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            limiter,
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor);

        MockUpstreamState.Handler = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
        });

        try
        {
            var held = await limiter.AcquireAsync(tier1.ProviderId, tier1.Provider!.MaxParallelism, CancellationToken.None);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var sendTask = invoker.SendAsync(
                vm,
                tier1,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/chat/completions"),
                cts.Token);

            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (limiter.GetWaitingCount(tier1.ProviderId) == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10, cts.Token);
            }

            Assert.AreEqual(1, limiter.GetWaitingCount(tier1.ProviderId));
            await held.DisposeAsync();

            await using var result = await sendTask;
            Assert.IsNotNull(result);
            Assert.AreEqual(tier1.Id, result.Backend.Id, "Should queue on highest-priority backend when all backends share the same saturated provider.");
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    private sealed class ImmediateDelayTimeProvider(
        Action<TimeSpan>? onDelay = null,
        CancellationTokenSource? cancelOnDelay = null) : TimeProvider
    {
        public List<TimeSpan> RecordedDelays { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            RecordedDelays.Add(dueTime);
            onDelay?.Invoke(dueTime);
            cancelOnDelay?.Cancel();
            var timer = new NoOpTimer();
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    if (!timer.IsDisposed)
                    {
                        callback(state);
                    }
                });
            }

            return timer;
        }

        private sealed class NoOpTimer : ITimer
        {
            public bool IsDisposed { get; private set; }
            public bool Change(TimeSpan dueTime, TimeSpan period) => !IsDisposed;
            public void Dispose() => IsDisposed = true;

            public ValueTask DisposeAsync()
            {
                IsDisposed = true;
                return ValueTask.CompletedTask;
            }
        }
    }

    private const string GoogleTransientNotFoundBody =
        """{"error":{"code":404,"message":"Requested entity was not found.","status":"NOT_FOUND"}}""";

    [TestMethod]
    public async Task TransientNotFound404_RetriesSameBackendWithBackoffAndSucceedsWithoutFailoverOrBan()
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        var selector = new ModelSelector();
        var limiter = new ProviderConcurrencyLimiter();
        var monitor = new BackendMonitor(TimeProvider.System);
        var activeSlotsDuringDelay = new List<int>();
        var clock = new ImmediateDelayTimeProvider(_ =>
            activeSlotsDuringDelay.Add(limiter.GetActiveCount(primary.ProviderId)));

        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            limiter,
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor,
            clock);

        var hostsHit = new List<string>();
        var attempt = 0;
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            attempt++;
            if (attempt <= 2)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent(GoogleTransientNotFoundBody, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"resp_recovered","status":"completed"}""", Encoding.UTF8, "application/json")
            });
        };

        try
        {
            await using var result = await invoker.SendAsync(
                vm,
                primary,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/responses"),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.OK, result.Response.StatusCode);
            Assert.AreEqual(primary.Id, result.Backend.Id);
            CollectionAssert.AreEqual(
                new[] { "codex-primary.test", "codex-primary.test", "codex-primary.test" },
                hostsHit);
            CollectionAssert.AreEqual(
                new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) },
                clock.RecordedDelays);
            CollectionAssert.AreEqual(new[] { 0, 0 }, activeSlotsDuringDelay);
            Assert.IsNull(selector.GetBanUntil(primary.Id));
            Assert.AreEqual(0, monitor.Snapshot([]).SingleOrDefault()?.FailuresInTenMinutes ?? 0);
        }
        finally
        {
            MockUpstreamState.Reset();
        }

        Assert.AreEqual(0, limiter.GetActiveCount(primary.ProviderId));
    }

    [TestMethod]
    public async Task TransientNotFound404_WhenRetryBudgetExhausted_ReturnsIntact404WithoutFailoverOrBan()
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        vm.MaxRetries = 4;
        var selector = new ModelSelector();
        var limiter = new ProviderConcurrencyLimiter();
        var monitor = new BackendMonitor(TimeProvider.System);
        var clock = new ImmediateDelayTimeProvider();
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            limiter,
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor,
            clock);

        var hostsHit = new List<string>();
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent(GoogleTransientNotFoundBody, Encoding.UTF8, "application/json")
            });
        };

        try
        {
            await using var result = await invoker.SendAsync(
                vm,
                primary,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/responses"),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.NotFound, result.Response.StatusCode);
            Assert.AreEqual(primary.Id, result.Backend.Id);
            Assert.AreEqual(GoogleTransientNotFoundBody, await result.Response.Content.ReadAsStringAsync());
            CollectionAssert.AreEqual(
                new[] { "codex-primary.test", "codex-primary.test", "codex-primary.test", "codex-primary.test" },
                hostsHit);
            CollectionAssert.AreEqual(
                new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4) },
                clock.RecordedDelays);
            Assert.IsNull(selector.GetBanUntil(primary.Id));
            Assert.AreEqual(0, monitor.Snapshot([]).SingleOrDefault()?.FailuresInTenMinutes ?? 0);
        }
        finally
        {
            MockUpstreamState.Reset();
        }

        Assert.AreEqual(0, limiter.GetActiveCount(primary.ProviderId));
    }

    [TestMethod]
    public async Task TransientNotFound404_RespectsMaxRetriesOne_DoesNotRetry()
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        vm.MaxRetries = 1;
        var selector = new ModelSelector();
        var monitor = new BackendMonitor(TimeProvider.System);
        var clock = new ImmediateDelayTimeProvider();
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            new ProviderConcurrencyLimiter(),
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor,
            clock);

        var attempts = 0;
        MockUpstreamState.Handler = (_, _) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent(GoogleTransientNotFoundBody, Encoding.UTF8, "application/json")
            });
        };

        try
        {
            await using var result = await invoker.SendAsync(
                vm,
                primary,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/responses"),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.NotFound, result.Response.StatusCode);
            Assert.AreEqual(GoogleTransientNotFoundBody, await result.Response.Content.ReadAsStringAsync());
            Assert.AreEqual(1, attempts);
            Assert.IsEmpty(clock.RecordedDelays);
            Assert.IsNull(selector.GetBanUntil(primary.Id));
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task TransientNotFound404_FollowedByRateLimit429_StillFailsOverToFallback()
    {
        var (vm, primary, fallback) = CreatePriorityFallbackModel();
        var selector = new ModelSelector();
        var monitor = new BackendMonitor(TimeProvider.System);
        var clock = new ImmediateDelayTimeProvider();
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            new ProviderConcurrencyLimiter(),
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor,
            clock);

        var hostsHit = new List<string>();
        var primaryCalls = 0;
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            if (request.RequestUri.Host == "codex-primary.test")
            {
                primaryCalls++;
                if (primaryCalls == 1)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent(GoogleTransientNotFoundBody, Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":{"type":"usage_limit_reached","resets_in_seconds":600}}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"resp_fallback","status":"completed"}""", Encoding.UTF8, "application/json")
            });
        };

        try
        {
            await using var result = await invoker.SendAsync(
                vm,
                primary,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/responses"),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.OK, result.Response.StatusCode);
            Assert.AreEqual(fallback.Id, result.Backend.Id);
            CollectionAssert.AreEqual(
                new[] { "codex-primary.test", "codex-primary.test", "dgx-fallback.test" },
                hostsHit);
            CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(1) }, clock.RecordedDelays);
            Assert.IsNotNull(selector.GetBanUntil(primary.Id));
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task TransientNotFound404_IfBusyFallback_StaysOnSameBackendInsteadOfDowngrading()
    {
        var (vm, tier1, _, _) = CreateIfBusyFallbackModel(maxRetries: 3);
        var selector = new ModelSelector();
        var limiter = new ProviderConcurrencyLimiter();
        var monitor = new BackendMonitor(TimeProvider.System);
        var clock = new ImmediateDelayTimeProvider();
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            limiter,
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor,
            clock);

        var hostsHit = new List<string>();
        var calls = 0;
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            calls++;
            if (calls == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent(GoogleTransientNotFoundBody, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
            });
        };

        try
        {
            await using var result = await invoker.SendAsync(
                vm,
                tier1,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/chat/completions"),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.OK, result.Response.StatusCode);
            Assert.AreEqual(tier1.Id, result.Backend.Id);
            CollectionAssert.AreEqual(new[] { "tier1-3090.test", "tier1-3090.test" }, hostsHit);
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task TransientNotFound404_WhenClientCancelsDuringBackoff_StopsImmediatelyWithoutRetrying()
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        var selector = new ModelSelector();
        var limiter = new ProviderConcurrencyLimiter();
        var monitor = new BackendMonitor(TimeProvider.System);
        using var clientCts = new CancellationTokenSource();
        var clock = new ImmediateDelayTimeProvider(cancelOnDelay: clientCts);

        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            limiter,
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor,
            clock);

        var attempts = 0;
        MockUpstreamState.Handler = (_, _) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent(GoogleTransientNotFoundBody, Encoding.UTF8, "application/json")
            });
        };

        try
        {
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => invoker.SendAsync(
                vm,
                primary,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/responses"),
                clientCts.Token));

            Assert.AreEqual(1, attempts);
            Assert.IsNull(selector.GetBanUntil(primary.Id));
            Assert.AreEqual(0, monitor.Snapshot([]).SingleOrDefault()?.FailuresInTenMinutes ?? 0);
            Assert.AreEqual(0, limiter.GetActiveCount(primary.ProviderId));
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    [DataRow("""{"error":"model 'nonexistent' not found"}""")]
    [DataRow("""{"error":{"message":"The model 'foo' does not exist","type":"invalid_request_error","code":"model_not_found"}}""")]
    [DataRow("""{"error":{"code":404,"message":"models/gemini-bad is not found for API version v1beta","status":"NOT_FOUND"}}""")]
    [DataRow("""{"error":{"code":404,"message":"Requested entity was not found.","status":"NOT_FOUND","details":[{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"MODEL_NOT_FOUND"}]}}""")]
    [DataRow("404 page not found")]
    public async Task PermanentNotFound404_DoesNotRetryOrFailOver(string responseBody)
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        var selector = new ModelSelector();
        var monitor = new BackendMonitor(TimeProvider.System);
        var clock = new ImmediateDelayTimeProvider();
        var invoker = new BackendInvoker(
            GetService<IHttpClientFactory>(),
            selector,
            new BackendCapabilityPlanner(),
            new ProviderConcurrencyLimiter(),
            GetService<GatewayRequestTracker>(),
            NullLogger<BackendInvoker>.Instance,
            monitor,
            clock);

        var hostsHit = new List<string>();
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            });
        };

        try
        {
            await using var result = await invoker.SendAsync(
                vm,
                primary,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/responses"),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.NotFound, result.Response.StatusCode);
            Assert.AreEqual(primary.Id, result.Backend.Id);
            Assert.AreEqual(responseBody, await result.Response.Content.ReadAsStringAsync());
            CollectionAssert.AreEqual(new[] { "codex-primary.test" }, hostsHit);
            Assert.IsEmpty(clock.RecordedDelays);
            Assert.IsNull(selector.GetBanUntil(primary.Id));
            Assert.AreEqual(0, monitor.Snapshot([]).SingleOrDefault()?.FailuresInTenMinutes ?? 0);
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    [DataRow("""{"error":{"code":404,"message":"Requested entity was not found.","status":"NOT_FOUND"}}""", true)]
    [DataRow("""{"error":{"code":404,"message":"  requested entity was not found  ","status":"not_found"}}""", true)]
    [DataRow("""{"type":"error","error":{"type":"not_found_error","message":"Requested entity was not found."}}""", true)]
    [DataRow("""{"error":{"code":404,"message":"Requested entity was not found.","status":"NOT_FOUND","details":[]}}""", true)]
    [DataRow("""{"error":{"code":404,"message":"Requested entity was not found.","status":"NOT_FOUND","details":[{"reason":"MODEL_NOT_FOUND"}]}}""", false)]
    [DataRow("""{"error":{"code":400,"message":"Requested entity was not found.","status":"NOT_FOUND"}}""", false)]
    [DataRow("""{"error":{"code":404,"message":"Requested entity was not found.","status":"INVALID_ARGUMENT"}}""", false)]
    [DataRow("""{"error":{"code":404,"message":"Model not found.","status":"NOT_FOUND"}}""", false)]
    [DataRow("", false)]
    [DataRow(null, false)]
    public void IsTransientNotFoundBody_MatchesOnlyOpaqueEntityNotFoundPayloads(string? body, bool expected)
    {
        Assert.AreEqual(expected, BackendInvoker.IsTransientNotFoundBody(body));
    }

    [TestMethod]
    public void BackendInvoker_ResolvesFromDependencyInjectionWithTimeProvider()
    {
        var invoker = GetService<IBackendInvoker>();
        Assert.IsInstanceOfType<BackendInvoker>(invoker);
    }
}
