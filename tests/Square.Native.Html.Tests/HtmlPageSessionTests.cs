using AngleSharp.Html.Parser;
using Square.Controls;
using Square.Controls.Primitives;
using Square.Html;
using Square.Runtime.Binding;
using Square.Runtime.State;
using Square.UI;
using Xunit;
using DomText = Square.UI.Text;
using SquareText = Square.Controls.Text;

namespace Square.Native.Html.Tests;

public sealed class HtmlPageSessionTests
{
    [Fact]
    public void RenderBuildsAndLoadsPageOnceAndPreservesCallerOptions()
    {
        var page = new ReactivePage();
        using var session = new HtmlPageSession(page);
        var options = new HtmlExportOptions
        {
            Title = "Caller title",
            Language = "zh-CN",
            IncludeDocument = true,
            IncludeBaselineCss = false,
            UseInlineStyles = true,
            StylesheetHref = "/caller.css",
            AdditionalCss = ".caller{color:red;}",
            EnableInteractions = false
        };

        var first = session.Render(options);
        var second = session.Render(options);

        Assert.Same(page, session.Page);
        Assert.Equal(0, session.Revision);
        Assert.Equal(1, page.BuildCount);
        Assert.Equal(new[] { "attached", "loaded" }, page.Lifecycle);
        Assert.Equal(first.Html, first.BodyHtml);
        Assert.Equal(first.Html, second.Html);
        Assert.DoesNotContain("<!doctype", first.Html);
        Assert.DoesNotContain("caller.css", first.Html);
        Assert.Contains("data-square-id=", first.Html);
        var document = new HtmlParser().ParseDocument(first.Html);
        Assert.Contains("input", document.QuerySelector("input")!.GetAttribute("data-square-events")!.Split(' '));
        Assert.Contains("style=", first.Html);
        Assert.Contains(".caller{color:red;}", first.Css);
        Assert.DoesNotContain("box-sizing:border-box", first.Css);
        Assert.True(options.IncludeDocument);
        Assert.False(options.EnableInteractions);
        Assert.Equal("/caller.css", options.StylesheetHref);
        Assert.Equal("Caller title", options.Title);
        Assert.Equal("zh-CN", options.Language);
    }

    [Fact]
    public void DispatchSynchronizesControlsAndFlushesReactiveBindingsAndStructure()
    {
        var page = new ReactivePage();
        using var session = new HtmlPageSession(page);

        var input = Dispatch(session, page.NameInput, "input", "Ada");
        Assert.Equal(1, input.Revision);
        Assert.Contains("value=\"Ada\"", input.Export.BodyHtml);
        Assert.Contains(">Ada</span>", input.Export.BodyHtml);

        var click = Dispatch(session, page.AddButton, "click");
        Assert.Equal(2, click.Revision);
        Assert.Contains("Added Ada", click.Export.BodyHtml);
        Assert.Contains("Item Ada", click.Export.BodyHtml);
        Assert.False(click.DefaultPrevented);

        var check = Dispatch(session, page.CheckBox, "change", checkedValue: true);
        Assert.Equal(3, check.Revision);
        Assert.True(page.Remembered.Value);
        Assert.Contains("type=\"checkbox\" checked", check.Export.BodyHtml);
        Assert.DoesNotContain("<!doctype", check.Export.Html);
    }

    [Fact]
    public void RenderFlushesQueuedWorkAndReconcilerAfterAnEarlierRender()
    {
        var page = new ReactivePage();
        using var session = new HtmlPageSession(page);
        var before = session.Render();
        var document = Assert.IsType<UIDocument>(page.OwnerDocument);
        document.Context.Dispatcher.Invoke(() =>
        {
            page.Name.Value = "Grace";
            page.ShowResult.Value = true;
            page.Items.Add("Queued item");
            page.Style.Set("background-color", "#1d4ed8");
        });

        var after = session.Render();

        Assert.DoesNotContain("Grace", before.BodyHtml);
        Assert.Contains(">Grace</span>", after.BodyHtml);
        Assert.Contains("Added Grace", after.BodyHtml);
        Assert.Contains("Queued item", after.BodyHtml);
        Assert.Contains("background-color:#1d4ed8;", after.Css);
        Assert.Equal(0, session.Revision);
        Assert.False(document.Context.Dispatcher.HasWork);
    }

