using System;
using System.Reflection;
using Square.Backends;
using Square.Controls;
using Square.CSS.Engine;
using Square.CSS.Tokenizer;
using Square.Events;
using Square.Graphics;
using Square.Hosting;
using Square.Platform;
using Square.Runtime.State;
using Square.Rendering;
using Square.UI;
using Square.UI.Svg;
using Square.Html;
using Xunit;

namespace Square.UI.Tests;

public class DocumentTests
{
    private static bool IsRenderRequested(DesktopApplication application)
    {
        var field = typeof(DesktopApplication).GetField(
            "_renderRequested",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<bool>(field!.GetValue(application));
    }

    private static void ClearRenderRequest(DesktopApplication application)
    {
        var field = typeof(DesktopApplication).GetField(
            "_renderRequested",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(application, false);
    }

    private static void InvokeHandleMouse(
        DesktopApplication application,
        Square.Graphics.Point point,
        MouseAction action,
        MouseButton button = MouseButton.Left)
    {
        var method = typeof(DesktopApplication).GetMethod(
            "HandleMouse",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method!.Invoke(application, [point, action, button]);
    }

    private static void SetPrivateField<T>(DesktopApplication application, string name, T value)
    {
        var field = typeof(DesktopApplication).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(application, value);
    }

    private static T? GetPrivateField<T>(DesktopApplication application, string name)
    {
        var field = typeof(DesktopApplication).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return (T?)field!.GetValue(application);
    }

    private static bool HasVisualInvalidation(Element element)
    {
        var method = typeof(DesktopApplication).GetMethod(
            "HasVisualInvalidation",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(method);
        return Assert.IsType<bool>(method!.Invoke(null, [element]));
    }

    [Theory]
    [InlineData(885f, 943f, 885.3333f, 942.6667f, true)]
    [InlineData(885f, 943f, 887f, 943f, false)]
    public void LayoutSizeComparisonAllowsSubpixelDpiRounding(
        float actualWidth, float actualHeight, float requestedWidth, float requestedHeight, bool expected)
    {
        var method = typeof(DesktopApplication).GetMethod(
            "AreLayoutSizesEquivalent",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);

        Assert.NotNull(method);
        Assert.Equal(expected, method!.Invoke(null,
            [new Square.Graphics.Size(actualWidth, actualHeight), new Square.Graphics.Size(requestedWidth, requestedHeight)]));
    }

    public DocumentTests()
    {
        ControlRegistration.RegisterDefaults();
    }

    [Fact]
    public void UIDocumentHasReadonlyShell()
    {
        var doc = new UIDocument();

        Assert.Same(doc.Ui, doc.DocumentElement);
        Assert.Equal("UI", doc.DocumentElement.TagName);
        Assert.Equal("Head", doc.Head.TagName);
        Assert.Equal("Body", doc.Body.TagName);
        Assert.Contains(doc.Head, doc.Ui.Children);
        Assert.Contains(doc.Body, doc.Ui.Children);
        Assert.Same(doc, doc.Body.OwnerDocument);
    }

    [Fact]
    public void FontIconUsesRequestedFamilyAndGlyph()
    {
        var icon = new FontIcon("Product Icons", "\uE000");

        Assert.Equal("\uE000", icon.Glyph);
        Assert.Equal("\uE000", icon.TextContent);
        Assert.Equal("Product Icons", icon.FontFamily);
        Assert.Equal("'Product Icons'", icon.Style.Get("font-family"));
        Assert.Equal("400", icon.Style.Get("font-weight"));
        Assert.Equal("normal", icon.Style.Get("font-style"));
        Assert.Equal("none", icon.Style.Get("user-select"));

        icon.Glyph = "\uE001";

        Assert.Equal("\uE001", icon.TextContent);
    }

    [Fact]
    public void SplitterTracksDragAndRaisesInputAndChange()
    {
        var splitter = new Splitter { Value = 300, Minimum = 240, Maximum = 420 };
        var inputCount = 0;
        var changeCount = 0;
        splitter.AddEventListener("input", () => inputCount++);
        splitter.AddEventListener("change", () => changeCount++);

        splitter.HandlePointerDown(new Square.Graphics.Point(100, 0));
        splitter.HandlePointerMove(new Square.Graphics.Point(170, 0));
        splitter.HandlePointerUp(new Square.Graphics.Point(200, 0));

        Assert.Equal(400, splitter.Value);
        Assert.Equal(2, inputCount);
        Assert.Equal(1, changeCount);
    }

    [Fact]
    public void SplitterReadsIntegerPropertiesAsFloatValues()
    {
        var splitter = new Splitter();
        splitter.SetProperty("Value", 320);
        splitter.SetProperty("Minimum", 250);
        splitter.SetProperty("Maximum", 390);

        Assert.Equal(320, splitter.Value);
        Assert.Equal(250, splitter.Minimum);
        Assert.Equal(390, splitter.Maximum);

        splitter.HandlePointerDown(new Square.Graphics.Point(450, 550));
        splitter.HandlePointerMove(new Square.Graphics.Point(500, 550));

        Assert.Equal(370, splitter.Value);
    }

    [Fact]
    public void SplitContainerResizesPanesOnSplitterDrag()
    {
        var root = new View();
        root.Style.Set("display", "flex");
        root.Style.Set("flex-direction", "row");
        var container = new SplitContainer { Value = 300, Minimum = 200, Maximum = 500, SplitterThickness = 8 };
        root.Children.Add(container);

        Layout(root, new Size(800, 600));

        Assert.Equal(300, container.First.Geometry.Width, precision: 1);
        Assert.Equal(8, container.Splitter.Geometry.Width, precision: 1);
        // 面板各向分隔条延伸一半厚度（4px），在接缝处无缝衔接；
        // Second 延伸到分隔条区域，宽度 = 容器 - First。
        Assert.Equal(800 - 300, container.Second.Geometry.Width, precision: 1);
        Assert.Equal(container.First.Geometry.Right, container.Second.Geometry.X, precision: 1);
        Assert.Equal(container.Splitter.Geometry.X, container.First.Geometry.Right - 4, precision: 1);
        Assert.Equal(container.Splitter.Geometry.Right, container.Second.Geometry.X + 4, precision: 1);

        container.Splitter.HandlePointerDown(new Square.Graphics.Point(400, 300));
        container.Splitter.HandlePointerMove(new Square.Graphics.Point(450, 300));
        container.Splitter.HandlePointerUp(new Square.Graphics.Point(450, 300));

        Assert.Equal(350, container.Value);

        Layout(root, new Size(800, 600));

        Assert.Equal(350, container.First.Geometry.Width, precision: 1);
        Assert.Equal(800 - 350, container.Second.Geometry.Width, precision: 1);
        Assert.Equal(container.First.Geometry.Right, container.Second.Geometry.X, precision: 1);
        Assert.Equal(container.Splitter.Geometry.X, container.First.Geometry.Right - 4, precision: 1);
        Assert.Equal(container.Splitter.Geometry.Right, container.Second.Geometry.X + 4, precision: 1);
    }

    [Fact]
    public void SplitContainerKeepsSplitterValueWhenMaximumIsSetAfterValue()
    {
        var root = new View();
        root.Style.Set("display", "flex");
        var container = new SplitContainer
        {
            Value = 780,
            Minimum = 480,
            Maximum = 980,
            SplitterThickness = 1
        };
        root.Children.Add(container);

        Layout(root, new Size(1280, 760));

        Assert.Equal(780, container.Value);
        Assert.Equal(780, container.Splitter.Value);
        Assert.Equal(780, container.First.Geometry.Width, precision: 1);

        container.Splitter.HandlePointerDown(new Point(780, 100));
        container.Splitter.HandlePointerMove(new Point(790, 100));

        Assert.Equal(790, container.Value);
        Assert.Equal(790, container.Splitter.Value);
    }

    [Fact]
    public void SplitContainerNonSeamlessLeavesVisibleGapBetweenPanes()
    {
        var root = new View();
        root.Style.Set("display", "flex");
        root.Style.Set("flex-direction", "row");
        var container = new SplitContainer { Value = 300, Minimum = 200, Maximum = 500, SplitterThickness = 8, IsSeamless = false };
        root.Children.Add(container);

        Layout(root, new Size(800, 600));

        // 有缝模式：分隔条独立显示在面板之间（First 右缘 = Splitter 左缘）。
        Assert.Equal(300, container.First.Geometry.Width, precision: 1);
        Assert.Equal(8, container.Splitter.Geometry.Width, precision: 1);
        Assert.Equal(800 - 300 - 8, container.Second.Geometry.Width, precision: 1);
        Assert.Equal(container.First.Geometry.Right, container.Splitter.Geometry.X, precision: 1);
        Assert.Equal(container.Splitter.Geometry.Right, container.Second.Geometry.X, precision: 1);

        // 切换为无缝：面板延伸覆盖分隔条，接缝闭合。
        container.IsSeamless = true;
        Layout(root, new Size(800, 600));

        Assert.Equal(container.First.Geometry.Right, container.Second.Geometry.X, precision: 1);
        Assert.Equal(container.Splitter.Geometry.X, container.First.Geometry.Right - 4, precision: 1);

        // 切回有缝：恢复间隙。
        container.IsSeamless = false;
        Layout(root, new Size(800, 600));

        Assert.Equal(container.First.Geometry.Right, container.Splitter.Geometry.X, precision: 1);
    }

    [Fact]
    public void SplitContainerHorizontalModeAdjustsHeights()
    {
        var root = new View();
        root.Style.Set("display", "flex");
        root.Style.Set("flex-direction", "column");
        var container = new SplitContainer { IsVertical = false, Value = 200, Minimum = 100, Maximum = 400, SplitterThickness = 6 };
        root.Children.Add(container);

        Layout(root, new Size(600, 500));

        Assert.Equal(200, container.First.Geometry.Height, precision: 1);
        Assert.Equal(500 - 200, container.Second.Geometry.Height, precision: 1);
        Assert.Equal(container.First.Geometry.Bottom, container.Second.Geometry.Y, precision: 1);

        container.Splitter.HandlePointerDown(new Square.Graphics.Point(300, 300));
        container.Splitter.HandlePointerMove(new Square.Graphics.Point(300, 350));
        container.Splitter.HandlePointerUp(new Square.Graphics.Point(300, 350));

        Assert.Equal(250, container.Value);

        Layout(root, new Size(600, 500));

        Assert.Equal(250, container.First.Geometry.Height, precision: 1);
        Assert.Equal(500 - 250, container.Second.Geometry.Height, precision: 1);
        Assert.Equal(container.First.Geometry.Bottom, container.Second.Geometry.Y, precision: 1);
    }

    [Theory]
    [InlineData(true, true, 1f)]
    [InlineData(true, true, 8f)]
    [InlineData(true, true, 16f)]
    [InlineData(true, false, 1f)]
    [InlineData(true, false, 8f)]
    [InlineData(true, false, 16f)]
    [InlineData(false, true, 1f)]
    [InlineData(false, true, 8f)]
    [InlineData(false, true, 16f)]
    [InlineData(false, false, 1f)]
    [InlineData(false, false, 8f)]
    [InlineData(false, false, 16f)]
    public void SplitContainerPaneChildrenStartAtTheirPaneContentOrigins(
        bool isVertical, bool isSeamless, float splitterThickness)
    {
        var firstContent = new View();
        firstContent.Style.Set("width", "40px");
        firstContent.Style.Set("height", "24px");
        var secondContent = new View();
        secondContent.Style.Set("width", "52px");
        secondContent.Style.Set("height", "28px");
        var container = new SplitContainer
        {
            Value = 180,
            Minimum = 100,
            Maximum = 300,
            SplitterThickness = splitterThickness,
            IsVertical = isVertical,
            IsSeamless = isSeamless
        };
        container.First.Children.Add(firstContent);
        container.Second.Children.Add(secondContent);

        var layout = new LayoutEngine();
        layout.Measure(container, new Size(640, 420));
        layout.Arrange(container, new Rect(37, 53, 640, 420));

        Assert.Equal(3, container.Children.Count);
        Assert.Same(container.First, container.Children[0]);
        Assert.Same(container.Splitter, container.Children[1]);
        Assert.Same(container.Second, container.Children[2]);
        Assert.Equal(37, container.Geometry.X, precision: 1);
        Assert.Equal(53, container.Geometry.Y, precision: 1);
        if (isVertical)
        {
            var paneGap = container.Second.Geometry.X - container.First.Geometry.Right;
            Assert.InRange(Math.Abs(paneGap - (isSeamless ? 0 : splitterThickness)), 0, 0.5f);
        }
        else
        {
            var paneGap = container.Second.Geometry.Y - container.First.Geometry.Bottom;
            Assert.InRange(Math.Abs(paneGap - (isSeamless ? 0 : splitterThickness)), 0, 0.5f);
        }
        Assert.InRange(Math.Abs(firstContent.Geometry.X - container.First.Geometry.X), 0, 0.5f);
        Assert.InRange(Math.Abs(firstContent.Geometry.Y - container.First.Geometry.Y), 0, 0.5f);
        Assert.InRange(Math.Abs(secondContent.Geometry.X - container.Second.Geometry.X), 0, 0.5f);
        Assert.InRange(Math.Abs(secondContent.Geometry.Y - container.Second.Geometry.Y), 0, 0.5f);
    }

    [Fact]
    public void GeneratedSplitContainerSlotsRemainUnderTheirPanes()
    {
        var page = new Square.Sample.Components.SplitterSamplesPage();

        page.BuildElementTree();

        var container = Assert.Single(page.QueryAll<SplitContainer>());
        Assert.Equal(3, container.Children.Count);
        var firstContent = Assert.Single(container.First.Children);
        var secondContent = Assert.Single(container.Second.Children);
        Assert.True(firstContent.ClassList.Contains("panel-left"));
        Assert.True(secondContent.ClassList.Contains("panel-right"));
        Assert.Same(container.First, firstContent.Parent);
        Assert.Same(container.Second, secondContent.Parent);
    }

    [Fact]
    public void SplitContainerRegistersFromElementRegistry()
    {
        var document = new UIDocument(ElementRegistry.SquareNamespaceUri);
        var container = Assert.IsType<SplitContainer>(document.CreateElement("SplitContainer"));
        Assert.NotNull(container.First);
        Assert.NotNull(container.Second);
        Assert.NotNull(container.Splitter);
        Assert.Equal(3, container.Children.Count);
    }

    private static void Layout(View root, Size size)
    {
        var layout = new LayoutEngine();
        layout.Measure(root, size);
        layout.Arrange(root, new Rect(0, 0, size.Width, size.Height));
    }

    [Fact]
    public void ReversedSplitterClampsValue()
    {
        var splitter = new Splitter
        {
            Value = 320,
            Minimum = 260,
            Maximum = 400,
            IsReversed = true
        };

        splitter.HandlePointerDown(new Square.Graphics.Point(100, 0));
        splitter.HandlePointerMove(new Square.Graphics.Point(200, 0));

        Assert.Equal(260, splitter.Value);
    }

    [Fact]
    public void SplitterDoesNotRaiseInputWhenClampedValueDoesNotChange()
    {
        var splitter = new Splitter { Value = 240, Minimum = 240, Maximum = 420 };
        var inputCount = 0;
        splitter.AddEventListener("input", () => inputCount++);

        splitter.HandlePointerDown(new Square.Graphics.Point(100, 0));
        splitter.HandlePointerMove(new Square.Graphics.Point(20, 0));
        splitter.HandlePointerMove(new Square.Graphics.Point(10, 0));

        Assert.Equal(240, splitter.Value);
        Assert.Equal(0, inputCount);
    }

    [Fact]
    public void DesktopApplicationCoalescesSplitterMovesUntilRender()
    {
        var window = new AppWindow("Splitter");
        var splitter = new Splitter { Value = 300, Minimum = 240, Maximum = 420 };
        window.Load(splitter);
        var application = new DesktopApplication(window);
        SetPrivateField<IPlatformHost>(application, "_host", new SplitterTestHost());
        SetPrivateField(application, "_draggingSplitter", splitter);
        splitter.HandlePointerDown(new Square.Graphics.Point(100, 0));

        InvokeHandleMouse(application, new Square.Graphics.Point(120, 0), MouseAction.Move);
        InvokeHandleMouse(application, new Square.Graphics.Point(170, 0), MouseAction.Move);

        Assert.Equal(300, splitter.Value);
        Assert.Equal(new Square.Graphics.Point(170, 0),
            GetPrivateField<Square.Graphics.Point?>(application, "_pendingSplitterPoint"));
        Assert.True(IsRenderRequested(application));

        var flush = typeof(DesktopApplication).GetMethod(
            "FlushPendingSplitterMove",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(flush);
        flush!.Invoke(application, null);

        Assert.Equal(370, splitter.Value);
        Assert.Null(GetPrivateField<Square.Graphics.Point?>(application, "_pendingSplitterPoint"));
        SetPrivateField<IPlatformHost?>(application, "_host", null);
    }

    [Fact]
    public void DesktopApplicationBlurRefocusKeepsOnlyOldTargetFocused()
    {
        var window = new AppWindow("Focus");
        var root = new View();
        var oldInput = new Input();
        var newInput = new Input();
        root.Children.Add(oldInput);
        root.Children.Add(newInput);
        window.Load(root);
        var application = new DesktopApplication(window);
        SetPrivateField<IPlatformHost>(application, "_host", new SplitterTestHost());
        var updateFocus = typeof(DesktopApplication).GetMethod(
            "UpdateFocus", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(updateFocus);
        updateFocus!.Invoke(application, [oldInput, new Square.Graphics.Point(0, 0), false]);
        Assert.True(oldInput.IsFocused);
        oldInput.AddEventListener("blur", oldInput.Focus);

        updateFocus!.Invoke(application, [newInput, new Square.Graphics.Point(0, 0), false]);

        Assert.True(oldInput.IsFocused);
        Assert.False(newInput.IsFocused);
        SetPrivateField<IPlatformHost?>(application, "_host", null);
    }

    [Fact]
    public void DesktopApplicationReattemptsFocusAfterTargetUnfocusesInFocusHandler()
    {
        var window = new AppWindow("Focus");
        var input = new Input();
        window.Load(input);
        var application = new DesktopApplication(window);
        SetPrivateField<IPlatformHost>(application, "_host", new SplitterTestHost());
        var focusCalls = 0;
        input.AddEventListener("focus", () =>
        {
            focusCalls++;
            input.Unfocus();
        });
        var updateFocus = typeof(DesktopApplication).GetMethod(
            "UpdateFocus", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(updateFocus);

        updateFocus!.Invoke(application, [input, new Square.Graphics.Point(0, 0), false]);
        updateFocus.Invoke(application, [input, new Square.Graphics.Point(0, 0), false]);

        Assert.False(input.IsFocused);
        Assert.Equal(2, focusCalls);
        SetPrivateField<IPlatformHost?>(application, "_host", null);
    }

    [Fact]
    public void BodyHostsApplicationContent()
    {
        var doc = new UIDocument();
        var view = new View();
        doc.Body.Children.Add(view);

        Assert.Same(doc.Body, view.Parent);
        Assert.Same(doc, view.OwnerDocument);
        Assert.Same(doc.Context.Reconciler, view.Reconciler);
        Assert.Same(doc.Context.Stores, view.Stores);
    }

    [Fact]
    public void DocumentsOwnIndependentUiContexts()
    {
        var first = new UIDocument();
        var second = new UIDocument();

        Assert.NotSame(first.Context.Dispatcher, second.Context.Dispatcher);
        Assert.NotSame(first.Context.Reconciler, second.Context.Reconciler);
        Assert.NotSame(first.Context.Stores, second.Context.Stores);
    }

    [Fact]
    public void DesktopApplicationExposesWindowToDocumentAndElements()
    {
        var window = new AppWindow("Initial", 800, 600);
        var content = new View();
        window.Load(content);
        var application = new DesktopApplication(window);

        Assert.Same(application.MainWindow, content.AppWindow);
        Assert.Same(application.MainWindow, content.AppWindow);
        Assert.Equal("Initial", application.MainWindow.Title);

        application.MainWindow.Title = "Updated";

        Assert.Equal("Updated", window.Document.Title);
    }

    [Fact]
    public void DesktopApplicationShowsTooltipForHoveredElement()
    {
        var window = new AppWindow("Tooltip", 320, 200);
        var root = new View { Geometry = new Square.Graphics.Rect(0, 0, 320, 200) };
        var button = new Button("Icon")
        {
            Tooltip = "按钮提示",
            Geometry = new Square.Graphics.Rect(10, 10, 80, 30)
        };
        root.Children.Add(button);
        window.Load(root);
        var application = new DesktopApplication(window);
        SetPrivateField<IPlatformHost>(application, "_host", new SplitterTestHost());
        window.WindowDocument.Build();
        GetPrivateField<DisplayTree>(application, "_displayTree")!.BuildFrom(application.Document.DocumentElement);

        InvokeHandleMouse(application, new Square.Graphics.Point(20, 20), MouseAction.Move);

        var tooltip = GetPrivateField<Popup>(application, "_tooltipPopup");
        Assert.NotNull(tooltip);
        Assert.True(tooltip!.IsOpen);
        Assert.Same(button, tooltip.Anchor);
        Assert.Equal("按钮提示", Assert.IsType<Square.Controls.Text>(Assert.Single(tooltip.Children)).TextContent);

        InvokeHandleMouse(application, new Square.Graphics.Point(200, 150), MouseAction.Move);

        Assert.False(tooltip.IsOpen);
        SetPrivateField<IPlatformHost?>(application, "_host", null);
    }

    [Fact]
    public void PointerCaptureRoutesMoveAndUpToTheCapturedElement()
    {
        var window = new AppWindow("Pointer capture", 320, 200);
        var root = new View { Geometry = new Square.Graphics.Rect(0, 0, 320, 200) };
        var target = new View { Geometry = new Square.Graphics.Rect(10, 10, 120, 60) };
        var outside = new View { Geometry = new Square.Graphics.Rect(200, 120, 100, 60) };
        root.Children.Add(target);
        root.Children.Add(outside);
        window.Load(root);
        var application = new DesktopApplication(window);
        SetPrivateField<IPlatformHost>(application, "_host", new SplitterTestHost());
        window.WindowDocument.Build();
        GetPrivateField<DisplayTree>(application, "_displayTree")!.BuildFrom(application.Document.DocumentElement);
        var moves = 0;
        var ups = 0;
        var outsideMoves = 0;
        target.AddEventListener(StandardEvents.PointerDown, e => target.SetPointerCapture(((PointerEvent)e).PointerId));
        target.AddEventListener(StandardEvents.PointerMove, _ => moves++);
        target.AddEventListener(StandardEvents.PointerUp, _ => ups++);
        outside.AddEventListener(StandardEvents.PointerMove, _ => outsideMoves++);

        InvokeHandleMouse(application, new Square.Graphics.Point(20, 20), MouseAction.Down);
        InvokeHandleMouse(application, new Square.Graphics.Point(240, 150), MouseAction.Move);
        InvokeHandleMouse(application, new Square.Graphics.Point(240, 150), MouseAction.Up);

        Assert.Equal(1, moves);
        Assert.Equal(1, ups);
        Assert.Equal(0, outsideMoves);
        Assert.False(target.HasPointerCapture(0));
        SetPrivateField<IPlatformHost?>(application, "_host", null);
    }

    [Fact]
    public void MouseHostEventsCarryClientCoordinatesInPointerEvents()
    {
        var window = new AppWindow("Pointer coordinates", 320, 200);
        var root = new View { Geometry = new Square.Graphics.Rect(0, 0, 320, 200) };
        var target = new View { Geometry = new Square.Graphics.Rect(10, 10, 120, 60) };
        root.Children.Add(target);
        window.Load(root);
        var application = new DesktopApplication(window);
        SetPrivateField<IPlatformHost>(application, "_host", new SplitterTestHost());
        window.WindowDocument.Build();
        GetPrivateField<DisplayTree>(application, "_displayTree")!.BuildFrom(application.Document.DocumentElement);
        var events = new List<PointerEvent>();
        target.AddEventListener(StandardEvents.PointerDown, e => events.Add((PointerEvent)e));
        target.AddEventListener(StandardEvents.PointerMove, e => events.Add((PointerEvent)e));
        target.AddEventListener(StandardEvents.PointerUp, e => events.Add((PointerEvent)e));

        InvokeHandleMouse(application, new Square.Graphics.Point(20, 25), MouseAction.Move, MouseButton.None);
        InvokeHandleMouse(application, new Square.Graphics.Point(25, 30), MouseAction.Down);
        InvokeHandleMouse(application, new Square.Graphics.Point(26, 31), MouseAction.Up);

        Assert.Equal(3, events.Count);
        Assert.Equal(new[] { 20f, 25f, 26f }, events.Select(e => e.ClientX).ToArray());
        Assert.Equal(new[] { 25f, 30f, 31f }, events.Select(e => e.ClientY).ToArray());
        Assert.All(events, e => Assert.Equal(Square.Platform.PointerDeviceKind.Mouse, e.PointerType));
        SetPrivateField<IPlatformHost?>(application, "_host", null);
    }

    [Fact]
    public async Task DevToolsPointerInjectionCarriesPayloadCoordinates()
    {
        var window = new AppWindow("Injected pointer coordinates", 320, 200);
        var root = new View { Geometry = new Square.Graphics.Rect(0, 0, 320, 200) };
        var target = new View { Geometry = new Square.Graphics.Rect(10, 10, 120, 60) };
        root.Children.Add(target);
        window.Load(root);
        var application = new DesktopApplication(window);
        SetPrivateField<IPlatformHost>(application, "_host", new SplitterTestHost());
        window.WindowDocument.Build();
        GetPrivateField<DisplayTree>(application, "_displayTree")!.BuildFrom(application.Document.DocumentElement);
        var events = new List<PointerEvent>();
        target.AddEventListener(StandardEvents.PointerDown, e => events.Add((PointerEvent)e));

        var injection = application.InjectPointerAsync(
            new DevToolsPointerInput(new Square.Graphics.Point(42, 33), MouseAction.Down));
        application.Dispatcher.Run();
        await injection;

        var pointer = Assert.Single(events);
        Assert.Equal(42f, pointer.ClientX);
        Assert.Equal(33f, pointer.ClientY);
        SetPrivateField<IPlatformHost?>(application, "_host", null);
    }

    [Fact]
    public void MouseMoveWithoutTooltipRequestsFrameOnlyWhenTooltipStateChanges()
    {
        var window = new AppWindow("No tooltip", 320, 200);
        var root = new View { Geometry = new Square.Graphics.Rect(0, 0, 320, 200) };
        var button = new Button("Button")
        {
            Tooltip = "Button tooltip",
            Geometry = new Square.Graphics.Rect(10, 10, 80, 30)
        };
        root.Children.Add(button);
        window.Load(root);
        var application = new DesktopApplication(window);
        SetPrivateField<IPlatformHost>(application, "_host", new SplitterTestHost());
        window.WindowDocument.Build();
        GetPrivateField<DisplayTree>(application, "_displayTree")!.BuildFrom(application.Document.DocumentElement);
        var tooltipPoint = new Square.Graphics.Point(20, 20);
        var plainPoint = new Square.Graphics.Point(200, 150);

        InvokeHandleMouse(application, plainPoint, MouseAction.Move, MouseButton.None);
        ClearRenderRequest(application);
        InvokeHandleMouse(application, plainPoint, MouseAction.Move, MouseButton.None);
        Assert.False(IsRenderRequested(application));

        InvokeHandleMouse(application, tooltipPoint, MouseAction.Move, MouseButton.None);
        InvokeHandleMouse(application, plainPoint, MouseAction.Move, MouseButton.None);
        ClearRenderRequest(application);
        InvokeHandleMouse(application, plainPoint, MouseAction.Move, MouseButton.None);
        Assert.False(IsRenderRequested(application));
        SetPrivateField<IPlatformHost?>(application, "_host", null);
    }

    [Fact]
    public void PopupAnchorBoundsFollowScrolledAncestor()
    {
        var scroll = new ScrollViewer
        {
            Geometry = new Square.Graphics.Rect(0, 0, 200, 100)
        };
        scroll.SetScrollContentSize(new Square.Graphics.Size(200, 300));
        scroll.ScrollTop = 60;
        var anchor = new Button("Icon")
        {
            Geometry = new Square.Graphics.Rect(20, 120, 30, 30)
        };
        scroll.Children.Add(anchor);
        var popup = new Popup
        {
            Anchor = anchor,
            Geometry = new Square.Graphics.Rect(0, 0, 80, 20),
            VerticalOffset = 4
        };

        var bounds = popup.PopupBounds;

        Assert.Equal(20, bounds.X);
        Assert.Equal(94, bounds.Y);
    }

    [Fact]
    public void AttachedLayoutInvalidationRequestsApplicationFrame()
    {
        var window = new AppWindow("Layout");
        var root = new View();
        var text = new Square.Controls.Text("Initial");
        root.Children.Add(text);
        window.Load(root);
        var application = new DesktopApplication(window);
        window.WindowDocument.Build();
        ClearRenderRequest(application);

        text.TextContent = "Updated";

        Assert.True(root.IsLayoutDirty);
        Assert.True(IsRenderRequested(application));
    }

    [Fact]
    public void AttachedPaintInvalidationRequestsApplicationFrame()
    {
        var window = new AppWindow("Paint");
        var view = new View();
        window.Load(view);
        var application = new DesktopApplication(window);
        window.WindowDocument.Build();
        ClearRenderRequest(application);

        view.InvalidatePaint();

        Assert.True(view.NeedsPaint);
        Assert.True(IsRenderRequested(application));
    }

    [Fact]
    public void RightMouseUpDispatchesContextMenuWithClientCoordinates()
    {
        var window = new AppWindow("Context menu", 200, 100);
        var target = new View { Geometry = new Square.Graphics.Rect(0, 0, 200, 100) };
        window.Load(target);
        var application = new DesktopApplication(window);
        SetPrivateField<IPlatformHost>(application, "_host", new SplitterTestHost());
        Assert.IsType<DisplayTree>(GetPrivateField<DisplayTree>(application, "_displayTree")).BuildFrom(target);
        PointerEvent? received = null;
        target.AddEventListener<PointerEvent>(StandardEvents.ContextMenu, e => received = e);

        InvokeHandleMouse(application, new Square.Graphics.Point(32, 18), MouseAction.Up, MouseButton.Right);

        Assert.NotNull(received);
        Assert.Equal(32, received.ClientX);
        Assert.Equal(18, received.ClientY);
        Assert.Equal(2, received.Button);
        Assert.True(received.IsTrusted);
    }

    [Fact]
    public void InvalidationBeforeApplicationBindingDoesNotThrow()
    {
        var window = new AppWindow("Before binding");
        var text = new Square.Controls.Text("Initial");
        window.Load(text);

        var exception = Record.Exception(() => text.TextContent = "Updated");

        Assert.Null(exception);
        Assert.True(text.IsLayoutDirty);
    }

    [Fact]
    public void HiddenDirtySubtreeDoesNotCountAsVisualWork()
    {
        var root = new View();
        var hidden = new View { IsVisible = false };
        hidden.Children.Add(new Square.Controls.Text("hidden"));
        root.Children.Add(hidden);
        root.ClearLayoutDirty();
        root.ClearPaintDirty();

        Assert.True(hidden.IsLayoutDirty);
        Assert.True(hidden.NeedsPaint);
        Assert.False(HasVisualInvalidation(root));
    }

    [Fact]
    public void DisplayNoneDirtySubtreeDoesNotCountAsVisualWork()
    {
        var root = new View();
        var hidden = new View();
        hidden.Style.Set("display", "none");
        hidden.Children.Add(new Square.Controls.Text("hidden"));
        root.Children.Add(hidden);
        root.ClearLayoutDirty();
        root.ClearPaintDirty();

        Assert.True(hidden.IsLayoutDirty);
        Assert.True(hidden.NeedsPaint);
        Assert.False(HasVisualInvalidation(root));
    }

    [Fact]
    public void HtmlSidecarAttachmentAndReplacementAdvanceDocumentStructureRevision()
    {
        var document = new UIDocument();
        var host = new HTMLInputElement();
        document.Body.Children.Add(host);
        var root = document.DocumentElement;
        var revision = root.StructureRevision;

        host.Measure(new Size(200, 40));

        var original = Assert.IsType<Input>(Assert.Single(host.VisualSidecars));
        Assert.True(root.StructureRevision > revision);
        Assert.Same(host, original.VisualParent);
        Assert.Empty(host.ChildNodes);

        host.Type = "checkbox";
        revision = root.StructureRevision;

        host.Measure(new Size(200, 40));

        var replacement = Assert.IsType<CheckBox>(Assert.Single(host.VisualSidecars));
        Assert.True(root.StructureRevision > revision);
        Assert.Null(original.VisualParent);
        Assert.Null(original.ParentNode);
        Assert.Same(host, replacement.VisualParent);
        Assert.Empty(host.ChildNodes);
    }

    [Theory]
    [InlineData(ElementInvalidation.Paint)]
    [InlineData(ElementInvalidation.Composite)]
    public void HtmlSidecarVisualInvalidationCountsAsDocumentVisualWork(ElementInvalidation invalidation)
    {
        var root = new View();
        var host = new HTMLInputElement { Type = "checkbox" };
        root.Children.Add(host);
        host.Measure(new Size(200, 40));
        var sidecar = Assert.IsType<CheckBox>(Assert.Single(host.VisualSidecars));
        foreach (var element in new Element[] { root, host, sidecar })
        {
            element.ClearLayoutDirty();
            element.ClearPaintDirty();
            element.ClearCompositeDirty();
        }
        Assert.False(HasVisualInvalidation(root));

        sidecar.Invalidate(invalidation);

        Assert.False(root.NeedsPaint);
        Assert.False(host.NeedsPaint);
        Assert.True(HasVisualInvalidation(root));
    }

    [Fact]
    public void AppWindowOwnsContentAndReplacesItBeforeRun()
    {
        var window = new AppWindow("Window", 640, 480);
        var first = new View();
        var second = new Button();

        window.Load(first);
        window.Load(second);

        Assert.Same(second, window.Content);
        Assert.Null(first.Parent);
        Assert.Same(window.Document, second.OwnerDocument);
        Assert.Same(window, second.AppWindow);
        Assert.Equal(new Square.Graphics.Size(640, 480), window.ClientSize);
        Assert.Equal(IntPtr.Zero, window.NativeWindow);
    }

    [Fact]
    public void AppWindowLoadsMultipleGlobalCssSourcesInOrder()
    {
        var window = new AppWindow("Styles");
        var button = new Button("Styled");
        window.Load(button);
        window.LoadGlobalCssText(
            "Button { color: red; background: white; }",
            "Button { color: blue; }");

        ApplyWindowStyles(window);

        Assert.Equal("blue", button.Style.Get("color"));
        Assert.Equal("white", button.Style.Get("background"));
        CssStyleReconciler.UnregisterScopesForTree(window.WindowDocument.DocumentElement);
    }

    [Fact]
    public void ModalChildWindowInheritsOwnerGlobalAndUserAgentStyles()
    {
        var owner = new AppWindow("Owner");
        owner.Load(new View());
        owner.LoadGlobalCssText(".modal-control { color: #123456; }");
        var host = new SplitterTestHost();
        owner.Attach(host);
        var button = new Button("Modal");
        button.SetProperty("class", "modal-control");

        try
        {
            var createChild = typeof(AppWindow).GetMethod(
                "CreateChildWindow",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(createChild);
            var child = Assert.IsType<AppWindow>(createChild!.Invoke(owner, [button, null, null, true]));

            ApplyWindowStyles(child);

            Assert.Equal("auto", button.Style.Get("appearance"));
            Assert.Equal("#123456", button.Style.Get("color"));
            Assert.Single(child.Document.StyleSheets);
            CssStyleReconciler.UnregisterScopesForTree(child.WindowDocument.DocumentElement);
        }
        finally
        {
            owner.Detach(host);
        }
    }

    [Fact]
    public void AppWindowLoadsMultipleGlobalCssFilesRelativeToApplicationDirectory()
    {
        var window = new AppWindow("Styles");
        var button = new Button("Styled");
        window.Load(button);

        window.LoadGlobalCss("global-base.css", "global-overrides.css");
        ApplyWindowStyles(window);

        Assert.Equal("18px", button.Style.Get("font-size"));
        Assert.Equal("green", button.Style.Get("color"));
        CssStyleReconciler.UnregisterScopesForTree(window.WindowDocument.DocumentElement);
    }

    [Fact]
    public void ComponentCssOverridesGlobalCssAtEqualSpecificity()
    {
        var window = new AppWindow("Styles");
        var button = new Button("Styled");
        window.Load(button);
        window.LoadGlobalCssText("Button { color: red; background: white; }");
        window.RegisterGlobalCssScope(window.WindowDocument.DocumentElement);

        var componentEngine = new CssEngine();
        componentEngine.LoadStyleSheet(new CssParser(new CssTokenizer(
            "Button { color: blue; }").Tokenize()).Parse());
        componentEngine.ApplyStylesToTree(button);
        CssStyleReconciler.ReapplyScopesToTree(window.WindowDocument.DocumentElement);

        Assert.Equal("blue", button.Style.Get("color"));
        Assert.Equal("white", button.Style.Get("background"));
        CssStyleReconciler.UnregisterScopesForTree(window.WindowDocument.DocumentElement);
    }

    [Fact]
    public void MetadataUpdateHandlerQueuesWorkOnTheApplicationDispatcher()
    {
        var window = new AppWindow("Hot reload");
        window.Load(new View());
        var application = new DesktopApplication(window);
        var isRunning = typeof(Square.Runtime.Application).GetField(
            "<IsRunning>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isRunning);
        isRunning!.SetValue(application, true);
        SquareHotReloadHandler.Register(application);
        try
        {
            SquareHotReloadHandler.UpdateApplication(null);

            Assert.True(application.Dispatcher.HasWork);
            application.Dispatcher.Run();
            Assert.False(application.Dispatcher.HasWork);
        }
        finally
        {
            SquareHotReloadHandler.Unregister(application);
            isRunning.SetValue(application, false);
        }
    }

    [Fact]
    public void DisposingGeneratedScopePreservesOtherScopesOnTheSameRoot()
    {
        var root = new View();
        var component = new View();
        var button = new Button("Styled");
        root.Children.Add(component);
        component.Children.Add(button);

        var customEngine = new CssEngine();
        customEngine.LoadStyleSheet(new CssParser(new CssTokenizer(
            "Button { color: green; background: white; }").Tokenize()).Parse());
        customEngine.ApplyStylesToTree(component);

        var generatedEngine = new CssEngine();
        generatedEngine.LoadStyleSheet(new CssParser(new CssTokenizer(
            "Button { color: blue; }").Tokenize()).Parse());
        using var generatedScope = generatedEngine.ApplyGeneratedStylesToTree(component);
        CssStyleReconciler.ReapplyScopesToTree(root);
        Assert.Equal("blue", button.Style.Get("color"));

        generatedScope.Dispose();
        CssStyleReconciler.ReapplyScopesToTree(root);

        Assert.Equal("green", button.Style.Get("color"));
        Assert.Equal("white", button.Style.Get("background"));
        CssStyleReconciler.UnregisterScopesForTree(root);
    }

    [Fact]
    public void DisposingGeneratedScopeClearsAnimatedOverrides()
    {
        var root = new View();
        var button = new Button("Animated");
        root.Children.Add(button);

        var baseEngine = new CssEngine();
        baseEngine.LoadStyleSheet(new CssParser(new CssTokenizer(
            "Button { opacity: 0.75; }").Tokenize()).Parse());
        baseEngine.ApplyStylesToTree(root);

        var generatedEngine = new CssEngine();
        generatedEngine.LoadStyleSheet(new CssParser(new CssTokenizer("""
            Button { animation: fade 10s linear infinite; }
            @keyframes fade { from { opacity: 0; } to { opacity: 1; } }
            """).Tokenize()).Parse());
        var generatedScope = generatedEngine.ApplyGeneratedStylesToTree(root);
        CssStyleReconciler.ReapplyScopesToTree(root);
        CssStyleReconciler.TickAnimations(root, 1f);
        Assert.NotEqual("0.75", button.Style.Get("opacity"));

        generatedScope.Dispose();
        CssStyleReconciler.ReapplyScopesToTree(root);

        Assert.Equal("0.75", button.Style.Get("opacity"));
        CssStyleReconciler.UnregisterScopesForTree(root);
    }

    [Fact]
    public void ReapplyingStyleScopeKeepsInfiniteAnimationProgress()
    {
        var root = new View();
        var bar = new View();
        root.Children.Add(bar);

        var engine = new CssEngine();
        engine.LoadStyleSheet(new CssParser(new CssTokenizer("""
            View { animation: grow 4s linear infinite; }
            @keyframes grow { from { width: 0px; } to { width: 100px; } }
            """).Tokenize()).Parse());
        using var scope = engine.ApplyGeneratedStylesToTree(root);
        CssStyleReconciler.ReapplyScopesToTree(root);
        CssStyleReconciler.TickAnimations(root, 1f);
        var advanced = bar.Style.Get("width");

        // A click only replays state pseudo-classes; the animation must continue, not restart.
        CssStyleReconciler.ReapplyScopesToTree(root);

        Assert.Equal(advanced, bar.Style.Get("width"));
        Assert.NotEqual("0", advanced);
        CssStyleReconciler.UnregisterScopesForTree(root);
    }

    [Fact]
    public void HoverFlushDoesNotReapplySiblingComponentScope()
    {
        var root = new View();
        var left = new View();
        var right = new View();
        var button = new Button();
        root.Children.Add(left);
        root.Children.Add(right);
        left.Children.Add(button);

        var leftEngine = new CssEngine();
        leftEngine.LoadStyleSheet(new CssParser(new CssTokenizer(
            "Button:hover { color: red; }").Tokenize()).Parse());
        leftEngine.ApplyStylesToTree(left);

        var rightEngine = new CssEngine();
        rightEngine.LoadStyleSheet(new CssParser(new CssTokenizer(
            "View { color: blue; }").Tokenize()).Parse());
        rightEngine.ApplyStylesToTree(right);
        right.Style.SetCascaded("color", "sentinel", int.MaxValue);

        button.SetState(ElementState.Hover, true);
        CssStyleReconciler.Flush();

        Assert.Equal("red", button.Style.Get("color"));
        Assert.Equal("sentinel", right.Style.Get("color"));
        CssStyleReconciler.UnregisterScopesForTree(root);
    }

    [Fact]
    public void AppWindowLoadsNestedCssImportsRelativeToEachStyleSheet()
    {
        var window = new AppWindow("Imports");
        var button = new Button("Styled");
        window.Load(button);

        window.LoadGlobalCss("css-imports/root.css");
        ApplyWindowStyles(window);

        Assert.Equal("blue", button.Style.Get("color"));
        Assert.Equal("19px", button.Style.Get("font-size"));
        Assert.Equal("white", button.Style.Get("background"));
        var rootSheet = Assert.Single(window.Document.StyleSheets);
        Assert.EndsWith(Path.Combine("css-imports", "root.css"), rootSheet.Href);
        var baseSheet = Assert.Single(rootSheet.Imports);
        var paletteSheet = Assert.Single(baseSheet.Imports);
        Assert.EndsWith(Path.Combine("css-imports", "palette.css"), paletteSheet.Href);
        CssStyleReconciler.UnregisterScopesForTree(window.WindowDocument.DocumentElement);
    }

    [Fact]
    public void AppWindowRejectsCircularCssImports()
    {
        var window = new AppWindow("Imports");

        var exception = Assert.Throws<InvalidOperationException>(() =>
            window.LoadGlobalCss("css-imports/cycle-a.css"));

        Assert.Contains("Circular CSS @import", exception.Message);
        Assert.Empty(window.Document.StyleSheets);
    }

    [Fact]
    public void AppWindowRejectsUnsupportedConditionalCssImports()
    {
        var window = new AppWindow("Imports");

        var exception = Assert.Throws<NotSupportedException>(() =>
            window.LoadGlobalCssText("@import \"theme.css\" screen;"));

        Assert.Contains("Conditional CSS @import", exception.Message);
    }

    [Fact]
    public void RelativeCssImportRequiresFileBackedStyleSheet()
    {
        var window = new AppWindow("Imports");

        var exception = Assert.Throws<InvalidOperationException>(() =>
            window.LoadGlobalCssText("@import \"theme.css\";"));

        Assert.Contains("requires a stylesheet loaded from a file", exception.Message);
    }

    [Fact]
    public void LoadTextWithHtmlSourcePathResolvesImportsRelativeToSourceDirectory()
    {
        var htmlPath = Path.Combine(AppContext.BaseDirectory, "css-imports", "page.html");
        var engine = new CssEngine();
        var loader = new DocumentStyleSheetLoader(engine);
        var root = new View();
        var button = new Button("Styled");
        root.Children.Add(button);

        var previousDirectory = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(Path.GetTempPath());
        try
        {
            var sheet = loader.LoadText(
                "@import url(\"./nested/base.css\");\nButton { color: blue; }",
                htmlPath);
            engine.ApplyStylesToTree(root);
            CssStyleReconciler.Flush();

            Assert.Equal("blue", button.Style.Get("color"));
            Assert.Equal("19px", button.Style.Get("font-size"));
            Assert.Equal("white", button.Style.Get("background"));
            Assert.EndsWith(Path.Combine("css-imports", "page.html"), sheet.Href);
            var baseSheet = Assert.Single(sheet.Imports);
            Assert.EndsWith(Path.Combine("css-imports", "nested", "base.css"), baseSheet.Href);
            var paletteSheet = Assert.Single(baseSheet.Imports);
            Assert.EndsWith(Path.Combine("css-imports", "palette.css"), paletteSheet.Href);
        }
        finally
        {
            Directory.SetCurrentDirectory(previousDirectory);
            CssStyleReconciler.UnregisterScopesForTree(root);
        }
    }

    [Fact]
    public void LoadTextWithoutSourcePathRejectsRelativeImportWithoutPartialRules()
    {
        var engine = new CssEngine();
        var loader = new DocumentStyleSheetLoader(engine);
        var root = new View();
        var button = new Button("Styled");
        root.Children.Add(button);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            loader.LoadText("@import \"theme.css\";\nButton { color: blue; }"));

        Assert.Contains("requires a stylesheet loaded from a file", exception.Message);
        engine.ApplyStylesToTree(root);
        CssStyleReconciler.Flush();
        Assert.NotEqual("blue", button.Style.Get("color"));
        CssStyleReconciler.UnregisterScopesForTree(root);
    }

    [Fact]
    public void LoadTextWithSourcePathKeepsExistingImportErrorRules()
    {
        var htmlPath = Path.Combine(AppContext.BaseDirectory, "css-imports", "page.html");
        var loader = new DocumentStyleSheetLoader(new CssEngine());

        var circular = Assert.Throws<InvalidOperationException>(() =>
            loader.LoadText("@import \"cycle-a.css\";", htmlPath));
        Assert.Contains("Circular CSS @import", circular.Message);

        var conditional = Assert.Throws<NotSupportedException>(() =>
            loader.LoadText("@import \"theme.css\" screen;", htmlPath));
        Assert.Contains("Conditional CSS @import", conditional.Message);

        var missing = Assert.Throws<FileNotFoundException>(() =>
            loader.LoadText("@import \"missing-import.css\";", htmlPath));
        Assert.NotNull(missing.FileName);
        Assert.Contains("missing-import.css", missing.FileName);
    }

    private static void ApplyWindowStyles(AppWindow window)
    {
        var root = window.WindowDocument.DocumentElement;
        window.RegisterGlobalCssScope(root);
        window.WindowDocument.Build();
        CssStyleReconciler.ReapplyScopesToTree(root);
    }

    [Fact]
    public void AppWindowRejectsInvalidDimensionsAndMultipleApplications()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AppWindow("Window", 0, 480));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AppWindow("Window", 640, 0));

        var window = new AppWindow("Window");
        window.Load(new View());
        _ = new DesktopApplication(window);

        Assert.Throws<InvalidOperationException>(() => new DesktopApplication(window));
    }

    [Fact]
    public void CustomTitleBarIsLoadedIntoWindowHead()
    {
        var window = new AppWindow("Window");
        var titleBar = new TitleBar { PreferredHeight = 42 };

        window.LoadCustomTitleBar(titleBar);

        Assert.Equal(TitleStyle.Custom, window.TitleStyle);
        Assert.Same(titleBar, window.CustomTitleBar);
        Assert.Same(window.Document, titleBar.OwnerDocument);
        Assert.Same(window, titleBar.AppWindow);
    }

    [Fact]
    public void AppWindowUsesResizableBorderByDefaultAndPassesConfiguredStyleToHost()
    {
        var window = new AppWindow("Window")
        {
            BorderStyle = BorderStyle.Fixed
        };

        var hostInfo = window.CreateHostInfo();

        Assert.Equal(BorderStyle.Fixed, hostInfo.BorderStyle);
        Assert.Equal(BorderStyle.Resizable, new AppWindow("Default").BorderStyle);
    }

    [Fact]
    public void AppWindowPassesOwnerAndModalStateToHost()
    {
        var window = new AppWindow("Dialog", 480, 320)
        {
            OwnerHandle = new IntPtr(42),
            IsModal = true
        };

        var hostInfo = window.CreateHostInfo();

        Assert.Equal(new IntPtr(42), hostInfo.OwnerHandle);
        Assert.True(hostInfo.IsModal);
    }

    [Fact]
    public async Task AppWindowRejectsChildWindowsWithoutRunningOwner()
    {
        var window = new AppWindow("Owner");

        Assert.Throws<InvalidOperationException>(() => window.Open(new View()));
        Assert.Throws<InvalidOperationException>(() => window.Open(new View(), customTitleBar: new TitleBar()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => window.OpenDialog(new View()));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            window.OpenDialog(new View(), customTitleBar: new TitleBar()));
    }

    [Fact]
    public void TitleBarRendersIconTitleAndControlSlots()
    {
        var window = new AppWindow("Window");
        var titleBar = new TitleBar();
        var icon = new Square.Controls.Text("I");
        var title = new Square.Controls.Text("Custom title");
        var control = new Button("Menu");
        titleBar.Slots.Set("icon", parent => parent.Children.Add(icon));
        titleBar.Slots.Set("", parent => parent.Children.Add(title));
        titleBar.Slots.Set("control", parent => parent.Children.Add(control));
        window.LoadCustomTitleBar(titleBar);

        titleBar.BuildElementTree();

        Assert.Equal(3, titleBar.Children.Count);
        Assert.Same(icon, titleBar.Children[0].Children[0]);
        Assert.Same(title, titleBar.Children[1].Children[0]);
        Assert.Same(control, titleBar.Children[2].Children[0]);
    }

    [Fact]
    public void TitleBarProvidesDefaultTitleAndWindowControls()
    {
        var window = new AppWindow("Default title");
        var titleBar = new TitleBar();
        window.LoadCustomTitleBar(titleBar);

        titleBar.BuildElementTree();

        var titleHost = titleBar.Children[1];
        var controlHost = titleBar.Children[2];
        Assert.Equal("Default title",
            Assert.IsType<Square.Controls.Text>(Assert.Single(titleHost.Children)).TextContent);
        Assert.Equal(3, controlHost.Children.Count);
        Assert.Equal(new[] { "最小化", "最大化", "关闭" },
            controlHost.Children.Cast<Button>().Select(button => button.Tooltip ?? "").ToArray());
        Assert.All(controlHost.Children, child =>
        {
            var button = Assert.IsAssignableFrom<Button>(child);
            var icon = Assert.IsType<Square.Controls.Text>(Assert.Single(button.Children));
            Assert.Equal("'Square Iconfont'", icon.Style.Get("font-family"));
            Assert.Single(icon.TextContent);
            Assert.NotNull(new Square.Text.Glyph.SystemGlyphRasterizer().Rasterize(
                new Square.Graphics.Font("Square Iconfont", 16), icon.TextContent[0]));
        });
        Assert.NotEqual(
            "Square Iconfont",
            Square.Text.Glyph.FontCollection.Shared.Resolve("Missing family", 'A')?.Family);
    }

    [Fact]
    public void ReactiveBindingUsesDocumentDispatcher()
    {
        var document = new UIDocument();
        var text = new Square.Controls.Text();
        document.Body.Children.Add(text);
        using var store = new Store<string>("initial");

        text.BindProperty("TextContent", store);
        var worker = new Thread(() => store.Set("updated"));
        worker.Start();
        worker.Join();

        document.Context.Dispatcher.Run();
        Assert.Equal("updated", text.TextContent);
    }

    [Fact]
    public void DocumentSelectionDispatchesSelectionChange()
    {
        var document = new UIDocument();
        var text = new Square.UI.Text("hello");
        document.Body.ChildNodes.Add(text);
        var changes = 0;
        document.AddEventListener(StandardEvents.SelectionChange, () => changes++);
        var range = document.CreateRange();
        range.SetStart(text, 1);
        range.SetEnd(text, 4);

        document.GetSelection().AddRange(range);
        document.GetSelection().RemoveAllRanges();

        Assert.Equal(2, changes);
    }
    [Fact]
    public void DesktopHtmlSelectionPointsToOriginalDomTextNode()
    {
        var window = new AppWindow("Selection", 240, 80);
        var root = new View();
        root.Style.Set("display", "block");
        root.Style.Set("user-select", "text");
        var paragraph = new HTMLParagraphElement();
        var duplicate = new Square.UI.Text("世界");
        paragraph.ChildNodes.Add(duplicate);
        var source = new Square.UI.Text("世界");
        paragraph.ChildNodes.Add(source);
        root.Children.Add(paragraph);
        window.Load(root);
        var application = new DesktopApplication(window);
        window.WindowDocument.Build();
        new LayoutEngine().MeasureAndArrange(window.WindowDocument.DocumentElement, new Size(240, 80));
        var tree = GetPrivateField<DisplayTree>(application, "_displayTree")!;
        tree.BuildFrom(application.Document.DocumentElement);
        var fragment = Assert.Single(tree.CollectTextFragments(paragraph), item => ReferenceEquals(item.TextNode, source));
        var point = new Square.Graphics.Point(fragment.Bounds.X + fragment.Bounds.Width / 2f,
            fragment.Bounds.Y + fragment.Bounds.Height / 2f);
        var beginSelection = typeof(DesktopApplication).GetMethod("TryStartTextSelection",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(beginSelection);
        Assert.True(Assert.IsType<bool>(beginSelection!.Invoke(application, [paragraph, point, false])));

        var selection = window.Document.GetSelection();
        Assert.Equal(1, selection.RangeCount);
        var range = selection.GetRangeAt(0);
        Assert.Same(source, range.StartContainer);
        Assert.NotSame(duplicate, range.StartContainer);
        Assert.Same(source, range.EndContainer);
        Assert.InRange(range.StartOffset, 0, source.Length);
    }


    [Fact]
    public void CreateElementUsesRegistry()
    {
        var doc = new UIDocument();
        var text = doc.CreateComponentElement(ElementRegistry.SquareNamespaceUri, "Text");

        Assert.IsType<Square.Controls.Text>(text);
        Assert.Same(doc, text.OwnerDocument);
    }

    [Fact]
    public void CreateElementRegistersScrollViewer()
    {
        var doc = new UIDocument();

        var scroller = doc.CreateComponentElement(ElementRegistry.SquareNamespaceUri, "ScrollViewer");

        Assert.IsType<ScrollViewer>(scroller);
        Assert.Same(doc, scroller.OwnerDocument);
    }

    [Theory]
    [InlineData("VirtualList", typeof(VirtualList))]
    [InlineData("VirtualTree", typeof(VirtualTree))]
    public void CreateElementRegistersVirtualizedControls(string tag, Type expectedType)
    {
        var doc = new UIDocument();

        var element = doc.CreateComponentElement(ElementRegistry.SquareNamespaceUri, tag);

        Assert.IsType(expectedType, element);
        Assert.Same(doc, element.OwnerDocument);
    }

    [Fact]
    public void CreateElementRegistersPopup()
    {
        var doc = new UIDocument();

        var popup = doc.CreateComponentElement(ElementRegistry.SquareNamespaceUri, "Popup");

        Assert.IsType<Popup>(popup);
        Assert.Same(doc, popup.OwnerDocument);
    }

    [Fact]
    public void CreateElementRegistersDialog()
    {
        var doc = new UIDocument();

        var dialog = doc.CreateComponentElement(ElementRegistry.SquareNamespaceUri, "Dialog");

        Assert.IsType<Dialog>(dialog);
        Assert.Same(doc, dialog.OwnerDocument);
    }

    [Theory]
    [InlineData("MenuBar", typeof(MenuBar))]
    [InlineData("Menu", typeof(Menu))]
    [InlineData("ContextMenu", typeof(ContextMenu))]
    [InlineData("MenuItem", typeof(MenuItem))]
    [InlineData("MenuSeparator", typeof(MenuSeparator))]
    public void CreateElementRegistersMenuControls(string tag, Type expectedType)
    {
        var doc = new UIDocument();

        var element = doc.CreateComponentElement(ElementRegistry.SquareNamespaceUri, tag);

        Assert.Equal(expectedType, element.GetType());
        Assert.Same(doc, element.OwnerDocument);
    }

    [Fact]
    public void HtmlElementsPreserveNamespaceAndAttributesWithoutReplacingSquareControls()
    {
        var document = new UIDocument();
        var html = Assert.IsType<HTMLButtonElement>(document.CreateElement("button"));
        Assert.Equal("http://www.w3.org/1999/xhtml", html.NamespaceURI);
        Assert.Same(document, html.OwnerDocument);
        // HTML names are ASCII case-insensitive: every casing resolves the XHTML concrete type.
        Assert.IsType<HTMLButtonElement>(document.CreateElement("Button"));
        Assert.IsType<HTMLButtonElement>(document.CreateElement("BUTTON"));
        // Programmatic qualified names are rejected; a namespace is always carried by a URI call.
        Assert.Throws<ArgumentException>(() => document.CreateElement("HTML:BUTTON"));
        // Square controls keep their own resolution surface.
        Assert.IsType<Button>(document.CreateComponentElement(ElementRegistry.SquareNamespaceUri, "Button"));

        html.SetAttribute("DATA-State", "on");
        html.SetAttribute("checked", "");
        html.SetAttribute("id", "sample");
        Assert.True(html.HasAttribute("CHECKED"));
        Assert.Equal("on", html.GetProperty<string>("data-state"));
        var snapshot = html.GetAttributes();
        html.RemoveAttribute("checked");
        Assert.False(html.HasAttribute("checked"));
        Assert.True(snapshot.ContainsKey("checked"));
        html.SetProperty("disabled", false);
        Assert.False(html.HasAttribute("disabled"));
        html.SetProperty("disabled", true);
        Assert.True(html.HasAttribute("disabled"));
        Assert.True(html.IsDisabled);
        Assert.Equal("sample", html.GetAttribute("id"));
        html.SetProperty("id", "bound");
        Assert.Equal("bound", html.Id);
        Assert.Equal("bound", html.GetAttribute("id"));
        html.RemoveProperty("id");
        Assert.False(html.HasAttribute("id"));
        // Deprecated/unknown locals stay unregistered instead of degrading to a generic host.
        Assert.Throws<InvalidOperationException>(() => document.CreateElement("param"));
        Assert.Throws<InvalidOperationException>(() => document.CreateElement("NoSuchTag"));
    }

    [Fact]
    public void DocumentResolvesElementsUriFirst()
    {
        var xhtml = new UIDocument();
        var ui = new UIDocument(ElementRegistry.SquareNamespaceUri);
        Assert.Equal(ElementRegistry.HtmlNamespaceUri, xhtml.DefaultElementNamespaceUri);
        Assert.Equal(ElementRegistry.SquareNamespaceUri, ui.DefaultElementNamespaceUri);

        // The immutable default URI wins before any other candidate: the same spelling
        // resolves to HTML or to a Square control depending on the document.
        Assert.IsType<HTMLButtonElement>(xhtml.CreateElement("button"));
        Assert.IsType<Button>(ui.CreateElement("button"));
        Assert.IsType<HTMLMenuElement>(xhtml.CreateElement("Menu"));
        Assert.IsType<Menu>(ui.CreateElement("Menu"));
        Assert.IsType<HTMLDialogElement>(xhtml.CreateElement("Dialog"));
        Assert.IsType<Dialog>(ui.CreateElement("Dialog"));

        // DOM URIs go through CreateElementNS; component URIs through CreateComponentElement.
        Assert.IsType<HTMLButtonElement>(xhtml.CreateElementNS(ElementRegistry.HtmlNamespaceUri, "button"));
        Assert.IsType<SVGSVGElement>(xhtml.CreateElementNS(ElementRegistry.SvgNamespaceUri, "svg"));
        Assert.Throws<ArgumentException>(() =>
            xhtml.CreateElementNS(ElementRegistry.SquareNamespaceUri, "Button"));
        Assert.Throws<ArgumentException>(() =>
            ui.CreateComponentElement(ElementRegistry.HtmlNamespaceUri, "button"));

        // Locals the default URI does not define fall back to the single other candidate.
        Assert.IsType<Square.Controls.Text>(xhtml.CreateElement("Text"));

        Assert.Throws<ArgumentException>(() => new UIDocument("square/ui"));
    }

    [Fact]
    public void HtmlAttributeSelectorsRespectPresenceAndKeepSquareControlSemantics()
    {
        var html = new HTMLInputElement();
        html.SetAttribute("checked", "");
        html.SetAttribute("data-state", "on");
        var square = new Button();
        square.SetProperty("checked", true);
        var root = new View();
        root.Children.Add(html);
        root.Children.Add(square);

        var css = new CssEngine();
        css.LoadStyleSheet(new CssParser(new CssTokenizer(
            "[checked][data-state=on] { color: red; } [checked] { opacity: 0.5; }").Tokenize()).Parse());
        css.ApplyStylesToTree(root);

        Assert.Equal("red", html.Style.Get("color"));
        Assert.Equal("0.5", html.Style.Get("opacity"));
        Assert.Equal("0.5", square.Style.Get("opacity"));
        html.RemoveAttribute("checked");
        CssStyleReconciler.Flush();
        Assert.NotEqual("0.5", html.Style.Get("opacity"));
    }

    [Fact]
    public void HtmlProgressPaintsMeasuredFillIntoDesktopBitmap()
    {
        var root = new View();
        root.Style.Set("display", "block");
        var progress = new HTMLProgressElement { Value = 50, Max = 100 };
        progress.Style.Set("width", "100px");
        progress.Style.Set("height", "16px");
        root.Children.Add(progress);

        new LayoutEngine().MeasureAndArrange(root, new Size(120, 40));
        var tree = new DisplayTree();
        tree.BuildFrom(root);
        using var bitmap = new Bitmap(120, 40);
        using var context = new RenderContext(bitmap, 1f);
        context.Clear(Color.Transparent);
        tree.Render(context);

        var y = (int)progress.Geometry.Y + 8;
        var filled = bitmap.GetPixel((int)progress.Geometry.X + 10, y);
        var unfilled = bitmap.GetPixel((int)progress.Geometry.X + 90, y);
        Assert.True(filled[0] > unfilled[0]);
        Assert.True(filled[3] > 0 && unfilled[3] > 0);
    }

    [Fact]
    public void HtmlCheckboxPaintsCheckedStateWithoutSemanticProxy()
    {
        static int BluePixels(bool isChecked, bool disableAppearanceAfterLayout = false)
        {
            var root = new View();
            root.Style.Set("display", "block");
            var input = new HTMLInputElement { Type = "checkbox", Checked = isChecked };
            root.Children.Add(input);
            new LayoutEngine().MeasureAndArrange(root, new Size(80, 40));
            if (disableAppearanceAfterLayout)
            {
                input.Style.Set("appearance", "none");
                new LayoutEngine().MeasureAndArrange(root, new Size(80, 40));
            }
            Assert.Empty(input.ChildNodes);
            var tree = new DisplayTree();
            tree.BuildFrom(root);
            using var bitmap = new Bitmap(80, 40);
            using var context = new RenderContext(bitmap, 1f);
            context.Clear(Color.White);
            tree.Render(context);
            var blue = 0;
            for (var y = 0; y < bitmap.Height; y++)
                for (var x = 0; x < bitmap.Width; x++)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    if (pixel[0] > 200 && pixel[1] is > 70 and < 170 && pixel[2] < 80) blue++;
                }
            return blue;
        }

        Assert.True(BluePixels(true) > 0);
        Assert.Equal(0, BluePixels(false));
        Assert.Equal(0, BluePixels(true, disableAppearanceAfterLayout: true));
    }

    [Fact]
    public void HtmlDetailsSummaryTogglesContentVisibility()
    {
        var details = new HTMLDetailsElement();
        var summary = new HTMLSummaryElement();
        var body = new HTMLParagraphElement();
        details.Children.Add(summary);
        details.Children.Add(body);

        Assert.False(details.Open);
        Assert.False(body.IsVisible);
        summary.DispatchEvent(StandardEvents.CreateClick());
        Assert.True(details.Open);
        Assert.True(details.HasAttribute("open"));
        Assert.True(body.IsVisible);
        summary.DispatchEvent(StandardEvents.CreateClick());
        Assert.False(details.Open);
        Assert.False(body.IsVisible);
        summary.DispatchEvent(new KeyboardEvent(StandardEvents.KeyDown, 13));
        Assert.True(details.Open);
        Assert.True(body.IsVisible);
    }

    [Fact]
    public void HtmlFocusAndTitleAreIndependentOfSquareAndSvgSiblings()
    {
        var root = new View();
        var html = new HTMLButtonElement();
        var ui = new Button();
        var svg = new SVGSVGElement();
        root.Children.Add(html);
        root.Children.Add(ui);
        root.Children.Add(svg);
        var focus = 0;
        var blur = 0;
        html.AddEventListener(StandardEvents.Focus, () => focus++);
        html.AddEventListener(StandardEvents.Blur, () => blur++);
        html.SetAttribute("title", "HTML hint");

        html.Focus();
        Assert.True(html.IsFocused);
        Assert.Equal("HTML hint", html.Tooltip);
        Assert.Equal(1, focus);
        Assert.False(ui.IsFocused);
        Assert.False(svg.State.HasFlag(ElementState.Focus));

        html.Unfocus();
        html.Disabled = true;
        html.Focus();
        Assert.False(html.IsFocused);
        Assert.Equal(1, blur);
        Assert.Equal(1, focus);
        ui.Focus();
        Assert.True(ui.IsFocused);
    }

    [Fact]
    public void CreateElementUnknownTagThrows()
    {
        var doc = new UIDocument();
        Assert.Throws<InvalidOperationException>(() => doc.CreateElement("NoSuchTag"));
    }

    [Fact]
    public void EmbeddedSvgUsesItsOwnXmlDocument()
    {
        var uiDocument = new UIDocument();
        var svg = Assert.IsType<SVGSVGElement>(uiDocument.CreateElement("svg"));
        var group = new SVGGElement();
        var path = new SVGPathElement { Id = "shape" };
        group.Children.Add(path);
        svg.Children.Add(group);
        uiDocument.Body.Children.Add(svg);

        Assert.IsAssignableFrom<XMLDocument>(svg.SvgDocument);
        Assert.Equal("image/svg+xml", svg.SvgDocument.ContentType);
        Assert.Same(svg.SvgDocument, svg.OwnerDocument);
        Assert.Same(svg.SvgDocument, group.OwnerDocument);
        Assert.Same(svg.SvgDocument, path.OwnerDocument);
        Assert.Same(path, svg.SvgDocument.GetElementById("shape"));
        Assert.Same(svg, svg.SvgDocument.DocumentElement);
    }

    [Fact]
    public void GetElementByIdFindsDescendant()
    {
        var doc = new UIDocument();
        var item = new ListItem { Id = "item-1", TextContent = "One" };
        doc.Body.Children.Add(item);

        Assert.Same(item, doc.GetElementById("item-1"));
        Assert.Same(item, doc.GetElementById<ListItem>("item-1"));
    }

    [Fact]
    public void TitleRoundTrips()
    {
        var doc = new UIDocument { Title = "Hello" };
        Assert.Equal("Hello", doc.Title);
    }

    [Fact]
    public void EventFromBodyBubblesToDocument()
    {
        var doc = new UIDocument();
        var button = new Button();
        doc.Body.Children.Add(button);
        var seen = 0;
        doc.AddEventListener("click", _ => seen++);

        button.DispatchEvent(Square.Events.StandardEvents.CreateClick());

        Assert.Equal(1, seen);
    }

    [Fact]
    public void AppendChildAndRemoveChildMatchDomSemantics()
    {
        var parent = new View();
        var a = new Square.Controls.Text("a");
        var b = new Square.Controls.Text("b");

        Assert.Same(a, parent.AppendChild(a));
        parent.AppendChild(b);
        Assert.Equal(2, parent.ChildElementCount);
        Assert.Same(a, parent.FirstElementChild);
        Assert.Same(b, parent.LastElementChild);
        Assert.Same(parent, a.ParentNode);
        Assert.Same(parent, a.ParentElement);

        Assert.Same(a, parent.RemoveChild(a));
        Assert.Null(a.Parent);
        Assert.Equal(1, parent.ChildElementCount);
        var ex = Assert.Throws<InvalidOperationException>(() => parent.RemoveChild(a));
        Assert.Contains("not a child", ex.Message);
    }

    [Fact]
    public void InsertBeforeAndReplaceChildrenWork()
    {
        var parent = new View();
        var a = new Square.Controls.Text("a");
        var b = new Square.Controls.Text("b");
        var c = new Square.Controls.Text("c");
        parent.AppendChild(b);
        parent.InsertBefore(a, b);
        Assert.Equal(2, parent.Children.Count);
        Assert.Same(a, parent.Children[0]);
        Assert.Same(b, parent.Children[1]);

        parent.ReplaceChildren(c);
        Assert.Single(parent.Children);
        Assert.Same(c, parent.FirstElementChild);
        Assert.Null(a.Parent);
        Assert.Null(b.Parent);
    }

    [Fact]
    public void GetBoundingClientRectReturnsGeometry()
    {
        var view = new View { Geometry = new Square.Graphics.Rect(10, 20, 30, 40) };
        Assert.Equal(view.Geometry, view.GetBoundingClientRect());
    }

    [Fact]
    public void NodeInheritanceForkIsDocumentAndElement()
    {
        var doc = new UIDocument();
        var view = new View();
        doc.Body.AppendChild(view);

        Assert.IsAssignableFrom<Node>(doc);
        Assert.IsAssignableFrom<Node>(view);
        Assert.Equal(Node.NodeType.Document, doc.NodeTypeValue);
        Assert.Equal(Node.NodeType.Element, view.NodeTypeValue);
        Assert.Equal("#document", doc.NodeName);
        Assert.Equal("View", view.NodeName);
        Assert.Same(doc, view.OwnerDocument);
        Assert.Same(doc.Body, view.ParentNode);
        Assert.Same(doc.Body, view.ParentElement);
        Assert.Null(doc.ParentNode);
        Assert.Null(doc.OwnerDocument);

        // 事件：Parent 为空时经 OwnerDocument 冒泡到 Document
        var hops = 0;
        doc.AddEventListener("click", _ => hops++);
        view.DispatchEvent(Square.Events.StandardEvents.CreateClick());
        Assert.Equal(1, hops);
    }

    [Fact]
    public void DomTextNodeCoexistsWithTextControl()
    {
        var domText = new Square.UI.Text("hello");
        var controlText = new Square.Controls.Text("hello");

        Assert.Equal(Node.NodeType.Text, domText.NodeTypeValue);
        Assert.Equal("#text", domText.NodeName);
        Assert.Equal("hello", domText.Data);
        Assert.Equal(5, domText.Length);

        domText.AppendData(" world");
        domText.ReplaceData(0, 5, "Hi");

        Assert.Equal("Hi world", domText.Data);
        Assert.Equal(Node.NodeType.Element, controlText.NodeTypeValue);
        Assert.Equal("Text", controlText.NodeName);
        Assert.Equal("hello", controlText.TextContent);
    }

    [Fact]
    public void ElementChildNodesCanContainDomTextWithoutChangingChildrenView()
    {
        var doc = new UIDocument();
        var parent = new View();
        var textNode = new Square.UI.Text("hello");
        var childElement = new Button("button");

        doc.Body.AppendChild(parent);
        parent.AppendChild(textNode);
        parent.AppendChild(childElement);

        Assert.Equal(2, parent.ChildNodes.Count);
        Assert.Single(parent.Children);
        Assert.Same(textNode, parent.ChildNodes[0]);
        Assert.Same(childElement, parent.ChildNodes[1]);
        Assert.Same(childElement, parent.Children[0]);
        Assert.Same(parent, textNode.ParentNode);
        Assert.Same(parent, textNode.ParentElement);
        Assert.Same(doc, textNode.OwnerDocument);
        Assert.Same(doc, childElement.OwnerDocument);

        Assert.Same(textNode, parent.RemoveChild(textNode));
        Assert.Null(textNode.ParentNode);
        Assert.Single(parent.ChildNodes);
        Assert.Single(parent.Children);
    }

    [Fact]
    public void ChildrenIterationFiltersTextAndKeepsTheLiveElementOrder()
    {
        var parent = new View();
        var first = new View();
        var second = new View();
        parent.ChildNodes.Add(new Square.UI.Text("before"));
        parent.Children.Add(first);
        parent.ChildNodes.Add(new Square.UI.Text("between"));
        parent.Children.Add(second);

        var direct = new System.Collections.Generic.List<Element>();
        foreach (var element in parent.Children) direct.Add(element);
        Assert.Equal(new Element[] { first, second }, direct);
        Assert.Equal(direct, ((System.Collections.Generic.IEnumerable<Element>)parent.Children).ToArray());
        Assert.Equal(2, parent.Children.Count);
        Assert.Same(second, parent.Children[1]);
        Assert.Equal(1, parent.Children.IndexOf(second));

        parent.Children.Remove(first);
        Assert.Same(second, Assert.Single(parent.Children));
        Assert.Equal(0, parent.Children.IndexOf(second));
        Assert.Equal(3, parent.ChildNodes.Count);
    }

    [Fact]
    public void IndexedChildrenFollowMixedNodeInsertsMovesRemovalsAndClear()
    {
        var parent = new View();
        var first = new View();
        var second = new View();
        var text = new Square.UI.Text("between");
        parent.Children.Add(first);
        parent.ChildNodes.Add(text);
        parent.Children.Add(second);
        Assert.Same(second, parent.Children[1]);
        parent.ChildNodes.Insert(0, new Square.UI.Text("prefix"));
        Assert.Same(first, parent.Children[0]);
        parent.Children.Move(1, 0);
        Assert.Same(second, parent.Children[0]);
        parent.ChildNodes.Remove(text);
        parent.Children.RemoveAt(1);
        Assert.Same(second, Assert.Single(parent.Children));
        parent.ChildNodes.Clear();
        Assert.Empty(parent.Children);
        parent.Children.Add(first);
        Assert.Same(first, parent.Children[0]);
    }

    [Fact]
    public void ChildrenEnumeratorDefersVersionCaptureButRejectsMutationDuringIteration()
    {
        var parent = new View();
        var first = new View();
        var second = new View();
        var enumerator = parent.Children.GetEnumerator();
        parent.Children.Add(first);
        parent.ChildNodes.Add(new Square.UI.Text("text"));
        parent.Children.Add(second);

        Assert.True(enumerator.MoveNext());
        Assert.Same(first, enumerator.Current);

        parent.Children.Add(new View());

        Assert.Throws<InvalidOperationException>(() => enumerator.MoveNext());
        enumerator.Dispose();
    }

    [Fact]
    public void ChildrenClearDetachesInOrderAndPreservesTextAndCallbackAdditions()
    {
        var parent = new View();
        var text = new Square.UI.Text("retained");
        var addedDuringDetach = new View();
        var detached = new System.Collections.Generic.List<string>();
        var first = new DetachCallbackView(() =>
        {
            detached.Add("first");
            parent.Children.Add(addedDuringDetach);
        });
        var second = new DetachCallbackView(() => detached.Add("second"));
        parent.ChildNodes.Add(text);
        parent.Children.Add(first);
        parent.Children.Add(second);
        var lifecycle = (Square.Runtime.IComponentLifecycle)parent;
        lifecycle.OnAttached();
        try
        {
            parent.Children.Clear();

            Assert.Equal(new[] { "first", "second" }, detached);
            Assert.Equal(new Node[] { text, addedDuringDetach }, parent.ChildNodes.ToArray());
            Assert.Same(addedDuringDetach, Assert.Single(parent.Children));
            Assert.Null(first.ParentNode);
            Assert.Null(second.ParentNode);
        }
        finally
        {
            lifecycle.OnDetached();
        }
    }

    [Fact]
    public void RangeExtractsTextAcrossDomTextNodes()
    {
        var doc = new UIDocument();
        var parent = new View();
        var first = new Square.UI.Text("hello ");
        var middle = new View();
        var second = new Square.UI.Text("world");
        var third = new Square.UI.Text("!");

        doc.Body.AppendChild(parent);
        parent.AppendChild(first);
        parent.AppendChild(middle);
        middle.AppendChild(second);
        parent.AppendChild(third);

        var range = doc.CreateRange();
        range.SetStart(first, 3);
        range.SetEnd(second, 2);

        Assert.False(range.Collapsed);
        Assert.Equal("lo wo", range.ToString());
    }

    [Fact]
    public void SelectionStoresSingleRangeAndReturnsSelectedText()
    {
        var doc = new UIDocument();
        var text = new Square.UI.Text("hello");
        doc.Body.AppendChild(text);

        var range = doc.CreateRange();
        range.SetStart(text, 1);
        range.SetEnd(text, 4);

        var selection = doc.GetSelection();
        selection.AddRange(range);

        Assert.Equal(1, selection.RangeCount);
        Assert.False(selection.IsCollapsed);
        Assert.Same(text, selection.AnchorNode);
        Assert.Equal(1, selection.AnchorOffset);
        Assert.Same(text, selection.FocusNode);
        Assert.Equal(4, selection.FocusOffset);
        Assert.Equal("ell", selection.ToString());

        selection.RemoveAllRanges();

        Assert.Equal(0, selection.RangeCount);
        Assert.True(selection.IsCollapsed);
        Assert.Equal(string.Empty, selection.ToString());
    }

    [Fact]
    public void SelectionRejectsRangeFromDifferentDocument()
    {
        var first = new UIDocument();
        var second = new UIDocument();
        var firstText = new Square.UI.Text("first");
        var secondText = new Square.UI.Text("second");
        first.Body.AppendChild(firstText);
        second.Body.AppendChild(secondText);

        var current = first.CreateRange();
        current.SelectNodeContents(firstText);
        first.GetSelection().AddRange(current);
        var foreign = second.CreateRange();
        foreign.SelectNodeContents(secondText);

        Assert.Throws<InvalidOperationException>(() => first.GetSelection().AddRange(foreign));
        Assert.Same(current, first.GetSelection().GetRangeAt(0));
        Assert.Equal("first", first.GetSelection().ToString());
    }

    [Fact]
    public void TextControlMaintainsDomTextChildNode()
    {
        var doc = new UIDocument();
        var text = new Square.Controls.Text("hello");

        doc.Body.AppendChild(text);

        var textNode = Assert.IsType<Square.UI.Text>(Assert.Single(text.ChildNodes));
        Assert.Empty(text.Children);
        Assert.Equal("hello", textNode.Data);
        Assert.Same(text, textNode.ParentNode);
        Assert.Same(doc, textNode.OwnerDocument);

        text.TextContent = "hello world";

        Assert.Equal("hello world", textNode.Data);
        var range = doc.CreateRange();
        range.SetStart(textNode, 6);
        range.SetEnd(textNode, 11);
        Assert.Equal("world", range.ToString());
    }

    [Fact]
    public void LinkAndButtonMaintainDomTextChildNodes()
    {
        var doc = new UIDocument();
        var link = new Link("docs", "/docs");
        var button = new Button("submit");

        doc.Body.AppendChild(link);
        doc.Body.AppendChild(button);

        var linkText = Assert.IsType<Square.UI.Text>(Assert.Single(link.ChildNodes));
        var buttonText = Assert.IsType<Square.UI.Text>(Assert.Single(button.ChildNodes));
        Assert.Empty(link.Children);
        Assert.Empty(button.Children);
        Assert.Equal("docs", linkText.Data);
        Assert.Equal("submit", buttonText.Data);
        Assert.Same(doc, linkText.OwnerDocument);
        Assert.Same(doc, buttonText.OwnerDocument);

        link.TextContent = "documentation";
        button.TextContent = "submit form";

        Assert.Equal("documentation", linkText.Data);
        Assert.Equal("submit form", buttonText.Data);

        var range = doc.CreateRange();
        range.SetStart(linkText, 0);
        range.SetEnd(buttonText, 6);
        Assert.Equal("documentationsubmit", range.ToString());
    }

    private sealed class DetachCallbackView(Action onDetached) : View
    {
        protected override void OnDetachedCore()
        {
            base.OnDetachedCore();
            onDetached();
        }
    }

    private sealed class SplitterTestHost : IPlatformHost, IPlatformNativeWindow
    {
        public IntPtr Handle => 1;
        public Square.Graphics.Size ClientSize => new(800, 600);
        public float DpiScale => 1;
        public bool IsRunning => true;
        public string Title { get; set; } = "";
        public CursorKind Cursor { get; set; }
        public KeyModifiers Modifiers => KeyModifiers.None;
        public event Action<Square.Graphics.Size>? SizeChanged { add { } remove { } }
        public event Action<Square.Graphics.Point, MouseAction, MouseButton>? MouseEvent { add { } remove { } }
        public event Action<Square.Platform.WheelInput>? WheelEvent { add { } remove { } }
        public event Action<int, KeyAction>? KeyEvent { add { } remove { } }
        public event Action<string>? TextInput { add { } remove { } }
        public event Action? Tick { add { } remove { } }
        public void Show() { }
        public void Close() { }
        public Square.Graphics.IRenderContext CreateRenderContext() => throw new NotSupportedException();
        public void PumpEvents() { }
        public void SetTextInputRect(Square.Graphics.Rect rect) { }
        public string GetClipboardText() => "";
        public void SetClipboardText(string text) { }
        public void Dispose() { }
    }
}
