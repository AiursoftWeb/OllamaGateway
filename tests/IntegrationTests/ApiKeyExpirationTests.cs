using System.Globalization;
using System.Net;
using Aiursoft.OllamaGateway.Configuration;
using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Services;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.OllamaGateway.Tests.IntegrationTests;

[TestClass]
public class ApiKeyExpirationTests : TestBase
{
    private static readonly HttpClient CleanHttp = new HttpClient();

    [TestInitialize]
    public override async Task CreateServer()
    {
        await base.CreateServer();

        // Explicitly disable anonymous access — API key expiration tests must verify
        // that expired keys are rejected regardless of the global anonymous setting.
        using var scope = Server!.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousApiCall, "False");
    }

    [TestMethod]
    public async Task TestExpiredApiKey()
    {
        // 1. Setup Data with an expired API Key
        string apiKeyStr = "expired-token-123";
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var user = await db.Users.FirstAsync();
            db.ApiKeys.Add(new ApiKey
            {
                Name = "Expired Key",
                Key = apiKeyStr,
                UserId = user.Id,
                ExpirationTime = DateTime.UtcNow.AddMinutes(-1) // Already expired
            });
            await db.SaveChangesAsync();
        }

        // 2. Request with Expired API Key
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/tags");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKeyStr);
        var response = await Http.SendAsync(request);

        // Should return 401 Unauthorized because the key is expired
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TestValidApiKey()
    {
        // 1. Setup Data with a valid API Key
        string apiKeyStr = "valid-token-123";
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var user = await db.Users.FirstAsync();
            db.ApiKeys.Add(new ApiKey
            {
                Name = "Valid Key",
                Key = apiKeyStr,
                UserId = user.Id,
                ExpirationTime = DateTime.UtcNow.AddDays(1) // Valid
            });
            await db.SaveChangesAsync();
        }

        // 2. Request with Valid API Key
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/tags");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKeyStr);
        var response = await Http.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    [DataRow("/ApiKeys", true)]
    [DataRow("/ApiKeys", false)]
    [DataRow("/AllApiKeys", true)]
    [DataRow("/AllApiKeys", false)]
    public async Task TestApiKeyExpirationWorkflow(string controller, bool includeOffset)
    {
        var (email, password) = await RegisterAndLoginAsync();
        await GrantPermissionToUser(email, Authorization.AppPermissionNames.CanManageApiKeys);
        await GrantPermissionToUser(email, Authorization.AppPermissionNames.CanManageAnyApiKey);

        // RE-LOGIN to refresh claims in cookie
        await PostForm("/Account/Login", new Dictionary<string, string>
        {
            { "EmailOrUserName", email },
            { "Password", password }
        });

        // 0. Reject out-of-range expiration days (0 and > 100 years)
        Assert.AreEqual(HttpStatusCode.OK, (await PostForm("/ApiKeys/Create", new Dictionary<string, string>
        {
            { "Name", "Invalid Never Key" },
            { "ExpirationDays", "0" }
        })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await PostForm("/ApiKeys/Create", new Dictionary<string, string>
        {
            { "Name", "Invalid Too Long Key" },
            { "ExpirationDays", "36501" }
        })).StatusCode);

        // 1. Create API Key with 1 day expiration
        var createResponse = await PostForm("/ApiKeys/Create", new Dictionary<string, string>
        {
            { "Name", "One Day Key" },
            { "ExpirationDays", "1" }
        });
        AssertRedirect(createResponse, "/ApiKeys", exact: false);

        // 2. Verify key exists and check expiration
        using var dbScope = Server!.Services.CreateScope();
        var db = dbScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var key = await db.ApiKeys.OrderByDescending(k => k.Id).FirstAsync();
        Assert.IsTrue(key.ExpirationTime > DateTime.UtcNow);
        Assert.IsTrue(key.ExpirationTime < DateTime.UtcNow.AddHours(25));

        // 2b. Reject expiration beyond 100 years on Edit
        var tooFarResponse = await PostForm($"{controller}/Edit", new Dictionary<string, string>
        {
            { "Id", key.Id.ToString(CultureInfo.InvariantCulture) },
            { "Name", "Too Far Expiration" },
            { "ExpirationTime", DateTime.UtcNow.AddDays(36502).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) }
        });
        Assert.AreEqual(HttpStatusCode.OK, tooFarResponse.StatusCode);

        // 2c. Allow expiration up to 100 years on Edit
        var maxValidResponse = await PostForm($"{controller}/Edit", new Dictionary<string, string>
        {
            { "Id", key.Id.ToString(CultureInfo.InvariantCulture) },
            { "Name", "Max 100 Years" },
            { "ExpirationTime", DateTime.UtcNow.AddDays(36500).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) }
        });
        AssertRedirect(maxValidResponse, controller, exact: false);

        // 3. Edit API Key to expire it
        var expiredTime = DateTime.UtcNow.AddDays(-1);
        var editResponse = await PostForm($"{controller}/Edit", new Dictionary<string, string>
        {
            { "Id", key.Id.ToString(CultureInfo.InvariantCulture) },
            { "Name", "Manually Expired" },
            { "ExpirationTime", includeOffset
                ? new DateTimeOffset(expiredTime).ToOffset(TimeSpan.FromHours(8)).ToString("O")
                : expiredTime.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture) }
        });
        AssertRedirect(editResponse, controller, exact: false);

        // 4. Verify in DB
        var updatedKey = await db.ApiKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Id == key.Id);
        Assert.AreEqual("Manually Expired", updatedKey!.Name);
        // Compare with some tolerance due to string conversion in form post
        Assert.IsTrue(Math.Abs((updatedKey.ExpirationTime - expiredTime).TotalMinutes) < 2);

        // 5. Verify it fails authentication
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Http.BaseAddress!, "/api/tags"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", updatedKey.Key);
        var response = await CleanHttp.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);

        // 6. Verify Delete confirmation page (GET) and revocation (POST)
        var deleteGet = await Http.GetAsync($"{controller}/Delete/{key.Id}");
        Assert.AreEqual(HttpStatusCode.OK, deleteGet.StatusCode);
        var deletePost = await PostForm($"{controller}/Delete/{key.Id}", new Dictionary<string, string>());
        AssertRedirect(deletePost, controller, exact: false);
        Assert.IsNull(await db.ApiKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Id == key.Id));
    }
}
