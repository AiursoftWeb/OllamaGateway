using System.Text.RegularExpressions;
using Aiursoft.OllamaGateway.Entities;
using Microsoft.Playwright;
using SkiaSharp;
using static Microsoft.Playwright.Assertions;

namespace Aiursoft.OllamaGateway.Tests.BrowserTests;

[TestClass]
public class SmokeTests : BrowserTestBase
{
    [TestMethod]
    public async Task LoginPageRendersWithLocalAssets()
    {
        const string assetRoot = "/node_modules/@aiursoft/uistack/dist/";
        var css = Page.WaitForResponseAsync(response => new Uri(response.Url).AbsolutePath == assetRoot + "css/app.css");
        var js = Page.WaitForResponseAsync(response => new Uri(response.Url).AbsolutePath == assetRoot + "js/app.js");
        await NavigateAsync("/Account/Login");
        await Expect(Page.Locator("#EmailOrUserName")).ToBeVisibleAsync();
        await Expect(Page.Locator("#Password")).ToBeVisibleAsync();
        foreach (var response in await Task.WhenAll(css, js))
        {
            Assert.IsTrue(response.Ok, $"{response.Url}: HTTP {response.Status}");
        }
    }

    [TestMethod]
    public async Task LocalLoginGrantsAccessToProtectedPage()
    {
        await SignInThroughBrowserAsync();
        await NavigateAsync("/Manage/Index");
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage/Index$", RegexOptions.IgnoreCase));
        await Expect(Page.Locator("h1.h3")).ToBeVisibleAsync();
    }

