using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Square.Native.Html;
using Square.UI;

namespace Square.Hosting.WebAssembly;

/// <summary>在浏览器主线程运行 Square 组件，将语义 HTML/CSS 提交到 DOM。</summary>
[SupportedOSPlatform("browser")]
public static partial class SquareWebAssemblyHost
{
    private static HtmlPageSession? _session;
    private static HtmlExportOptions? _options;

    /// <summary>挂载新的页面实例；浏览器启动脚本须先注册 square-dom 模块。</summary>
    public static void Mount(Element page, HtmlExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(page);
        Unmount();
        var session = new HtmlPageSession(page);
        _session = session;
        _options = options;
        try
        {
            Refresh();
        }
        catch
        {
            Unmount();
            throw;
        }
    }

    /// <summary>刷新异步任务或外部状态变更后的页面；在浏览器主线程调用。</summary>
    [JSExport]
    public static void Refresh()
    {
        if (_session == null) return;
        var result = _session.Render(_options);
        ApplyUpdate(result.BodyHtml, result.Css);
    }

    /// <summary>释放页面的生命周期、绑定和样式作用域，并清空挂载容器。</summary>
    [JSExport]
    public static void Unmount()
    {
        var session = _session;
        _session = null;
        _options = null;
        session?.Dispose();
        if (session != null) ApplyUpdate("", "");
    }

    /// <summary>供 DOM 委托监听器同步派发事件；返回是否阻止浏览器默认动作。</summary>
    [JSExport]
    public static bool Dispatch(int elementId, string type, string? value, string? checkedValue)
    {
        if (_session == null) return false;
        var update = _session.Dispatch(new HtmlPageEvent(
            _session.Revision, elementId, type, value,
            checkedValue == null ? null : checkedValue == "true"), _options);
        if (update == null) return false;
        ApplyUpdate(update.Export.BodyHtml, update.Export.Css);
        return update.DefaultPrevented;
    }

    [JSImport("applyUpdate", "square-dom")]
    private static partial void ApplyUpdate(string bodyHtml, string css);
}
