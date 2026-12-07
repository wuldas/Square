using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.FileProviders;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Square.Hosting.WebAssembly.Tests;

public sealed class BrowserTests
{
    [Fact]
    [Trait("Category", "ChromiumIntegration")]
    public async Task PublishedAppHandlesFormsBindingsAndListsAfterServerStops()
    {
        await using var app = await StartApp();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using var context = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 1600, Height = 1000 } });
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        var requests = new List<string>();
        page.PageError += (_, error) => errors.Add(error);
        page.Request += (_, request) => requests.Add(request.Method + " " + request.Url);
        await page.GotoAsync(app.Urls.Single());
        await Expect(page.Locator("#app")).ToHaveAttributeAsync("data-square-runtime", "wasm", new() { Timeout = 60000 });
        await Expect(page.Locator(".window-product-name")).ToHaveTextAsync("PiSquared");
        Assert.Contains(requests, request => request.Contains(".wasm", StringComparison.Ordinal));

        // All runtime assets are loaded. UI interactions must now work with no server or network.
        await app.StopAsync();
        await context.SetOfflineAsync(true);
        requests.Clear();

        var search = page.Locator("#session-search");
        await search.FillAsync("SQLite");
        await Expect(page.Locator(".session-count")).ToHaveTextAsync("1 session in this workspace");
        await Expect(search).ToBeFocusedAsync();
        await search.PressSequentiallyAsync(" architecture");
        await Expect(search).ToHaveValueAsync("SQLite architecture");
        await Expect(page.Locator(".session-count")).ToHaveTextAsync("0 sessions in this workspace");

        var name = page.Locator("#html-preview-name");
        await name.FillAsync("WASM 用户");
        await Expect(page.Locator("#html-preview-status")).ToHaveTextAsync("Name: WASM 用户");
        await page.Locator("#html-preview-check").UncheckAsync();
        await Expect(page.Locator("#html-preview-check")).Not.ToBeCheckedAsync();
        await Expect(page.Locator("#html-preview-status")).ToHaveTextAsync("Unsubscribed");
        await page.Locator("#html-preview-button").ClickAsync();
        await Expect(page.Locator("#html-preview-status")).ToHaveTextAsync("HTML button clicked");

        await page.Locator("#composer-input").FillAsync("Runs entirely in WebAssembly");
        await page.Locator(".send-button").ClickAsync();
        await Expect(page.Locator(".user-message").Last).ToHaveTextAsync("Runs entirely in WebAssembly");
        await Expect(page.Locator("#composer-input")).ToHaveValueAsync("");
        Assert.Empty(errors);
        Assert.Empty(requests);
        await Expect(page.Locator("#app")).Not.ToHaveAttributeAsync("data-square-interaction-error", "true");
    }

    [Fact]
    [Trait("Category", "ChromiumIntegration")]
    public async Task HtmlElementsAndLinkNavigationUseBrowserDom()
    {
        await using var app = await StartApp();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        var page = await browser.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, error) => errors.Add(error);
        await page.GotoAsync(app.Urls.Single() + "/?page=/html-elements");
        await Expect(page.Locator("#app")).ToHaveAttributeAsync("data-square-runtime", "wasm", new() { Timeout = 60000 });
        await Expect(page.Locator("h1")).ToHaveTextAsync("HTML rendering comparison");
        await page.Locator("a[href='#comparison-table']").ClickAsync();
        await Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("#comparison-table$"));
        Assert.Empty(errors);

        await page.GotoAsync(app.Urls.Single() + "/?page=/hello/WASM");
        await Expect(page.Locator("#app")).ToHaveAttributeAsync("data-square-runtime", "wasm", new() { Timeout = 60000 });
        await Expect(page.Locator("#app")).ToContainTextAsync("Hello, WASM.");
        await page.GetByRole(AriaRole.Link, new() { Name = "Back to home" }).ClickAsync();
        await Expect(page.Locator(".window-product-name")).ToHaveTextAsync("PiSquared", new() { Timeout = 60000 });
        Assert.Empty(errors);
    }

    private static async Task<WebApplication> StartApp()
    {
        var bundle = Environment.GetEnvironmentVariable("SQUARE_WASM_APP");
        if (string.IsNullOrEmpty(bundle) || !File.Exists(Path.Combine(bundle, "index.html")))
            throw new InvalidOperationException("Publish Square.Sample.WebAssembly and set SQUARE_WASM_APP to its publish/wwwroot directory before running ChromiumIntegration tests.");
        var builder = WebApplication.CreateBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var files = new PhysicalFileProvider(Path.GetFullPath(bundle));
        app.Lifetime.ApplicationStopped.Register(files.Dispose);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        var contentTypes = new FileExtensionContentTypeProvider();
        contentTypes.Mappings[".dat"] = "application/octet-stream";
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files, ContentTypeProvider = contentTypes });
        await app.StartAsync();
        return app;
    }
}