    [Fact]
    public void DispatchSynchronizesTypedHtmlFormStateBeforeHandlersRun()
    {
        var root = new HTMLDivElement();
        var input = new HTMLInputElement();
        var textarea = new HTMLTextAreaElement();
        var checkbox = new HTMLInputElement { Type = "checkbox" };
        var select = new HTMLSelectElement();
        var first = new HTMLOptionElement { Value = "A", Selected = true };
        first.ChildNodes.Add(new DomText("First"));
        var second = new HTMLOptionElement();
        second.ChildNodes.Add(new DomText("Second"));
        select.AppendChild(first);
        select.AppendChild(second);
        string? observedInput = null;
        string? observedTextArea = null;
        bool? observedChecked = null;
        string? observedSelect = null;
        input.AddEventListener("input", () => observedInput = input.Value);
        textarea.AddEventListener("input", () => observedTextArea = textarea.Value);
        checkbox.AddEventListener("change", () => observedChecked = checkbox.Checked);
        select.AddEventListener("change", () => observedSelect = select.Value);
        root.AppendChild(input);
        root.AppendChild(textarea);
        root.AppendChild(checkbox);
        root.AppendChild(select);
        using var session = new HtmlPageSession(root);

        Dispatch(session, input, "input", "Ada");
        Dispatch(session, textarea, "input", "Line one\nLine two");
        Dispatch(session, checkbox, "change", checkedValue: true);
        var update = Dispatch(session, select, "change", "Second");

        Assert.Equal("Ada", observedInput);
        Assert.Equal("Line one\nLine two", observedTextArea);
        Assert.True(observedChecked);
        Assert.Equal("Second", observedSelect);
        Assert.False(first.Selected);
        Assert.True(second.Selected);
        Assert.Contains("value=\"Ada\"", update.Export.BodyHtml);
        var document = new HtmlParser().ParseDocument(update.Export.BodyHtml);
        Assert.Equal("Line one\nLine two", document.QuerySelector("textarea")!.TextContent);
        Assert.Contains(" selected>Second</option>", update.Export.BodyHtml);
        Assert.Contains(" checked", update.Export.BodyHtml);
    }

    [Fact]
    public void HtmlRadioSynchronizesExclusiveStateAcrossDifferentParents()
    {
        var root = new HTMLDivElement();
        var firstParent = new HTMLDivElement();
        var secondParent = new HTMLDivElement();
        var first = new HTMLInputElement { Type = "radio", Name = "group", Checked = true };
        var second = new HTMLInputElement { Type = "radio", Name = "group" };
        var other = new HTMLInputElement { Type = "radio", Name = "other", Checked = true };
        second.AddEventListener("change", () => { });
        firstParent.AppendChild(first);
        secondParent.AppendChild(second);
        secondParent.AppendChild(other);
        root.AppendChild(firstParent);
        root.AppendChild(secondParent);
        using var session = new HtmlPageSession(root);

        Dispatch(session, second, "change", checkedValue: true);

        Assert.False(first.Checked);
        Assert.True(second.Checked);
        Assert.True(other.Checked);
    }

    [Fact]
    public void InvalidEventsDoNotMutateStateOrConsumeRevision()
    {
        var page = new ReactivePage();
        var unobserved = new HTMLDivElement();
        page.Children.Add(unobserved);
        using var session = new HtmlPageSession(page);
        var update = Dispatch(session, page.NameInput, "input", "Ada");

        Assert.Null(session.Dispatch(new HtmlPageEvent(0, page.NameInput.DebugId, "input", "Stale")));
        Assert.Null(session.Dispatch(new HtmlPageEvent(1, int.MaxValue, "click")));
        Assert.Null(session.Dispatch(new HtmlPageEvent(1, unobserved.DebugId, "click")));
        Assert.Null(session.Dispatch(new HtmlPageEvent(1, page.NameInput.DebugId, "keydown", "Unsupported")));
        Assert.Equal(update.Revision, session.Revision);
        Assert.Equal("Ada", page.Name.Value);
        Assert.Equal("Ada", page.NameInput.Value);
    }

    [Fact]
    public void DisabledControlsAndHtmlFieldsetDescendantsDoNotReceiveEvents()
    {
        var root = new View();
        var button = new Button { IsEnabled = false };
        var fieldset = new HTMLFieldSetElement();
        fieldset.SetAttribute("disabled", "");
        var input = new HTMLInputElement { Value = "initial" };
        var called = 0;
        button.AddEventListener("click", () => called++);
        input.AddEventListener("input", () => called++);
        fieldset.AppendChild(input);
        root.Children.Add(button);
        root.Children.Add(fieldset);
        using var session = new HtmlPageSession(root);

        Assert.Null(session.Dispatch(new HtmlPageEvent(0, button.DebugId, "click")));
        Assert.Null(session.Dispatch(new HtmlPageEvent(0, input.DebugId, "input", "blocked")));
        Assert.Equal(0, called);
        Assert.Equal(0, session.Revision);
        Assert.Equal("initial", input.Value);
    }

    [Fact]
    public void DispatchBubblesAndReportsPreventDefault()
    {
        var root = new View();
        var child = new SquareText("Click target");
        root.Children.Add(child);
        root.AddEventListener("click", e => e.PreventDefault());
        using var session = new HtmlPageSession(root);

        var update = Dispatch(session, child, " CLICK ");

        Assert.True(update.DefaultPrevented);
        Assert.Equal(1, update.Revision);
    }

