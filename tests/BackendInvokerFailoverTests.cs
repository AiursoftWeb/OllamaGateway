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
}
