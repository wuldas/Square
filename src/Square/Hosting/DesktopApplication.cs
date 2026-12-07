using System.Collections.Concurrent;
using System.Diagnostics;
using Square.Backends;
using Square.Controls;
using Square.CSS.Engine;
using Square.Events;
using Square.Graphics;
using Square.Html;
using Square.Rendering;
using Square.Platform;
using Square.Runtime;
using Square.UI;
using Square.UI.ElementApi;
using Square.UI.Scrolling;
using Reconciler = Square.UI.Reconciler;

namespace Square.Hosting;

/// <summary>桌面平台应用程序：驱动平台宿主、布局、渲染与输入分发。</summary>
public sealed partial class DesktopApplication : Application, IAppWindowRuntime
{
    private static readonly Color DefaultSelectionBackground = Color.FromRgb(51, 144, 255);
    private static readonly Color DefaultSelectionForeground = Color.White;

    /// <summary>未提供配置时的 Inspector 高亮默认四层颜色。</summary>
    private static readonly ElementInspectionHighlightOptions DefaultInspectorHighlightOptions = new(
        Color.FromRgba(111, 168, 220, 168),
        Color.FromRgba(147, 196, 125, 140),
        Color.FromRgba(250, 215, 132, 166),
        Color.FromRgba(246, 178, 107, 140));

    private readonly UIDocument _document;
    private readonly Element _root;
    private readonly PlatformHostCreateInfo _hostCreateInfo;
    private readonly LayoutEngine _layout = new();
    private readonly DisplayTree _displayTree = new();
    private readonly NativeViewSynchronizer _nativeViews;
    private readonly Dictionary<Element, double> _scheduledFrames = [];
    private readonly ConcurrentQueue<TaskCompletionSource<Bitmap>> _pendingRendererCaptures = new();
    private bool _rendererCapturesClosed;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastAnimationTickSeconds;
    private IPlatformHost? _host;
    private IRenderContext? _renderContext;
    private (long Structure, long Focus) _lastFocusScan = (-1, -1);
    private Element? _lastTreeFocus;
    private Element? _focusedElement;
    private ITextEditor? _focusedEditor;
    private TextSelectionState? _textSelection;
    private Point? _pendingTextSelectionPoint;
    private Element? _pendingTextSelectionHit;
    private Rect _textSelectionOverlayDirtyBounds = Rect.Empty;
    private bool _isSelectingText;
    private Element? _pointerDownTarget;
    private Element? _draggingScrollbar;
    private Element? _pressedScrollbar;
    private ScrollbarPart _pressedScrollbarPart;
    private bool _scrollbarCornerPressed;
    private double _nextScrollbarRepeatSeconds;
    private Splitter? _draggingSplitter;
    private Point? _pendingSplitterPoint;
    private Element? _lastClickTarget;
    private Point _lastClickPoint;
    private double _lastClickSeconds = double.NegativeInfinity;
    private readonly List<Element> _hoverPath = [];
    private Element? _hoveringScrollbar;
    private readonly List<Element> _activePath = [];
    private readonly TooltipPopup _tooltipPopup;
    private Element? _tooltipTarget;
    private bool _renderRequested;
    private KeyModifiers? _devToolsModifiers;
    private long? _pointerOwner;
    private Point _gesturePoint;
    private long _inspectorOwner;
    private long? _presentedOverlayOwner;
    private int? _inspectorHighlightDebugId;
    private bool _inspectorModeEnabled;
    private ElementInspectionHighlightOptions? _inspectorHighlightOptions;
    private bool _inspectorOverlayDirty;
    private bool _inspectorConsumeNextPointerUp;
    private ElementInspectionHighlightOptions? _inspectorRenderedOptions;
    private SolidColorBrush? _inspectorContentBrush;
    private SolidColorBrush? _inspectorPaddingBrush;
    private SolidColorBrush? _inspectorBorderBrush;
    private SolidColorBrush? _inspectorMarginBrush;
    private Pen? _inspectorBorderOutlinePen;
    private ElementInspectionStyleEditor? _inspectionStyleEditor;
    private readonly Dictionary<int, Element> _inspectionElements = [];
    private long _inspectionStructure = -1;
    private int _hotReloadPending;
    private IDisposable? _textLayoutScope;
    private bool _sessionPrepared;
    private bool _sessionSuspended;
    private bool _firstFrameShown;
    private int _activePointerId = -1;
    private Point _touchDownPoint;
    private bool _touchMoved;
    private Element? _touchDownTarget;

    /// <summary>渲染帧提交到后端后触发，可用于原生宿主与性能测量。</summary>
    public event Action? FramePresented;

    /// <summary>主窗口。</summary>
    public AppWindow MainWindow { get; }

    /// <summary>Inspector 点选元素时触发；参数为发起点选的 owner ID 与元素调试 ID。</summary>
    public event Action<long, int>? InspectorNodeSelected;
    /// <summary>Inspector 点选被新 owner 接管或 Escape 取消时触发；参数为被取消的 owner ID。</summary>
    public event Action<long>? InspectorModeCanceled;
    /// <summary>基于现有窗口构造桌面应用程序。</summary>
    public DesktopApplication(AppWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        MainWindow = window;
        _document = window.WindowDocument;
        _root = _document.DocumentElement;
        _nativeViews = new NativeViewSynchronizer(_root);
        _hostCreateInfo = window.CreateHostInfo();
        window.BindApplication(Dispatcher, this);
        InspectorNodeSelected += window.RaiseInspectorNodeSelected;
        InspectorModeCanceled += window.RaiseInspectorModeCanceled;
        _tooltipPopup = new TooltipPopup();
        _document.Body.Children.Add(_tooltipPopup);
    }

    /// <summary>兼容构造函数：直接由内容根构造单窗口应用程序。</summary>
    [Obsolete("Create an AppWindow, call Load(content), then pass it to DesktopApplication.")]
    public DesktopApplication(Element contentRoot, PlatformHostCreateInfo hostCreateInfo)
        : this(CreateWindow(contentRoot, hostCreateInfo))
    {
    }

    /// <summary>主窗口对应的文档。</summary>
    public Document Document => _document;

    /// <summary>渲染后端名称（已废弃，请使用 <see cref="AppWindow.RenderBackend"/>）。</summary>
    [Obsolete("Use MainWindow.RenderBackend.")]
    public string RenderBackend
    {
        get => MainWindow.RenderBackend;
        set
        {
            if (IsRunning)
                throw new InvalidOperationException(
                    "The render backend cannot be changed while the application is running.");
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            MainWindow.RenderBackend = value;
            _hostCreateInfo.RenderBackend = value;
        }
    }

    /// <summary>窗口背景色（已废弃，请使用 <see cref="AppWindow.Background"/>）。</summary>
    [Obsolete("Use MainWindow.Background.")]
    public Color Background
    {
        get => MainWindow.Background;
        set => MainWindow.Background = value;
    }

    /// <summary>渲染模式（已废弃，请使用 <see cref="AppWindow.RenderingMode"/>）。</summary>
    [Obsolete("Use MainWindow.RenderingMode.")]
    public RenderMode RenderingMode
    {
        get => MainWindow.RenderingMode;
        set => MainWindow.RenderingMode = value;
    }

    /// <summary>最大脏矩形数量（已废弃，请使用 <see cref="AppWindow.MaxDirtyRectCount"/>）。</summary>
    [Obsolete("Use MainWindow.MaxDirtyRectCount.")]
    public int MaxDirtyRectCount
    {
        get => MainWindow.MaxDirtyRectCount;
        set => MainWindow.MaxDirtyRectCount = value;
    }

    /// <summary>触发全帧重绘的脏区面积比例上限（已废弃，请使用 <see cref="AppWindow.MaxDirtyAreaRatio"/>）。</summary>
    [Obsolete("Use MainWindow.MaxDirtyAreaRatio.")]
    public float MaxDirtyAreaRatio
    {
        get => MainWindow.MaxDirtyAreaRatio;
        set => MainWindow.MaxDirtyAreaRatio = value;
    }

    /// <summary>是否显示渲染诊断覆盖层（已废弃，请使用 <see cref="AppWindow.ShowRenderDiagnosticsOverlay"/>）。</summary>
    [Obsolete("Use MainWindow.ShowRenderDiagnosticsOverlay.")]
    public bool ShowRenderDiagnosticsOverlay
    {
        get => MainWindow.ShowRenderDiagnosticsOverlay;
        set => MainWindow.ShowRenderDiagnosticsOverlay = value;
    }

    /// <summary>是否显示脏区合并矩形覆盖层（已废弃，请使用 <see cref="AppWindow.ShowDirtyUnionOverlay"/>）。</summary>
    [Obsolete("Use MainWindow.ShowDirtyUnionOverlay.")]
    public bool ShowDirtyUnionOverlay
    {
        get => MainWindow.ShowDirtyUnionOverlay;
        set => MainWindow.ShowDirtyUnionOverlay = value;
    }

    /// <summary>最近一次渲染诊断信息（已废弃，请使用 <see cref="AppWindow.LastRenderDiagnostics"/>）。</summary>
    [Obsolete("Use MainWindow.LastRenderDiagnostics.")]
    public RenderDiagnostics LastRenderDiagnostics => MainWindow.LastRenderDiagnostics;

    /// <summary>全局按键事件（已废弃，请使用 <see cref="AppWindow.GlobalKeyEvent"/>）。</summary>
    [Obsolete("Use MainWindow.GlobalKeyEvent.")]
    public event Action<int, KeyAction>? GlobalKeyEvent
    {
        add => MainWindow.GlobalKeyEvent += value;
        remove => MainWindow.GlobalKeyEvent -= value;
    }

    private static AppWindow CreateWindow(Element contentRoot, PlatformHostCreateInfo hostCreateInfo)
    {
        ArgumentNullException.ThrowIfNull(contentRoot);
        ArgumentNullException.ThrowIfNull(hostCreateInfo);
        var window = new AppWindow(hostCreateInfo.Title, hostCreateInfo.Width, hostCreateInfo.Height)
        {
            RenderBackend = hostCreateInfo.RenderBackend,
            SoftwareDoubleBufferingEnabled = hostCreateInfo.SoftwareDoubleBufferingEnabled,
            TitleStyle = hostCreateInfo.TitleStyle,
            BorderStyle = hostCreateInfo.BorderStyle
        };
        window.Load(contentRoot);
        return window;
    }

    protected override void RunCore()
    {
        SquareHotReloadHandler.Register(this);
        try
        {
            RunRegisteredApplication();
        }
        finally
        {
            SquareHotReloadHandler.Unregister(this);
        }
    }

    private void RunRegisteredApplication()
    {
        try
        {
            PrepareSession();
            _hostCreateInfo.Title = MainWindow.Title;
            _hostCreateInfo.RenderBackend = MainWindow.RenderBackend;
            _hostCreateInfo.SoftwareDoubleBufferingEnabled = MainWindow.SoftwareDoubleBufferingEnabled;
            _hostCreateInfo.TitleStyle = MainWindow.TitleStyle;
            _hostCreateInfo.BorderStyle = MainWindow.BorderStyle;
            var host = PlatformRegistry.Get().CreateHost(_hostCreateInfo);
            AttachSessionHost(host);
            host.Show();
            ProcessSessionFrame();
            host.PumpEvents();
        }
        finally
        {
            DetachSession();
        }
    }

    internal void PrepareSession(ITextLayoutProviderSource? hostTextLayout = null)
    {
        if (_sessionPrepared) return;
        _sessionPrepared = true;
        _layout.EnableRetainedFlexLayout();
        _firstFrameShown = false;
        lock (_pendingRendererCaptures) _rendererCapturesClosed = false;
        _lastAnimationTickSeconds = _clock.Elapsed.TotalSeconds;

        BackendRegistration.RegisterDefaults();
        Square.Controls.ControlRegistration.RegisterDefaults();
        var renderBackend = MainWindow.RenderBackend;
        var provider = hostTextLayout?.TextLayoutProvider;
        if (provider == null && RenderBackendRegistry.TryGet(renderBackend, out var registeredFactory) &&
            registeredFactory is ITextLayoutProviderSource source)
            provider = source.TextLayoutProvider;
        _textLayoutScope = provider == null ? null : TextLayoutProviderContext.Push(provider);

        MainWindow.RegisterGlobalCssScope(_root);
        _document.Build();
        CssStyleReconciler.ReapplyScopesToTree(_root);
        var lifecycle = (IComponentLifecycle)_root;
        // 先注册帧调度，再 OnAttached：组件在 OnAttached 里 RequestAnimationFrame 才能被调度
        _root.AddEventListener(StandardEvents.RequestFrame, HandleFrameRequest);
        _document.AddEventListener(StandardEvents.RequestFrame, HandleFrameRequest);
        lifecycle.OnAttached();
    }


