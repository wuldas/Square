using Square.Hosting.WebAssembly;
using Square.Native.Html;
using Square.Sample.WebServer.Components;
using Square.UI;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("browser")]

var path = args.FirstOrDefault() ?? "/";
Element page;
if (path == "/html-elements") page = new HtmlElementsPage();
else if (path.StartsWith("/hello/", StringComparison.Ordinal))
{
    var hello = new HelloPage();
    hello.Name.Value = "Hello, " + Uri.UnescapeDataString(path[7..]) + ".";
    page = hello;
}
else page = new Main();

SquareWebAssemblyHost.Mount(page, new HtmlExportOptions
{
    AdditionalCss = ".session-list-scroll::-webkit-scrollbar,.conversation-scroll::-webkit-scrollbar{display:none;}"
});
