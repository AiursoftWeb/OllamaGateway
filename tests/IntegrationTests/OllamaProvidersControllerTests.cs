using Aiursoft.OllamaGateway.Entities;

namespace Aiursoft.OllamaGateway.Tests.IntegrationTests;

[TestClass]
public class OllamaProvidersControllerTests : TestBase
{
    [TestMethod]
    public async Task GetIndex_Authenticated_ReturnsSuccess()
    {
        await LoginAsAdmin();
        var url = "/OllamaProviders/Index";

        var response = await Http.GetAsync(url);

        // Assert
        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(content.Contains("Providers"));
    }

    [TestMethod]
    public async Task GetCreate_Authenticated_ReturnsSuccess()
    {
        await LoginAsAdmin();
        var url = "/OllamaProviders/Create";

        var response = await Http.GetAsync(url);

        // Assert
        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync();
        Assert.Contains("SupportsOpenAiChatCompletions", content);
        Assert.Contains("SupportsOpenAiResponses", content);
        Assert.Contains("StripEncryptedContent", content);
        Assert.Contains("openAiResponsesOptions", content);
        Assert.Contains("RetryOn5xx", content);
        Assert.Contains("RetryOn400And429", content);
        Assert.Contains("RetryOnOther4xx", content);
        Assert.Contains("/v1/chat/completions", content);
        Assert.Contains("/v1/responses", content);
    }

    [TestMethod]
    public async Task Index_ShowsOpenAiProviderProtocolCapabilitiesAtAGlance()
    {
        await LoginAsAdmin();
        TestStartup.OllamaStub.Reset();
        TestStartup.OllamaStub.OpenAIModels = ["gpt-physical"];
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            db.OllamaProviders.Add(new OllamaProvider
            {
                Name = "Visible dual protocol provider",
                BaseUrl = "https://dual-provider.test",
                ProviderType = ProviderType.OpenAI,
                SupportsOpenAiChatCompletions = true,
                SupportsOpenAiResponses = true
            });
            db.OllamaProviders.Add(new OllamaProvider
            {
                Name = "Visible legacy inferred provider",
                BaseUrl = "https://legacy-inferred.test",
                ProviderType = ProviderType.OpenAI
            });
            await db.SaveChangesAsync();
        }

