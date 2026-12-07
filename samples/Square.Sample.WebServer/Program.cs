using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Square.Graphics.Codecs;
using Square.Hosting;
using Square.Hosting.Web;
using Square.Sample.WebServer.Components;

if (HasOption(args, "--desktop"))
{
    RunDesktop(args);
    return;
}

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

if (GetOption(args, "--wasm-dir") is { } wasmDirectory)
{
    using var files = new PhysicalFileProvider(Path.GetFullPath(wasmDirectory));
    var contentTypes = new FileExtensionContentTypeProvider();
    contentTypes.Mappings[".dat"] = "application/octet-stream";
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = files, ContentTypeProvider = contentTypes });
    app.Run();
    return;
}

app.MapSquareInteractivePage<Main>("/", options =>
{
    options.Html.Title = "PiSquared";
    options.Html.Language = "zh-CN";
    options.Html.AdditionalCss = ".session-list-scroll::-webkit-scrollbar,.conversation-scroll::-webkit-scrollbar{display:none;}";
});

app.MapSquarePage<HtmlElementsPage>("/html-elements");
app.MapGet("/Assets/animated-demo.gif", () => Results.File(
    Path.Combine(AppContext.BaseDirectory, "Assets", "animated-demo.gif"), "image/gif"));

app.MapSquarePage("/hello/{name}", context =>
{
    var page = new HelloPage();
    page.Name.Value = "Hello, " + (context.Request.RouteValues["name"]?.ToString() ?? "Square") + ".";
    return page;
}, options => options.Html.Title = "Square route values");

app.Run();

static void RunDesktop(string[] args)
{
    var htmlElements = HasOption(args, "--html-elements");
    if (htmlElements) Square.Images.ImageSourceRegistration.RegisterDefaults();
    var width = GetIntOption(args, "--width", htmlElements ? 900 : 1600);
    var height = GetIntOption(args, "--height", htmlElements ? 960 : 900);
    var window = new AppWindow(htmlElements ? "HTML elements" : "PiSquared", width, height);
    if (htmlElements) window.Load(new HtmlElementsPage());
    else window.Load(new Main());
    if (htmlElements) Console.WriteLine($"HTML elements desktop loaded ({width}x{height}).");
    if (HasOption(args, "--trace-input"))
    {
        var body = ((Square.UI.UIDocument)window.Document).Body;
        body.AddEventListener(Square.Events.StandardEvents.Wheel,
            _ => Console.WriteLine($"TRACE wheel scrollTop={body.ScrollTop}"));
        body.AddEventListener(Square.Events.StandardEvents.Scroll,
            _ => Console.WriteLine($"TRACE scroll scrollTop={body.ScrollTop}"));
        _ = Task.Run(async () =>
        {
            await Task.Delay(700);
            Console.WriteLine($"TRACE body attached={body.IsAttached} scrollable={body.IsScrollContainer()} " +
                $"geometry={body.Geometry} content={body.ScrollContentSize} scrollTop={body.ScrollTop}");
        });
    }

    var screenshotPath = GetOption(args, "--screenshot");
    var inspectionPath = GetOption(args, "--inspection");
    var metricsPath = GetOption(args, "--metrics");
    if (!string.IsNullOrWhiteSpace(screenshotPath) || !string.IsNullOrWhiteSpace(inspectionPath) ||
        !string.IsNullOrWhiteSpace(metricsPath))
        ScheduleCapture(window, screenshotPath, inspectionPath, metricsPath);

    new DesktopApplication(window).Run();
}

static void ScheduleCapture(AppWindow window, string? screenshotPath, string? inspectionPath, string? metricsPath)
{
    _ = Task.Run(async () =>
    {
        await Task.Delay(1200);
        try
        {
            if (!string.IsNullOrWhiteSpace(screenshotPath))
            {
                using var bitmap = await window.CaptureRendererBitmapAsync();
                BitmapPngEncoder.Save(bitmap, screenshotPath);
                Console.WriteLine($"Desktop screenshot saved to {screenshotPath} ({bitmap.Width}x{bitmap.Height}).");
            }

            if (!string.IsNullOrWhiteSpace(inspectionPath))
            {
                var snapshot = await window.CaptureInspectionSnapshotAsync();
                await File.WriteAllTextAsync(
                    inspectionPath,
                    JsonSerializer.Serialize(snapshot, WebServerJsonContext.Default.ElementInspectionSnapshot));
                Console.WriteLine($"Desktop inspection saved to {inspectionPath}.");
            }

            if (!string.IsNullOrWhiteSpace(metricsPath))
            {
                var metrics = GetConformanceSelectors().Select(selector =>
                {
                    var element = window.Document.QuerySelector(selector)
                        ?? throw new InvalidOperationException($"Desktop selector '{selector}' did not match an element.");
                    var bounds = element.Geometry;
                    return new WebConformanceMetric(
                        selector,
                        element.TagName,
                        bounds.X,
                        bounds.Y,
                        bounds.Width,
                        bounds.Height);
                }).ToArray();
                await File.WriteAllTextAsync(
                    metricsPath,
                    JsonSerializer.Serialize(metrics, WebServerJsonContext.Default.WebConformanceMetricArray));
                Console.WriteLine($"Desktop metrics saved to {metricsPath}.");
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Desktop capture failed: {exception}");
            Environment.ExitCode = 1;
        }
        finally
        {
            window.Close();
        }
    });
}

static int GetIntOption(string[] args, string name, int defaultValue) =>
    int.TryParse(GetOption(args, name), out var value) && value > 0 ? value : defaultValue;

static string? GetOption(string[] args, string name)
{
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            return args[i][(name.Length + 1)..];
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            return args[i + 1];
    }
    return null;
}

static bool HasOption(string[] args, string name) =>
    args.Any(argument => string.Equals(argument, name, StringComparison.OrdinalIgnoreCase));

static string[] GetConformanceSelectors() =>
[
    ".window-shell",
    ".window-title-bar",
    ".app-toolbar",
    ".workbench-row",
    ".workspace-rail",
    ".session-sidebar",
    ".workspace-heading",
    ".new-session-button",
    ".session-search-box",
    ".session-filter",
    ".session-list-scroll",
    ".conversation-panel",
    ".conversation-header",
    ".conversation-scroll",
    ".conversation-document",
    ".welcome-card",
    ".user-message",
    ".design-summary",
    ".tool-card",
    ".composer-shell",
    ".composer-box",
    ".composer-input",
    ".context-sidebar",
    ".context-tabs",
    ".context-content",
    ".change-summary-card",
    ".status-bar"
];

internal sealed record WebConformanceMetric(
    [property: JsonPropertyName("selector")] string Selector,
    [property: JsonPropertyName("tagName")] string TagName,
    [property: JsonPropertyName("x")] float X,
    [property: JsonPropertyName("y")] float Y,
    [property: JsonPropertyName("width")] float Width,
    [property: JsonPropertyName("height")] float Height);

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ElementInspectionSnapshot))]
[JsonSerializable(typeof(WebConformanceMetric[]))]
internal sealed partial class WebServerJsonContext : JsonSerializerContext;
