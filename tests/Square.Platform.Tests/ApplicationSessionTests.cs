using Square.Backends;
using Square.Controls;
using Square.Events;
using Square.Graphics;
using Square.Hosting;
using Square.UI;
using Square.Platform;
using Xunit;

using TextControl = Square.Controls.Text;
namespace Square.Platform.Tests;

public sealed partial class ApplicationSessionTests
{
    [Fact]
    public void ExternalSessionDoesNotPumpAndCleansHostOnce()
    {
        var window = new AppWindow("session", 64, 48);
        window.Load(new TextControl("session"));
        var host = new FakeHost();
        using var session = new ApplicationSession(window, host);

        session.Attach();
        session.Attach();
        Assert.True(session.IsAttached);
        Assert.Equal(1, host.ShowCount);
        Assert.Equal(1, host.RenderContextCount);
        Assert.Equal(0, host.PumpEventsCount);
        session.ProcessFrame();
        Assert.False(session.HasPendingFrame);

        session.Suspend();
        session.Suspend();
        Assert.True(session.IsSuspended);
        session.Tick();
        session.Resume();
        session.Resume();
        Assert.False(session.IsSuspended);
        session.ProcessFrame();

        session.Detach();
        session.Detach();
        Assert.True(session.IsDetached);
        Assert.Equal(1, host.DisposeCount);
        Assert.Equal(1, host.ShowAfterFirstFrameCount);
    }
    [Fact]
    public async Task FailedExternalAttachDisposesSuppliedHost()
    {
        var window = new AppWindow("session", 64, 48);
        window.Load(new TextControl("session"));
        var host = new FakeHost { ThrowOnCreateRenderContext = true };
        using var session = new ApplicationSession(window, host);
        var capture = window.CaptureRendererBitmapAsync();

        var failure = Assert.Throws<InvalidOperationException>(session.Attach);
        Assert.True(session.IsDetached);
        Assert.Equal(1, host.DisposeCount);
        Assert.Equal(0, host.PumpEventsCount);
        Assert.True(capture.IsCompleted);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => capture));
    }
    [Fact]
    public void DispatcherSignalsOnlyWhenQueueBecomesNonEmpty()
    {
        var dispatcher = new Square.Runtime.Dispatcher();
        var notifications = 0;
        dispatcher.WorkAvailable += () => notifications++;

        dispatcher.Invoke(() => { });
        dispatcher.Invoke(() => { });
        Assert.Equal(1, notifications);
        dispatcher.Run();

        dispatcher.Invoke(() => { });
        Assert.Equal(2, notifications);
    }

    [Fact]
    public void PointerFactoryPreservesDeviceIdentityAndCoordinates()
    {
        var input = new PointerInput(
            new Point(12.5f, 8.25f),
            PointerAction.Down,
            pointerId: 7,
            deviceKind: PointerDeviceKind.Touch,
            button: MouseButton.Left,
            isPrimary: true);

        var pointer = StandardEvents.CreatePointerDown(input);

        Assert.Equal(StandardEvents.PointerDown, pointer.Type);
        Assert.Equal(12.5f, pointer.ClientX);
        Assert.Equal(8.25f, pointer.ClientY);
        Assert.Equal(7, pointer.PointerId);
        Assert.Equal(PointerDeviceKind.Touch, pointer.PointerType);
        Assert.Equal(0, pointer.Button);
        Assert.True(pointer.IsPrimary);
        Assert.False(pointer.IsTrusted);
    }

    [Fact]
    public void CompositionUpdatesDoNotCreateIntermediateUndoEntries()
    {
        var input = new Input { Value = "a" };
        ITextInputClient client = input;
        client.SetSelection(1, 1);

        client.SetComposingText("ni");
        Assert.Equal("ani", input.Value);
        Assert.Equal(1, client.CompositionStart);
        Assert.Equal(2, client.CompositionLength);
        client.SetComposingText("你");
        Assert.Equal("a你", input.Value);
        Assert.Equal(1, client.CompositionLength);

        client.CommitText("好");
        Assert.Equal("a好", input.Value);
        Assert.Equal(-1, client.CompositionStart);
        Assert.True(input.CanUndo);
        input.HandleKey(90, control: true);
        Assert.Equal("a", input.Value);
    }

    [Fact]
    public void DispatcherFrameNotifiesAfterUpdatedPixelsArePresented()
    {
        var root = new View();
        root.Style.Set("background", "#ff0000");
        var window = new AppWindow("frames", 64, 48);
        window.Load(root);
        var host = new FakeHost();
        using var session = new ApplicationSession(window, host);
        var presentedBlue = new List<byte>();
        session.FramePresented += () => presentedBlue.Add(host.LastFrame!.GetPixel(10, 10)[0]);
        session.Attach();

        window.Dispatcher.Invoke(() => root.Style.Set("background", "#0000ff"));
        session.Tick();

        Assert.Equal(new byte[] { 0, 255 }, presentedBlue);
        Assert.False(session.HasPendingFrame);
        session.Tick();
        Assert.Equal(2, presentedBlue.Count);
    }

    [Fact]
    public async Task CaptureQueuedBeforeFirstFrameReturnsPaintedPixels()
    {
        var root = new View();
        root.Style.Set("background", "#1a73e8");
        var window = new AppWindow("capture", 64, 48);
        window.Load(root);
        using var session = new ApplicationSession(window, new FakeHost());

        var capture = window.CaptureRendererBitmapAsync();
        session.Attach();

        Assert.True(capture.IsCompleted);
        using var bitmap = await capture;
        Assert.Equal(new byte[] { 232, 115, 26, 255 }, bitmap.GetPixel(10, 10).ToArray());
    }

    [Fact]
    public async Task CaptureQueuedBeforeResizeReturnsRepaintedSurface()
    {
        var root = new View();
        root.Style.Set("background", "#1a73e8");
        var window = new AppWindow("capture", 64, 48);
        window.Load(root);
        var host = new FakeHost();
        using var session = new ApplicationSession(window, host);
        session.Attach();

        var capture = window.CaptureRendererBitmapAsync();
        host.Resize(new Size(80, 60));

        Assert.True(capture.IsCompleted);
        using var bitmap = await capture;
        Assert.Equal(80, bitmap.Width);
        Assert.Equal(60, bitmap.Height);
        Assert.Equal(new byte[] { 232, 115, 26, 255 }, bitmap.GetPixel(70, 50).ToArray());
    }

    [Fact]
    public async Task CaptureOnIdleSessionSchedulesOneCompletedFrame()
    {
        var window = new AppWindow("capture", 64, 48);
        window.Load(new View { Style = { CssText = "background: #1a73e8;" } });
        using var session = new ApplicationSession(window, new FakeHost());
        session.Attach();
        session.ProcessFrame();
        Assert.False(session.HasPendingFrame);

        var capture = window.CaptureRendererBitmapAsync();
        session.Tick();

        Assert.True(capture.IsCompleted);
        using var bitmap = await capture;
        Assert.Equal(new byte[] { 232, 115, 26, 255 }, bitmap.GetPixel(10, 10).ToArray());
        Assert.False(session.HasPendingFrame);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DetachFaultsOutstandingCaptures(bool attached, bool dispatched)
    {
        var window = new AppWindow("capture", 64, 48);
        using var session = new ApplicationSession(window, new FakeHost());
        if (attached) session.Attach();
        var capture = window.CaptureRendererBitmapAsync();
        if (dispatched) window.Dispatcher.Run();

        session.Detach();

        Assert.True(capture.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => capture);
    }

    [Fact]
    public async Task CaptureAfterDetachFailsWithoutPumpingDispatcher()
    {
        var window = new AppWindow("capture", 64, 48);
        using var session = new ApplicationSession(window, new FakeHost());
        session.Attach();
        session.Detach();

        var capture = window.CaptureRendererBitmapAsync();

        Assert.True(capture.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => capture);
    }

    [Fact]
    public async Task FailedPresentationFaultsCaptureAndNextFrameCanRecover()
    {
        var window = new AppWindow("capture", 64, 48);
        window.Load(new View { Style = { CssText = "background: #1a73e8;" } });
        var host = new FakeHost();
        using var session = new ApplicationSession(window, host);
        session.Attach();
        var failure = new InvalidOperationException("presentation failure");
        host.PresentationFailure = failure;
        var capture = window.CaptureRendererBitmapAsync();

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(session.ProcessFrame));
        Assert.True(capture.IsCompleted);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => capture));

        host.PresentationFailure = null;
        var recoveredCapture = window.CaptureRendererBitmapAsync();
        session.ProcessFrame();
        Assert.True(recoveredCapture.IsCompleted);
        using var bitmap = await recoveredCapture;
        Assert.Equal(new byte[] { 232, 115, 26, 255 }, bitmap.GetPixel(10, 10).ToArray());
    }

    [Fact]
    public void PendingControlFrameSurvivesSuspendAndResume()
    {
        var root = new ScheduledView();
        var window = new AppWindow("scheduled", 64, 48);
        window.Load(root);
        var host = new FakeHost();
        using var session = new ApplicationSession(window, host);
        session.Attach();
        root.DispatchEvent(StandardEvents.CreateRequestFrame(TimeSpan.Zero));

        session.Suspend();
        session.Tick();
        Assert.Equal(0, root.FrameCount);
        session.Resume();
        session.Tick();

        Assert.Equal(1, root.FrameCount);
        Assert.Equal(255, host.LastFrame!.GetPixel(10, 10)[0]);
        Assert.False(session.HasPendingFrame);
    }


    [Fact]
    public void FocusLossCancelsPointerClickButNextClickWorks()
    {
        var root = new View { Geometry = new Rect(0, 0, 120, 80) };
        var button = new Button("click") { Geometry = new Rect(4, 4, 80, 32) };
        root.Children.Add(button);
        var clicks = 0;
        button.AddEventListener(StandardEvents.Click, _ => clicks++);
        var window = new AppWindow("pointer", 120, 80);
        window.Load(root);
        var host = new FakeHost();
        using var session = new ApplicationSession(window, host);
        session.Attach();

        host.RaisePointer(new PointerInput(new Point(12, 12), PointerAction.Down, button: MouseButton.Left));
        session.NotifyFocusLost();
        host.RaisePointer(new PointerInput(new Point(12, 12), PointerAction.Up, button: MouseButton.Left));

        Assert.Equal(0, clicks);
        Assert.False(button.IsFocused);
        Assert.False(button.HasState(ElementState.Active));

        host.RaisePointer(new PointerInput(new Point(12, 12), PointerAction.Down, button: MouseButton.Left));
        host.RaisePointer(new PointerInput(new Point(12, 12), PointerAction.Up, button: MouseButton.Left));
        Assert.Equal(1, clicks);
    }

    [Theory]
    [InlineData(RenderMode.FullFrame)]
    [InlineData(RenderMode.DirtyRegion)]
    public void ContextMenuCoversSelectionAndCopyKeepsItsRange(RenderMode mode)
    {
        var root = new View();
        var text = new TextControl("Select this message to copy it.");
        text.Style.Set("user-select", "text");
        text.Style.Set("line-height", "26px");
        text.Style.Set("selection-background", "#ff00ff");
        var copy = new MenuItem { TextContent = "Copy" };
        var menu = new ContextMenu();
        menu.Children.Add(copy);
        root.Children.Add(text);
        root.Children.Add(menu);
        var window = new AppWindow("selection", 400, 160) { RenderingMode = mode };
        window.Load(root);
        text.AddEventListener(StandardEvents.ContextMenu, e =>
        {
            var pointer = (PointerEvent)e;
            menu.OpenAt(new Point(pointer.ClientX, pointer.ClientY));
        });
        copy.AddEventListener(StandardEvents.PointerDown, e => e.PreventDefault());
        var selection = window.Document.GetSelection();
        string? copied = null;
        copy.Command = _ => copied = selection.ToString();

        var host = new FakeHost();
        host.Resize(new Size(400, 160));
        using var session = new ApplicationSession(window, host);
        session.Attach();
        var left = (int)text.Geometry.Left;
        var top = (int)text.Geometry.Top;
        void Pointer(int x, int y, PointerAction action, MouseButton button = MouseButton.Left) =>
            host.RaisePointer(new PointerInput(new Point(left + x, top + y), action, button: button));
        byte[] Pixel(int x, int y) => host.LastFrame!.GetPixel(left + x, top + y).ToArray();

        Pointer(0, 10, PointerAction.Down);
        Pointer(340, 10, PointerAction.Up);
        Assert.Equal(text.TextContent, selection.ToString());
        var range = selection.GetRangeAt(0);
        byte[] highlight = [255, 0, 255, 255];
        Assert.Equal(highlight, Pixel(48, 4));

        Pointer(40, 1, PointerAction.Down, MouseButton.Right);
        Pointer(40, 1, PointerAction.Up, MouseButton.Right);
        Assert.True(menu.IsOpen);
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, Pixel(48, 4));
        Assert.Equal(highlight, Pixel(4, 4));

        Pointer(48, 12, PointerAction.Down);
        Assert.Same(range, selection.GetRangeAt(0));
        Pointer(48, 12, PointerAction.Up);
        Assert.False(menu.IsOpen);
        Assert.Equal(text.TextContent, copied);
        Assert.Same(range, selection.GetRangeAt(0));
        Assert.Equal(highlight, Pixel(48, 4));

        Pointer(20, 100, PointerAction.Down);
        Pointer(20, 100, PointerAction.Up);
        Assert.Equal("", selection.ToString());
    }

    [Fact]
    public void FocusLossPreservesScheduledFrameAndPresentsItOnTick()
    {
        var root = new ScheduledView { Geometry = new Rect(0, 0, 64, 48) };
        var window = new AppWindow("scheduled-focus", 64, 48);
        window.Load(root);
        var host = new FakeHost();
        using var session = new ApplicationSession(window, host);
        session.Attach();
        root.DispatchEvent(StandardEvents.CreateRequestFrame(TimeSpan.Zero));

        session.NotifyFocusLost();
        session.Tick();

        Assert.Equal(1, root.FrameCount);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, host.LastFrame!.GetPixel(10, 10).ToArray());
    }

    [Fact]
    public void FocusLossBlocksTextUntilInputIsFocusedAgain()
    {
        var root = new View { Geometry = new Rect(0, 0, 160, 64) };
        var input = new Input { Geometry = new Rect(4, 4, 120, 28), Value = "" };
        root.Children.Add(input);
        var window = new AppWindow("input-focus", 160, 64);
        window.Load(root);
        var host = new FakeHost();
        using var session = new ApplicationSession(window, host);
        session.Attach();

        host.RaisePointer(new PointerInput(new Point(12, 12), PointerAction.Down, button: MouseButton.Left));
        session.NotifyFocusLost();
        host.RaiseText("blocked");
        Assert.Equal("", input.Value);

        host.RaisePointer(new PointerInput(new Point(12, 12), PointerAction.Down, button: MouseButton.Left));
        host.RaiseText("accepted");
        Assert.Equal("accepted", input.Value);
    }

    [Fact]
    public void ProgrammaticFocusChangesAreReflectedWithoutHardwareInput()
    {
        var root = new View();
        var first = new Input();
        var second = new TextArea();
        root.Children.Add(first);
        root.Children.Add(second);
        var window = new AppWindow("programmatic-input", 64, 48);
        window.Load(root);
        using var session = new ApplicationSession(window, new FakeHost());
        session.Attach();
        Assert.False(session.HasTextEditorFocus);

        first.Focus();
        Assert.True(session.HasTextEditorFocus);
        Assert.Same(first, session.FocusedTextEditor);
        Assert.Same(first, session.FocusedTextInputClient);
        first.Unfocus();
        second.Focus();
        session.ProcessFrame();
        Assert.Same(second, session.FocusedTextEditor);
        Assert.Same(second, session.FocusedTextInputClient);
        second.Unfocus();
        Assert.False(session.HasTextEditorFocus);
        Assert.Null(session.FocusedTextEditor);
        Assert.Null(session.FocusedTextInputClient);
    }

    [Fact]
    public void SuspendedSessionDoesNotExposeTextInputFocusAndResumeRestoresClient()
    {
        var input = new Input { Geometry = new Rect(0, 0, 64, 48) };
        var window = new AppWindow("suspended-input", 64, 48);
        window.Load(input);
        var host = new FakeHost();
        using var session = new ApplicationSession(window, host);
        Assert.False(session.HasTextEditorFocus);
        Assert.Null(session.FocusedTextInputClient);
        session.Attach();
        host.RaisePointer(new PointerInput(new Point(12, 12), PointerAction.Down, button: MouseButton.Left));
        Assert.True(session.HasTextEditorFocus);
        Assert.Same(input, session.FocusedTextInputClient);

        session.Suspend();
        Assert.False(session.HasTextEditorFocus);
        Assert.Null(session.FocusedTextInputClient);
        session.Resume();
        Assert.True(session.HasTextEditorFocus);
        Assert.Same(input, session.FocusedTextInputClient);
        session.Detach();
        Assert.False(session.HasTextEditorFocus);
        Assert.Null(session.FocusedTextInputClient);
    }

    [Fact]
    public void PointerExitClearsHoverWithoutDroppingKeyboardFocus()
    {
        var root = new View { Geometry = new Rect(0, 0, 160, 64) };
        var input = new Input { Geometry = new Rect(4, 4, 120, 28), Value = "" };
        root.Children.Add(input);
        var window = new AppWindow("pointer-exit", 160, 64);
        window.Load(root);
        var host = new FakeHost();
        using var session = new ApplicationSession(window, host);
        session.Attach();

        host.RaisePointer(new PointerInput(new Point(12, 12), PointerAction.Down, button: MouseButton.Left));
        session.NotifyPointerExited();
        host.RaiseText("still-focused");

        Assert.True(input.IsFocused);
        Assert.Equal("still-focused", input.Value);
    }
    [Fact]
    public void CssAnimationKeepsExternalSessionPendingUntilStopped()
    {
        var root = new View();
        root.ClassList.Add("animated");
        var window = new AppWindow("animation", 64, 48);
        window.Load(root);
        window.LoadGlobalCssText("@keyframes fade { from { opacity: 0; } to { opacity: 1; } } " +
            ".animated { animation: fade 60s linear; }");
        using var session = new ApplicationSession(window, new FakeHost());
        session.Attach();
        session.Tick();

        Assert.True(session.HasPendingFrame);
        root.ClassList.Remove("animated");
        session.Tick();
        Assert.False(session.HasPendingFrame);
    }

    [Fact]
    public void ReplacingNativeRenderContextPreservesDocumentAndPendingFrames()
    {
        var root = new ScheduledView();
        root.Style.Set("background", "#ff0000");
        var window = new AppWindow("surface", 64, 48);
        window.Load(root);
        var host = new FakeHost();
        using var session = new ApplicationSession(window, host);
        session.Attach();
        Assert.Throws<InvalidOperationException>(session.ReleaseRenderContext);
        root.DispatchEvent(StandardEvents.CreateRequestFrame(TimeSpan.Zero));

        session.Suspend();
        session.ReleaseRenderContext();
        session.Resume();
        session.ProcessFrame();
        session.Tick();

        Assert.Equal(1, root.FrameCount);
        Assert.Equal(255, host.LastFrame!.GetPixel(10, 10)[0]);
        Assert.True(root.IsAttached);
        Assert.True(root.IsLoaded);
        Assert.Equal(0, host.DisposeCount);
    }

    private sealed class ScheduledView : View
    {
        public int FrameCount { get; private set; }

        protected override void OnFrameDueCore()
        {
            base.OnFrameDueCore();
            FrameCount++;
            Style.Set("background", "#0000ff");
        }
    }

    private sealed class FakeHost : IPlatformHost
    {
        private readonly RenderBackendFactory _factory = new();
        private bool _disposed;
        private string _title = "session";

        public Size ClientSize { get; private set; } = new(64, 48);
        public float DpiScale => 1f;
        public bool IsRunning { get; private set; }
        public AppWindowState State { get; private set; }
        public Func<TimeSpan?>? FrameDelayQuery { get; set; }
        public int WakeCount;
        public int PresentCount { get; private set; }
        public void Wake() => Interlocked.Increment(ref WakeCount);
        public event Action<AppWindowState>? StateChanged;
        public void ChangeState(AppWindowState state)
        {
            State = state;
            StateChanged?.Invoke(state);
        }
        public string Title { get => _title; set => _title = value; }
        public CursorKind Cursor { get; set; }
        public KeyModifiers Modifiers => KeyModifiers.None;
        public int ShowCount { get; private set; }
        public int ShowAfterFirstFrameCount { get; private set; }
        public int PumpEventsCount { get; private set; }
        public int RenderContextCount { get; private set; }
        public int DisposeCount { get; private set; }
        public bool ThrowOnCreateRenderContext { get; init; }
        public Bitmap? LastFrame { get; private set; }
        public Exception? PresentationFailure { get; set; }

        public event Action<Size>? SizeChanged;
        public event Action<PointerInput>? PointerEvent;
        public event Action<Point, MouseAction, MouseButton>? MouseEvent
        {
            add { }
            remove { }
        }
        public event Action<WheelInput>? WheelEvent
        {
            add { }
            remove { }
        }
        public event Action<int, KeyAction>? KeyEvent
        {
            add { }
            remove { }
        }
        public event Action<string>? TextInput;
        public event Action? Tick
        {
            add { }
            remove { }
        }

        public void Show()
        {
            ShowCount++;
            IsRunning = true;
        }

        public void ShowAfterFirstFrame() => ShowAfterFirstFrameCount++;
        public void Close() => IsRunning = false;

        public void Resize(Size size)
        {
            ClientSize = size;
            SizeChanged?.Invoke(size);
        }

        public void RaisePointer(PointerInput input) => PointerEvent?.Invoke(input);
        public void RaiseText(string text) => TextInput?.Invoke(text);

        public IRenderContext CreateRenderContext()
        {
            RenderContextCount++;
            if (ThrowOnCreateRenderContext)
                throw new InvalidOperationException("renderer failure");
            return _factory.CreateContext(new RenderContextCreateInfo
            {
                CanvasSize = ClientSize,
                DpiScale = DpiScale,
                PresentFrame = (bitmap, _) =>
                {
                    if (PresentationFailure is { } failure) throw failure;
                    LastFrame = bitmap;
                    PresentCount++;
                }
            });
        }

        public void PumpEvents() => PumpEventsCount++;
        public void SetTextInputRect(Rect rect) { }
        public string GetClipboardText() => "";
        public void SetClipboardText(string text) { }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DisposeCount++;
            IsRunning = false;
        }
    }
}