        var response = await Http.GetAsync("/OllamaProviders/Index");
        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync();
        Assert.Contains("Visible dual protocol provider", content);
        Assert.Contains("Protocols", content);
        Assert.Contains("Chat Completions", content);
        Assert.Contains("Responses", content);
        Assert.Contains("Visible legacy inferred provider", content);
        Assert.Contains("Legacy inferred", content);
    }

    [TestMethod]
    public async Task CreateOpenAiProvider_RequiresAtLeastOneGenerationProtocol()
    {
        await LoginAsAdmin();

        var response = await PostForm("/OllamaProviders/Create", new Dictionary<string, string>
        {
            ["Name"] = "Invalid OpenAI provider",
            ["BaseUrl"] = "https://invalid-provider.test",
            ["ProviderType"] = ((int)ProviderType.OpenAI).ToString(),
            ["SupportsOpenAiChatCompletions"] = "false",
            ["SupportsOpenAiResponses"] = "false",
            ["KeepAlive"] = "5m",
            ["HealthCheckTimeoutSeconds"] = "60"
        });

        Assert.AreEqual(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(
            "Select at least one OpenAI generation protocol",
            await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task CreateOpenAiProvider_PersistsBothProtocolCapabilities()
    {
        await LoginAsAdmin();
        TestStartup.OllamaStub.Reset();
        TestStartup.OllamaStub.OpenAIModels = ["gpt-physical"];

        var response = await PostForm("/OllamaProviders/Create", new Dictionary<string, string>
        {
            ["Name"] = "Persisted dual protocol provider",
            ["BaseUrl"] = "https://persisted-dual.test",
            ["ProviderType"] = ((int)ProviderType.OpenAI).ToString(),
            ["SupportsOpenAiChatCompletions"] = "true",
            ["SupportsOpenAiResponses"] = "true",
            ["KeepAlive"] = "5m",
            ["HealthCheckTimeoutSeconds"] = "60"
        });

        AssertRedirect(response, "/OllamaProviders", exact: false);
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var provider = db.OllamaProviders.Single(item => item.Name == "Persisted dual protocol provider");
        Assert.IsTrue(provider.SupportsOpenAiChatCompletions == true);
        Assert.IsTrue(provider.SupportsOpenAiResponses == true);
        Assert.IsFalse(provider.StripEncryptedContent);
        Assert.IsFalse(provider.RetryOn5xx);
        Assert.IsFalse(provider.RetryOn400And429);
        Assert.IsFalse(provider.RetryOnOther4xx);
    }

    [TestMethod]
    public async Task CreateAndEditProvider_PersistsRetryPolicyFlags()
    {
        await LoginAsAdmin();
        TestStartup.OllamaStub.Reset();
        TestStartup.OllamaStub.OpenAIModels = ["gemini-4-neon-high"];

        var createResponse = await PostForm("/OllamaProviders/Create", new Dictionary<string, string>
        {
            ["Name"] = "Retry policy provider",
            ["BaseUrl"] = "https://retry-policy.test",
            ["ProviderType"] = ((int)ProviderType.OpenAI).ToString(),
            ["SupportsOpenAiChatCompletions"] = "true",
            ["SupportsOpenAiResponses"] = "true",
            ["KeepAlive"] = "5m",
            ["HealthCheckTimeoutSeconds"] = "60",
            ["RetryOn5xx"] = "true",
            ["RetryOn400And429"] = "false",
            ["RetryOnOther4xx"] = "true"
        });

        AssertRedirect(createResponse, "/OllamaProviders", exact: false);

        int providerId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var provider = db.OllamaProviders.Single(item => item.Name == "Retry policy provider");
            providerId = provider.Id;
            Assert.IsTrue(provider.RetryOn5xx);
            Assert.IsFalse(provider.RetryOn400And429);
            Assert.IsTrue(provider.RetryOnOther4xx);
        }

        var editPage = await Http.GetAsync($"/OllamaProviders/Edit/{providerId}");
        editPage.EnsureSuccessStatusCode();
        var editHtml = await editPage.Content.ReadAsStringAsync();
        Assert.Contains("RetryOn5xx", editHtml);
        Assert.Contains("RetryOn400And429", editHtml);
        Assert.Contains("RetryOnOther4xx", editHtml);

        var editResponse = await PostForm($"/OllamaProviders/Edit/{providerId}", new Dictionary<string, string>
        {
            ["Name"] = "Retry policy provider",
            ["BaseUrl"] = "https://retry-policy.test",
            ["ProviderType"] = ((int)ProviderType.OpenAI).ToString(),
            ["SupportsOpenAiChatCompletions"] = "true",
            ["SupportsOpenAiResponses"] = "true",
            ["KeepAlive"] = "5m",
            ["HealthCheckTimeoutSeconds"] = "60",
            ["RetryOn5xx"] = "false",
            ["RetryOn400And429"] = "true",
            ["RetryOnOther4xx"] = "false"
        });

        AssertRedirect(editResponse, "/OllamaProviders", exact: false);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var updated = db.OllamaProviders.Single(item => item.Id == providerId);
            Assert.IsFalse(updated.RetryOn5xx);
            Assert.IsTrue(updated.RetryOn400And429);
            Assert.IsFalse(updated.RetryOnOther4xx);
        }
    }

    [TestMethod]
    public async Task CreateAndEditProvider_PersistsStripEncryptedContentAndClearsWhenResponsesDisabled()
    {
        await LoginAsAdmin();
        TestStartup.OllamaStub.Reset();
        TestStartup.OllamaStub.OpenAIModels = ["qwen3-vllm"];

        var createResponse = await PostForm("/OllamaProviders/Create", new Dictionary<string, string>
        {
            ["Name"] = "vLLM Responses provider",
            ["BaseUrl"] = "https://vllm-responses.test",
            ["ProviderType"] = ((int)ProviderType.OpenAI).ToString(),
            ["SupportsOpenAiChatCompletions"] = "true",
            ["SupportsOpenAiResponses"] = "true",
            ["StripEncryptedContent"] = "true",
            ["KeepAlive"] = "5m",
            ["HealthCheckTimeoutSeconds"] = "60"
        });

        AssertRedirect(createResponse, "/OllamaProviders", exact: false);

        int providerId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var provider = db.OllamaProviders.Single(item => item.Name == "vLLM Responses provider");
            providerId = provider.Id;
            Assert.IsTrue(provider.StripEncryptedContent);
        }

        var editPage = await Http.GetAsync($"/OllamaProviders/Edit/{providerId}");
        editPage.EnsureSuccessStatusCode();
        var editHtml = await editPage.Content.ReadAsStringAsync();
        Assert.Contains("StripEncryptedContent", editHtml);
        Assert.Contains("id=\"openAiResponsesOptions\" class=\"ms-4 mt-1 \"", editHtml);

        // Unchecking /v1/responses must normalize StripEncryptedContent back to false even if posted as true.
        var editWithoutResponses = await PostForm($"/OllamaProviders/Edit/{providerId}", new Dictionary<string, string>
        {
            ["Name"] = "vLLM Responses provider",
            ["BaseUrl"] = "https://vllm-responses.test",
            ["ProviderType"] = ((int)ProviderType.OpenAI).ToString(),
            ["SupportsOpenAiChatCompletions"] = "true",
            ["SupportsOpenAiResponses"] = "false",
            ["StripEncryptedContent"] = "true",
            ["KeepAlive"] = "5m",
            ["HealthCheckTimeoutSeconds"] = "60"
        });

        AssertRedirect(editWithoutResponses, "/OllamaProviders", exact: false);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var updated = db.OllamaProviders.Single(item => item.Id == providerId);
            Assert.IsFalse(updated.StripEncryptedContent);
        }
    }
}