    [TestMethod]
    public async Task AvatarCanBeUploadedAndReplacedThroughTheBrowser()
    {
        await SignInThroughBrowserAsync();
        var changeAvatar = Page.Locator("a[href='/Manage/ChangeAvatar']");
        await changeAvatar.ClickAsync();
        await UploadAndSaveAvatarAsync("first-avatar.png", SKColors.Blue);
        await changeAvatar.ClickAsync();
        await ExpectCurrentAvatarAsync("first-avatar.png");

        await UploadAndSaveAvatarAsync("replacement-avatar.png", SKColors.Red);
        await changeAvatar.ClickAsync();
        await ExpectCurrentAvatarAsync("replacement-avatar.png");
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task MonitorFallbackCheckboxTogglesTopologyWithoutReload()
    {
        var pageErrors = new List<string>();
        Page.PageError += (_, error) => pageErrors.Add(error);

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        // Clear virtual models/providers left in the shared InMemory database by earlier tests
        // so the rendered Mermaid topology stays bounded and deterministic.
        db.VirtualModelBackends.RemoveRange(db.VirtualModelBackends);
        db.VirtualModels.RemoveRange(db.VirtualModels);
        db.OllamaProviders.RemoveRange(db.OllamaProviders);
        await db.SaveChangesAsync();

        var primaryProvider = new OllamaProvider
        {
            Name = "browser-primary-pool",
            BaseUrl = "http://localhost:11434",
            ProviderType = ProviderType.Ollama
        };
        var fallbackProvider = new OllamaProvider
        {
            Name = "browser-fallback-pool",
            BaseUrl = "http://localhost:11435",
            ProviderType = ProviderType.Ollama
        };
        var primaryBackend = new VirtualModelBackend
        {
            Provider = primaryProvider,
            UnderlyingModelName = "browser-primary-model",
            Priority = 1,
            Enabled = true,
            IsReady = true,
            IsHealthy = true
        };
        var fallbackBackend = new VirtualModelBackend
        {
            Provider = fallbackProvider,
            UnderlyingModelName = "browser-fallback-model",
            Priority = 2,
            Enabled = true,
            IsReady = true,
            IsHealthy = true
        };
        db.VirtualModels.Add(new VirtualModel
        {
            Name = "browser-pf-model:latest",
            Type = ModelType.Chat,
            SelectionStrategy = SelectionStrategy.PriorityFallback,
            VirtualModelBackends = [primaryBackend, fallbackBackend]
        });
        await db.SaveChangesAsync();

        await SignInThroughBrowserAsync();
        var monitorJs = Page.WaitForResponseAsync(response => new Uri(response.Url).AbsolutePath == "/js/monitor.js");
        var trafficMonitorJs = Page.WaitForResponseAsync(response => new Uri(response.Url).AbsolutePath == "/js/traffic-monitor.js");
        var monitorCss = Page.WaitForResponseAsync(response => new Uri(response.Url).AbsolutePath == "/styles/monitor.css");
        await NavigateAsync("/Dashboard/Monitor");
        foreach (var response in await Task.WhenAll(monitorJs, trafficMonitorJs, monitorCss))
        {
            Assert.IsTrue(response.Ok, $"{response.Url}: HTTP {response.Status}");
        }

        var checkbox = Page.Locator("#traffic-include-fallback");
        await Expect(checkbox).ToBeVisibleAsync();
        await Expect(checkbox).Not.ToBeCheckedAsync();
        await Expect(Page.Locator("#traffic-topology svg")).ToBeVisibleAsync();
        await Expect(Page.Locator($"#traffic-topology .backend-route-{primaryBackend.Id}")).ToBeVisibleAsync();
        await Expect(Page.Locator($"#traffic-topology .backend-route-{fallbackBackend.Id}")).ToHaveCountAsync(0);
        await Expect(Page.Locator("#traffic-topology svg .traffic-markers")).ToHaveCountAsync(1);

        // Mark the document window so we can verify toggling does not trigger a full page reload.
        await Page.EvaluateAsync("window.__monitorSpaToken = 'alive'");

        await checkbox.CheckAsync();
        await Expect(Page).ToHaveURLAsync(new Regex(@"/Dashboard/Monitor\?includeFallback=true$", RegexOptions.IgnoreCase));
        await Expect(Page.Locator($"#traffic-topology .backend-route-{fallbackBackend.Id}")).ToBeVisibleAsync();
        await Expect(Page.Locator($"#traffic-topology .backend-route-{primaryBackend.Id}")).ToBeVisibleAsync();
        await Expect(Page.Locator("#traffic-topology svg .traffic-markers")).ToHaveCountAsync(1);
        Assert.AreEqual("alive", await Page.EvaluateAsync<string>("window.__monitorSpaToken"));

        await checkbox.UncheckAsync();
        await Expect(Page).ToHaveURLAsync(new Regex(@"/Dashboard/Monitor$", RegexOptions.IgnoreCase));
        await Expect(Page.Locator($"#traffic-topology .backend-route-{fallbackBackend.Id}")).ToHaveCountAsync(0);
        await Expect(Page.Locator($"#traffic-topology .backend-route-{primaryBackend.Id}")).ToBeVisibleAsync();
        await Expect(Page.Locator("#traffic-topology svg .traffic-markers")).ToHaveCountAsync(1);
        Assert.AreEqual("alive", await Page.EvaluateAsync<string>("window.__monitorSpaToken"));
        Assert.AreEqual(0, pageErrors.Count, $"Unexpected uncaught page errors: {string.Join(" | ", pageErrors)}");
    }

    private async Task SignInThroughBrowserAsync()
    {
        await NavigateAsync("/Manage/Index");
        await Expect(Page).ToHaveURLAsync(new Regex("/Account/Login\\?", RegexOptions.IgnoreCase));

        var form = Page.Locator("form").Filter(new() { Has = Page.Locator("#EmailOrUserName") });
        await form.Locator("#EmailOrUserName").FillAsync("admin@default.com");
        await form.Locator("#Password").FillAsync("Admin@123456!");
        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage/Index(?:\\?.*)?$", RegexOptions.IgnoreCase));
    }

    private async Task UploadAndSaveAvatarAsync(string name, SKColor color)
    {
        using var bitmap = new SKBitmap(32, 32);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        var avatarPath = $"avatar/{name}";
        var form = Page.Locator("form[action='/Manage/ChangeAvatar']");
        var uploader = form.Locator(".dropify-wrapper");
        await Expect(uploader).ToBeVisibleAsync();

        var upload = await Page.RunAndWaitForResponseAsync(
            () => uploader.Locator("input[type=file]").SetInputFilesAsync(new FilePayload
            {
                Name = name,
                MimeType = "image/png",
                Buffer = png.ToArray()
            }),
            response => response.Request.Method == "POST" && new Uri(response.Url).AbsolutePath == "/upload/avatar");
        Assert.IsTrue(upload.Ok, $"Avatar upload returned HTTP {upload.Status}.");
        await Expect(uploader.Locator(".dropify-render img[src^='data:image/png']")).ToBeVisibleAsync();
        await Expect(form.Locator("input[name=AvatarUrl]")).ToHaveValueAsync(avatarPath);

        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage(?:/Index)?\\?Message=ChangeAvatarSuccess$", RegexOptions.IgnoreCase));
        await Expect(Page.Locator(".alert-success[role=alert]")).ToBeVisibleAsync();
    }

    private async Task ExpectCurrentAvatarAsync(string name)
    {
        var avatar = Page.Locator($"img.rounded-circle[src$='/download/avatar/{name}?w=256&square=true']");
        await Expect(avatar).ToBeVisibleAsync();
        await Expect(avatar).ToHaveJSPropertyAsync("complete", true);
        Assert.IsTrue(await avatar.EvaluateAsync<int>("img => img.naturalWidth") > 0,
            $"The saved avatar {name} did not load as an image.");
    }

    private async Task NavigateAsync(string path)
    {
        var response = await Page.GotoAsync(path);
        Assert.IsNotNull(response);
        Assert.IsTrue(response.Ok, $"{path}: HTTP {response.Status}");
    }
}
