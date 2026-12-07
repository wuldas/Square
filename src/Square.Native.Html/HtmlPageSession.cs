using System.Text;
using Square.Controls;
using Square.CSS.Engine;
using Square.Events;
using Square.Html;
using Square.Runtime;
using Square.UI;

namespace Square.Native.Html;

/// <summary>
/// 无窗口 HTML 页面会话，管理组件生命周期、事件与响应式更新。
/// 调用方须串行执行构造、渲染、事件派发和释放；会话不持有线程或运行事件循环。
/// </summary>
public sealed class HtmlPageSession : IDisposable
{
    private readonly UIDocument _document = new();
    private bool _disposed;

    /// <summary>构建并挂载一个由此会话独占的页面实例。</summary>
    public HtmlPageSession(Element page)
    {
        ArgumentNullException.ThrowIfNull(page);
        Page = page;
        _document.Body.Children.Add(page);
        try
        {
            _document.Build();
            _document.FlushPendingUpdates();
            ((IComponentLifecycle)page).OnAttached();
            ((IComponentLifecycle)page).OnLoaded();
            _document.FlushPendingUpdates();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>此会话独占的页面组件。</summary>
    public Element Page { get; }

    /// <summary>已接受的交互次数；无效事件不会消耗修订号。</summary>
    public long Revision { get; private set; }

    /// <summary>刷新待处理更新并输出含交互元数据的 HTML 片段与当前 CSS。</summary>
    public HtmlExportResult Render(HtmlExportOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _document.FlushPendingUpdates();
        return HtmlExporter.Export(Page, FragmentOptions(options));
    }

    /// <summary>同步表单值、派发事件并返回新片段；过期、禁用或未监听的事件返回 null。</summary>
    public HtmlPageUpdate? Dispatch(HtmlPageEvent request, HtmlExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_disposed || request.Revision != Revision || request.ElementId <= 0) return null;
        var type = request.Type?.Trim().ToLowerInvariant();
        if (type is not ("click" or "input" or "change")) return null;
        request = request with { Type = type };
        var target = FindByDebugId(Page, request.ElementId);
        if (target == null || IsDisabledInPath(target) || !HasListenerInPath(target, type)) return null;

        SynchronizeControlValue(target, request);
        var accepted = target.DispatchTrusted(StandardEvents.Create(type));
        _document.FlushPendingUpdates();
        Revision++;
        return new HtmlPageUpdate(HtmlExporter.Export(Page, FragmentOptions(options)), Revision, DefaultPrevented: !accepted);
    }

    /// <summary>卸载页面并释放绑定、生成资源、CSS 作用域和文档 Store；重复调用无效果。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var lifecycle = (IComponentLifecycle)Page;
        if (Page.IsLoaded) lifecycle.OnUnloaded();
        if (Page.IsAttached) lifecycle.OnDetached();
        CssStyleReconciler.UnregisterScopesForTree(_document.Ui);
        Page.DiscardGeneratedSubtree();
        _document.Context.Dispose();
    }

    private static HtmlExportOptions FragmentOptions(HtmlExportOptions? options) => new()
    {
        Title = options?.Title,
        Language = options?.Language ?? "en",
        IncludeDocument = false,
        IncludeBaselineCss = options?.IncludeBaselineCss ?? true,
        UseInlineStyles = options?.UseInlineStyles ?? false,
        StylesheetHref = null,
        AdditionalCss = options?.AdditionalCss,
        EnableInteractions = true
    };

    private static Element? FindByDebugId(Element element, int debugId)
    {
        if (element.DebugId == debugId) return element;
        foreach (var child in element.Children)
        {
            var found = FindByDebugId(child, debugId);
            if (found != null) return found;
        }
        return null;
    }