    internal void AttachSessionHost(IPlatformHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!_sessionPrepared) throw new InvalidOperationException("The application session is not prepared.");
        if (_host != null) throw new InvalidOperationException("The application host is already attached.");
        _host = host;
        MainWindow.Attach(host);
        AttachHostEvents(host);
    }

    internal void NotifySessionFocusLost()
    {
        if (_host == null) return;
        ClearInputInteractionState();
        ClearHoverInteractionState();
        RequestRender();
    }

    internal void NotifySessionPointerExited()
    {
        if (_host == null) return;
        ClearHoverInteractionState();
        _host.Cursor = CursorKind.Arrow;
        RequestRender();
    }

    internal bool ProcessSessionFrame()
    {
        if (_sessionSuspended) return false;
        if (!EnsureRenderer()) return false;
        if (!_root.IsLoaded) ((IComponentLifecycle)_root).OnLoaded();
        RenderFrame();
        if (!_firstFrameShown)
        {
            _host?.ShowAfterFirstFrame();
            _firstFrameShown = true;
        }
        return true;
    }
    internal void ProcessSessionTick()
    {
        if (_sessionSuspended) return;
        _frameProcessingDepth++;
        try
        {
            if (_renderContext == null || !_root.IsLoaded) ProcessSessionFrame();
            else HandleTick();
        }
        finally
        {
            if (--_frameProcessingDepth == 0) FrameRequested?.Invoke();
        }
    }

    internal void SuspendSession()
    {
        if (_sessionSuspended) return;
        _sessionSuspended = true;
        _frameClockIdle = true;
        NotifyFrameRequested();
    }

    internal void ResumeSession()
    {
        if (!_sessionSuspended) return;
        _sessionSuspended = false;
        _lastAnimationTickSeconds = _clock.Elapsed.TotalSeconds;
        RequestRender();
    }

    internal void ReleaseSessionRenderContext()
    {
        var context = _renderContext;
        _renderContext = null;
        context?.Dispose();
        _root.InvalidateLayout();
        RequestRender();
    }

    internal void DetachSession()
    {
        lock (_pendingRendererCaptures) _rendererCapturesClosed = true;
        FailRendererCaptures(new InvalidOperationException("The application session ended before renderer capture completed."));
        if (!_sessionPrepared && _host == null && _textLayoutScope == null) return;

        Exception? cleanupException = null;
        void Cleanup(Action action)
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                cleanupException ??= exception;
            }
        }

        var host = _host;
        if (host != null)
            Cleanup(() => DetachHostEvents(host));
        Cleanup(ClearTransientInteractionState);

        Cleanup(() => _root.RemoveEventListener(StandardEvents.RequestFrame, HandleFrameRequest));
        Cleanup(() => _document.RemoveEventListener(StandardEvents.RequestFrame, HandleFrameRequest));
        _scheduledFrames.Clear();
        if (_root.IsLoaded) Cleanup(() => ((IComponentLifecycle)_root).OnUnloaded());
        if (_root.IsAttached) Cleanup(() => ((IComponentLifecycle)_root).OnDetached());
        Cleanup(() => CssStyleReconciler.UnregisterScopesForTree(_root));
        Cleanup(_layout.ClearCachedYoga);
        if (_renderContext != null)
        {
            var renderContext = _renderContext;
            _renderContext = null;
            Cleanup(renderContext.Dispose);
        }
        if (host != null)
        {
            Cleanup(() => MainWindow.Detach(host));
            _host = null;
            Cleanup(host.Dispose);
        }
        _firstFrameShown = false;
        if (_textLayoutScope != null)
        {
            var textLayoutScope = _textLayoutScope;
            _textLayoutScope = null;
            Cleanup(textLayoutScope.Dispose);
        }
        _sessionSuspended = false;
        _sessionPrepared = false;
        FramePresented = null;
        FrameRequested = null;
        if (cleanupException != null) throw cleanupException;
    }
    internal bool HasSessionHost => _host != null;

    private bool EnsureRenderer()
    {
        if (_renderContext != null) return true;
        if (_host == null) return false;
        var size = _host.ClientSize;
        if (size.Width <= 0 || size.Height <= 0) return false;
        try
        {
            _renderContext = _host.CreateRenderContext();
        }
        catch (Exception exception)
        {
            FailRendererCaptures(exception);
            throw;
        }
        return true;
    }

    private void HandleHostSizeChanged(Size size)
    {
        if (_host == null || _sessionSuspended || size.Width <= 0 || size.Height <= 0) return;
        // Some hosts resize their render context before publishing SizeChanged.
        if (_renderContext != null && (_renderContext.CanvasSize != size || _renderContext.DpiScale != _host.DpiScale))
        {
            if (_renderContext is IDpiResizableRenderContext dpiResizable)
                dpiResizable.Resize(size, _host.DpiScale);
            else if (_renderContext is IResizableRenderContext resizable)
                resizable.Resize(size);
        }
        if (!ProcessSessionFrame()) RequestRender();
    }

    private void AttachHostEvents(IPlatformHost host)
    {
        host.SizeChanged += HandleHostSizeChanged;
        host.PointerEvent += HandlePointerInput;
        host.WheelEvent += HandleWheel;
        host.MouseEvent += HandleMouseFromHost;
        host.KeyEvent += HandleKey;
        host.TextInput += HandleTextInput;
        host.Tick += ProcessSessionTick;
        host.RenderRequested += RequestRender;
        host.StateChanged += HandleHostStateChanged;
        host.FrameDelayQuery = () => NextFrameDelay;
        if (host is IPlatformTitleBarHitTest chrome)
            chrome.IsDraggableTitleBar = point => !_inspectorModeEnabled && IsDraggableTitleBar(point, HitTest(point));
        Dispatcher.WorkAvailable += NotifyFrameRequested;
        _document.Context.Reconciler.WorkAvailable += NotifyFrameRequested;
    }

    private void DetachHostEvents(IPlatformHost host)
    {
        host.SizeChanged -= HandleHostSizeChanged;
        host.PointerEvent -= HandlePointerInput;
        host.WheelEvent -= HandleWheel;
        host.MouseEvent -= HandleMouseFromHost;
        host.KeyEvent -= HandleKey;
        host.TextInput -= HandleTextInput;
        host.Tick -= ProcessSessionTick;
        host.RenderRequested -= RequestRender;
        host.StateChanged -= HandleHostStateChanged;
        host.FrameDelayQuery = null;
        if (host is IPlatformTitleBarHitTest chrome) chrome.IsDraggableTitleBar = null;
        Dispatcher.WorkAvailable -= NotifyFrameRequested;
        _document.Context.Reconciler.WorkAvailable -= NotifyFrameRequested;
    }

    private void HandlePointerInput(PointerInput input)
    {
        if (_sessionSuspended || _host == null) return;
        if (input.DeviceKind == PointerDeviceKind.Mouse)
        {
            var action = input.Action switch
            {
                PointerAction.Down => MouseAction.Down,
                PointerAction.Move => MouseAction.Move,
                PointerAction.Up or PointerAction.Cancel => MouseAction.Up,
                _ => MouseAction.Move
            };
            HandleMouseWithPointer(input.Position, action, input.Button, input);
            return;
        }

        if (!input.IsPrimary) return;

        // 触摸点选同样先于应用的 pointerdown/move/cancel 派发。
        if (_inspectorModeEnabled || (_inspectorConsumeNextPointerUp && input.Action is PointerAction.Move or PointerAction.Up))
        {
            switch (input.Action)
            {
                case PointerAction.Down:
                    HandleInspectorPointer(input.Position, MouseAction.Down);
                    return;
                case PointerAction.Move:
                    HandleInspectorPointer(input.Position, MouseAction.Move);
                    return;
                case PointerAction.Up:
                    HandleInspectorPointer(input.Position, MouseAction.Up);
                    return;
                default:
                    _inspectorConsumeNextPointerUp = false;
                    return;
            }
        }

        if (input.Action == PointerAction.Down)
        {
            if (_activePointerId >= 0) return;
            _activePointerId = input.PointerId;
            _touchDownPoint = input.Position;
            _touchMoved = false;
            _touchDownTarget = HitTest(input.Position);
            HandleMouseWithPointer(input.Position, MouseAction.Down, input.Button, input);
            UpdateHoverPath(null);
            return;
        }

        if (_activePointerId != input.PointerId) return;
        switch (input.Action)
        {
            case PointerAction.Move:
            {
                if (!_touchMoved)
                {
                    var dx = input.Position.X - _touchDownPoint.X;
                    var dy = input.Position.Y - _touchDownPoint.Y;
                    _touchMoved = dx * dx + dy * dy > 64;
                    if (!_touchMoved)
                    {
                        _touchDownTarget?.DispatchTrusted(StandardEvents.CreatePointerMove(input));
                        return;
                    }

                    _pointerDownTarget = null;
                    ClearActivePath();
                    _touchDownTarget?.DispatchTrusted(StandardEvents.CreatePointerCancel(input));
                    _document.ClearPointerCapture(input.PointerId);
                }

                HandleMouseWithPointer(input.Position, MouseAction.Move, input.Button, input);
                UpdateHoverPath(null);
                return;
            }
            case PointerAction.Up:
                HandleMouseWithPointer(input.Position, MouseAction.Up, input.Button, input);
                UpdateHoverPath(null);
                ClearTouchPointerState();
                return;
            case PointerAction.Cancel:
                _pointerDownTarget = null;
                _touchDownTarget?.DispatchTrusted(StandardEvents.CreatePointerCancel(input));
                HandleMouse(input.Position, MouseAction.Up, MouseButton.None);
                UpdateHoverPath(null);
                ClearTouchPointerState();
                return;
        }
    }

    private void ClearTouchPointerState()
    {
        _activePointerId = -1;
        _touchMoved = false;
        _touchDownTarget = null;
    }

    private void HandleFrameRequest(Event e)
    {
        // Target 为派发源；不要用 CurrentTarget（冒泡到 root 时已是 root）。
        // 只登记到期时间，不立刻 _renderRequested——否则会在每次帧时钟 tick
        // 都做全窗口软件 Clear+Present，动画 CPU 极高。
        if (e is FrameRequestEvent args && e.Target is Element { IsAttached: true, IsEffectivelyVisible: true } target)
        {
            var requestedTime = _clock.Elapsed.TotalSeconds + args.IntervalSeconds;
            if (!_scheduledFrames.TryGetValue(target, out var current) || requestedTime < current)
                _scheduledFrames[target] = requestedTime;
        }
        e.StopPropagation();
        NotifyFrameRequested();
    }

    internal bool HasPendingSessionFrame =>
        _sessionPrepared && !_sessionSuspended && _host != null &&
        _host.ClientSize.Width > 0 && _host.ClientSize.Height > 0 &&
        (Volatile.Read(ref _renderRequested) || Dispatcher.HasWork || _pendingRendererCaptures.Count > 0 ||
         _document.Context.Reconciler.HasWork || CssStyleReconciler.HasWorkForTree(_root) ||
         CssStyleReconciler.HasRunningAnimationsForTree(_root) ||
         _scheduledFrames.Count > 0 || HasVisualInvalidation(_root));
    internal ITextEditor? FocusedTextEditor
    {
        get
        {
            SyncFocusedElementFromTree();
            return _focusedEditor;
        }
    }
    internal bool HasFocusedTextEditor => FocusedTextEditor != null;
    internal Square.Controls.ITextInputClient? FocusedTextInputClient => FocusedTextEditor as Square.Controls.ITextInputClient;

    internal bool HandleBackSession()
    {
        if (_host == null || _sessionSuspended) return false;
        if (!_displayTree.DismissTopmostPopupOnEscape()) return false;
        SyncFocusedElementFromTree();
        RequestRender();
        ProcessSessionFrame();
        return true;
    }

    /// <inheritdoc/>
    public void RequestRender()
    {
        Volatile.Write(ref _renderRequested, true);
        NotifyFrameRequested();
    }

    internal void QueueHotReloadUpdate()
    {
        if (!IsRunning || Interlocked.Exchange(ref _hotReloadPending, 1) != 0) return;

        Dispatcher.Invoke(() =>
        {
            Volatile.Write(ref _hotReloadPending, 0);
            if (IsRunning) ApplyHotReload();
        });
        RequestRender();
    }

    private void ApplyHotReload()
    {
        var contentChanged = MainWindow.Content is { } content && HasHotReloadChanges(content);
        var titleBarChanged = MainWindow.CustomTitleBar is { } titleBar && HasHotReloadChanges(titleBar);
        if (!contentChanged && !titleBarChanged)
        {
            InvalidatePaintSubtree(_root);
            RequestRender();
            return;
        }

        ClearTransientInteractionState();
        if (contentChanged && MainWindow.Content is { } changedContent)
            RebuildTopLevelComponent(changedContent);
        if (titleBarChanged && MainWindow.CustomTitleBar is { } changedTitleBar)
            RebuildTopLevelComponent(changedTitleBar);

        CssStyleReconciler.ReapplyScopesToTree(_root);
        _root.InvalidateLayout();
        RequestRender();
    }

    private static bool HasHotReloadChanges(Element element)
    {
        if (element is ISquareHotReloadComponent { HasHotReloadChanges: true }) return true;
        foreach (var child in element.Children)
            if (HasHotReloadChanges(child)) return true;
        return false;
    }

    private void RebuildTopLevelComponent(Element component)
    {
        if (component is not ISquareHotReloadComponent hotReloadComponent)
        {
            ReportHotReloadDiagnostic(
                "Square Hot Reload requires a generated top-level component: ", component, null, TraceEventType.Warning);
            return;
        }

        var lifecycle = (IComponentLifecycle)component;
        var wasLoaded = component.IsLoaded;
        var wasAttached = component.IsAttached;
        if (wasLoaded) lifecycle.OnUnloaded();
        if (wasAttached) lifecycle.OnDetached();
        try
        {
            hotReloadComponent.RebuildAfterHotReload();
        }
        catch (Exception exception)
        {
            ReportHotReloadDiagnostic("Square Hot Reload failed to rebuild ", component, exception, TraceEventType.Error);
        }
        finally
        {
            try
            {
                if (wasAttached) lifecycle.OnAttached();
                if (wasLoaded) lifecycle.OnLoaded();
            }
            catch (Exception exception)
            {
                ReportHotReloadDiagnostic(
                    "Square Hot Reload failed to restore lifecycle for ", component, exception, TraceEventType.Error);
            }
        }
    }

    /// <summary>
    /// 保留原始完整 Debug 输出，同时向窗口 DiagnosticMessage 订阅者转发同一条消息；
    /// Release 且无订阅者时不构造任何字符串（Debug.WriteLine 调用点随条件编译移除）。
    /// </summary>
    private void ReportHotReloadDiagnostic(string prefix, Element component, Exception? exception, TraceEventType level)
    {
        if (!MainWindow.HasDiagnosticListeners)
        {
            Debug.WriteLine(FormatHotReloadDiagnostic(prefix, component, exception));
            return;
        }

        var message = FormatHotReloadDiagnostic(prefix, component, exception);
        MainWindow.RaiseDiagnosticMessage(level, message);
        Debug.WriteLine(message);
    }

    private static string FormatHotReloadDiagnostic(string prefix, Element component, Exception? exception) =>
        exception is null
            ? $"{prefix}{component.GetType().FullName}"
            : $"{prefix}{component.GetType().FullName}: {exception}";

    private void ClearTransientInteractionState()
    {
        ClearInputInteractionState();
        ClearHoverInteractionState();
        _scheduledFrames.Clear();
        _inspectorHighlightDebugId = null;
        _inspectorHighlightOptions = null;
        _inspectorOverlayDirty = true;
    }

    private void ClearInputInteractionState()
    {
        CancelPointerGesture();
        (_focusedElement as IFocusableElement)?.Unfocus();
        _focusedElement = null;
        _focusedEditor = null;
        _textSelectionOverlayDirtyBounds = Rect.Empty;
        ClearDocumentSelection();
        ClearTouchPointerState();
    }

    private void CancelPointerGesture()
    {
        _pointerOwner = null;
        if (_isSelectingText) _focusedEditor?.HandlePointerUp(MapPointerPoint(_focusedElement, _gesturePoint));
        _isSelectingText = false;
        if (_textSelection != null) _textSelection.IsSelecting = false;
        _pendingTextSelectionPoint = null;
        _pendingTextSelectionHit = null;
        _document.ClearPointerCapture(0);
        _pointerDownTarget = null;
        if (_draggingScrollbar is { } activeDraggingScrollbar)
            EndScrollbarInteraction(activeDraggingScrollbar);
        _draggingScrollbar = null;
        if (_pressedScrollbar is { } activePressedScrollbar)
            EndScrollbarInteraction(activePressedScrollbar);
        _pressedScrollbar = null;
        _pressedScrollbarPart = ScrollbarPart.None;
        _scrollbarCornerPressed = false;
        _draggingSplitter = null;
        _pendingSplitterPoint = null;
        _lastClickTarget = null;
        _lastClickSeconds = double.NegativeInfinity;
        ClearActivePath();
    }

    private void ClearHoverInteractionState()
    {
        UpdateHoverPath(null);
        _tooltipTarget = null;
        _tooltipPopup.Anchor = null;
        _tooltipPopup.Close();
        _hoveringScrollbar?.ClearScrollbarHover();
        _hoveringScrollbar = null;
    }

    private static void InvalidatePaintSubtree(Element element)
    {
        element.InvalidatePaint();
        foreach (var child in element.Children)
            InvalidatePaintSubtree(child);
    }

    /// <inheritdoc/>
    public void Close()
    {
        MainWindow.Close();
    }

    /// <inheritdoc/>
    public Task InjectPointerAsync(DevToolsPointerInput input) => Dispatcher.InvokeAsync(() =>
    {
        WithDevToolsModifiers(input.Modifiers, () => HandleMouse(input.Position, input.Action, input.Button));
    });

    /// <inheritdoc/>
    public Task InjectKeyAsync(DevToolsKeyInput input) => Dispatcher.InvokeAsync(() =>
    {
        WithDevToolsModifiers(input.Modifiers, () => HandleKey(input.KeyCode, input.Action));
    });

    Task IAppWindowRuntime.InjectPreviewPointerAsync(DevToolsPointerInput input, long owner, CancellationToken token) =>
        InvokeOnDispatcherAsync(_ => WithDevToolsModifiers(input.Modifiers,
            () => DispatchMouse(input.Position, input.Action, input.Button, owner)), token);

    void IAppWindowRuntime.ReleasePreviewPointer(long owner)
    {
        if (!MainWindow.IsClosed) Dispatcher.Invoke(() =>
        {
            if (_pointerOwner != owner) return;
            CancelPointerGesture();
            RequestRender();
        });
    }

    Task<bool> IAppWindowRuntime.InjectPreviewKeyAsync(DevToolsKeyInput key, bool repeat, CancellationToken token) =>
        InvokeOnDispatcherAsync(_ =>
        {
            var accepted = false;
            WithDevToolsModifiers(key.Modifiers, () => accepted = DispatchKey(key.KeyCode, key.Action, repeat));
            return accepted;
        }, token);

    /// <inheritdoc/>
    public Task InjectTextAsync(string text) => Dispatcher.InvokeAsync(() => HandleTextInput(text ?? ""));

    /// <inheritdoc/>
    public Task InjectWheelAsync(DevToolsWheelInput input) => Dispatcher.InvokeAsync(() =>
    {
        WithDevToolsModifiers(input.Modifiers, () => HandleWheel(new WheelInput(
            input.Position,
            input.DeltaX,
            input.DeltaY,
            input.IsPrecise,
            input.IsInertial)));
    });

    /// <inheritdoc/>
    public Task<Bitmap> CaptureRendererBitmapAsync()
    {
        var completion = new TaskCompletionSource<Bitmap>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingRendererCaptures)
        {
            if (_rendererCapturesClosed)
            {
                completion.SetException(new InvalidOperationException("Renderer capture is unavailable after the application session ends."));
                return completion.Task;
            }
            _pendingRendererCaptures.Enqueue(completion);
        }
        Dispatcher.Invoke(() =>
        {
            if (completion.Task.IsCompleted) return;
            if (_host == null || _renderContext == null)
            {
                completion.TrySetException(new InvalidOperationException(
                    "The application must be running before renderer capture is available."));
            }
        });
        return completion.Task;
    }

    private void FailRendererCaptures(Exception exception)
    {
        lock (_pendingRendererCaptures)
        {
            while (_pendingRendererCaptures.TryDequeue(out var completion))
                completion.TrySetException(exception);
        }
    }

    private void CompleteRendererCaptures()
    {
        while (_pendingRendererCaptures.TryDequeue(out var completion))
        {
            if (completion.Task.IsCompleted) continue;
            try
            {
                completion.SetResult(ReadRendererBitmap());
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        }
    }

    private Bitmap ReadRendererBitmap(bool captureClient = false, bool omitOverlay = false)
    {
        if (!omitOverlay)
        {
            if (_renderContext is IRenderBitmapSource { IsCaptureAvailable: true } liveSource)
                return liveSource.CaptureBitmap();
            if (captureClient && _renderContext is IPresentedFrameSource source && source.TryCapturePresentedFrame() is { } image)
                return image;
        }

        using var textLayoutScope = TextLayoutProviderContext.Push(Square.Text.OpenTypeTextLayoutProvider.Shared);
        using var capture = new RenderBackendFactory().CreateContext(new RenderContextCreateInfo
        {
            CanvasSize = _host!.ClientSize,
            DpiScale = _host.DpiScale
        });
        capture.Clear(MainWindow.Background);
        RenderDocument(capture);
        if (captureClient && !omitOverlay) RenderInspectorOverlay(capture);
        RenderDiagnosticsOverlay(capture);
        capture.Flush();
        return ((IRenderBitmapSource)capture).CaptureBitmap();
    }

    Task<PresentedFrame?> IAppWindowRuntime.CapturePresentedFrameAsync(CancellationToken token, long? excludeOverlayOwner) =>
        InvokeOnDispatcherAsync<PresentedFrame?>(_ =>
        {
            if (_host == null || _renderContext == null || MainWindow.PresentedFrameNumber == 0 ||
                _host.State == AppWindowState.Minimized) return null;
            // The casting DevTools frontend composites its own box onto the image.
            var omitOverlay = excludeOverlayOwner.HasValue && excludeOverlayOwner == _presentedOverlayOwner;
            return new PresentedFrame(ReadRendererBitmap(captureClient: true, omitOverlay), _host.ClientSize, MainWindow.PresentedFrameNumber);
        }, token);

    /// <inheritdoc/>
    public Task<ElementInspectionSnapshot> CaptureInspectionSnapshotAsync(bool includeSourcePaths = true,
        bool includeTextContent = true) =>
        InvokeOnDispatcherAsync(() =>
        {
            FlushPendingInspectionWork();
            return new ElementInspectionSnapshot(CreateInspectionNode(_root, includeSourcePaths, includeTextContent,
                includeChildren: true));
        });

    /// <inheritdoc/>
    public Task<ElementInspectionNode?> InspectElementAsync(int debugId, bool includeSourcePaths = true,
        bool includeTextContent = true) =>
        InvokeOnDispatcherAsync(() => FindElementByDebugId(_root, debugId) is { } element
            ? CreateInspectionNode(element, includeSourcePaths, includeTextContent, includeChildren: true)
            : null);

    /// <inheritdoc/>
    public Task<ElementInspectionStyleSnapshot?> InspectElementStylesAsync(int debugId,
        bool includeStyleText = false, CancellationToken cancellationToken = default) =>
        InvokeOnDispatcherAsync(_ =>
        {
            FlushPendingInspectionWork();
            RequestRender();
            if (FindElementByDebugId(_root, debugId) is not { } element) return default(ElementInspectionStyleSnapshot?);
            return includeStyleText ? StyleEditor.BuildSnapshot(element) : BuildStyleSnapshot(element);
        }, cancellationToken);

    /// <inheritdoc/>
    public Task<IReadOnlyList<ElementInspectionStyleText>> CaptureInspectionStyleSheetsAsync(
        CancellationToken cancellationToken = default) =>
        InvokeOnDispatcherAsync<IReadOnlyList<ElementInspectionStyleText>>(_ =>
        {
            FlushPendingInspectionWork();
            RequestRender();
            return StyleEditor.CaptureStyleSheets();
        }, cancellationToken);

    /// <inheritdoc/>
    public Task<ElementInspectionStyleText?> InspectStyleSheetAsync(string styleSheetId,
        CancellationToken cancellationToken = default) =>
        InvokeOnDispatcherAsync<ElementInspectionStyleText?>(_ =>
        {
            FlushPendingInspectionWork();
            RequestRender();
            return StyleEditor.InspectStyleSheet(styleSheetId);
        }, cancellationToken);

    /// <inheritdoc/>
    public Task<IReadOnlyList<ElementInspectionStyleText>> ApplyInspectionStyleEditsAsync(
        IReadOnlyList<ElementInspectionStyleTextEdit> edits, CancellationToken cancellationToken = default) =>
        InvokeOnDispatcherAsync<IReadOnlyList<ElementInspectionStyleText>>(token =>
        {
            token.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(edits);
            if (edits.Count == 0) return [];
            var results = StyleEditor.ApplyEdits(edits, token);
            FlushPendingInspectionWork();
            RequestRender();
            return results;
        }, cancellationToken);

    /// <inheritdoc/>
    public Task<IReadOnlyList<ElementInspectionComputedStyleSnapshot>> InspectComputedStylesAsync(
        IReadOnlyList<int> debugIds, IReadOnlyList<string>? propertyNames = null,
        CancellationToken cancellationToken = default) =>
        InvokeOnDispatcherAsync<IReadOnlyList<ElementInspectionComputedStyleSnapshot>>(_ =>
        {
            FlushPendingInspectionWork();
            RequestRender();
            return CollectComputedStyles(debugIds, propertyNames);
        }, cancellationToken);

    /// <summary>不含编辑元数据的样式快照：computed、inline 与 matched 规则；来源仍如实标注。</summary>
    private ElementInspectionStyleSnapshot BuildStyleSnapshot(Element element)
    {
        var matched = CssStyleReconciler.GetMatchedRules(element);
        var rules = new ElementInspectionStyleRule[matched.Count];
        for (var index = 0; index < matched.Count; index++)
        {
            var rule = matched[index];
            rules[index] = new ElementInspectionStyleRule(
                rule.Selector,
                ElementInspectionStyleEditor.CreateDeclarationSnapshots(rule.Declarations),
                Origin: rule.Source is { } source && source.Origin == CssCascadeOrigin.UserAgent
                    ? "user-agent"
                    : "regular");
        }

        return new ElementInspectionStyleSnapshot(element.Style.GetAll(), element.Style.CssText, rules);
    }

    /// <summary>批量读取最终应用样式：单节点直接查找，多节点一次遍历；未知/已移除节点省略。</summary>
    private IReadOnlyList<ElementInspectionComputedStyleSnapshot> CollectComputedStyles(
        IReadOnlyList<int> debugIds, IReadOnlyList<string>? propertyNames)
    {
        ArgumentNullException.ThrowIfNull(debugIds);
        var results = new List<ElementInspectionComputedStyleSnapshot>(debugIds.Count);
        if (debugIds.Count == 0) return results;

        if (debugIds.Count == 1)
        {
            if (FindElementByDebugId(_root, debugIds[0]) is { } element)
                results.Add(new ElementInspectionComputedStyleSnapshot(
                    debugIds[0], ReadComputedProperties(element, propertyNames)));
            return results;
        }

        var remaining = new HashSet<int>(debugIds);
        var snapshots = new Dictionary<int, IReadOnlyDictionary<string, string>>();
        CollectComputedStyles(_root, remaining, snapshots, propertyNames);
        HashSet<int>? reported = null;
        foreach (var debugId in debugIds)
        {
            if (!snapshots.TryGetValue(debugId, out var snapshot)) continue;
            reported ??= [];
            if (!reported.Add(debugId)) continue;
            results.Add(new ElementInspectionComputedStyleSnapshot(debugId, snapshot));
        }

        return results;
    }

    private void CollectComputedStyles(Element element, HashSet<int> remaining,
        Dictionary<int, IReadOnlyDictionary<string, string>> snapshots, IReadOnlyList<string>? propertyNames)
    {
        if (remaining.Count == 0) return;
        if (remaining.Remove(element.DebugId))
            snapshots[element.DebugId] = ReadComputedProperties(element, propertyNames);
        foreach (var child in element.Children)
            CollectComputedStyles(child, remaining, snapshots, propertyNames);
    }

    /// <summary>读取最终应用值；propertyNames 为 null 时取全部，否则只读取所给属性。</summary>
    private static IReadOnlyDictionary<string, string> ReadComputedProperties(
        Element element, IReadOnlyList<string>? propertyNames)
    {
        if (propertyNames == null) return element.Style.GetAll();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in propertyNames)
        {
            var normalized = StyleAccessor.NormalizePropertyName(name);
            if (normalized.Length == 0 || result.ContainsKey(normalized)) continue;
            if (element.Style.Get(normalized) is { } value) result[normalized] = value;
        }

        return result;
    }

    /// <inheritdoc/>
    public Task<bool> SetInspectorHighlightAsync(int debugId, ElementInspectionHighlightOptions? options = null,
        long ownerId = 0, CancellationToken cancellationToken = default) =>
        InvokeOnDispatcherAsync(_ =>
        {
            if (InspectionElement(debugId) == null) return false;
            if (_inspectorOwner == ownerId && _inspectorHighlightDebugId == debugId && _inspectorHighlightOptions == options) return true;
            AcquireInspectorOwnership(ownerId);
            _inspectorHighlightDebugId = debugId;
            _inspectorHighlightOptions = options;
            _inspectorOverlayDirty = true;
            RequestRender();
            return true;
        }, cancellationToken);

    /// <inheritdoc/>
    public Task ClearInspectorHighlightAsync(long ownerId = 0, CancellationToken cancellationToken = default) =>
        InvokeOnDispatcherAsync(_ =>
        {
            if (ownerId != _inspectorOwner) return;
            if (!_inspectorHighlightDebugId.HasValue && _inspectorHighlightOptions == null) return;
            _inspectorHighlightDebugId = null;
            _inspectorHighlightOptions = null;
            _inspectorOverlayDirty = true;
            RequestRender();
        }, cancellationToken);

    /// <inheritdoc/>
    public Task SetInspectorModeAsync(bool enabled, ElementInspectionHighlightOptions? options = null,
        long ownerId = 0, CancellationToken cancellationToken = default) =>
        InvokeOnDispatcherAsync(_ =>
        {
            if (enabled)
            {
                AcquireInspectorOwnership(ownerId);
                _inspectorModeEnabled = true;
                _inspectorHighlightOptions = options;
            }
            else
            {
                if (ownerId != _inspectorOwner) return;
                _inspectorModeEnabled = false;
                _inspectorConsumeNextPointerUp = false;
                _inspectorHighlightDebugId = null;
                _inspectorHighlightOptions = null;
            }

            _inspectorOverlayDirty = true;
            RequestRender();
        }, cancellationToken);

    /// <inheritdoc/>
    public void ReleaseInspectorSession(long ownerId)
    {
        if (ownerId == 0) return;
        if (Dispatcher.CheckAccess())
        {
            ReleaseInspectorSessionCore(ownerId);
            return;
        }

        // 窗口已关闭时不排队、不等待；否则仅排队，立即返回。
        if (MainWindow.IsClosed) return;
        Dispatcher.Invoke(() => ReleaseInspectorSessionCore(ownerId));
    }

    /// <summary>新 owner 接管 overlay：先结束旧 owner 的活跃点选并通知其取消。</summary>
    private void AcquireInspectorOwnership(long ownerId)
    {
        if (ownerId == _inspectorOwner) return;
        var previousOwner = _inspectorOwner;
        var hadActiveMode = _inspectorModeEnabled;
        _inspectorModeEnabled = false;
        _inspectorConsumeNextPointerUp = false;
        _inspectorHighlightDebugId = null;
        _inspectorHighlightOptions = null;
        _inspectorOwner = ownerId;
        _inspectorOverlayDirty = true;
        if (hadActiveMode) InspectorModeCanceled?.Invoke(previousOwner);
    }

    private void ReleaseInspectorSessionCore(long ownerId)
    {
        if (ownerId != _inspectorOwner) return;
        _inspectorModeEnabled = false;
        _inspectorConsumeNextPointerUp = false;
        _inspectorHighlightDebugId = null;
        _inspectorHighlightOptions = null;
        _inspectorOwner = 0;
        _inspectorOverlayDirty = true;
        RequestRender();
    }

    /// <summary>Escape 取消点选：退出模式、清高亮并通知 owner，不进入全局快捷键/popup/编辑器。</summary>
    private void CancelInspectorMode()
    {
        var hadActiveMode = _inspectorModeEnabled;
        _inspectorModeEnabled = false;
        _inspectorConsumeNextPointerUp = false;
        _inspectorHighlightDebugId = null;
        _inspectorHighlightOptions = null;
        _inspectorOverlayDirty = true;
        if (hadActiveMode) InspectorModeCanceled?.Invoke(_inspectorOwner);
    }

    /// <summary>
    /// 点选模式独占指针流：move 只反选高亮，down 命中即选中并一次性退出点选，
    /// 消费对应 up；不向应用派发任何 pointer/hover/click。
    /// </summary>
    private bool HandleInspectorPointer(Point point, MouseAction action)
    {
        if (_inspectorModeEnabled)
        {
            switch (action)
            {
                case MouseAction.Move:
                {
                    var nextHighlight = HitTest(point)?.DebugId;
                    if (_inspectorHighlightDebugId != nextHighlight)
                    {
                        _inspectorHighlightDebugId = nextHighlight;
                        _inspectorOverlayDirty = true;
                        RequestRender();
                    }

                    return true;
                }
                case MouseAction.Down:
                {
                    if (HitTest(point) is { } hit)
                    {
                        _inspectorHighlightDebugId = hit.DebugId;
                        _inspectorModeEnabled = false;
                        _inspectorConsumeNextPointerUp = true;
                        _inspectorOverlayDirty = true;
                        InspectorNodeSelected?.Invoke(_inspectorOwner, hit.DebugId);
                        RequestRender();
                    }

                    return true;
                }
                default:
                    _inspectorConsumeNextPointerUp = false;
                    return true;
            }
        }

        if (_inspectorConsumeNextPointerUp)
        {
            // 消费选中后配对的 up（及同一手势内的 move），保证下一次正常点击生效。
            if (action == MouseAction.Up) _inspectorConsumeNextPointerUp = false;
            return true;
        }

        return false;
    }

    /// <inheritdoc/>
    public Task<ElementInspectionNode?> HitTestInspectionAsync(Point point, bool includeSourcePaths = true,
        bool includeTextContent = true) =>
        InvokeOnDispatcherAsync(() => HitTest(point) is { } element
            ? CreateInspectionNode(element, includeSourcePaths, includeTextContent, includeChildren: false)
            : null);

    Task<int?> IAppWindowRuntime.HitTestElementIdAsync(Point point, CancellationToken token) =>
        InvokeOnDispatcherAsync(_ => HitTest(point)?.DebugId, token);

    Task<ElementInspectionBoxModel?> IAppWindowRuntime.InspectClientBoxAsync(int id, CancellationToken token) =>
        InvokeOnDispatcherAsync(_ =>
        {
            if (InspectionElement(id) is not { } element || _layout.GetInspectionBoxModel(element) is not { } box) return null;
            var offset = MapPointerPoint(element, Point.Zero);
            return new ElementInspectionBoxModel(ShiftToClientSpace(box.Content, offset), ShiftToClientSpace(box.Padding, offset),
                ShiftToClientSpace(box.Border, offset), ShiftToClientSpace(box.Margin, offset));
        }, token);

    private Element? InspectionElement(int id)
    {
        if (_inspectionStructure != _root.StructureRevision)
        {
            _inspectionElements.Clear();
            void Visit(Element element)
            {
                _inspectionElements[element.DebugId] = element;
                foreach (var child in element.Children) Visit(child);
            }
            Visit(_root);
            _inspectionStructure = _root.StructureRevision;
        }
        return _inspectionElements.GetValueOrDefault(id);
    }

    private void RenderFrame()
    {
        if (_host?.State == AppWindowState.Minimized) return;
        _frameProcessingDepth++;
        try
        {
            RenderFrameCore();
        }
        catch (Exception exception)
        {
            FailRendererCaptures(exception);
            throw;
        }
        finally
        {
            if (--_frameProcessingDepth == 0) FrameRequested?.Invoke();
        }
    }

    private void RenderFrameCore()
    {
        FlushPendingSplitterMove();
        var hadPendingTextSelection = _pendingTextSelectionPoint.HasValue;
        var textSelectionChanged = FlushPendingTextSelection();
        var textSelectionOverlayDirtyBounds = _textSelectionOverlayDirtyBounds;
        _textSelectionOverlayDirtyBounds = Rect.Empty;
        Volatile.Write(ref _renderRequested, false);
        if (_host == null || _renderContext == null)
        {
            return;
        }

        RunUpdatePass();

        if (!string.IsNullOrEmpty(_document.Title) && _hostCreateInfo.Title != _document.Title)
        {
            _hostCreateInfo.Title = _document.Title;
            _host.Title = _document.Title;
            MainWindow.SynchronizeTitle(_document.Title);
        }

        var size = _host.ClientSize;
        var layoutDirty = _root.IsLayoutDirty || !AreLayoutSizesEquivalent(_root.Geometry.Size, size);
        if (layoutDirty)
        {
            var fixedShell = CanArrangeFixedWindowShell();
            if (fixedShell)
                _root.Geometry = new Rect(0, 0, size.Width, size.Height);
            else
                _layout.MeasureAndArrange(_root, size);

            ArrangeWindowShell(size);
            if (fixedShell) _root.ClearLayoutDirty();

        }
        if (_displayTree.NeedsSynchronization(_root))
        {
            _displayTree.Synchronize(_root);
        }
        _displayTree.UpdateDirty();
        _nativeViews.Synchronize(_host.DpiScale);

        var overlayFullFrame = _inspectorOverlayDirty || _inspectorHighlightDebugId.HasValue ||
            MainWindow.ShowRenderDiagnosticsOverlay;
        if (MainWindow.RenderingMode == RenderMode.FullFrame || _displayTree.RequiresFullFrame ||
            _renderContext.NeedsFullRedraw || overlayFullFrame || !_renderContext.SupportsPartialRendering)
        {
            MainWindow.LastRenderDiagnostics = new RenderDiagnostics(
                MainWindow.RenderingMode,
                true,
                _renderContext.NeedsFullRedraw ? "TargetFullFrame" :
                    !_renderContext.SupportsPartialRendering ? "BackendFullFrame" :
                    _displayTree.RequiresFullFrame ? "DisplayTreeFullFrame" : overlayFullFrame ? "Overlay" : "ModeFullFrame",
                0,
                1f,
                new Rect(0, 0, size.Width, size.Height));
            RenderFullFrame();
        }
        else
        {
            var dirty = _displayTree.CollectDirtyRects(size);
            if (!textSelectionOverlayDirtyBounds.IsEmpty)
                dirty.Add(textSelectionOverlayDirtyBounds);
            if (dirty.Count == 0)
            {
                if (hadPendingTextSelection && !textSelectionChanged && _pendingRendererCaptures.Count == 0)
                {
                    if (_focusedEditor != null)
                        _host.SetTextInputRect(MapContentRectToScreen(_focusedElement, _focusedEditor.CaretRect));
                    return;
                }
                // 无节点标脏时仍全量重绘一帧，避免“状态已变但未 InvalidatePaint”时界面卡住
                // （与脏区优化前“每次 RenderFrame 都清屏重放命令”的行为对齐）
                MainWindow.LastRenderDiagnostics = new RenderDiagnostics(
                    MainWindow.RenderingMode,
                    true,
                    "NoDirtyRects",
                    0,
                    1f,
                    new Rect(0, 0, size.Width, size.Height));
                RenderFullFrame();
            }
            else
            {
                MainWindow.LastRenderDiagnostics = RenderDecision.Decide(
                    MainWindow.RenderingMode,
                    dirty,
                    size,
                    MainWindow.MaxDirtyRectCount,
                    MainWindow.MaxDirtyAreaRatio);

                if (MainWindow.LastRenderDiagnostics.UsedFullFrame)
                {
                    RenderFullFrame();
                }
                else
                {
                    foreach (var dirtyRect in dirty)
                    {
                        _renderContext.Clear(MainWindow.Background, dirtyRect);
                        RenderDocument(_renderContext, dirtyRect);
                    }
                    RenderInspectorOverlay(_renderContext);
                    RenderDiagnosticsOverlay(_renderContext);
                    _renderContext.Flush();
                    _renderContext.Present(MainWindow.ShowRenderDiagnosticsOverlay
                        ? null
                        : dirty);
                }
            }
        }
        if (_renderContext.NeedsFullRedraw)
        {
            RequestRender();
            return;
        }
        _displayTree.CommitPresentedFrame();
        _presentedOverlayOwner = _inspectorHighlightDebugId.HasValue ? _inspectorOwner : null;

        if (_focusedEditor != null)
            _host.SetTextInputRect(MapContentRectToScreen(_focusedElement, _focusedEditor.CaretRect));
        CompleteRendererCaptures();
        MainWindow.NotifyFramePresented();
        FramePresented?.Invoke();
    }

    /// <summary>惰性创建运行时样式编辑器；仅在需要可编辑元数据时构造。</summary>
    private ElementInspectionStyleEditor StyleEditor => _inspectionStyleEditor ??= new(_root);

    /// <summary>在构建检查快照前冲刷文档 reconciler 与当前树的 CSS 工作，保证快照看到最新状态。</summary>
    private void FlushPendingInspectionWork()
    {
        if (_document.Context.Reconciler.HasWork)
            _document.Context.Reconciler.Flush();
        if (CssStyleReconciler.HasWorkForTree(_root))
            CssStyleReconciler.Flush(_root);
    }

    private ElementInspectionNode CreateInspectionNode(Element element, bool includeSourcePaths,
        bool includeTextContent, bool includeChildren)
    {
        var children = includeChildren
            ? element.Children.Select(child =>
                CreateInspectionNode(child, includeSourcePaths, includeTextContent, includeChildren: true)).ToArray()
            : [];
        return new ElementInspectionNode(
            element.DebugId,
            element.DebugInfo?.TagName ?? element.TagName,
            element.Id,
            element.DebugInfo?.ComponentName,
            element.Geometry,
            new ElementInspectionState(
                element.HasState(ElementState.Hover),
                element.HasState(ElementState.Focus),
                element.HasState(ElementState.Active),
                element.HasState(ElementState.Disabled)),
            CreateInspectionSource(element.DebugInfo, includeSourcePaths),
            includeTextContent ? ReadElementText(element) : null,
            element.Children.Count,
            children,
            element.ClassList.GetAll().OrderBy(static name => name, StringComparer.Ordinal).ToArray(),
            CreateInspectionBoxModel(element),
            CreateInspectionAttributes(element));
    }

    /// <summary>构建元素属性快照：HTMLElement 复用真实属性字典，普通元素仅承载 id/class/style。</summary>
    private static IReadOnlyDictionary<string, string>? CreateInspectionAttributes(Element element)
    {
        if (element is HTMLElement htmlElement) return htmlElement.GetAttributes();
        var id = element.Id;
        var classNames = element.ClassList.GetAll();
        var hasInlineStyle = element.Style.Length != 0;
        if (id == null && classNames.Count == 0 && !hasInlineStyle) return null;
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (id != null) attributes["id"] = id;
        if (classNames.Count != 0) attributes["class"] = element.ClassList.ToClassString();
        if (hasInlineStyle) attributes["style"] = element.Style.CssText;
        return attributes;
    }

    private ElementInspectionBoxModel? CreateInspectionBoxModel(Element element)
    {
        var box = _layout.GetInspectionBoxModel(element);
        return box is { } value
            ? new ElementInspectionBoxModel(value.Content, value.Padding, value.Border, value.Margin)
            : null;
    }

    private Task InvokeOnDispatcherAsync(Action action) =>
        InvokeOnDispatcherAsync<object?>(_ =>
        {
            action();
            return null;
        }, CancellationToken.None);

    private Task<T> InvokeOnDispatcherAsync<T>(Func<T> action) =>
        InvokeOnDispatcherAsync(_ => action(), CancellationToken.None);

    private Task InvokeOnDispatcherAsync(Action<CancellationToken> action, CancellationToken cancellationToken) =>
        InvokeOnDispatcherAsync<object?>(token =>
        {
            action(token);
            return null;
        }, cancellationToken);

    /// <summary>排队到 Dispatcher；在实际变更状态前立即检查取消，取消的排队操作不产生任何状态变化。</summary>
    private Task<T> InvokeOnDispatcherAsync<T>(Func<CancellationToken, T> action, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.Invoke(() =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    completion.SetCanceled(cancellationToken);
                    return;
                }

                completion.SetResult(action(cancellationToken));
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        });
        return completion.Task;
    }

    private static string? ReadElementText(Element element)
    {
        var textContent = element.GetProperty<string>("TextContent");
        return string.IsNullOrEmpty(textContent) ? null : textContent;
    }

    private static ElementInspectionSource? CreateInspectionSource(ElementDebugInfo? debugInfo, bool includeSourcePaths)
    {
        if (debugInfo == null) return null;
        return new ElementInspectionSource(
            debugInfo.SourceId,
            includeSourcePaths ? debugInfo.SourcePath : null,
            debugInfo.StartLine,
            debugInfo.StartColumn,
            debugInfo.EndLine,
            debugInfo.EndColumn,
            debugInfo.Kind.ToString());
    }

    private static Element? FindElementByDebugId(Element element, int debugId)
    {
        if (element.DebugId == debugId) return element;
        foreach (var child in element.Children)
        {
            var found = FindElementByDebugId(child, debugId);
            if (found != null) return found;
        }

        return null;
    }

    private bool RunUpdatePass()
    {
        var hadWork = Dispatcher.HasWork || _document.Context.Reconciler.HasWork;
        Dispatcher.Run();
        if (_document.Context.Reconciler.HasWork)
        {
            hadWork = true;
            _document.Context.Reconciler.Flush();
        }

        if (CssStyleReconciler.HasWorkForTree(_root))
        {
            hadWork = true;
            CssStyleReconciler.Flush(_root);
        }

        return hadWork;
    }

    private Element? HitTest(Point point) =>
        _displayTree.HitTest(point, includeOwnedChrome: false, out _);

    private void UpdateScrollbarHover(Point point)
    {
        var next = _displayTree.HitTestOwnedScrollbar(point);
        var changed = false;
        if (!ReferenceEquals(next, _hoveringScrollbar))
        {
            if (_hoveringScrollbar != null)
            {
                if (_hoveringScrollbar is ITextEditor { OwnsScrollbarChrome: true } previousEditor)
                    previousEditor.ClearScrollbarHover();
                else
                    _hoveringScrollbar.ClearScrollbarHover();
                changed = true;
            }
            _hoveringScrollbar = next;
        }
        if (_hoveringScrollbar is ITextEditor { OwnsScrollbarChrome: true } editor)
            changed |= editor.UpdateScrollbarHover(MapPointerPoint(_hoveringScrollbar, point));
        else if (_hoveringScrollbar?.UpdateScrollbarHover(MapPointerPoint(_hoveringScrollbar, point)) == true)
            changed = true;
        if (changed) RequestRender();
    }

    private static bool AreLayoutSizesEquivalent(Size actual, Size requested) =>
        MathF.Abs(actual.Width - requested.Width) < 0.5f &&
        MathF.Abs(actual.Height - requested.Height) < 0.5f;

    private bool CanArrangeFixedWindowShell() =>
        ReferenceEquals(_root, _document.Ui) && _root.IsVisible &&
        _root.Children.Count == 2 &&
        ReferenceEquals(_root.Children[0], _document.Head) &&
        ReferenceEquals(_root.Children[1], _document.Body) &&
        !_root.Style.HasAuthorDeclarations && !_root.IsScrollContainer() &&
        _root.VisualSidecars.Count == 0;

    private void ArrangeWindowShell(Size size)
    {
        var titleHeight = 0f;
        if (MainWindow.TitleStyle == TitleStyle.Custom && MainWindow.CustomTitleBar != null)
        {
            var titleBar = MainWindow.CustomTitleBar.Query<TitleBar>() ?? MainWindow.CustomTitleBar;
            titleHeight = Math.Clamp(
                titleBar.Measure(new Size(size.Width, size.Height)).Height,
                0,
                size.Height);
            var titleBounds = new Rect(0, 0, size.Width, titleHeight);
            _layout.MeasureAndArrange(_document.Head, titleBounds);
        }
        else
        {
            var titleBounds = new Rect(0, 0, size.Width, 0);
            _layout.MeasureAndArrange(_document.Head, titleBounds);
            _document.Head.Geometry = titleBounds;
        }

        var bodyBounds = new Rect(
            0,
            titleHeight,
            size.Width,
            Math.Max(0, size.Height - titleHeight));
        _layout.MeasureAndArrange(_document.Body, bodyBounds);
    }

    private void RenderDocument(IRenderContext context, Rect? dirtyClip = null) =>
        _displayTree.RenderRegion(context, dirtyClip, _textSelection == null ? null : RenderTextSelection, _textSelection?.Popup);

    private void RenderFullFrame()
    {
        if (_renderContext == null) return;
        _renderContext.Clear(MainWindow.Background);
        RenderDocument(_renderContext);
        RenderInspectorOverlay(_renderContext);
        RenderDiagnosticsOverlay(_renderContext);
        _renderContext.Flush();
        _renderContext.Present(null);
        _inspectorOverlayDirty = false;
    }


    private void RenderInspectorOverlay(IRenderContext context)
    {
        if (!_inspectorHighlightDebugId.HasValue) return;
        var element = InspectionElement(_inspectorHighlightDebugId.Value);
        if (element == null)
        {
            _inspectorHighlightDebugId = null;
            return;
        }

        var options = _inspectorHighlightOptions ?? DefaultInspectorHighlightOptions;
        if (_inspectorRenderedOptions is not { } rendered || rendered != options)
            RebuildInspectorBrushes(options);

        // 元素几何位于其滚动/弹层内容坐标系：按 MapPointerPoint 的逆偏移换回客户区。
        var contentOrigin = MapPointerPoint(element, Point.Zero);
        var box = CreateInspectionBoxModel(element);
        if (box == null)
        {
            // 无法证明四层时仅绘制真实 border bounds 轮廓，不伪造 edges。
            context.DrawRect(ShiftToClientSpace(element.Geometry, contentOrigin), _inspectorBorderOutlinePen!);
            return;
        }

        DrawInspectionRing(context,
            ShiftToClientSpace(box.Margin, contentOrigin),
            ShiftToClientSpace(box.Border, contentOrigin),
            _inspectorMarginBrush!);
        DrawInspectionRing(context,
            ShiftToClientSpace(box.Border, contentOrigin),
            ShiftToClientSpace(box.Padding, contentOrigin),
            _inspectorBorderBrush!);
        DrawInspectionRing(context,
            ShiftToClientSpace(box.Padding, contentOrigin),
            ShiftToClientSpace(box.Content, contentOrigin),
            _inspectorPaddingBrush!);
        var contentRect = ShiftToClientSpace(box.Content, contentOrigin);
        if (options.ContentColor.A > 0 && !contentRect.IsEmpty)
            context.FillRect(contentRect, _inspectorContentBrush!);
    }

    /// <summary>按配置重建高亮画刷与描边；仅在配置变化时分配并跨帧复用。</summary>
    private void RebuildInspectorBrushes(ElementInspectionHighlightOptions options)
    {
        _inspectorContentBrush = new SolidColorBrush(options.ContentColor);
        _inspectorPaddingBrush = new SolidColorBrush(options.PaddingColor);
        _inspectorBorderBrush = new SolidColorBrush(options.BorderColor);
        _inspectorMarginBrush = new SolidColorBrush(options.MarginColor);
        _inspectorBorderOutlinePen = Pen.FromColor(options.BorderColor, 2);
        _inspectorRenderedOptions = options;
    }

    private static Rect ShiftToClientSpace(Rect rect, Point contentOrigin) => rect.IsEmpty
        ? rect
        : new Rect(rect.X - contentOrigin.X, rect.Y - contentOrigin.Y, rect.Width, rect.Height);

    /// <summary>绘制 outer−inner 的非重叠矩形环：以交集裁切，空或负面积条带不绘制。</summary>
    private static void DrawInspectionRing(IRenderContext context, Rect outer, Rect inner, SolidColorBrush brush)
    {
        if (brush.Color.A == 0 || outer.IsEmpty) return;
        var clip = Rect.Intersect(outer, inner);
        if (clip.IsEmpty)
        {
            FillInspectorStrip(context, outer, brush);
            return;
        }

        FillInspectorStrip(context, new Rect(outer.X, outer.Y, outer.Width, clip.Y - outer.Y), brush);
        FillInspectorStrip(context, new Rect(outer.X, clip.Bottom, outer.Width, outer.Bottom - clip.Bottom), brush);
        FillInspectorStrip(context, new Rect(outer.X, clip.Y, clip.X - outer.X, clip.Height), brush);
        FillInspectorStrip(context, new Rect(clip.Right, clip.Y, outer.Right - clip.Right, clip.Height), brush);
    }

    private static void FillInspectorStrip(IRenderContext context, Rect rect, SolidColorBrush brush)
    {
        if (rect.IsEmpty) return;
        context.FillRect(rect, brush);
    }

    private void RenderDiagnosticsOverlay(IRenderContext context)
    {
        if (!MainWindow.ShowRenderDiagnosticsOverlay) return;

        var diagnostics = MainWindow.LastRenderDiagnostics;
        var panel = new Rect(8, 8, 300, 86);
        context.FillRect(panel, new SolidColorBrush(Color.FromRgba(20, 24, 28, 220)));
        context.DrawRect(panel, Pen.FromColor(Color.FromRgb(80, 180, 255)));

        DrawOverlayText(context, $"mode: {diagnostics.Mode} / {(diagnostics.UsedFullFrame ? "full" : "dirty")}", 16,
            16);
        DrawOverlayText(context, $"reason: {diagnostics.Reason}", 16, 34);
        DrawOverlayText(context, $"dirty: {diagnostics.DirtyRectCount}, area: {diagnostics.DirtyAreaRatio:P1}", 16, 52);
        DrawOverlayText(context, $"union: {FormatRect(diagnostics.DirtyUnion)}", 16, 70);

        if (MainWindow.ShowDirtyUnionOverlay && !diagnostics.DirtyUnion.IsEmpty)
            context.DrawRect(diagnostics.DirtyUnion, Pen.FromColor(Color.FromRgba(255, 64, 64, 220), 2));
    }

    private static void DrawOverlayText(IRenderContext context, string text, float x, float y)
    {
        context.DrawText(
            new TextLayout(text, new Font("Segoe UI", 12)),
            new Point(x, y),
            new SolidColorBrush(Color.White));
    }

    private static string FormatRect(Rect rect) => rect.IsEmpty
        ? "empty"
        : $"{rect.X:0},{rect.Y:0} {rect.Width:0}x{rect.Height:0}";

    private void HandleWheel(WheelInput input)
    {
        if (_sessionSuspended) return;
        var hit = HitTest(input.Position);
        if (input.DeviceKind != PointerDeviceKind.Touch)
            UpdateHoverPath(hit);
        hit?.DispatchTrusted(StandardEvents.CreateWheel(
            input.DeltaX,
            input.DeltaY,
            input.IsPrecise,
            input.IsInertial));
    }

    private void HandleMouseFromHost(Point point, MouseAction action, MouseButton button) =>
        HandleMouse(point, action, button);

    private void HandleMouse(Point point, MouseAction action, MouseButton button = MouseButton.Left) =>
        DispatchMouse(point, action, button, 0);

    private void DispatchMouse(Point point, MouseAction action, MouseButton button, long owner)
    {
        // Win32/macOS host mouse events and DevTools injection enter here instead of the
        // PointerEvent path. Synthesize the payload so pointerdown/move/up carry the real
        // client coordinates instead of the zero-position compatibility events.
        var pointerAction = action switch
        {
            MouseAction.Down => PointerAction.Down,
            MouseAction.Up => PointerAction.Up,
            _ => PointerAction.Move
        };
        HandleMouseWithPointer(point, action, button,
            new PointerInput(point, pointerAction, 0, PointerDeviceKind.Mouse, button), owner);
    }

    private void HandleMouseWithPointer(Point point, MouseAction action, MouseButton button = MouseButton.Left,
        PointerInput? pointerInput = null, long owner = 0)
    {
        if (_sessionSuspended || _host == null) return;
        if (action == MouseAction.Down && button == MouseButton.Left)
        {
            if (_pointerOwner.HasValue && _pointerOwner != owner) CancelPointerGesture();
            _pointerOwner = owner;
        }
        else if (_pointerOwner.HasValue && _pointerOwner != owner) return;
        if (_pointerOwner.HasValue) _gesturePoint = point;
        if (action == MouseAction.Up && button == MouseButton.Left) _pointerOwner = null;
        // 点选模式独占指针流：先于应用 popup/drag/scrollbar/focus/click 的任何派发。
        if (HandleInspectorPointer(point, action)) return;
        if (action == MouseAction.Move || button == MouseButton.Left) UpdateScrollbarHover(point);

        if (_draggingScrollbar is { } dragging &&
            !IsUsableScrollbarInteraction(dragging, dragging.ScrollbarInteractionPart))
        {
            EndScrollbarInteraction(dragging);
            _draggingScrollbar = null;
            RequestRender();
        }
        if (_pressedScrollbar is { } pressed &&
            !IsUsableScrollbarInteraction(pressed, _pressedScrollbarPart))
        {
            EndScrollbarInteraction(pressed);
            _pressedScrollbar = null;
            _pressedScrollbarPart = ScrollbarPart.None;
            RequestRender();
        }

        if (button == MouseButton.Right)
        {
            if (action == MouseAction.Down && _displayTree.DismissPopupsOutside(point)) RequestRender();
            var contextTarget = HitTest(point);
            UpdateHoverPath(contextTarget);
            if (action == MouseAction.Up)
                contextTarget?.DispatchTrusted(StandardEvents.CreateContextMenu(point.X, point.Y));
            RenderFrame();
            return;
        }

        if (action == MouseAction.Down && button == MouseButton.Left &&
            _displayTree.DismissPopupsOutside(point))
            RequestRender();

        if (_scrollbarCornerPressed)
        {
            if (action == MouseAction.Up && button == MouseButton.Left)
            {
                _scrollbarCornerPressed = false;
                RenderFrame();
                return;
            }
            if (action == MouseAction.Move) return;
        }

        if (_draggingScrollbar != null)
        {
            if (action == MouseAction.Move)
            {
                if (_draggingScrollbar is ITextEditor { OwnsScrollbarChrome: true } draggingEditor)
                    draggingEditor.HandlePointerMove(MapPointerPoint(_draggingScrollbar, point));
                else if (_draggingScrollbar.ContinueScrollbarInteraction(MapPointerPoint(_draggingScrollbar, point)))
                    RequestRender();
                return;
            }
            if (action == MouseAction.Up)
            {
                EndScrollbarInteraction(_draggingScrollbar);
                _draggingScrollbar = null;
                RenderFrame();
                return;
            }
        }

        if (_pressedScrollbar != null)
        {
            if (action == MouseAction.Up)
            {
                EndScrollbarInteraction(_pressedScrollbar);
                _pressedScrollbar = null;
                _pressedScrollbarPart = ScrollbarPart.None;
                RenderFrame();
                return;
            }
            if (action == MouseAction.Move)
            {
                if (_pressedScrollbar is ITextEditor { OwnsScrollbarChrome: true } pressedEditor)
                {
                    if (pressedEditor.UpdateScrollbarInteractionPointer(
                        MapPointerPoint(_pressedScrollbar, point)))
                        RequestRender();
                    return;
                }
                if (_pressedScrollbar.UpdateScrollbarInteractionPointer(MapPointerPoint(_pressedScrollbar, point)))
                    RequestRender();
                return;
            }
        }

        if (action == MouseAction.Down && button == MouseButton.Left)
        {
            var scrollbarTarget = _displayTree.HitTestScrollbar(point);
            if (scrollbarTarget != null)
            {
                var scrollbarPoint = MapPointerPoint(scrollbarTarget, point);
                var customScrollbarPart = scrollbarTarget is ITextEditor customEditor
                    ? customEditor.GetScrollbarPartAt(scrollbarPoint)
                    : ScrollbarPart.None;
                var ownsCustomScrollbar = scrollbarTarget is ITextEditor { OwnsScrollbarChrome: true };
                if (!ownsCustomScrollbar && customScrollbarPart == ScrollbarPart.None &&
                    scrollbarTarget.GetScrollbarMetrics().HitTest(scrollbarPoint) == ScrollbarPart.Corner)
                {
                    _scrollbarCornerPressed = true;
                    _pointerDownTarget = null;
                    ClearActivePath();
                    RenderFrame();
                    return;
                }
                var scrollbarPart = ownsCustomScrollbar || customScrollbarPart != ScrollbarPart.None
                    ? ScrollbarPart.None
                    : scrollbarTarget.StartScrollbarInteraction(scrollbarPoint);
                if (scrollbarPart != ScrollbarPart.None)
                {
                    _draggingScrollbar = scrollbarPart is ScrollbarPart.VerticalThumb or ScrollbarPart.HorizontalThumb
                        ? scrollbarTarget
                        : null;
                    if (_draggingScrollbar == null)
                    {
                        _pressedScrollbar = scrollbarTarget;
                        _pressedScrollbarPart = scrollbarPart;
                        _nextScrollbarRepeatSeconds = _clock.Elapsed.TotalSeconds + 0.5;
                    }
                    _pointerDownTarget = null;
                    ClearActivePath();
                    RenderFrame();
                    return;
                }
            }
        }

        if (_draggingSplitter != null && action == MouseAction.Move)
        {
            _pendingSplitterPoint = point;
            RequestRender();
            return;
        }

        if (_draggingSplitter != null && action == MouseAction.Up)
        {
            var releaseHit = HitTest(point);
            _pendingSplitterPoint = null;
            _draggingSplitter.HandlePointerUp(point);
            _draggingSplitter = null;
            UpdateHoverPath(releaseHit);
            _host.Cursor = ResolveCursor(releaseHit, point);
            if (_pointerDownTarget != null && releaseHit == _pointerDownTarget)
                DispatchPointerClick(releaseHit, point, pointerInput);
            _pointerDownTarget = null;
            ClearActivePath();
            RenderFrame();
            return;
        }

        var hit = HitTest(point);
        if (pointerInput is { Action: PointerAction.Move } moveInput &&
            (_document.GetPointerCapture(moveInput.PointerId) ?? hit) is { } moveTarget)
            moveTarget.DispatchTrusted(StandardEvents.CreatePointerMove(moveInput));

        if (action == MouseAction.Down && IsDraggableTitleBar(point, hit))
        {
            MainWindow.BeginMoveAsync().GetAwaiter().GetResult();
            return;
        }

        if (action == MouseAction.Move)
        {
            var isSelectingDocumentText = _textSelection is { IsSelecting: true };
            if (!isSelectingDocumentText) UpdateHoverPath(hit);
            var needsRender = false;
            _host.Cursor = ResolveCursor(hit, point);
            if (_isSelectingText && _focusedEditor != null)
            {
                _focusedEditor.HandlePointerMove(MapPointerPoint(_focusedElement, point));
                needsRender = true;
            }
            else if (_textSelection is { IsSelecting: true })
            {
                if (_textSelection.PreserveWordSelectionUntilDrag)
                {
                    var dragDeltaX = point.X - _textSelection.PointerDownPoint.X;
                    var dragDeltaY = point.Y - _textSelection.PointerDownPoint.Y;
                    if (dragDeltaX * dragDeltaX + dragDeltaY * dragDeltaY <= 25)
                    {
                        return;
                    }

                    _textSelection.PreserveWordSelectionUntilDrag = false;
                }

                _pendingTextSelectionPoint = point;
                _pendingTextSelectionHit = hit;
                needsRender = true;
            }
            else
            {
                needsRender |= _displayTree.HandlePointerMove(point);
            }

            if (needsRender) RequestRender();
            return;
        }

        if (action == MouseAction.Up)
        {
            if (_isSelectingText && _focusedEditor != null)
            {
                _focusedEditor.HandlePointerUp(MapPointerPoint(_focusedElement, point));
                _isSelectingText = false;
            }

            if (_textSelection is { IsSelecting: true } selection)
            {
                if (!selection.PreserveWordSelectionUntilDrag)
                    UpdateTextSelection(selection, hit, point);
                _pendingTextSelectionPoint = null;
                _pendingTextSelectionHit = null;
                selection.PreserveWordSelectionUntilDrag = false;
                selection.IsSelecting = false;
                SyncDocumentSelection(selection);
                UpdateHoverPath(hit);
            }

            if (pointerInput is { Action: PointerAction.Up } upInput)
            {
                var upTarget = _document.GetPointerCapture(upInput.PointerId) ?? hit;
                upTarget?.DispatchTrusted(StandardEvents.CreatePointerUp(upInput));
                _document.ClearPointerCapture(upInput.PointerId);
            }
            if (_pointerDownTarget != null && hit == _pointerDownTarget)
                DispatchPointerClick(hit, point, pointerInput);
            _pointerDownTarget = null;
            ClearActivePath();
            RenderFrame();
            return;
        }

        if (action != MouseAction.Down) return;

        var elapsed = _clock.Elapsed.TotalSeconds - _lastClickSeconds;
        var deltaX = point.X - _lastClickPoint.X;
        var deltaY = point.Y - _lastClickPoint.Y;
        var isDoubleClick = ReferenceEquals(hit, _lastClickTarget) && elapsed <= 0.5 &&
                            deltaX * deltaX + deltaY * deltaY <= 25;
        var suppressDocumentPointer = IsEditorScrollbarHit(hit, point);
        _lastClickTarget = isDoubleClick ? null : hit;
        _lastClickPoint = point;
        _lastClickSeconds = _clock.Elapsed.TotalSeconds;
        _pointerDownTarget = suppressDocumentPointer ? null : hit;
        if (suppressDocumentPointer)
        {
            UpdateHoverPath(null);
            ClearActivePath();
        }
        else
        {
            UpdateHoverPath(hit);
            UpdateActivePath(hit);
            if (hit?.DispatchTrusted(pointerInput is { } downInput
                ? StandardEvents.CreatePointerDown(downInput)
                : StandardEvents.CreatePointerDown()) == false)
            {
                // The release may still activate a command that operates on the current selection.
                RenderFrame();
                return;
            }
        }
        _draggingSplitter = FindAncestor<Splitter>(hit);
        _pendingSplitterPoint = null;
        _draggingSplitter?.HandlePointerDown(point);
        UpdateFocus(hit, point, isDoubleClick);

        if (hit is ITextEditor editor && hit is UIElement editorElement)
        {
            var editorPart = editor.GetScrollbarPartAt(MapPointerPoint(editorElement, point));
            if (editorPart is ScrollbarPart.VerticalBackButton or ScrollbarPart.VerticalTrack or
                ScrollbarPart.VerticalForwardButton or ScrollbarPart.HorizontalBackButton or
                ScrollbarPart.HorizontalTrack or ScrollbarPart.HorizontalForwardButton)
            {
                _pressedScrollbar = hit;
                _pressedScrollbarPart = editorPart;
                _nextScrollbarRepeatSeconds = _clock.Elapsed.TotalSeconds + 0.5;
            }
        }

        if (hit is Select selected) selected.HandlePointerDown(point);
        RenderFrame();
    }

    private void DispatchPointerClick(Element? target, Point point, PointerInput? input) =>
        target?.DispatchTrusted(StandardEvents.CreateClick(
            input ?? new PointerInput(point, PointerAction.Up, 0, PointerDeviceKind.Mouse, MouseButton.Left), CurrentModifiers));

    private void FlushPendingSplitterMove()
    {
        if (_draggingSplitter == null || _pendingSplitterPoint is not { } point) return;
        _pendingSplitterPoint = null;
        _draggingSplitter.HandlePointerMove(point);
    }

    private void UpdateFocus(Element? hit, Point point, bool selectWord)
    {
        if (_host == null) return;

        var focusTarget = FindFocusableAncestor(hit);

        if (_focusedElement != focusTarget)
        {
            var previous = _focusedElement;
            (previous as IFocusableElement)?.Unfocus();
            if (previous is IFocusableElement { IsFocused: true })
            {
                _focusedElement = previous;
                _focusedEditor = previous as ITextEditor;
                return;
            }
            _focusedElement = focusTarget;
            _focusedEditor = focusTarget as ITextEditor;
            (focusTarget as IFocusableElement)?.Focus(focusVisible: false);
            if (focusTarget is not IFocusableElement { IsFocused: true })
            {
                _focusedElement = null;
                _focusedEditor = null;
            }
        }

        if (hit is ITextEditor editor && hit is UIElement editorElement)
        {
            ClearDocumentSelection();
            var editorPoint = MapPointerPoint(editorElement, point);
            var startedDrag = editor.HandlePointerDown(
                editorPoint,
                CurrentModifiers.HasFlag(KeyModifiers.Shift),
                CurrentModifiers.HasFlag(KeyModifiers.Alt));
            if (selectWord && startedDrag && editor.IsTextSelectionDragActive)
                editor.SelectWordAt(editorPoint);
            // gutter/折叠等消费点击时返回 false：保留选区，不进入拖选
            _isSelectingText = startedDrag;
            return;
        }

        if (TryStartTextSelection(hit, point, selectWord))
        {
            (_focusedElement as IFocusableElement)?.Unfocus();
            _focusedElement = null;
            _focusedEditor = null;
            _isSelectingText = false;
            return;
        }

        _isSelectingText = false;
        ClearDocumentSelection();
    }

    private void ClearDocumentSelection()
    {
        if (_textSelection == null && _document.GetSelection().RangeCount == 0) return;
        if (_textSelection != null)
            InvalidateTextSelectionOverlay(GetTextSelectionBounds(_textSelection));
        _textSelection = null;
        _document.GetSelection().RemoveAllRanges();
        RequestRender();
    }

    private static bool IsFocusable(UIElement element) => element.IsEnabled &&
                                                          (element is ITextEditor or Button or CheckBox or TriStateCheckBox or Radio
                                                              or Select or List or Tree or Swiper or Link or ScrollViewer);

    private static Point MapPointerPoint(Element? target, Point point)
    {
        if (target is IPopupElement { IsLayoutOverlay: true } targetPopup)
            return targetPopup.MapPointToContent(point);
        if (target?.IsFixedPositioned() == true) return point;
        var mapped = point;
        for (var current = target == null ? null : VisualAncestorOf(target); current != null; current = VisualAncestorOf(current))
        {
            if (current is IPopupElement popup)
            {
                mapped = popup.MapPointToContent(mapped);
                if (popup.IsLayoutOverlay && current.MapsScrollOffsetForChildren())
                    mapped = new Point(mapped.X + current.ScrollLeft, mapped.Y + current.ScrollTop);
                return mapped;
            }
            if (current.IsFixedPositioned())
            {
                if (current.MapsScrollOffsetForChildren())
                    mapped = new Point(mapped.X + current.ScrollLeft, mapped.Y + current.ScrollTop);
                break;
            }
            if (current.MapsScrollOffsetForChildren())
                mapped = new Point(mapped.X + current.ScrollLeft, mapped.Y + current.ScrollTop);
        }
        return mapped;
    }

    private bool IsUsableScrollbarInteraction(Element element, ScrollbarPart part)
    {
        if (!element.IsAttached || !ReferenceEquals(element.OwnerDocument, _document) ||
            !element.IsEffectivelyVisible) return false;
        for (var current = element; current != null; current = VisualAncestorOf(current))
            if (current is IPopupElement popup && !popup.IsPopupOpen) return false;
        if (element is ITextEditor customEditor && customEditor.OwnsScrollbarChrome)
            return customEditor.IsScrollbarInteractionUsable(part);
        if (!element.IsCssDisplayed() || element.IsCssVisibilityHidden()) return false;
        var metrics = element.GetScrollbarMetrics();
        if (metrics.IsOverlay) return false;
        return part switch
        {
            ScrollbarPart.VerticalBackButton or ScrollbarPart.VerticalTrack or ScrollbarPart.VerticalThumb or
                ScrollbarPart.VerticalForwardButton => metrics.HasVertical,
            ScrollbarPart.HorizontalBackButton or ScrollbarPart.HorizontalTrack or ScrollbarPart.HorizontalThumb or
                ScrollbarPart.HorizontalForwardButton => metrics.HasHorizontal,
            _ => false
        };
    }

    private static Rect MapContentRectToScreen(Element? target, Rect rect)
    {
        for (var current = target == null ? null : VisualAncestorOf(target); current != null; current = VisualAncestorOf(current))
        {
            if (current is not IPopupElement popup) continue;
            var origin = popup.MapPointToContent(Point.Zero);
            var scrollOffset = popup is Element element && popup.IsLayoutOverlay
                ? new Point(element.ScrollLeft, element.ScrollTop)
                : default;
            return rect.Offset(-origin.X - scrollOffset.X, -origin.Y - scrollOffset.Y);
        }

        return rect;
    }

    private static Element? FindFocusableAncestor(Element? hit)
    {
        for (var current = hit; current != null; current = VisualAncestorOf(current))
        {
            // UIElement 的可聚焦判定保持原样；HTML host 以 Element 焦点目标身份参与。
            if (current is UIElement element && IsFocusable(element)) return element;
            if (current is IFocusableElement { IsEnabled: true } && current is HTMLElement host &&
                IsHtmlFocusableTag(host.LocalName))
                return current;
        }
        return null;
    }

    /// <summary>本地名对应的 HTML host 是否可作为键盘焦点目标（对齐 Square 已支持的交互控件）。</summary>
    private static bool IsHtmlFocusableTag(string localName) =>
        localName is "button" or "input" or "textarea" or "select" or "a" or "summary";

    /// <summary>命中路径的上一跳：先语义父级，内部视觉 sidecar 则回到其宿主。</summary>
    private static Element? VisualAncestorOf(Element element) => element.Parent ?? element.VisualParent;

    private static T? FindAncestor<T>(Element? hit) where T : Element
    {
        for (var current = hit; current != null; current = VisualAncestorOf(current))
            if (current is T match) return match;
        return null;
    }

    private static bool IsEditorScrollbarHit(Element? hit, Point point) =>
        hit is ITextEditor editor && hit is UIElement element &&
        editor.IsScrollbarInteractionAt(MapPointerPoint(element, point));

    private static void EndScrollbarInteraction(Element element)
    {
        if (element is ITextEditor editor && editor.OwnsScrollbarChrome)
            editor.EndScrollbarInteraction();
        else
            element.EndScrollbarInteraction();
    }

    private static CursorKind ResolveCursor(Element? hit, Point point)
    {
        for (var current = hit; current != null; current = VisualAncestorOf(current))
        {
            var value = current.Style.Get("cursor")?.Trim();
            if (!string.IsNullOrEmpty(value))
            {
                var cursor = value.ToLowerInvariant() switch
                {
                    "pointer" or "hand" => CursorKind.Hand,
                    "text" => CursorKind.Text,
                    "default" => CursorKind.Arrow,
                    "auto" => (CursorKind?)null,
                    _ => null
                };
                if (cursor.HasValue) return cursor.Value;
            }
        }

        for (var current = hit; current != null; current = VisualAncestorOf(current))
        {
            if (current is Link link) return link.IsEnabled ? CursorKind.Hand : CursorKind.Arrow;
            if (current is Splitter splitter)
                return splitter.IsVertical ? CursorKind.ResizeHorizontal : CursorKind.ResizeVertical;
            if (current is ITextEditor editor)
                return editor.ResolveCursorAt(point) ?? CursorKind.Text;
        }

        return FindUserSelectRoot(hit) != null ? CursorKind.Text : CursorKind.Arrow;
    }

    private bool IsDraggableTitleBar(Point point, Element? hit) => MainWindow.TitleStyle == TitleStyle.Custom &&
        _document.Head.Geometry.Contains(point) && !IsInteractiveTitleBarElement(hit);

    private static bool IsInteractiveTitleBarElement(Element? hit)
    {
        for (var current = hit; current != null; current = current.Parent)
        {
            if (current is Button or Input or TextArea or CheckBox or TriStateCheckBox or Radio or Select or Link or
                MenuBar or Menu or MenuItem or List or Tree or Swiper or ITextEditor)
                return true;
            if (current is UIHeadElement) break;
        }

        return false;
    }

    private bool UpdateHoverPath(Element? hit)
    {
        var changed = UpdateStatePath(_hoverPath, hit, ElementState.Hover);
        UpdateTooltip(hit);
        return changed;
    }

    private void UpdateTooltip(Element? hit)
    {
        var target = FindTooltipTarget(hit);
        var text = target switch
        {
            UIElement uiElement => uiElement.Tooltip,
            HTMLElement htmlElement => htmlElement.Tooltip,
            _ => null
        };
        if (ReferenceEquals(_tooltipTarget, target) &&
            (target == null || string.Equals(_tooltipPopup.Message, text, StringComparison.Ordinal)))
            return;

        _tooltipTarget = target;
        if (target == null || string.IsNullOrWhiteSpace(text))
        {
            _tooltipPopup.Anchor = null;
            _tooltipPopup.Close();
        }
        else
        {
            _tooltipPopup.Anchor = target;
            _tooltipPopup.Message = text;
            _tooltipPopup.Open();
        }

        RequestRender();
    }

    private static Element? FindTooltipTarget(Element? hit)
    {
        for (var current = hit; current != null; current = VisualAncestorOf(current))
        {
            var tooltip = current switch
            {
                UIElement uiElement => uiElement.Tooltip,
                HTMLElement htmlElement => htmlElement.Tooltip,
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(tooltip))
                return current;
        }

        return null;
    }

    private bool UpdateActivePath(Element? hit) => UpdateStatePath(_activePath, hit, ElementState.Active);

    private bool ClearActivePath() => UpdateStatePath(_activePath, null, ElementState.Active);

    private static bool UpdateStatePath(List<Element> currentPath, Element? hit, ElementState state)
    {
        Element? pathStart = null;
        for (var current = hit; current != null; current = VisualAncestorOf(current))
        {
            if (!IsStatePathElement(current)) continue;
            pathStart = current;
            break;
        }

        if ((currentPath.Count == 0 && pathStart == null) ||
            (currentPath.Count > 0 && ReferenceEquals(currentPath[0], pathStart)))
            return false;

        var nextPath = BuildElementPath(hit);
        if (PathsEqual(currentPath, nextPath)) return false;

        foreach (var element in currentPath)
        {
            if (!nextPath.Contains(element))
                element.SetState(state, false);
        }

        for (var i = nextPath.Count - 1; i >= 0; i--)
        {
            if (!currentPath.Contains(nextPath[i]))
                nextPath[i].SetState(state, true);
        }

        currentPath.Clear();
        currentPath.AddRange(nextPath);
        return true;
    }

    /// <summary>参与 hover/active 伪状态路径的元素：原生 UI 控件与 HTML host。</summary>
    private static bool IsStatePathElement(Element element) => element is UIElement or HTMLElement;

    private static List<Element> BuildElementPath(Element? hit)
    {
        var path = new List<Element>();
        for (var current = hit; current != null; current = VisualAncestorOf(current))
            if (IsStatePathElement(current))
                path.Add(current);
        return path;
    }

    private static bool PathsEqual(List<Element> left, List<Element> right)
    {
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
            if (!ReferenceEquals(left[i], right[i]))
                return false;
        return true;
    }

    private void HandleKey(int keyCode, KeyAction action) => DispatchKey(keyCode, action, false);

    private bool DispatchKey(int keyCode, KeyAction action, bool repeat)
    {
        if (_sessionSuspended || _host == null) return false;

        // Escape 先于全局快捷键、popup 与焦点编辑器取消点选。
        if (_inspectorModeEnabled && action == KeyAction.Down && keyCode == 27)
        {
            CancelInspectorMode();
            RenderFrame();
            return false;
        }

        MainWindow.RaiseGlobalKeyEvent(keyCode, action);

        var shift = CurrentModifiers.HasFlag(KeyModifiers.Shift);
        var control = CurrentModifiers.HasFlag(KeyModifiers.Control);
        var alt = CurrentModifiers.HasFlag(KeyModifiers.Alt);

        if (action == KeyAction.Down && _displayTree.HandlePopupKey(keyCode, shift, control, alt))
        {
            RenderFrame();
            return false;
        }

        if (action == KeyAction.Down && keyCode == 27 && _displayTree.DismissTopmostPopupOnEscape())
        {
            SyncFocusedElementFromTree();
            RenderFrame();
            return false;
        }

        SyncFocusedElementFromTree();

        var key = new KeyboardEvent(action == KeyAction.Down ? StandardEvents.KeyDown : StandardEvents.KeyUp,
            keyCode, shift, control, alt) { Repeat = repeat };
        if (_focusedElement?.DispatchTrusted(key) == false || action != KeyAction.Down) return false;
        if (keyCode == 9 && !control && !alt && (_focusedEditor is null or TextEditorBase))
        {
            MoveTabFocus(shift);
            RenderFrame();
            return false;
        }

        if (_focusedEditor == null)
        {
            if (control && keyCode == 67)
            {
                var text = GetSelectedUserText();
                if (!string.IsNullOrEmpty(text)) _host.SetClipboardText(text);
            }

            RenderFrame();
            return false;
        }

        var clipboardShortcut = !_focusedEditor.ClipboardShortcutsRequireShift || shift;
        if (control && clipboardShortcut && keyCode == 67)
        {
            if (_focusedEditor.CanCopySelection && _focusedEditor.SelectionLength > 0)
                _host.SetClipboardText(_focusedEditor.SelectedText);
            else
                _focusedEditor.HandleKey(keyCode, shift, control);
        }
        else if (control && keyCode == 88)
        {
            if (_focusedEditor.CanCutSelection && _focusedEditor.SelectionLength > 0)
            {
                _host.SetClipboardText(_focusedEditor.SelectedText);
                _focusedEditor.HandleKey(keyCode, shift, control);
            }
            else
            {
                _focusedEditor.HandleKey(keyCode, shift, control);
            }
        }
        else if (control && clipboardShortcut && keyCode == 86)
        {
            var text = _host.GetClipboardText();
            if (!string.IsNullOrEmpty(text))
                _focusedEditor.HandleTextInput(text);
        }
        else
        {
            _focusedEditor.HandleKey(keyCode, shift, control);
        }

        RenderFrame();
        return true;
    }

    private void MoveTabFocus(bool reverse)
    {
        var targets = new List<Element>();
        void Collect(Element element)
        {
            if (!element.IsEffectivelyVisible || !element.IsCssDisplayed() || element.IsCssVisibilityHidden() ||
                element is IPopupElement { IsPopupOpen: false }) return;
            if (ReferenceEquals(FindFocusableAncestor(element), element)) targets.Add(element);
            foreach (var child in element.Children) Collect(child);
        }
        Collect(_document.Body);
        if (targets.Count == 0) return;
        var index = _focusedElement == null ? -1 : targets.IndexOf(_focusedElement);
        var next = reverse ? (index <= 0 ? targets.Count - 1 : index - 1) : (index + 1) % targets.Count;
        (_focusedElement as IFocusableElement)?.Unfocus();
        if (_focusedElement is not IFocusableElement { IsFocused: true })
            ((IFocusableElement)targets[next]).Focus(focusVisible: true);
        SyncFocusedElementFromTree();
    }

    private void SyncFocusedElementFromTree()
    {
        var revision = (_root.StructureRevision, ElementFocusState.Revision);
        if (_lastFocusScan != revision)
        {
            _lastTreeFocus = null;
            CollectFocusedElement(_root, ref _lastTreeFocus);
            _lastFocusScan = revision;
        }
        var focused = _lastTreeFocus;
        if (ReferenceEquals(_focusedElement, focused)) return;
        _focusedElement = focused;
        _focusedEditor = focused as ITextEditor;
    }

    /// <summary>
    /// 深度优先寻找最后一个持有焦点的可聚焦元素（与原 QueryAll 的文档序 LastOrDefault 一致），
    /// 并经由 <see cref="HTMLElement.VisualSidecars"/> 覆盖不在语义 DOM 里的原生代理。
    /// </summary>
    private static void CollectFocusedElement(Element element, ref Element? last)
    {
        if (element is IFocusableElement { IsFocused: true }) last = element;
        foreach (var child in element.Children)
            CollectFocusedElement(child, ref last);
        if (element is not HTMLElement host) return;
        foreach (var sidecar in host.VisualSidecars)
            CollectFocusedElement(sidecar, ref last);
    }

    private void HandleTextInput(string text)
    {
        if (_sessionSuspended) return;
        SyncFocusedElementFromTree();
        _focusedEditor?.HandleTextInput(text);
        RenderFrame();
    }

    private KeyModifiers CurrentModifiers => _devToolsModifiers ?? _host?.Modifiers ?? KeyModifiers.None;

    private void WithDevToolsModifiers(KeyModifiers modifiers, Action action)
    {
        var previous = _devToolsModifiers;
        _devToolsModifiers = modifiers;
        try
        {
            action();
        }
        finally
        {
            _devToolsModifiers = previous;
        }
    }

    private bool TryStartTextSelection(Element? hit, Point point, bool selectWord = false)
    {
        var root = FindUserSelectRoot(hit);
        if (root == null) return false;

        var selection = new TextSelectionState(FindSelectionPopup(hit), CollectSelectableText(root));
        var selectionPoint = FindTextSelectionPoint(selection, hit, point);
        if (selectionPoint.Index < 0) return false;

        selection.Anchor = selectionPoint;
        selection.Focus = selectionPoint;
        if (selectWord)
        {
            var item = selection.Items[selectionPoint.Index];
            var (start, end) = FindDocumentWordAt(item.Text, selectionPoint.Offset);
            selection.Anchor = new TextSelectionPoint(selectionPoint.Index, start);
            selection.Focus = new TextSelectionPoint(selectionPoint.Index, end);
        }

        selection.IsSelecting = true;
        selection.PointerDownPoint = point;
        selection.PreserveWordSelectionUntilDrag = selectWord;
        _textSelection = selection;
        SyncDocumentSelection(selection);
        InvalidateTextSelectionOverlay(GetTextSelectionBounds(selection));
        RequestRender();
        return true;
    }

    private static (int Start, int End) FindDocumentWordAt(string text, int offset)
    {
        if (text.Length == 0) return (0, 0);
        var index = Math.Clamp(offset, 0, text.Length - 1);
        if (!char.IsLetterOrDigit(text[index]) && text[index] != '_') return (index, index + 1);
        var start = index;
        var end = index + 1;
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_')) start--;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
        return (start, end);
    }

    private bool UpdateTextSelection(TextSelectionState selection, Element? hit, Point point)
    {
        var selectionPoint = FindTextSelectionPoint(selection, hit, point);
        if (selectionPoint.Index < 0 || selectionPoint == selection.Focus) return false;
        var previousFocus = selection.Focus;
        selection.Focus = selectionPoint;
        SyncDocumentSelection(selection);
        InvalidateTextSelectionOverlay(GetTextSelectionBounds(selection.Items, previousFocus, selectionPoint));
        return true;
    }

    private bool FlushPendingTextSelection()
    {
        if (_pendingTextSelectionPoint is not { } point ||
            _textSelection is not { IsSelecting: true } selection)
            return false;

        var hit = _pendingTextSelectionHit;
        _pendingTextSelectionPoint = null;
        _pendingTextSelectionHit = null;
        return UpdateTextSelection(selection, hit, point);
    }

    private static Element? FindUserSelectRoot(Element? element)
    {
        Element? candidate = null;
        for (var current = element; current != null; current = current.Parent)
        {
            var value = current.Style.Get("user-select")?.Trim();
            if (string.Equals(value, "none", StringComparison.OrdinalIgnoreCase)) return null;
            if (string.Equals(value, "text", StringComparison.OrdinalIgnoreCase)) candidate = current;
        }

        return candidate;
    }

    private List<TextSelectionItem> CollectSelectableText(Element root)
    {
        var items = new List<TextSelectionItem>();
        var fragmentsByElement = _displayTree.CollectTextFragments(root)
            .GroupBy(fragment => fragment.Element)
            .ToDictionary(group => group.Key, group => group.ToList());
        CollectSelectableText(root, items, fragmentsByElement);
        return items;
    }

    private static void CollectSelectableText(Element element, List<TextSelectionItem> items,
        Dictionary<Element, List<TextFragment>> fragmentsByElement)
    {
        if (!element.IsVisible || !element.IsUserSelectText()) return;
        var selectableStart = items.Count;

        if (element is HTMLElement host)
        {
            // All painted fragments of a host share it as their element; walking ChildNodes once
            // keeps Text/Element/Text items in document order instead of per-element command order.
            fragmentsByElement.TryGetValue(element, out var hostFragments);
            foreach (var node in host.ChildNodes)
            {
                if (node is Square.UI.Text { Data.Length: > 0 } text &&
                    host.AcceptsDirectTextContent && hostFragments != null)
                {
                    foreach (var fragment in hostFragments)
                        if (ReferenceEquals(fragment.TextNode, text))
                            items.Add(new TextSelectionItem(element, fragment.Text, fragment.Bounds, fragment, text));
                }
                else if (node is Element child)
                    CollectSelectableText(child, items, fragmentsByElement);
            }
            return;
        }

        if (fragmentsByElement.TryGetValue(element, out var fragments))
        {
            if (element is ITextSelectable selectable && !string.IsNullOrEmpty(selectable.SelectableText))
            {
                var fragment = MergeSelectableTextFragments(element, selectable.SelectableText, fragments);
                items.Add(new TextSelectionItem(
                    element,
                    selectable.SelectableText,
                    fragment.Bounds,
                    fragment,
                    FindTextNode(element, selectable.SelectableText)));
            }
            else
            {
                foreach (var fragment in fragments)
                    items.Add(new TextSelectionItem(
                        element,
                        fragment.Text,
                        fragment.Bounds,
                        fragment,
                        // Square control text keeps the text-equality lookup; its fragments carry
                        // no source DOM Text node.
                        fragment.TextNode ?? FindTextNode(element, fragment.Text)));
            }
        }
        else if (element is ITextSelectable selectable && !string.IsNullOrEmpty(selectable.SelectableText))
            items.Add(new TextSelectionItem(
                element,
                selectable.SelectableText,
                selectable.SelectableTextBounds,
                null,
                FindTextNode(element, selectable.SelectableText)));

        foreach (var child in element.Children)
            CollectSelectableText(child, items, fragmentsByElement);
        if (items.Count > selectableStart + 1 && element is ITextSelectable)
            items.RemoveAt(selectableStart);
    }

    internal static TextFragment MergeSelectableTextFragments(
        Element element,
        string selectableText,
        IReadOnlyList<TextFragment> fragments)
    {
        if (fragments.Count == 1 && fragments[0].Text == selectableText)
            return fragments[0];

        var characters = new List<TextCharacterFragment>();
        var paintedRuns = new List<(int Offset, TextFragment Fragment)>(fragments.Count);
        var bounds = Rect.Empty;
        var searchFrom = 0;
        foreach (var fragment in fragments)
        {
            bounds = bounds.IsEmpty ? fragment.Bounds : Rect.Union(bounds, fragment.Bounds);
            var fragmentStart = selectableText.IndexOf(fragment.Text, searchFrom, StringComparison.Ordinal);
            if (fragmentStart < 0)
                fragmentStart = Math.Min(searchFrom, selectableText.Length);
            paintedRuns.Add((fragmentStart, fragment));
            foreach (var character in fragment.Characters)
            {
                characters.Add(new TextCharacterFragment(
                    Math.Min(selectableText.Length, fragmentStart + character.StartOffset),
                    Math.Min(selectableText.Length, fragmentStart + character.EndOffset),
                    character.Bounds,
                    character.SelectionBounds)
                    {
                        Direction = character.Direction
                    });
            }
            searchFrom = Math.Min(selectableText.Length, fragmentStart + fragment.Text.Length);
        }

        return new TextFragment(element, selectableText, fragments[0].Font, bounds, characters)
        {
            PaintedRuns = paintedRuns
        };
    }

    private static TextSelectionPoint FindTextSelectionPoint(TextSelectionState selection, Element? hit, Point point)
    {
        var visibleBounds = selection.Items.Select(GetVisibleTextBounds).ToArray();
        for (var current = hit; current != null; current = current.Parent)
        {
            var direct = -1;
            for (var index = selection.Items.Count - 1; index >= 0; index--)
                if (ReferenceEquals(selection.Items[index].Element, current) &&
                    IsValidTextSelectionBounds(visibleBounds[index]) && visibleBounds[index].Contains(point))
                {
                    direct = index;
                    break;
                }
            if (direct >= 0) return CreateSelectionPoint(selection.Items[direct], direct, point);
        }

        var containing = visibleBounds
            .Select((bounds, index) => (bounds, index))
            .Where(pair => IsValidTextSelectionBounds(pair.bounds) && pair.bounds.Contains(point))
            .OrderBy(pair => pair.bounds.Width * pair.bounds.Height)
            .Select(pair => pair.index)
            .FirstOrDefault(-1);
        if (containing >= 0) return CreateSelectionPoint(selection.Items[containing], containing, point);
        if (selection.Items.Count == 0) return new TextSelectionPoint(-1, 0);

        var bestIndex = FindNearestTextBoundsIndex(visibleBounds, point);

        return bestIndex < 0
            ? new TextSelectionPoint(-1, 0)
            : CreateSelectionPoint(selection.Items[bestIndex], bestIndex, ClampPoint(point, visibleBounds[bestIndex]));
    }

    internal static int FindNearestTextBoundsIndex(IReadOnlyList<Rect> bounds, Point point)
    {
        var bestIndex = -1;
        var bestVerticalDistance = float.MaxValue;
        var bestHorizontalDistance = float.MaxValue;
        for (var i = 0; i < bounds.Count; i++)
        {
            var itemBounds = bounds[i];
            if (!IsValidTextSelectionBounds(itemBounds)) continue;
            var dy = point.Y < itemBounds.Top ? itemBounds.Top - point.Y :
                point.Y > itemBounds.Bottom ? point.Y - itemBounds.Bottom : 0;
            var dx = point.X < itemBounds.Left ? itemBounds.Left - point.X :
                point.X > itemBounds.Right ? point.X - itemBounds.Right : 0;
            if (dy > bestVerticalDistance || dy == bestVerticalDistance && dx >= bestHorizontalDistance)
                continue;
            bestVerticalDistance = dy;
            bestHorizontalDistance = dx;
            bestIndex = i;
        }
        return bestIndex;
    }

    internal static bool IsValidTextSelectionBounds(Rect bounds) =>
        !bounds.IsEmpty && float.IsFinite(bounds.X) && float.IsFinite(bounds.Y) &&
        float.IsFinite(bounds.Width) && float.IsFinite(bounds.Height) &&
        float.IsFinite(bounds.Left) && float.IsFinite(bounds.Top) &&
        float.IsFinite(bounds.Right) && float.IsFinite(bounds.Bottom);

    private static Point ClampPoint(Point point, Rect bounds) => new(
        Math.Clamp(point.X, bounds.Left, bounds.Right),
        Math.Clamp(point.Y, bounds.Top, bounds.Bottom));

    private static TextSelectionPoint CreateSelectionPoint(TextSelectionItem item, int index, Point point)
    {
        var offset = GetTextSelectionVisualOffset(item.Element);
        var contentPoint = new Point(point.X - offset.X, point.Y - offset.Y);
        if (item.Fragment != null)
            return new TextSelectionPoint(index, item.Fragment.HitTestOffset(contentPoint));
        var midpoint = item.Bounds.X + item.Bounds.Width / 2f;
        return new TextSelectionPoint(index, contentPoint.X < midpoint ? 0 : item.Text.Length);
    }

    private string GetSelectedUserText()
    {
        var documentSelectionText = _document.GetSelection().ToString();
        if (!string.IsNullOrEmpty(documentSelectionText)) return documentSelectionText;

        if (_textSelection == null || _textSelection.Items.Count == 0) return "";
        var (start, end) = GetOrderedSelectionPoints(_textSelection);
        if (start.Index < 0 || end.Index < 0) return "";
        if (start.Index == end.Index)
        {
            var item = _textSelection.Items[start.Index];
            return start.Offset == end.Offset ? "" : item.Text[start.Offset..end.Offset];
        }

        var selected = new List<string>();
        for (var i = start.Index; i <= end.Index; i++)
        {
            var item = _textSelection.Items[i];
            if (i == start.Index) selected.Add(item.Text[start.Offset..]);
            else if (i == end.Index) selected.Add(item.Text[..end.Offset]);
            else selected.Add(item.Text);
        }

        return string.Join(Environment.NewLine, selected.Where(text => text.Length > 0));
    }

    private void SyncDocumentSelection(TextSelectionState selection)
    {
        var documentSelection = _document.GetSelection();
        if (selection.Items.Count == 0)
        {
            documentSelection.RemoveAllRanges();
            return;
        }

        var (startPoint, endPoint) = GetOrderedSelectionPoints(selection);
        var start = startPoint.Index;
        var end = endPoint.Index;
        if (start < 0 || end < 0) return;
        var startItem = selection.Items[start];
        var endItem = selection.Items[end];
        var startElement = startItem.Element;
        var endElement = endItem.Element;
        if (startElement.OwnerDocument != _document || endElement.OwnerDocument != _document) return;

        var range = _document.CreateRange();
        if (startItem.TextNode is { } startText && endItem.TextNode is { } endText)
        {
            range.SetStart(startText, MapSelectionOffsetToNode(startItem, startPoint.Offset, startText));
            range.SetEnd(endText, MapSelectionOffsetToNode(endItem, endPoint.Offset, endText));
        }
        else if (startItem.TextNode == null || endItem.TextNode == null)
        {
            // Custom-painted selectable text has no DOM Text node. Keep the visual selection
            // as the source of truth so clipboard text includes its logical SelectableText.
            documentSelection.RemoveAllRanges();
            return;
        }
        else
        {
            range.SetStart(startElement, 0);
            range.SetEnd(endElement, endElement.ChildNodes.Count);
        }

        documentSelection.SetRange(range);
    }

    /// <summary>Maps a fragment-relative selection offset onto the source Text node's UTF-16
    /// coordinates, honoring whitespace collapse and text-transform expansion.</summary>
    private static int MapSelectionOffsetToNode(TextSelectionItem item, int offset, Square.UI.Text node) =>
        Math.Clamp(
            item.Fragment != null ? item.Fragment.MapCharacterOffsetToTextNode(offset) : offset,
            0,
            node.Length);

    private static Square.UI.Text? FindTextNode(Element element, string text)
    {
        return element.ChildNodes.OfType<Square.UI.Text>().FirstOrDefault(node => node.Data == text)
               ?? element.ChildNodes.OfType<Square.UI.Text>().FirstOrDefault();
    }

    private void RenderTextSelection(IRenderContext context)
    {
        if (_textSelection == null || _textSelection.Items.Count == 0) return;
        var (startPoint, endPoint) = GetOrderedSelectionPoints(_textSelection);
        if (startPoint.Index < 0 || endPoint.Index < 0) return;
        for (var i = startPoint.Index; i <= endPoint.Index; i++)
        {
            var item = _textSelection.Items[i];
            var startOffset = i == startPoint.Index ? startPoint.Offset : 0;
            var endOffset = i == endPoint.Index ? endPoint.Offset : item.Text.Length;
            if (startOffset == endOffset) continue;
            var background = ResolveSelectionColor(item.Element, foreground: false);
            var foreground = ResolveSelectionColor(item.Element, foreground: true);
            var backgroundBrush = new SolidColorBrush(background);
            var foregroundBrush = new SolidColorBrush(foreground);
            var visualOffset = GetTextSelectionVisualOffset(item.Element);
            var clip = GetTextSelectionClip(item.Element);
            if (clip is { IsEmpty: true }) continue;
            if (clip is { } clipRect) context.PushClip(clipRect);
            if (item.Fragment == null)
            {
                context.FillRect(Translate(item.Bounds, visualOffset), backgroundBrush);
                if (clip != null) context.PopClip();
                continue;
            }

            RenderSelectedTextRuns(
                context,
                item.Fragment,
                startOffset,
                endOffset,
                backgroundBrush,
                foregroundBrush,
                visualOffset);
            if (clip != null) context.PopClip();
        }
    }

    private void InvalidateTextSelectionOverlay(params Rect[] bounds)
    {
        foreach (var bound in bounds)
        {
            if (bound.IsEmpty) continue;
            var dirty = bound.Inflate(1, 1);
            _textSelectionOverlayDirtyBounds = _textSelectionOverlayDirtyBounds.IsEmpty
                ? dirty
                : Rect.Union(_textSelectionOverlayDirtyBounds, dirty);
        }
    }

    private static Rect GetTextSelectionBounds(TextSelectionState selection)
    {
        var (startPoint, endPoint) = GetOrderedSelectionPoints(selection);
        return GetTextSelectionBounds(selection.Items, startPoint, endPoint);
    }

    private static Rect GetTextSelectionBounds(
        List<TextSelectionItem> items,
        TextSelectionPoint startPoint,
        TextSelectionPoint endPoint)
    {
        if (items.Count == 0) return Rect.Empty;
        if (startPoint.Index > endPoint.Index ||
            startPoint.Index == endPoint.Index && startPoint.Offset > endPoint.Offset)
            (startPoint, endPoint) = (endPoint, startPoint);
        if (startPoint.Index < 0 || endPoint.Index < 0) return Rect.Empty;

        var bounds = Rect.Empty;
        for (var i = startPoint.Index; i <= endPoint.Index; i++)
        {
            var item = items[i];
            var startOffset = i == startPoint.Index ? startPoint.Offset : 0;
            var endOffset = i == endPoint.Index ? endPoint.Offset : item.Text.Length;
            if (startOffset == endOffset) continue;

            if (item.Fragment == null)
            {
                var itemBounds = GetVisualTextBounds(item);
                bounds = bounds.IsEmpty ? itemBounds : Rect.Union(bounds, itemBounds);
                continue;
            }

            var visualOffset = GetTextSelectionVisualOffset(item.Element);
            foreach (var character in item.Fragment.Characters)
            {
                if (character.EndOffset <= startOffset || character.StartOffset >= endOffset) continue;
                var characterBounds = Translate(character.SelectionBounds, visualOffset);
                bounds = bounds.IsEmpty
                    ? characterBounds
                    : Rect.Union(bounds, characterBounds);
            }
        }

        return bounds;
    }

    private static void RenderSelectedTextRuns(
        IRenderContext context,
        TextFragment fragment,
        int startOffset,
        int endOffset,
        Brush background,
        Brush foreground,
        Point visualOffset)
    {
        if (fragment.PaintedRuns is { } paintedRuns)
        {
            foreach (var (offset, run) in paintedRuns)
            {
                var from = Math.Max(0, startOffset - offset);
                var to = Math.Min(run.Text.Length, endOffset - offset);
                if (to > from) RenderSelectedTextRuns(context, run, from, to, background, foreground, visualOffset);
            }
            return;
        }
        var characters = fragment.Characters;
        if (fragment.Layout != null)
        {
            foreach (var selectionRect in fragment.Layout.GetSelectionRects(startOffset, endOffset - startOffset))
            {
                var layoutBounds = selectionRect.Offset(fragment.LayoutOrigin.X, fragment.LayoutOrigin.Y);
                var bounds = Translate(fragment.Layout.InlineLine?.SelectionBand(layoutBounds) ?? layoutBounds, visualOffset);
                foreach (var character in characters)
                {
                    if (character.EndOffset <= startOffset || character.StartOffset >= endOffset) continue;
                    if (character.Bounds.Bottom < layoutBounds.Top || character.Bounds.Top > layoutBounds.Bottom ||
                        character.Bounds.Right < layoutBounds.Left - 0.01f ||
                        character.Bounds.Left > layoutBounds.Right + 0.01f)
                        continue;
                    bounds = Rect.Union(bounds, Translate(character.SelectionBounds, visualOffset));
                }
                // Adjacent inline runs must share a device-pixel edge at fractional advances and DPI scales.
                if (fragment.Layout.InlineLine != null)
                {
                    var scale = context.DpiScale;
                    var left = MathF.Round(bounds.Left * scale) / scale;
                    var right = MathF.Round(bounds.Right * scale) / scale;
                    bounds = new Rect(left, bounds.Top, right - left, bounds.Height);
                }
                context.FillRect(bounds, background);
                context.PushClip(bounds);
                context.DrawText(fragment.Layout, fragment.LayoutOrigin + visualOffset, foreground);
                context.PopClip();
            }
            return;
        }
        var index = 0;
        while (index < characters.Count)
        {
            while (index < characters.Count &&
                   (characters[index].EndOffset <= startOffset || characters[index].StartOffset >= endOffset))
                index++;
            if (index >= characters.Count) break;

            var first = characters[index];
            var runStart = first.StartOffset;
            var runEnd = first.EndOffset;
            var bounds = Translate(first.SelectionBounds, visualOffset);
            var origin = new Point(first.Bounds.X + visualOffset.X, first.Bounds.Y + visualOffset.Y);
            var lineY = first.Bounds.Y;
            index++;

            while (index < characters.Count)
            {
                var character = characters[index];
                if (character.EndOffset <= startOffset || character.StartOffset >= endOffset ||
                    character.Bounds.Y != lineY || character.StartOffset != runEnd)
                    break;
                runEnd = character.EndOffset;
                bounds = Rect.Union(bounds, Translate(character.SelectionBounds, visualOffset));
                index++;
            }

            context.FillRect(bounds, background);
            context.DrawText(
                new TextLayout(fragment.Text[runStart..runEnd], fragment.Font),
                origin,
                foreground);
        }
    }

    private static Rect GetVisualTextBounds(TextSelectionItem item) =>
        Translate(item.Bounds, GetTextSelectionVisualOffset(item.Element));

    private static Rect GetVisibleTextBounds(TextSelectionItem item) =>
        GetVisibleTextSelectionBounds(item.Element, GetVisualTextBounds(item));

    internal static Rect GetVisibleTextSelectionBounds(Element element, Rect visualBounds)
    {
        if (!IsValidTextSelectionBounds(visualBounds)) return Rect.Empty;
        var clip = GetTextSelectionClip(element);
        if (clip == null) return visualBounds;
        var visible = Rect.Intersect(visualBounds, clip.Value);
        return IsValidTextSelectionBounds(visible) ? visible : Rect.Empty;
    }

    private static Point GetTextSelectionVisualOffset(Element element)
    {
        var x = 0f;
        var y = 0f;
        for (var current = element.Parent; current != null; current = current.Parent)
        {
            if (!current.MapsScrollOffsetForChildren()) continue;
            x -= current.ScrollLeft;
            y -= current.ScrollTop;
        }
        return new Point(x, y);
    }

    private static Rect? GetTextSelectionClip(Element element)
    {
        Rect? clip = null;
        for (var current = element.Parent; current != null; current = current.Parent)
        {
            if (!current.ClipsOverflow()) continue;
            var currentClip = current.GetOverflowClipRect();
            if (!IsValidTextSelectionBounds(currentClip)) return Rect.Empty;
            currentClip = Translate(currentClip, GetTextSelectionVisualOffset(current));
            if (!IsValidTextSelectionBounds(currentClip)) return Rect.Empty;
            clip = clip == null ? currentClip : Rect.Intersect(clip.Value, currentClip);
            if (!IsValidTextSelectionBounds(clip.Value)) return Rect.Empty;
        }
        return clip;
    }

    private static Rect Translate(Rect rect, Point offset) =>
        new(rect.X + offset.X, rect.Y + offset.Y, rect.Width, rect.Height);

    private static Color ResolveSelectionColor(Element element, bool foreground)
    {
        var value = foreground
            ? FindStyleInPath(element, "selection-color")
            : FindStyleInPath(element, "selection-background") ??
              FindStyleInPath(element, "selection-background-color");
        if (Color.TryParse(value, out var color)) return color;

        return foreground ? DefaultSelectionForeground : DefaultSelectionBackground;
    }

    private static string? FindStyleInPath(Element element, string property)
    {
        for (var current = element; current != null; current = current.Parent)
        {
            var value = current.Style.Get(property);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }

        return null;
    }

    private static (TextSelectionPoint Start, TextSelectionPoint End) GetOrderedSelectionPoints(
        TextSelectionState selection)
    {
        var anchor = selection.Anchor;
        var focus = selection.Focus;
        if (anchor.Index < focus.Index || anchor.Index == focus.Index && anchor.Offset <= focus.Offset)
            return (anchor, focus);
        return (focus, anchor);
    }

    private static IPopupElement? FindSelectionPopup(Element? element)
    {
        for (var current = element; current != null; current = VisualAncestorOf(current))
            if (current is IPopupElement { IsLayoutOverlay: true } popup) return popup;
        return null;
    }

    private sealed class TextSelectionState(IPopupElement? popup, List<TextSelectionItem> items)
    {
        public IPopupElement? Popup { get; } = popup;
        public List<TextSelectionItem> Items { get; } = items;
        public TextSelectionPoint Anchor { get; set; }
        public TextSelectionPoint Focus { get; set; }
        public bool IsSelecting { get; set; }
        public Point PointerDownPoint { get; set; }
        public bool PreserveWordSelectionUntilDrag { get; set; }
    }

    private readonly record struct TextSelectionItem(
        Element Element,
        string Text,
        Rect Bounds,
        TextFragment? Fragment,
        Square.UI.Text? TextNode);

    private readonly record struct TextSelectionPoint(int Index, int Offset);

    private sealed class TooltipPopup : Popup
    {
        private readonly Square.Controls.Text _text = new();

        public TooltipPopup()
        {
            ClassList.Add("square-tooltip");
            Style.Set("display", "flex");
            Style.Set("align-items", "center");
            Style.Set("padding", "5px 8px");
            Style.Set("background", "#263448");
            Style.Set("border", "1px solid #526783");
            Style.Set("border-radius", "4px");
            Style.Set("max-width", "320px");
            Placement = PopupPlacement.Bottom;
            Alignment = PopupAlignment.Center;
            VerticalOffset = 6;
            FlipOnOverflow = true;
            ConstrainToViewport = true;
            DismissOnPointerDownOutside = false;
            _text.Style.Set("color", "#f3f6fb");
            _text.Style.Set("font-size", "12px");
            _text.Style.Set("white-space", "nowrap");
            _text.Style.Set("user-select", "none");
            Children.Add(_text);
        }

        public string? Message
        {
            get => _text.TextContent;
            set
            {
                _text.TextContent = value ?? "";
                _text.InvalidateLayout();
            }
        }

        public override Size Measure(Size availableSize)
        {
            var textSize = ControlDrawing.MeasureText(_text, Message ?? "", 12f, new Size(320, float.MaxValue));
            return new Size(textSize.Width + 16, textSize.Height + 10);
        }

        public override Element? HitTestPopup(Point point) => null;

        public override bool ContainsPopupInteraction(Point point) => false;
    }

    private void HandleTick()
    {
        if (_host?.State == AppWindowState.Minimized)
        {
            RunUpdatePass();
            _frameClockIdle = true;
            _lastAnimationTickSeconds = _clock.Elapsed.TotalSeconds;
            return;
        }
        var now = _clock.Elapsed.TotalSeconds;
        var animationDelta = _frameClockIdle ? 0f : (float)Math.Max(0, now - _lastAnimationTickSeconds);
        _frameClockIdle = false;
        _lastAnimationTickSeconds = now;
        var animationsRunning = CssStyleReconciler.TickAnimations(_root, animationDelta);
        // 避免每 tick 分配 LINQ 数组
        List<Element>? dueTargets = null;
        List<Element>? staleTargets = null;
        foreach (var pair in _scheduledFrames)
        {
            if (!pair.Key.IsAttached || !ReferenceEquals(pair.Key.OwnerDocument, _document))
            {
                staleTargets ??= [];
                staleTargets.Add(pair.Key);
                continue;
            }
            if (!pair.Key.IsEffectivelyVisible || now < pair.Value) continue;
            dueTargets ??= [];
            dueTargets.Add(pair.Key);
        }

        if (staleTargets != null)
            foreach (var target in staleTargets)
                _scheduledFrames.Remove(target);

        if (_draggingScrollbar is { } draggingScrollbar &&
            !IsUsableScrollbarInteraction(draggingScrollbar, draggingScrollbar.ScrollbarInteractionPart))
        {
            draggingScrollbar.EndScrollbarInteraction();
            _draggingScrollbar = null;
            RequestRender();
        }

        var scrollbarRepeated = false;
        if (_pressedScrollbar is { } pressedScrollbar)
        {
            if (!IsUsableScrollbarInteraction(pressedScrollbar, _pressedScrollbarPart))
            {
                EndScrollbarInteraction(pressedScrollbar);
                _pressedScrollbar = null;
                _pressedScrollbarPart = ScrollbarPart.None;
            }
            else if (now >= _nextScrollbarRepeatSeconds)
            {
                scrollbarRepeated = pressedScrollbar is ITextEditor { OwnsScrollbarChrome: true } pressedEditor
                    ? pressedEditor.RepeatScrollbarInteraction()
                    : pressedScrollbar.RepeatScrollbarInteraction();
                _nextScrollbarRepeatSeconds = now + 0.05;
            }
        }

        if (dueTargets != null)
        {
            foreach (var target in dueTargets)
            {
                _scheduledFrames.Remove(target);
                if (target is IFrameScheduledElement scheduled)
                    scheduled.OnFrameDue();
                else
                    target.InvalidatePaint();
            }
        }

        var needsRender = (dueTargets != null && dueTargets.Count > 0)
                          || scrollbarRepeated
                          || animationsRunning
                          || Volatile.Read(ref _renderRequested)
                          || _pendingRendererCaptures.Count > 0
                          || _document.Context.Reconciler.HasWork
                          || CssStyleReconciler.HasWorkForTree(_root)
                          || Dispatcher.HasWork;
        if (_focusedEditor?.ToggleCaretBlink() == true) needsRender = true;
        if (needsRender && HasVisualWork()) RenderFrame();
    }

    private bool HasVisualWork()
    {
        RunUpdatePass();
        return _renderRequested || _pendingRendererCaptures.Count > 0 || HasVisualInvalidation(_root);
    }

    private static bool HasVisualInvalidation(Element element)
    {
        if (!element.IsVisible || element.Style.IsDisplayNone) return false;
        if (element.IsLayoutDirty || element.NeedsPaint || element.NeedsCompositeUpdate) return true;
        foreach (var child in element.Children)
            if (HasVisualInvalidation(child)) return true;
        foreach (var sidecar in element.VisualSidecars)
            if (HasVisualInvalidation(sidecar)) return true;
        return false;
    }
}
