using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Square.Graphics;
using Square.Hosting;

namespace Square.Platform.Wayland;

internal sealed unsafe partial class WaylandHost : IPlatformHost, IPlatformCloseRequestSource, IPlatformTitleBarHitTest
{
    // SDL's video subsystem and event queue belong to one UI thread per process.
    private static int _videoInUse;
    private readonly object _wakeGate = new();
    private readonly string _backend;
    private readonly Sdl.EventType _wakeEvent;
    private readonly bool _resizable;
    private nint _window;
    private GCHandle _hitTestHandle;
    private IRenderContext? _renderContext;
    private bool _ownsVideo;
    private bool _disposed;
    private bool _closed;
    private bool _closing;
    private bool _wakeQueued;
    private TimeSpan _frameInterval;
    private string _title;

    internal WaylandHost(PlatformHostCreateInfo info)
    {
        if (info.OwnerHandle != 0 || info.IsModal || Interlocked.CompareExchange(ref _videoInUse, 1, 0) != 0)
            throw new PlatformNotSupportedException("The Wayland host supports one top-level window per process.");
        try
        {
            Sdl.SDL_GetVersion(out var version);
            if (version.Major != 2 || version.Minor < 26)
                throw new PlatformNotSupportedException($"The Wayland host requires SDL 2.26+ (found {version.Major}.{version.Minor}.{version.Patch}).");
            if (Sdl.SDL_GetCurrentVideoDriver() != 0)
                throw new InvalidOperationException("SDL video is already in use by another host.");
            if (Sdl.SDL_VideoInit("wayland") < 0)
                throw Sdl.Error("Cannot open the Wayland display (check WAYLAND_DISPLAY and XDG_RUNTIME_DIR)");
            _ownsVideo = true;
            _wakeEvent = (Sdl.EventType)Sdl.SDL_RegisterEvents(1);
            if ((uint)_wakeEvent == uint.MaxValue) throw Sdl.Error("SDL_RegisterEvents");
            Sdl.SDL_SetHint("SDL_QUIT_ON_LAST_WINDOW_CLOSE", "0");
            // Square does not consume file drops or extended preedit strings. SDL allocates their payloads.
            Sdl.SDL_EventState(0x1000, 0); // SDL_DROPFILE
            Sdl.SDL_EventState(0x1001, 0); // SDL_DROPTEXT
            Sdl.SDL_EventState(0x305, 0);  // SDL_TEXTEDITING_EXT

            _title = info.Title;
            _backend = info.RenderBackend;
            _resizable = info.BorderStyle == BorderStyle.Resizable;
            var flags = Sdl.WindowHidden | Sdl.WindowHighDpi;
            if (_resizable) flags |= Sdl.WindowResizable;
            if (info.TitleStyle != TitleStyle.System) flags |= Sdl.WindowBorderless;
            if (IsVulkan) flags |= Sdl.WindowVulkan;
            _window = Sdl.SDL_CreateWindow(_title, Sdl.WindowPosUndefined, Sdl.WindowPosUndefined,
                info.Width, info.Height, flags);
            if (_window == 0) throw Sdl.Error("SDL_CreateWindow");
            WindowId = Sdl.SDL_GetWindowID(_window);
            if (info.TitleStyle != TitleStyle.System)
            {
                _hitTestHandle = GCHandle.Alloc(this);
                if (Sdl.SDL_SetWindowHitTest(_window, &HitTest, GCHandle.ToIntPtr(_hitTestHandle)) < 0)
                    throw Sdl.Error("SDL_SetWindowHitTest");
            }
            UpdateMetrics();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private bool IsVulkan => string.Equals(_backend, "Vulkan", StringComparison.OrdinalIgnoreCase);
    internal uint WindowId { get; }
    public Size ClientSize { get; private set; }
    public float DpiScale { get; private set; } = 1;
    public bool IsRunning { get; private set; }
    public AppWindowState State { get; private set; }
    public Func<TimeSpan?>? FrameDelayQuery { get; set; }
    public Func<Point, bool>? IsDraggableTitleBar { get; set; }
    public string Title
    {
        get => _title;
        set
        {
            Sdl.SDL_SetWindowTitle(_window, value);
            _title = value;
        }
    }

    public event Action<Size>? SizeChanged;
    public event Action? Tick;
    public event Action? RenderRequested;
    public event Action<AppWindowState>? StateChanged;
    public event Action? Closed;
    public event EventHandler<CancelEventArgs>? Closing;

    public void Show()
    {
        if (_closed || IsRunning) return;
        Sdl.SDL_ShowWindow(_window);
        Sdl.SDL_StartTextInput();
        IsRunning = true;
        UpdateMetrics();
    }

    public void Close()
    {
        if (_closed || _closing) return;
        _closing = true;
        try
        {
            var args = new CancelEventArgs();
            Closing?.Invoke(this, args);
            if (args.Cancel) return;
            _closed = true;
            IsRunning = false;
            Sdl.SDL_HideWindow(_window);
            Closed?.Invoke();
        }
        finally { _closing = false; }
    }

    public void Minimize() => Sdl.SDL_MinimizeWindow(_window);
    public void Maximize() => Sdl.SDL_MaximizeWindow(_window);
    public void Restore() => Sdl.SDL_RestoreWindow(_window);

    private void UpdateMetrics()
    {
        Sdl.SDL_GetWindowSize(_window, out var width, out var height);
        Sdl.SDL_GetWindowSizeInPixels(_window, out var pixels, out _);
        var display = Sdl.SDL_GetWindowDisplayIndex(_window);
        var refresh = Sdl.SDL_GetCurrentDisplayMode(display, out var mode) == 0 ? mode.RefreshRate : 0;
        _frameInterval = TimeSpan.FromSeconds(1d / (refresh > 0 ? refresh : 60));
        if (width <= 0 || height <= 0 || pixels <= 0) return;
        var size = new Size(width, height);
        var scale = (float)pixels / width;
        if (ClientSize == size && DpiScale == scale) return;
        ClientSize = size;
        DpiScale = scale;
        SizeChanged?.Invoke(size);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static Sdl.HitTestResult HitTest(nint window, Sdl.Point* point, nint data)
    {
        var host = (WaylandHost)GCHandle.FromIntPtr(data).Target!;
        if (host._resizable && host.State == AppWindowState.Normal)
        {
            const int border = 5;
            var left = point->X < border;
            var right = point->X >= host.ClientSize.Width - border;
            if (point->Y < border)
                return left ? Sdl.HitTestResult.TopLeft : right ? Sdl.HitTestResult.TopRight : Sdl.HitTestResult.Top;
            if (point->Y >= host.ClientSize.Height - border)
                return left ? Sdl.HitTestResult.BottomLeft : right ? Sdl.HitTestResult.BottomRight : Sdl.HitTestResult.Bottom;
            if (left) return Sdl.HitTestResult.Left;
            if (right) return Sdl.HitTestResult.Right;
        }
        try
        {
            return host.IsDraggableTitleBar?.Invoke(new Point(point->X, point->Y)) == true
                ? Sdl.HitTestResult.Draggable : Sdl.HitTestResult.Normal;
        }
        catch (Exception ex)
        {
            // A managed hit-test failure must not unwind through the native SDL callback.
            Console.Error.WriteLine($"[Wayland] Title bar hit test failed: {ex}");
            return Sdl.HitTestResult.Normal;
        }
    }

    public IRenderContext CreateRenderContext()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_renderContext != null) return _renderContext;
        WaylandVulkanRenderTarget? target = null;
        if (IsVulkan)
        {
            var info = new Sdl.WindowManagerInfo { Version = new Sdl.Version { Major = 2, Minor = 26 } };
            if (Sdl.SDL_GetWindowWMInfo(_window, ref info) == 0) throw Sdl.Error("SDL_GetWindowWMInfo");
            if (info.Subsystem != 6 || info.Display == 0 || info.Surface == 0)
                throw new InvalidOperationException("SDL did not return a Wayland display and surface.");
            target = new WaylandVulkanRenderTarget(info.Display, info.Surface);
        }
        return _renderContext = RenderBackendRegistry.Get(_backend).CreateContext(new RenderContextCreateInfo
        {
            CanvasSize = ClientSize, DpiScale = DpiScale, NativeTarget = target,
            PresentFrame = IsVulkan ? null : PresentFrame,
            RequestRender = () => RenderRequested?.Invoke()
        });
    }

    private void PresentFrame(Bitmap bitmap, IReadOnlyList<Rect>? dirtyRects)
    {
        if (_closed || dirtyRects is { Count: 0 }) return;
        // SDL owns the destination and invalidates it on resize. Only pin the BGRA source for the blit.
        var dest = Sdl.SDL_GetWindowSurface(_window);
        if (dest == 0) throw Sdl.Error("SDL_GetWindowSurface");
        fixed (byte* pixels = bitmap.Pixels)
        {
            var bgra32 = BitConverter.IsLittleEndian ? 0x16362004u : 0x16862004u;
            var source = Sdl.SDL_CreateRGBSurfaceWithFormatFrom(pixels, bitmap.Width, bitmap.Height, 32, bitmap.Stride, bgra32);
            if (source == 0) throw Sdl.Error("SDL_CreateRGBSurfaceWithFormatFrom");
            try
            {
                if (Sdl.SDL_SetSurfaceBlendMode(source, 0) < 0 || Sdl.SDL_UpperBlitScaled(source, 0, dest, 0) < 0)
                    throw Sdl.Error("Copying the Square frame to the Wayland window");
            }
            finally { Sdl.SDL_FreeSurface(source); }
        }
        if (Sdl.SDL_UpdateWindowSurface(_window) < 0) throw Sdl.Error("SDL_UpdateWindowSurface");
    }

    public void Wake()
    {
        lock (_wakeGate)
        {
            if (_disposed || _wakeQueued) return;
            var e = new Sdl.Event { Type = _wakeEvent, WindowId = WindowId };
            if (Sdl.SDL_PushEvent(ref e) < 0) throw Sdl.Error("SDL_PushEvent");
            _wakeQueued = true;
        }
    }

    public void PumpEvents()
    {
        var clock = Stopwatch.StartNew();
        var nextFrame = TimeSpan.Zero;
        while (IsRunning)
        {
            var delay = FrameDelayQuery is { } query ? query() : TimeSpan.Zero;
            var now = clock.Elapsed;
            var wait = delay <= TimeSpan.Zero ? nextFrame - now : delay;
            var timeout = wait is { } due ? (int)Math.Clamp(Math.Ceiling(due.TotalMilliseconds), 0, int.MaxValue) : -1;
            var received = Sdl.SDL_WaitEventTimeout(out var e, timeout) != 0;
            if (!received && timeout < 0) throw Sdl.Error("SDL_WaitEventTimeout");
            var wake = false;
            for (var i = 0; received && IsRunning; i++)
            {
                if (e.Type == _wakeEvent)
                {
                    lock (_wakeGate) _wakeQueued = false;
                    wake = true;
                }
                else Dispatch(e);
                if (i == 127 || !IsRunning) break;
                received = Sdl.SDL_PollEvent(out e) != 0;
            }
            if (IsRunning && (wake || wait.HasValue && clock.Elapsed - now >= wait.Value))
            {
                nextFrame = clock.Elapsed + _frameInterval;
                Tick?.Invoke();
            }
        }
    }

    private void HandleWindowEvent(Sdl.WindowEvent action)
    {
        switch (action)
        {
            case Sdl.WindowEvent.Exposed:
                UpdateMetrics();
                RenderRequested?.Invoke();
                break;
            case Sdl.WindowEvent.SizeChanged:
            case Sdl.WindowEvent.DisplayChanged:
                UpdateMetrics();
                break;
            case Sdl.WindowEvent.Minimized: SetState(AppWindowState.Minimized); break;
            case Sdl.WindowEvent.Maximized: SetState(AppWindowState.Maximized); break;
            case Sdl.WindowEvent.Restored: SetState(AppWindowState.Normal); break;
            case Sdl.WindowEvent.FocusLost: Modifiers = KeyModifiers.None; break;
            case Sdl.WindowEvent.Close: Close(); break;
        }
    }

    private void SetState(AppWindowState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }

    public void Dispose()
    {
        lock (_wakeGate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        IsRunning = false;
        _closed = true;
        try { _renderContext?.Dispose(); }
        finally
        {
            if (_window != 0) Sdl.SDL_DestroyWindow(_window);
            _window = 0;
            if (_hitTestHandle.IsAllocated) _hitTestHandle.Free();
            if (_nativeCursor != 0) Sdl.SDL_FreeCursor(_nativeCursor);
            if (_ownsVideo) Sdl.SDL_VideoQuit();
            Volatile.Write(ref _videoInUse, 0);
        }
    }
}
