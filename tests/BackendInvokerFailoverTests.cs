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

    private const string UpstreamNotFoundBody =
        """{"error":{"code":404,"message":"Requested entity was not found.","status":"NOT_FOUND"}}""";

    [TestMethod]
    [DataRow(404)]
    [DataRow(408)]
    [DataRow(403)]
    public async Task RetryOnOther4xx_RetriesSameBackendWithBackoffAndSucceedsWithoutFailoverOrBan(int statusCode)
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        primary.Provider!.RetryOnOther4xx = true;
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
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)statusCode)
                {
                    Content = new StringContent(UpstreamNotFoundBody, Encoding.UTF8, "application/json")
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
    public async Task RetryOnOther4xx_DisabledByDefault_DoesNotRetry404()
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        Assert.IsFalse(primary.Provider!.RetryOnOther4xx);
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
                Content = new StringContent(UpstreamNotFoundBody, Encoding.UTF8, "application/json")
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
            Assert.AreEqual(UpstreamNotFoundBody, await result.Response.Content.ReadAsStringAsync());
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
    public async Task RetryOnOther4xx_DoesNotRetry400_ReturnsIntact400Immediately()
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        primary.Provider!.RetryOnOther4xx = true;
        primary.Provider.RetryOn400And429 = false;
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
        const string badRequestBody = """{"error":{"code":400,"message":"Invalid argument: unsupported parameter 'foo'.","status":"INVALID_ARGUMENT"}}""";
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(badRequestBody, Encoding.UTF8, "application/json")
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
            Assert.AreEqual(badRequestBody, await result.Response.Content.ReadAsStringAsync());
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
    public async Task RetryOnOther4xx_DoesNotIntercept429_StillFailsOverImmediately()
    {
        var (vm, primary, fallback) = CreatePriorityFallbackModel();
        primary.Provider!.RetryOnOther4xx = true;
        primary.Provider.RetryOn400And429 = false;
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
            if (request.RequestUri.Host == "codex-primary.test")
            {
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
            CollectionAssert.AreEqual(new[] { "codex-primary.test", "dgx-fallback.test" }, hostsHit);
            Assert.IsEmpty(clock.RecordedDelays);
            Assert.IsNotNull(selector.GetBanUntil(primary.Id));
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task RetryOnOther4xx_WhenBudgetExhaustedOn404_ReturnsIntact404WithoutFailoverOrBan()
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        vm.MaxRetries = 4;
        primary.Provider!.RetryOnOther4xx = true;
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
                Content = new StringContent(UpstreamNotFoundBody, Encoding.UTF8, "application/json")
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
            Assert.AreEqual(UpstreamNotFoundBody, await result.Response.Content.ReadAsStringAsync());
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
    public async Task RetryOnOther4xx_WhenBudgetExhaustedOn403_StillCircuitBreaksPrimary()
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        primary.Provider!.RetryOnOther4xx = true;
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
        const string forbiddenBody = """{"error":"forbidden"}""";
        MockUpstreamState.Handler = (_, _) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent(forbiddenBody, Encoding.UTF8, "application/json")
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
            Assert.AreEqual(HttpStatusCode.Forbidden, result.Response.StatusCode);
            Assert.AreEqual(forbiddenBody, await result.Response.Content.ReadAsStringAsync());
            Assert.AreEqual(3, attempts);
            CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) }, clock.RecordedDelays);
            Assert.IsNotNull(selector.GetBanUntil(primary.Id));
            Assert.AreEqual(1, monitor.Snapshot([]).Single(s => s.Key.ProviderId == primary.ProviderId).FailuresInTenMinutes);
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    [DataRow(400)]
    [DataRow(429)]
    public async Task RetryOn400And429_RetriesSameBackendWithBackoffAndSucceedsWithoutBan(int statusCode)
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        primary.Provider!.RetryOn400And429 = true;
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
        var attempts = 0;
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            attempts++;
            if (attempts <= 2)
            {
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)statusCode)
                {
                    Content = new StringContent("""{"error":"transient_client_error"}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"resp_ok"}""", Encoding.UTF8, "application/json")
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
            CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) }, clock.RecordedDelays);
            Assert.IsNull(selector.GetBanUntil(primary.Id));
            Assert.AreEqual(0, monitor.Snapshot([]).SingleOrDefault()?.FailuresInTenMinutes ?? 0);
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task RetryOn400And429_WhenBudgetExhaustedOn429_BansPrimaryWithResetDurationAndReturnsIntact429()
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        primary.Provider!.RetryOn400And429 = true;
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
        const string quotaBody = """{"error":{"type":"usage_limit_reached","resets_in_seconds":3600}}""";
        MockUpstreamState.Handler = (_, _) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(quotaBody, Encoding.UTF8, "application/json")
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
            Assert.AreEqual(quotaBody, await result.Response.Content.ReadAsStringAsync());
            Assert.AreEqual(3, attempts);
            CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) }, clock.RecordedDelays);

            var banUntil = selector.GetBanUntil(primary.Id);
            Assert.IsNotNull(banUntil);
            var remainingMinutes = (banUntil.Value - DateTime.UtcNow).TotalMinutes;
            Assert.IsTrue(remainingMinutes > 58 && remainingMinutes <= 61, $"Unexpected remaining ban minutes: {remainingMinutes}");
            Assert.AreEqual(1, monitor.Snapshot([]).Single(s => s.Key.ProviderId == primary.ProviderId).FailuresInTenMinutes);
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task RetryOn5xx_RetriesSameBackendWithBackoffInsteadOfImmediateFailover()
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        primary.Provider!.RetryOn5xx = true;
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
        var attempts = 0;
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            attempts++;
            if (attempts <= 2)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
                {
                    Content = new StringContent("""{"error":"bad_gateway"}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"resp_ok"}""", Encoding.UTF8, "application/json")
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
            CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) }, clock.RecordedDelays);
            Assert.IsNull(selector.GetBanUntil(primary.Id));
            Assert.AreEqual(0, monitor.Snapshot([]).SingleOrDefault()?.FailuresInTenMinutes ?? 0);
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task RetryOn5xx_DisabledByDefault_FailsOverImmediatelyWithoutDelay()
    {
        var (vm, primary, fallback) = CreatePriorityFallbackModel();
        Assert.IsFalse(primary.Provider!.RetryOn5xx);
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
            if (request.RequestUri.Host == "codex-primary.test")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("""{"error":"unavailable"}""", Encoding.UTF8, "application/json")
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
                primary,
                GatewayCapability.ChatCompletion,
                b => new HttpRequestMessage(HttpMethod.Post, $"{b.Provider!.BaseUrl}/v1/responses"),
                CancellationToken.None);

            Assert.IsNotNull(result);
            Assert.AreEqual(HttpStatusCode.OK, result.Response.StatusCode);
            Assert.AreEqual(fallback.Id, result.Backend.Id);
            CollectionAssert.AreEqual(new[] { "codex-primary.test", "dgx-fallback.test" }, hostsHit);
            Assert.IsEmpty(clock.RecordedDelays);
            Assert.AreEqual(1, monitor.Snapshot([]).Single(s => s.Key.ProviderId == primary.ProviderId).FailuresInTenMinutes);
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task SameBackendRetry_RespectsMaxRetriesOne_DoesNotRetry()
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        vm.MaxRetries = 1;
        primary.Provider!.RetryOn5xx = true;
        primary.Provider.RetryOn400And429 = true;
        primary.Provider.RetryOnOther4xx = true;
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
                Content = new StringContent(UpstreamNotFoundBody, Encoding.UTF8, "application/json")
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
            Assert.AreEqual(UpstreamNotFoundBody, await result.Response.Content.ReadAsStringAsync());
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
    public async Task SameBackendRetry_IfBusyFallback_StaysOnSameBackendInsteadOfDowngrading()
    {
        var (vm, tier1, _, _) = CreateIfBusyFallbackModel(maxRetries: 3);
        tier1.Provider!.RetryOnOther4xx = true;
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
                    Content = new StringContent(UpstreamNotFoundBody, Encoding.UTF8, "application/json")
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
    public async Task SameBackendRetry_WhenClientCancelsDuringBackoff_StopsImmediatelyWithoutRetrying()
    {
        var (vm, primary, _) = CreatePriorityFallbackModel();
        primary.Provider!.RetryOnOther4xx = true;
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
                Content = new StringContent(UpstreamNotFoundBody, Encoding.UTF8, "application/json")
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
    [DataRow(200, true, true, true, false)]
    [DataRow(400, true, false, true, false)]
    [DataRow(400, false, true, false, true)]
    [DataRow(404, false, false, true, true)]
    [DataRow(404, true, true, false, false)]
    [DataRow(429, true, false, true, false)]
    [DataRow(429, false, true, false, true)]
    [DataRow(500, true, false, false, true)]
    [DataRow(503, false, true, true, false)]
    [DataRow(599, true, false, false, true)]
    [DataRow(600, true, true, true, false)]
    public void ShouldRetrySameBackend_EvaluatesAllThreeFlagsAccurately(
        int statusCode,
        bool retry5xx,
        bool retry400And429,
        bool retryOther4xx,
        bool expected)
    {
        var provider = new OllamaProvider
        {
            Name = "test",
            BaseUrl = "https://test.invalid",
            RetryOn5xx = retry5xx,
            RetryOn400And429 = retry400And429,
            RetryOnOther4xx = retryOther4xx
        };

        Assert.AreEqual(expected, BackendInvoker.ShouldRetrySameBackend(provider, statusCode));
    }

    [TestMethod]
    public void BackendInvoker_ResolvesFromDependencyInjectionWithTimeProvider()
    {
        var invoker = GetService<IBackendInvoker>();
        Assert.IsInstanceOfType<BackendInvoker>(invoker);
    }

    [TestMethod]
    public async Task ContextLengthExceeded400_IfBusyFallback_FailsOverToLongerContextTierWithoutBan()
    {
        var (vm, tier1, tier2, _) = CreateIfBusyFallbackModel(maxRetries: 3);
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

        const string vllmTooLongBody = """{"error":{"message":"This model's maximum context length is 16384 tokens. However, your prompt contains at least 16385 input tokens, which exceeds this limit even without any output tokens.","type":"BadRequestError","code":400}}""";
        var hostsHit = new List<string>();
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            if (request.RequestUri.Host == "tier1-3090.test")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(vllmTooLongBody, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"ok"}}]}""", Encoding.UTF8, "application/json")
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
            Assert.IsNull(selector.GetBanUntil(tier1.Id));
            Assert.AreEqual(0, monitor.Snapshot([]).SingleOrDefault()?.FailuresInTenMinutes ?? 0);
            Assert.AreEqual(0, limiter.GetActiveCount(tier1.ProviderId));
            Assert.AreEqual(1, limiter.GetActiveCount(tier2.ProviderId));
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    public async Task ContextLengthExceeded400_WhenAllBackendsExceed_DoesNotWrapAroundAndReturnsIntact400()
    {
        var (vm, tier1, tier2, tier3) = CreateIfBusyFallbackModel(maxRetries: 5);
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

        const string tier3TooLongBody = """{"error":{"code":400,"message":"The input token count exceeds the maximum number of tokens allowed (1048576).","status":"INVALID_ARGUMENT"}}""";
        var hostsHit = new List<string>();
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            var body = request.RequestUri.Host == "tier3-cloud.test"
                ? tier3TooLongBody
                : """{"error":{"message":"This model's maximum context length is 16384 tokens.","code":"context_length_exceeded"}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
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
            Assert.AreEqual(HttpStatusCode.BadRequest, result.Response.StatusCode);
            Assert.AreEqual(tier3.Id, result.Backend.Id);
            Assert.AreEqual(tier3TooLongBody, await result.Response.Content.ReadAsStringAsync());
            CollectionAssert.AreEqual(new[] { "tier1-3090.test", "tier2-gx10.test", "tier3-cloud.test" }, hostsHit);
            Assert.IsNull(selector.GetBanUntil(tier1.Id));
            Assert.IsNull(selector.GetBanUntil(tier2.Id));
            Assert.IsNull(selector.GetBanUntil(tier3.Id));
            Assert.AreEqual(0, monitor.Snapshot([]).SingleOrDefault()?.FailuresInTenMinutes ?? 0);
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    [DataRow(HttpStatusCode.BadRequest)]
    [DataRow(HttpStatusCode.RequestEntityTooLarge)]
    [DataRow(HttpStatusCode.UnprocessableEntity)]
    public async Task ContextLengthExceeded_SkipsSameBackendRetryAndFailsOverImmediately(HttpStatusCode statusCode)
    {
        var (vm, primary, fallback) = CreatePriorityFallbackModel();
        primary.Provider!.RetryOn400And429 = true;
        primary.Provider.RetryOnOther4xx = true;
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
            if (request.RequestUri.Host == "codex-primary.test")
            {
                return Task.FromResult(new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent("""{"error":{"type":"invalid_request_error","message":"prompt is too long: 210000 tokens > 200000 maximum"}}""", Encoding.UTF8, "application/json")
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
            CollectionAssert.AreEqual(new[] { "codex-primary.test", "dgx-fallback.test" }, hostsHit);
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
    public async Task ContextLengthExceeded400_SingleBackendWithRetryOn400_DoesNotRetrySameBackend()
    {
        var (vm, primary, fallback) = CreatePriorityFallbackModel();
        vm.VirtualModelBackends.Remove(fallback);
        primary.Provider!.RetryOn400And429 = true;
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

        const string tooLongBody = """{"error":{"message":"Your input exceeds the context window of this model.","code":"context_length_exceeded"}}""";
        var hostsHit = new List<string>();
        MockUpstreamState.Handler = (request, _) =>
        {
            hostsHit.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(tooLongBody, Encoding.UTF8, "application/json")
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
            Assert.AreEqual(tooLongBody, await result.Response.Content.ReadAsStringAsync());
            CollectionAssert.AreEqual(new[] { "codex-primary.test" }, hostsHit);
            Assert.IsEmpty(clock.RecordedDelays);
            Assert.IsNull(selector.GetBanUntil(primary.Id));
        }
        finally
        {
            MockUpstreamState.Reset();
        }
    }

    [TestMethod]
    [DataRow("""{"error":{"message":"This model's maximum context length is 16384 tokens. However, your prompt contains at least 16385 input tokens."}}""", true)]
    [DataRow("""{"error":{"code":"context_length_exceeded","message":"Your input exceeds the context window of this model."}}""", true)]
    [DataRow("""{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 210000 tokens > 200000 maximum"}}""", true)]
    [DataRow("""{"error":{"code":400,"message":"The input token count exceeds the maximum number of tokens allowed (1048576).","status":"INVALID_ARGUMENT"}}""", true)]
    [DataRow("""{"error":{"type":"exceed_context_size_error","message":"the request exceeds the available context size"}}""", true)]
    [DataRow("""{"error":{"message":"Input length 20000 exceeds max_model_len 16384"}}""", true)]
    [DataRow("""{"error":{"message":"Invalid parameter: max_tokens must be positive."}}""", false)]
    [DataRow("""{"error":{"code":"invalid_request_error","message":"temperature must be between 0 and 2"}}""", false)]
    [DataRow("""{"error":"invalid_request"}""", false)]
    [DataRow("", false)]
    public void IsContextLengthExceededError_ClassifiesErrorBodiesAccurately(string body, bool expected)
    {
        Assert.AreEqual(expected, BackendInvoker.IsContextLengthExceededError(body));
    }
}
