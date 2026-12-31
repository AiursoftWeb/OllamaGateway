using System.Net.WebSockets;
using System.Text.RegularExpressions;
using System.Text.Json;
using Aiursoft.OllamaGateway.Controllers;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Services;

namespace Aiursoft.OllamaGateway.Tests.IntegrationTests;

[TestClass]
public class DashboardControllerTests : TestBase
{
    private async Task<ClientWebSocket> ConnectLiveAsync(string? origin = null, string? forwardedProto = null)
    {
        var response = await PostForm("/Account/Login", new Dictionary<string, string>
        {
            ["EmailOrUserName"] = "admin@default.com",
            ["Password"] = "Admin@123456!"
        });
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Cookie", string.Join("; ",
            response.Headers.GetValues("Set-Cookie").Select(value => value.Split(';')[0])));
        socket.Options.SetRequestHeader("Origin", origin ?? Http.BaseAddress!.GetLeftPart(UriPartial.Authority));
        if (!string.IsNullOrWhiteSpace(forwardedProto))
        {
            socket.Options.SetRequestHeader("X-Forwarded-Proto", forwardedProto);
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await socket.ConnectAsync(new UriBuilder(Http.BaseAddress!)
            {
                Scheme = "ws", Path = "/Dashboard/live-inference.ws"
            }.Uri, timeout.Token);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<JsonElement> ReadLiveAsync(ClientWebSocket socket, Func<JsonElement, bool> matches)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            using var body = new MemoryStream();
            var buffer = new byte[4096];
            WebSocketReceiveResult frame;
            do
            {
                frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
                Assert.AreEqual(WebSocketMessageType.Text, frame.MessageType);
                body.Write(buffer, 0, frame.Count);
            } while (!frame.EndOfMessage);
            using var document = JsonDocument.Parse(body.ToArray());
            if (matches(document.RootElement))
                return document.RootElement.Clone();
        }
    }

    [TestMethod]
    public async Task LiveInferenceSocket_StreamsArrivalCompletionAndReconnectSnapshot()
    {
        using var socket = await ConnectLiveAsync();
        await ReadLiveAsync(socket, state => state.GetProperty("items").GetArrayLength() == 0);
        var tracker = GetService<ActiveRequestTracker>();
        var request = tracker.BeginRequest("live-model", "first question", "display name");
        request.SetBackend(1, "physical-model");
        var busy = await ReadLiveAsync(socket, state => state.GetProperty("items").GetArrayLength() == 1 &&
            state.GetProperty("items")[0].GetProperty("backendModelName").GetString() == "physical-model");
        Assert.IsTrue(busy.GetProperty("items")[0].GetProperty("isActive").GetBoolean());
        Assert.AreEqual(string.Empty, busy.GetProperty("items")[0].GetProperty("answer").GetString());
        request.Complete(true, answer: "completed answer");
        await ReadLiveAsync(socket, state => state.GetProperty("items")[0].GetProperty("answer").GetString() == "completed answer");

        var next = tracker.BeginRequest("live-model", "next question");
        var nextBusy = await ReadLiveAsync(socket, state => state.GetProperty("items")[0].GetProperty("isActive").GetBoolean());
        Assert.AreEqual(string.Empty, nextBusy.GetProperty("items")[0].GetProperty("answer").GetString());
        using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "disconnect", closeTimeout.Token);
        next.Complete(true, answer: "answer while offline");
        using var reconnected = await ConnectLiveAsync();
        var restored = await ReadLiveAsync(reconnected, state => state.GetProperty("items").GetArrayLength() == 1);
        Assert.AreEqual("answer while offline", restored.GetProperty("items")[0].GetProperty("answer").GetString());
        await reconnected.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeTimeout.Token);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LiveInferenceSocket_RejectsCrossOriginEvenForAdmin(bool sameHostDifferentScheme)
    {
        await Assert.ThrowsExactlyAsync<WebSocketException>(async () =>
        {
            var origin = sameHostDifferentScheme
                ? new UriBuilder(Http.BaseAddress!) { Scheme = "https" }.Uri.GetLeftPart(UriPartial.Authority)
                : "https://other.example";
            using var socket = await ConnectLiveAsync(origin);
        });
    }

    [TestMethod]
    public void LiveInferenceSocket_OriginValidationMatrix_HandlesDefaultPortsReverseProxyAndRejections()
    {
        static HttpRequest BuildRequest(string scheme, string host, string? origin, string? forwardedProto = null)
        {
            var context = new DefaultHttpContext();
            context.Request.Scheme = scheme;
            context.Request.Host = new HostString(host);
            if (origin != null)
            {
                context.Request.Headers.Origin = origin;
            }
            if (forwardedProto != null)
            {
                context.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
            }
            return context.Request;
        }

        // Allowed: direct HTTPS default port & explicit :443 normalization.
        Assert.IsTrue(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("https", "gateway.aiursoft.com", "https://gateway.aiursoft.com")));
        Assert.IsTrue(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("https", "gateway.aiursoft.com", "https://gateway.aiursoft.com:443")));
        Assert.IsTrue(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("https", "gateway.aiursoft.com:443", "https://gateway.aiursoft.com")));
        Assert.IsTrue(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("wss", "gateway.aiursoft.com", "https://gateway.aiursoft.com")));

        // Allowed: single-hop and multi-hop reverse proxy terminating TLS (Cloudflare -> Caddy -> Swarm).
        Assert.IsTrue(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("http", "gateway.aiursoft.com", "https://gateway.aiursoft.com", "https")));
        Assert.IsTrue(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("http", "gateway.aiursoft.com:443", "https://gateway.aiursoft.com", "https")));
        Assert.IsTrue(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("http", "gateway.aiursoft.com", "https://gateway.aiursoft.com", "https, http")));
        Assert.IsTrue(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("http", "gateway.aiursoft.com", "https://gateway.aiursoft.com:443", "https, http")));

        // Allowed: direct HTTP default port :80, custom port, local dev, and non-browser clients omitting Origin.
        Assert.IsTrue(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("http", "gateway.local", "http://gateway.local")));
        Assert.IsTrue(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("http", "gateway.local:80", "http://gateway.local")));
        Assert.IsTrue(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("http", "gateway.local", "http://gateway.local:80")));
        Assert.IsTrue(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("http", "localhost:5000", "http://localhost:5000")));
        Assert.IsTrue(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("https", "gateway.aiursoft.com:8443", "https://gateway.aiursoft.com:8443")));
        Assert.IsTrue(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("https", "gateway.aiursoft.com", null)));

        // Rejected: HTTP downgrade on HTTPS or reverse-proxied HTTPS.
        Assert.IsFalse(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("https", "gateway.aiursoft.com", "http://gateway.aiursoft.com")));
        Assert.IsFalse(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("https", "gateway.aiursoft.com", "http://gateway.aiursoft.com", "http")));
        Assert.IsFalse(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("http", "gateway.aiursoft.com", "http://gateway.aiursoft.com", "https")));
        Assert.IsFalse(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("http", "gateway.aiursoft.com", "http://gateway.aiursoft.com", "https, http")));

        // Rejected: cross-origin, cross-subdomain, cross-port, unproxied scheme mismatch, and invalid schemes.
        Assert.IsFalse(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("https", "gateway.aiursoft.com", "https://evil.example")));
        Assert.IsFalse(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("https", "gateway.aiursoft.com", "https://sub.gateway.aiursoft.com")));
        Assert.IsFalse(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("https", "gateway.aiursoft.com", "https://other.aiursoft.com")));
        Assert.IsFalse(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("https", "gateway.aiursoft.com", "https://gateway.aiursoft.com:8443")));
        Assert.IsFalse(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("http", "localhost:5000", "https://localhost:5000")));
        Assert.IsFalse(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("https", "gateway.aiursoft.com", "null")));
        Assert.IsFalse(DashboardController.IsAllowedWebSocketOrigin(BuildRequest("https", "gateway.aiursoft.com", "javascript:alert(1)")));
    }

    [TestMethod]
    public async Task LiveInferenceSocket_AllowsReverseProxiedHttpsOriginAndRejectsHttpDowngradeEndToEnd()
    {
        var httpsOrigin = new UriBuilder(Http.BaseAddress!) { Scheme = "https" }.Uri.GetLeftPart(UriPartial.Authority);
        var httpOrigin = Http.BaseAddress!.GetLeftPart(UriPartial.Authority);
        using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using (var singleHop = await ConnectLiveAsync(httpsOrigin, forwardedProto: "https"))
        {
            Assert.AreEqual(WebSocketState.Open, singleHop.State);
            await singleHop.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeTimeout.Token);
        }

        using (var multiHop = await ConnectLiveAsync(httpsOrigin, forwardedProto: "https, http"))
        {
            Assert.AreEqual(WebSocketState.Open, multiHop.State);
            await multiHop.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeTimeout.Token);
        }

        await Assert.ThrowsExactlyAsync<WebSocketException>(async () =>
        {
            using var downgrade = await ConnectLiveAsync(httpOrigin, forwardedProto: "https");
        });

        await Assert.ThrowsExactlyAsync<WebSocketException>(async () =>
        {
            using var crossSubdomain = await ConnectLiveAsync($"https://evil.{Http.BaseAddress!.Host}:{Http.BaseAddress.Port}", forwardedProto: "https");
        });
    }

    [TestMethod]
    public async Task LiveInferenceSocket_RequiresDashboardPermission()
    {
        var anonymous = await Http.GetAsync("/Dashboard/live-inference.ws");
        Assert.AreEqual(System.Net.HttpStatusCode.Redirect, anonymous.StatusCode);
        await RegisterAndLoginAsync();
        var denied = await Http.GetAsync("/Dashboard/live-inference.ws");
        Assert.AreEqual(System.Net.HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Contains("Code403", denied.Headers.Location!.OriginalString);
    }

    [TestMethod]
    public async Task GetIndex_NotAuthenticated_RedirectsToLogin()
    {
        var url = "/Dashboard/Index";

        var response = await Http.GetAsync(url);

        // Assert
        Assert.AreEqual(System.Net.HttpStatusCode.Redirect, response.StatusCode);
    }

    [TestMethod]
    public async Task GetIndex_AuthenticatedWithoutPermission_RedirectsToAccessDenied()
    {
        await RegisterAndLoginAsync();
        var url = "/Dashboard/Index";

        var response = await Http.GetAsync(url);

        // Assert — a regular user without CanViewSystemContext should be denied.
        Assert.AreEqual(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location?.OriginalString ?? string.Empty;
        Assert.IsTrue(location.Contains("Code403"), $"Expected redirect to access denied, got: {location}");
    }

    [TestMethod]
    public async Task GetIndex_Authenticated_ReturnsSuccess()
    {
        await LoginAsAdmin();
        var url = "/Dashboard/Index";

        var response = await Http.GetAsync(url);

        // Assert
        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(content.Contains("Admin Center"));
    }

    [TestMethod]
    public async Task GetMonitor_Authenticated_ReturnsSuccess()
    {
        await LoginAsAdmin();
        var url = "/Dashboard/Monitor";

        var response = await Http.GetAsync(url);

        // Assert
        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(content.Contains("Traffic Visualization"));
        Assert.IsTrue(content.Contains("mermaid"));
    }

    [TestMethod]
    public async Task GetMonitor_SharedPhysicalModel_KeepsEachRoutesThinkingPolicy()
    {
        await LoginAsAdmin();
        var db = GetService<TemplateDbContext>();
        var provider = new OllamaProvider
        {
            Name = "topology-" + Guid.NewGuid(),
            BaseUrl = "http://localhost:1",
            ProviderType = ProviderType.OpenAI,
            SupportsOpenAiChatCompletions = true,
            SupportsOpenAiResponses = true
        };
        var models = new[] { "high", "medium", "follow" }.Select(policy => new VirtualModel
        {
            Name = $"topology-{policy}-{Guid.NewGuid()}",
            Type = ModelType.Chat,
            VirtualModelBackends = [new VirtualModelBackend
            {
                Provider = provider,
                UnderlyingModelName = "shared-physical",
                Protocol = BackendProtocol.OpenAiChatCompletions,
                ReasoningEffortOverride = policy == "follow" ? null : policy,
                Enabled = true,
                IsHealthy = true
            }]
        }).ToArray();
        db.VirtualModels.AddRange(models);
        await db.SaveChangesAsync();

        var response = await Http.GetAsync("/Dashboard/Monitor");
        response.EnsureSuccessStatusCode();
        var html = System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        var policies = new[] { "Depth: force high", "Depth: force medium", "Depth: follow request" };
        for (var i = 0; i < models.Length; i++)
        {
            var backendId = models[i].VirtualModelBackends.Single().Id;
            var label = Regex.Match(html, $"backend-route-{backendId}'>(.*?)</span></span>", RegexOptions.Singleline).Value;
            Assert.Contains("Thinking: follow request</span><br/><span class='backend-route-thinking'>", label);
            Assert.Contains(policies[i], label);
            var detail = Regex.Match(html, $"data-backend-id=\"{backendId}\">(.*?)</span>", RegexOptions.Singleline).Value;
            Assert.Contains("OpenAiChatCompletions / OpenAiResponses", detail);
            Assert.Contains("reasoning_effort / reasoning.effort", detail);
            Assert.Contains(i == 2 ? "upstream default" : "same-dialect direct forwarding", detail);
        }
        Assert.AreEqual(1, Regex.Matches(html, $"Phys_P{provider.Id}_B{models.Min(m => m.VirtualModelBackends.Single().Id)}\\[\\(").Count,
            "A shared physical model must remain a single node while route policies stay distinct.");
    }

    [TestMethod]
    public async Task GetMonitor_RendersDefaultWhenUnsetDepthLabel()
    {
        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var provider = new OllamaProvider
        {
            Name = "default-effort-" + Guid.NewGuid(),
            BaseUrl = "http://localhost:1",
            ProviderType = ProviderType.OpenAI,
            SupportsOpenAiResponses = true
        };
        var model = new VirtualModel
        {
            Name = $"default-effort-{Guid.NewGuid()}",
            Type = ModelType.Chat,
            VirtualModelBackends =
            [
                new VirtualModelBackend
                {
                    Provider = provider,
                    UnderlyingModelName = "model-a",
                    Protocol = BackendProtocol.OpenAiResponses,
                    ReasoningEffortOverride = "high",
                    ReasoningEffortMode = ReasoningEffortOverrideMode.DefaultWhenUnset,
                    Enabled = true,
                    IsHealthy = true
                }
            ]
        };
        db.VirtualModels.Add(model);
        await db.SaveChangesAsync();

        var response = await Http.GetAsync("/Dashboard/Monitor");
        response.EnsureSuccessStatusCode();
        var html = System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        var backendId = model.VirtualModelBackends.Single().Id;
        var label = Regex.Match(html, $"backend-route-{backendId}'>(.*?)</span></span>", RegexOptions.Singleline).Value;
        Assert.Contains("Depth: default high", label);
        var detail = Regex.Match(html, $"data-backend-id=\"{backendId}\">(.*?)</span>", RegexOptions.Singleline).Value;
        Assert.Contains("explicit client reasoning effort is preserved", detail);
    }

    [TestMethod]
    public async Task GetGuide_DescribesCurrentSemanticIrArchitecture()
    {
        await LoginAsAdmin();

        var response = await Http.GetAsync("/Dashboard/Guide");

        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("POST /v1/messages", html);
        Assert.Contains("POST /v1/responses", html);
        Assert.Contains("data-guide-architecture=\"semantic-ir-v2\"", html);
        Assert.Contains("data-stage=\"request-ir\"", html);
        Assert.Contains("data-stage=\"per-attempt-adapter\"", html);
        Assert.Contains("data-stage=\"event-ir\"", html);
        Assert.Contains("data-route-mode=\"same-dialect\"", html);
        Assert.Contains("data-route-mode=\"cross-dialect\"", html);
        Assert.Contains("data-responses-contract=\"native-state\"", html);
        Assert.Contains("data-guide-status=\"default-model-missing\"", html);
        Assert.Contains("data-retry-semantics=\"attempt-budget\"", html);
        Assert.Contains("data-timeout-scope=\"headers-only\"", html);
        Assert.Contains("data-dashboard-timeouts=\"ollama-ps-3-version-5-openai-models-10\"", html);
        Assert.DoesNotContain("Any OpenAI-compatible or Ollama-native client sends a request.", html);
        Assert.DoesNotContain("feeds the Dashboard charts in real-time", html);
        Assert.DoesNotContain("Every request is logged asynchronously", html);
    }

    [TestMethod]
    public async Task GetIndex_WithProviderAndModels_ShowsCorrectModelCount()
    {
        await LoginAsAdmin();

        var db = GetService<TemplateDbContext>();
        var provider = new OllamaProvider
        {
            Name = "Stats Provider",
            BaseUrl = "http://localhost:11434",
            ProviderType = ProviderType.Ollama
        };
        db.OllamaProviders.Add(provider);
        await db.SaveChangesAsync();

        var vm1 = new VirtualModel { Name = "vm1:latest", Type = ModelType.Chat };
        var vm2 = new VirtualModel { Name = "vm2:latest", Type = ModelType.Chat };
        db.VirtualModels.AddRange(vm1, vm2);
        await db.SaveChangesAsync();

        db.VirtualModelBackends.Add(new VirtualModelBackend
        {
            VirtualModelId = vm1.Id,
            ProviderId = provider.Id,
            UnderlyingModelName = "p1",
            Enabled = true
        });
        db.VirtualModelBackends.Add(new VirtualModelBackend
        {
            VirtualModelId = vm2.Id,
            ProviderId = provider.Id,
            UnderlyingModelName = "p2",
            Enabled = true
        });
        await db.SaveChangesAsync();

        var url = "/Dashboard/Index";
        var response = await Http.GetAsync(url);

        // Assert
        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(content.Contains("Stats Provider"));
        Assert.IsTrue(content.Contains("2</td>"), "Should show model count of 2 for Stats Provider");
    }

    [TestMethod]
    public async Task GetMonitor_WithBusyModel_HighlightsModel()
    {
        await LoginAsAdmin();

        // Add a virtual model and backend to the DB
        var db = GetService<TemplateDbContext>();
        var provider = new OllamaProvider
        {
            Name = "Test Provider",
            BaseUrl = "http://localhost:11434",
            ProviderType = ProviderType.Ollama
        };
        db.OllamaProviders.Add(provider);
        await db.SaveChangesAsync();

        var vm = new VirtualModel
        {
            Name = "test-virtual-model",
            Type = ModelType.Chat
        };
        db.VirtualModels.Add(vm);
        await db.SaveChangesAsync();

        var backend = new VirtualModelBackend
        {
            VirtualModelId = vm.Id,
            ProviderId = provider.Id,
            UnderlyingModelName = "test-physical-model",
            Enabled = true
        };
        db.VirtualModelBackends.Add(backend);
        await db.SaveChangesAsync();

        // Mark a model as busy
        var tracker = GetService<ActiveRequestTracker>();
        tracker.StartRequest(vm.Name, "test question", provider.Id, "test-physical-model");

        var url = "/Dashboard/Monitor";
        var response = await Http.GetAsync(url);

        // Assert
        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(content.Contains("virtualSvcBusy"), "Mermaid code should contain virtualSvcBusy class when a model is busy.");
        Assert.IsTrue(content.Contains("physicalBusy"), "Mermaid code should contain physicalBusy class when a physical model is busy.");
    }

    [TestMethod]
    public async Task GetMonitor_RendersSystemPromptPolicyLabel()
    {
        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var provider = new OllamaProvider
        {
            Name = "sysprompt-monitor-" + Guid.NewGuid(),
            BaseUrl = "http://localhost:1",
            ProviderType = ProviderType.OpenAI,
            SupportsOpenAiChatCompletions = true,
            SupportsOpenAiResponses = true
        };
        var passthroughBackend = new VirtualModelBackend
        {
            Provider = provider,
            UnderlyingModelName = "model-passthrough",
            Protocol = BackendProtocol.OpenAiChatCompletions,
            SystemPromptPolicy = SystemPromptPolicy.Passthrough,
            Enabled = true,
            IsHealthy = true
        };
        var stripBackend = new VirtualModelBackend
        {
            Provider = provider,
            UnderlyingModelName = "model-strip",
            Protocol = BackendProtocol.OpenAiResponses,
            SystemPromptPolicy = SystemPromptPolicy.Strip,
            Enabled = true,
            IsHealthy = true
        };
        var convertBackend = new VirtualModelBackend
        {
            Provider = provider,
            UnderlyingModelName = "model-convert",
            Protocol = BackendProtocol.OpenAiChatCompletions,
            SystemPromptPolicy = SystemPromptPolicy.ConvertToUser,
            Enabled = true,
            IsHealthy = true
        };
        var model = new VirtualModel
        {
            Name = $"sysprompt-monitor-{Guid.NewGuid()}",
            Type = ModelType.Chat,
            SelectionStrategy = SelectionStrategy.RoundRobin,
            VirtualModelBackends = [passthroughBackend, stripBackend, convertBackend]
        };
        db.VirtualModels.Add(model);
        await db.SaveChangesAsync();

        var response = await Http.GetAsync("/Dashboard/Monitor");
        response.EnsureSuccessStatusCode();
        var html = System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        var passthroughLabel = Regex.Match(html, $"backend-route-{passthroughBackend.Id}'>(.*?)</span></span>", RegexOptions.Singleline).Value;
        Assert.DoesNotContain("System prompt:", passthroughLabel);
        var passthroughDetail = Regex.Match(html, $"data-backend-id=\"{passthroughBackend.Id}\">(.*?)</span>", RegexOptions.Singleline).Value;
        Assert.Contains("System prompt: passthrough", passthroughDetail);

        var stripLabel = Regex.Match(html, $"backend-route-{stripBackend.Id}'>(.*?)</span></span>", RegexOptions.Singleline).Value;
        Assert.Contains("System prompt: strip", stripLabel);
        var stripDetail = Regex.Match(html, $"data-backend-id=\"{stripBackend.Id}\">(.*?)</span>", RegexOptions.Singleline).Value;
        Assert.Contains("System prompt: strip", stripDetail);

        var convertLabel = Regex.Match(html, $"backend-route-{convertBackend.Id}'>(.*?)</span></span>", RegexOptions.Singleline).Value;
        Assert.Contains("System prompt: convert to user", convertLabel);
        var convertDetail = Regex.Match(html, $"data-backend-id=\"{convertBackend.Id}\">(.*?)</span>", RegexOptions.Singleline).Value;
        Assert.Contains("System prompt: convert to user", convertDetail);
    }

    [TestMethod]
    public async Task GetMonitor_HidesPriorityFallbackPathsByDefaultAndShowsWhenIncluded()
    {
        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var primaryProvider = new OllamaProvider
        {
            Name = "primary-pool-" + Guid.NewGuid(),
            BaseUrl = "http://localhost:11434",
            ProviderType = ProviderType.Ollama
        };
        var fallbackOnlyProvider = new OllamaProvider
        {
            Name = "fallback-pool-" + Guid.NewGuid(),
            BaseUrl = "http://localhost:11435",
            ProviderType = ProviderType.Ollama
        };
        var roundRobinProvider = new OllamaProvider
        {
            Name = "rr-pool-" + Guid.NewGuid(),
            BaseUrl = "http://localhost:11436",
            ProviderType = ProviderType.Ollama
        };

        var primaryBackend = new VirtualModelBackend
        {
            Provider = primaryProvider,
            UnderlyingModelName = "primary-model",
            Priority = 1,
            Enabled = true,
            IsReady = true,
            IsHealthy = true
        };
        var fallbackBackend = new VirtualModelBackend
        {
            Provider = fallbackOnlyProvider,
            UnderlyingModelName = "fallback-model",
            Priority = 2,
            Enabled = true,
            IsReady = true,
            IsHealthy = true
        };
        var priorityModel = new VirtualModel
        {
            Name = $"pf-model-{Guid.NewGuid()}",
            Type = ModelType.Chat,
            SelectionStrategy = SelectionStrategy.PriorityFallback,
            VirtualModelBackends = [fallbackBackend, primaryBackend]
        };

        var disabledLowestPriority = new VirtualModelBackend
        {
            Provider = fallbackOnlyProvider,
            UnderlyingModelName = "disabled-primary-model",
            Priority = 1,
            Enabled = false,
            IsHealthy = true
        };
        var enabledPrimary = new VirtualModelBackend
        {
            Provider = primaryProvider,
            UnderlyingModelName = "enabled-primary-model",
            Priority = 2,
            Enabled = true,
            IsHealthy = true
        };
        var lowerFallback = new VirtualModelBackend
        {
            Provider = fallbackOnlyProvider,
            UnderlyingModelName = "lower-fallback-model",
            Priority = 3,
            Enabled = true,
            IsHealthy = true
        };
        var disabledPrimaryModel = new VirtualModel
        {
            Name = $"pf-disabled-primary-{Guid.NewGuid()}",
            Type = ModelType.Chat,
            SelectionStrategy = SelectionStrategy.PriorityFallback,
            VirtualModelBackends = [disabledLowestPriority, enabledPrimary, lowerFallback]
        };

        var rrFirst = new VirtualModelBackend
        {
            Provider = roundRobinProvider,
            UnderlyingModelName = "rr-model-1",
            Priority = 1,
            Enabled = true,
            IsHealthy = true
        };
        var rrSecond = new VirtualModelBackend
        {
            Provider = roundRobinProvider,
            UnderlyingModelName = "rr-model-2",
            Priority = 2,
            Enabled = true,
            IsHealthy = true
        };
        var roundRobinModel = new VirtualModel
        {
            Name = $"rr-model-{Guid.NewGuid()}",
            Type = ModelType.Chat,
            SelectionStrategy = SelectionStrategy.RoundRobin,
            VirtualModelBackends = [rrFirst, rrSecond]
        };

        db.VirtualModels.AddRange(priorityModel, disabledPrimaryModel, roundRobinModel);
        await db.SaveChangesAsync();

        // Default view: includeFallback = false
        var defaultResponse = await Http.GetAsync("/Dashboard/Monitor");
        defaultResponse.EnsureSuccessStatusCode();
        var defaultHtml = await defaultResponse.Content.ReadAsStringAsync();

        var defaultCheckbox = Regex.Match(defaultHtml, "<input[^>]*id=\"traffic-include-fallback\"[^>]*>").Value;
        Assert.IsFalse(string.IsNullOrEmpty(defaultCheckbox), "Monitor page should render the fallback checkbox.");
        Assert.DoesNotContain("checked", defaultCheckbox, "Fallback checkbox must default to unchecked.");
        Assert.Contains("Include fallback paths", defaultHtml);

        var defaultTopology = System.Net.WebUtility.HtmlDecode(
            Regex.Match(defaultHtml, "<pre id=\"traffic-topology\"[^>]*>(.*?)</pre>", RegexOptions.Singleline).Groups[1].Value);
        Assert.Contains($"dispatch_{primaryBackend.Id}@-.->", defaultTopology);
        Assert.DoesNotContain($"dispatch_{fallbackBackend.Id}@-.->", defaultTopology);
        Assert.Contains($"dispatch_{enabledPrimary.Id}@-.->", defaultTopology);
        Assert.DoesNotContain($"dispatch_{disabledLowestPriority.Id}@-.->", defaultTopology);
        Assert.DoesNotContain($"dispatch_{lowerFallback.Id}@-.->", defaultTopology);
        Assert.Contains($"dispatch_{rrFirst.Id}@-.->", defaultTopology);
        Assert.Contains($"dispatch_{rrSecond.Id}@-.->", defaultTopology);
        Assert.Contains($"PhysPool_P{primaryProvider.Id}", defaultTopology);
        Assert.Contains($"PhysPool_P{roundRobinProvider.Id}", defaultTopology);
        Assert.DoesNotContain($"PhysPool_P{fallbackOnlyProvider.Id}", defaultTopology);
        Assert.Contains($"data-route=\"{fallbackBackend.Id}\"", defaultHtml,
            "Hidden route metadata must retain fallback routes for live traffic trace display.");

        // Expanded view: includeFallback = true
        var fullResponse = await Http.GetAsync("/Dashboard/Monitor?includeFallback=true");
        fullResponse.EnsureSuccessStatusCode();
        var fullHtml = await fullResponse.Content.ReadAsStringAsync();

        var fullCheckbox = Regex.Match(fullHtml, "<input[^>]*id=\"traffic-include-fallback\"[^>]*>").Value;
        Assert.Contains("checked", fullCheckbox, "Fallback checkbox must be checked when includeFallback=true.");

        var fullTopology = System.Net.WebUtility.HtmlDecode(
            Regex.Match(fullHtml, "<pre id=\"traffic-topology\"[^>]*>(.*?)</pre>", RegexOptions.Singleline).Groups[1].Value);
        Assert.Contains($"dispatch_{primaryBackend.Id}@-.->", fullTopology);
        Assert.Contains($"dispatch_{fallbackBackend.Id}@-.->", fullTopology);
        Assert.Contains($"dispatch_{disabledLowestPriority.Id}@-.->", fullTopology);
        Assert.Contains($"dispatch_{enabledPrimary.Id}@-.->", fullTopology);
        Assert.Contains($"dispatch_{lowerFallback.Id}@-.->", fullTopology);
        Assert.Contains($"dispatch_{rrFirst.Id}@-.->", fullTopology);
        Assert.Contains($"dispatch_{rrSecond.Id}@-.->", fullTopology);
        Assert.Contains($"PhysPool_P{fallbackOnlyProvider.Id}", fullTopology);
    }

    [TestMethod]
    public async Task GetMonitor_HidesIfBusyFallbackPathsByDefaultAndShowsWhenIncluded()
    {
        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var primaryProvider = new OllamaProvider
        {
            Name = "ifbusy-primary-" + Guid.NewGuid(),
            BaseUrl = "http://localhost:11434",
            ProviderType = ProviderType.Ollama
        };
        var overflowProvider = new OllamaProvider
        {
            Name = "ifbusy-overflow-" + Guid.NewGuid(),
            BaseUrl = "http://localhost:11435",
            ProviderType = ProviderType.Ollama
        };

        var primaryBackend = new VirtualModelBackend
        {
            Provider = primaryProvider,
            UnderlyingModelName = "instruct-3090",
            Priority = 1,
            Enabled = true,
            IsReady = true,
            IsHealthy = true
        };
        var overflowBackend = new VirtualModelBackend
        {
            Provider = overflowProvider,
            UnderlyingModelName = "instruct-gx10",
            Priority = 2,
            Enabled = true,
            IsReady = true,
            IsHealthy = true
        };
        var ifBusyModel = new VirtualModel
        {
            Name = $"ifbusy-model-{Guid.NewGuid()}",
            Type = ModelType.Chat,
            SelectionStrategy = SelectionStrategy.IfBusyFallback,
            VirtualModelBackends = [overflowBackend, primaryBackend]
        };

        db.VirtualModels.Add(ifBusyModel);
        await db.SaveChangesAsync();

        var defaultResponse = await Http.GetAsync("/Dashboard/Monitor");
        defaultResponse.EnsureSuccessStatusCode();
        var defaultHtml = await defaultResponse.Content.ReadAsStringAsync();
        var defaultTopology = System.Net.WebUtility.HtmlDecode(
            Regex.Match(defaultHtml, "<pre id=\"traffic-topology\"[^>]*>(.*?)</pre>", RegexOptions.Singleline).Groups[1].Value);

        Assert.Contains("If Busy Fallback", defaultTopology);
        Assert.Contains($"dispatch_{primaryBackend.Id}@-.->", defaultTopology);
        Assert.DoesNotContain($"dispatch_{overflowBackend.Id}@-.->", defaultTopology);
        Assert.Contains($"PhysPool_P{primaryProvider.Id}", defaultTopology);
        Assert.DoesNotContain($"PhysPool_P{overflowProvider.Id}", defaultTopology);

        var fullResponse = await Http.GetAsync("/Dashboard/Monitor?includeFallback=true");
        fullResponse.EnsureSuccessStatusCode();
        var fullHtml = await fullResponse.Content.ReadAsStringAsync();
        var fullTopology = System.Net.WebUtility.HtmlDecode(
            Regex.Match(fullHtml, "<pre id=\"traffic-topology\"[^>]*>(.*?)</pre>", RegexOptions.Singleline).Groups[1].Value);

        Assert.Contains("If Busy Fallback", fullTopology);
        Assert.Contains($"dispatch_{primaryBackend.Id}@-.->", fullTopology);
        Assert.Contains($"dispatch_{overflowBackend.Id}@-.->", fullTopology);
        Assert.Contains($"PhysPool_P{overflowProvider.Id}", fullTopology);
    }
}