    private static bool HasListenerInPath(Element target, string type)
    {
        for (Element? current = target; current != null; current = current.Parent)
            if (current.RegisteredEventTypes.Contains(type, StringComparer.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsDisabledInPath(Element target)
    {
        for (Element? current = target; current != null; current = current.Parent)
            if (current is UIElement { IsDisabled: true } or HTMLElement { IsDisabled: true }) return true;
        return false;
    }

    private static void SynchronizeControlValue(Element target, HtmlPageEvent request)
    {
        if (target is HTMLElement)
        {
            SynchronizeHtmlFormState(target, request);
            return;
        }
        if (request.Type is not ("input" or "change")) return;
        switch (target)
        {
            case Input input when request.Value != null:
                input.Value = request.Value;
                break;
            case TextArea textArea when request.Value != null:
                textArea.Value = request.Value;
                break;
            case Select select when request.Value != null:
                select.Value = request.Value;
                break;
            case CheckBox checkBox when request.Checked.HasValue:
                checkBox.IsChecked = request.Checked.Value;
                break;
            case Radio radio when request.Checked == true:
                if (radio.Parent != null && radio.GroupName.Length > 0)
                    foreach (var sibling in radio.Parent.QueryAll<Radio>())
                        if (!ReferenceEquals(sibling, radio) && sibling.GroupName == radio.GroupName)
                            sibling.IsChecked = false;
                radio.IsChecked = true;
                break;
        }
    }

    /// <summary>
    /// Mirrors the browser-side form state carried in the event payload onto the HTML semantic host
    /// before dispatch: value for input/textarea, checked for checkbox/radio (radio exclusivity
    /// sweeps same-name hosts), and selected on the matching option. Handlers then observe current
    /// state and the next export reflects it; host OnPropertyChanged reconciles native proxies.
    /// </summary>
    private static void SynchronizeHtmlFormState(Element host, HtmlPageEvent request)
    {
        switch (host)
        {
            case HTMLInputElement input:
                SynchronizeHtmlInput(input, request);
                break;
            case HTMLTextAreaElement textarea when request.Value != null:
                textarea.Value = request.Value;
                break;
            case HTMLSelectElement select when request.Value != null:
                SynchronizeHtmlSelectedOption(select, request.Value);
                break;
        }
    }

    private static void SynchronizeHtmlInput(HTMLInputElement input, HtmlPageEvent request)
    {
        var type = (input.Type ?? "text").Trim().ToLowerInvariant();
        if (type is "checkbox" or "radio")
        {
            if (!request.Checked.HasValue) return;
            if (request.Checked.Value && type == "radio") UncheckHtmlRadioGroup(input);
            input.Checked = request.Checked.Value;
            return;
        }
        if (request.Value != null) input.Value = request.Value;
    }

    /// <summary>Radio exclusivity: clears the checked attribute of same-name radio hosts tree-wide.</summary>
    private static void UncheckHtmlRadioGroup(HTMLInputElement radio)
    {
        if (string.IsNullOrEmpty(radio.Name) || RootOf(radio) is not { } root) return;
        ClearHtmlCheckedAttribute(root, radio, radio.Name);
    }

    private static Element? RootOf(Element element)
    {
        Element? root = element;
        while (root.Parent != null) root = root.Parent;
        return root;
    }

    private static void ClearHtmlCheckedAttribute(Element element, HTMLInputElement radio, string name)
    {
        foreach (var child in element.Children)
        {
            if (child is HTMLInputElement input && !ReferenceEquals(input, radio) &&
                string.Equals((input.Type ?? "text").Trim(), "radio", StringComparison.OrdinalIgnoreCase) &&
                input.Name == name && input.Checked)
                input.Checked = false;
            ClearHtmlCheckedAttribute(child, radio, name);
        }
    }

    /// <summary>Selects the first option whose effective value matches and deselects every other one.</summary>
    private static void SynchronizeHtmlSelectedOption(HTMLSelectElement select, string value)
    {
        var options = new List<HTMLOptionElement>();
        CollectHtmlOptions(select, options);
        HTMLOptionElement? match = null;
        foreach (var option in options)
            if (HtmlOptionValue(option) == value)
            {
                match = option;
                break;
            }
        foreach (var option in options)
            option.Selected = ReferenceEquals(option, match);
        select.Value = value;
    }

    private static void CollectHtmlOptions(Element element, List<HTMLOptionElement> options)
    {
        foreach (var child in element.Children)
        {
            if (child is HTMLOptionElement option) options.Add(option);
            else CollectHtmlOptions(child, options);
        }
    }

    /// <summary>Option value mirrors the DOM: the value attribute, else the concatenated text runs.</summary>
    private static string HtmlOptionValue(HTMLOptionElement option)
    {
        if (option.Value != null) return option.Value;
        var builder = new StringBuilder();
        AppendHtmlText(option, builder);
        return builder.ToString();
    }

    private static void AppendHtmlText(Element element, StringBuilder builder)
    {
        if (element is Square.Controls.Text run)
        {
            builder.Append(run.TextContent);
            return;
        }
        foreach (var child in element.ChildNodes)
        {
            if (child is Square.UI.Text text) builder.Append(text.Data);
            else if (child is Element childElement) AppendHtmlText(childElement, builder);
        }
    }
}

/// <summary>浏览器交互事件；元素标识来自片段中的 data-square-id。</summary>
/// <param name="Revision">事件观察到的页面修订号。</param>
/// <param name="ElementId">目标元素标识。</param>
/// <param name="Type">click、input 或 change。</param>
/// <param name="Value">表单控件的当前值。</param>
/// <param name="Checked">checkbox/radio 的当前选中状态。</param>
public sealed record HtmlPageEvent(long Revision, int ElementId, string Type, string? Value = null, bool? Checked = null);

/// <summary>一次成功交互后的页面片段、修订号与默认动作结果。</summary>
/// <param name="Export">最新 HTML 片段与 CSS。</param>
/// <param name="Revision">交互后的修订号。</param>
/// <param name="DefaultPrevented">Square handler 是否阻止了默认动作。</param>
public sealed record HtmlPageUpdate(HtmlExportResult Export, long Revision, bool DefaultPrevented);