    [Fact]
    public void DispatchHonorsStopPropagationWithoutPreventingDefault()
    {
        var root = new View();
        var child = new SquareText("Click target");
        var parentCalls = 0;
        root.Children.Add(child);
        root.AddEventListener("click", () => parentCalls++);
        child.AddEventListener("click", e => e.StopPropagation());
        using var session = new HtmlPageSession(root);

        var update = Dispatch(session, child, "click");

        Assert.Equal(0, parentCalls);
        Assert.False(update.DefaultPrevented);
        Assert.Equal(1, update.Revision);
    }

    [Fact]
    public void DisposeUnloadsAndReleasesBindingsGeneratedResourcesAndStoresOnce()
    {
        var page = new ReactivePage();
        var session = new HtmlPageSession(page);
        Dispatch(session, page.NameInput, "input", "Ada");

        session.Dispose();
        session.Dispose();
        page.Name.Value = "stale";

        Assert.False(page.IsAttached);
        Assert.False(page.IsLoaded);
        Assert.Equal(new[] { "attached", "loaded", "unloaded", "detached" }, page.Lifecycle);
        Assert.Equal(1, page.Resource.DisposeCount);
        Assert.Equal("Ada", page.NameOutput.TextContent);
        Assert.Throws<ObjectDisposedException>(() => page.Store!.Value);
        Assert.Throws<ObjectDisposedException>(() => session.Render());
        Assert.Null(session.Dispatch(new HtmlPageEvent(1, page.AddButton.DebugId, "click")));
    }

    [Fact]
    public void FailedLoadReleasesMountedResourcesAndStores()
    {
        var page = new ReactivePage { FailLoad = true };

        Assert.Throws<InvalidOperationException>(() => new HtmlPageSession(page));

        Assert.Equal(new[] { "attached", "loaded", "unloaded", "detached" }, page.Lifecycle);
        Assert.False(page.IsAttached);
        Assert.False(page.IsLoaded);
        Assert.Equal(1, page.Resource.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => page.Store!.Value);
    }

    private static HtmlPageUpdate Dispatch(HtmlPageSession session, Element element, string type,
        string? value = null, bool? checkedValue = null) =>
        Assert.IsType<HtmlPageUpdate>(session.Dispatch(
            new HtmlPageEvent(session.Revision, element.DebugId, type, value, checkedValue)));

    private sealed class ReactivePage : View
    {
        private bool _built;
        public ObservableValue<string> Name { get; } = new("initial");
        public ObservableValue<bool> Remembered { get; } = new(false);
        public ObservableValue<bool> ShowResult { get; } = new(false);
        public ObservableCollection<string> Items { get; } = [];
        public Input NameInput { get; } = new();
        public SquareText NameOutput { get; } = new();
        public Button AddButton { get; } = new("Add");
        public CheckBox CheckBox { get; } = new();
        public TrackedResource Resource { get; } = new();
        public List<string> Lifecycle { get; } = [];
        public Store<int>? Store { get; private set; }
        public int BuildCount { get; private set; }
        public bool FailLoad { get; init; }

        public override void BuildElementTree()
        {
            if (_built) return;
            _built = true;
            BuildCount++;
            Style.Set("padding", "8px");
            NameInput.BindProperty("Value", Name);
            NameInput.AddEventListener("input", () => Name.Value = NameInput.Value);
            NameOutput.BindProperty("TextContent", Name);
            CheckBox.BindProperty("IsChecked", Remembered);
            CheckBox.AddEventListener("change", () => Remembered.Value = CheckBox.IsChecked);
            AddButton.AddEventListener("click", () =>
            {
                ShowResult.Value = true;
                Items.Add("Item " + Name.Value);
            });
            Children.Add(NameInput);
            Children.Add(NameOutput);
            Children.Add(AddButton);
            Children.Add(CheckBox);
            var show = new ShowNode(ShowResult, () => new SquareText("Added " + Name.Value));
            RegisterGeneratedResource(show);
            show.AttachTo(this);
            var loop = ForNode.Create(Items, item => new SquareText(item));
            RegisterGeneratedResource(loop);
            loop.AttachTo(this);
            RegisterGeneratedResource(Resource);
            Store = Stores.Add(0);
        }

        protected override void OnAttachedCore() => Lifecycle.Add("attached");
        protected override void OnLoadedCore()
        {
            Lifecycle.Add("loaded");
            if (FailLoad) throw new InvalidOperationException("Load failed.");
        }
        protected override void OnUnloadedCore() => Lifecycle.Add("unloaded");
        protected override void OnDetachedCore() => Lifecycle.Add("detached");
    }

    private sealed class TrackedResource : IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }
}
