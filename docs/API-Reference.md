# API 参考

> Document Revision: 0.3
> 配套：`Getting-Started.md`、`Architecture.md`、`Sqx-Spec.md`、`DevTools.md`、`Rendering-Targets.md`

本文按模块列出 Square 框架的公共 API。所有类型签名基于源码，以 `命名空间.类型名` 组织。

---

## 1. Square.Hosting — 桌面应用宿主

### DesktopApplication

```csharp
namespace Square.Hosting;

public sealed class DesktopApplication : Application
{
    public DesktopApplication(UIDocument document, PlatformHostCreateInfo hostCreateInfo);
    public DesktopApplication(Element contentRoot, PlatformHostCreateInfo hostCreateInfo); // 兼容：内容挂到新 UIDocument.Body
    public UIDocument Document { get; }
    public Color Background { get; set; }   // 默认 Color.White
    public RenderMode RenderingMode { get; set; } = RenderMode.FullFrame;
}
```

| 成员 | 说明 |
|---|---|
| 构造函数 | 接收 `UIDocument`（或兼容地接收内容 `Element` 并包进 Body）与窗口创建信息 |
| `Document` | 当前 UI 文档 |
| `Background` | 窗口背景色，默认白色 |
| `RenderingMode` | 每帧重绘策略，默认 `FullFrame`；可通过 `--render-mode` 参数或 `SQUARE_RENDER_MODE` 环境变量配置 |
| `Dispatcher`（继承自 `Application`） | UI 线程调度器，用于 Signal 跨线程投递 |
| `FramePresented` | `event Action?`；每次渲染帧提交后触发，供原生性能计数；不代表显示器已实际扫描输出该帧 |
| `FrameRequested` | `event Action?`；通知帧需求变化，可由后台线程触发，外部宿主须合并并投递到 UI 线程 |
| `Run()`（继承自 `Application`） | 启动应用：注册默认后端/控件 → 构建文档 → 使用已注册的平台工厂创建窗口 → 消息循环 |
| `Shutdown()`（继承自 `Application`） | 请求关闭消息循环 |

`Run()` 内部自动处理：

1. `BackendRegistration` / `ControlRegistration.RegisterDefaults()`
2. `document.Build()` → `documentElement` 上 `OnAttached()`
3. 创建 `IPlatformHost` 并绑定所有输入事件
4. `OnLoaded()` → 首帧渲染 → `PumpEvents()` 消息循环
5. 退出时 `OnUnloaded()` → `OnDetached()`

### RenderMode

```csharp
namespace Square.Hosting;

public enum RenderMode
{
    FullFrame,      // 每帧全量重绘
    Auto,           // 自动选择（按脏区/布局状态）
    DirtyRegion     // 仅重绘脏区
}
```

| 值 | 说明 |
|---|---|
| `FullFrame` | 默认；每帧全量构建 DisplayTree 并提交 |
| `Auto` | 按布局脏标记与绘制脏标记自动决定全量或增量 |
| `DirtyRegion` | 仅重绘 `NeedsPaint` 标记的脏区域 |

`Sample.Vue` 等示例通过 `--render-mode=DirtyRegion` 或 `SQUARE_RENDER_MODE=DirtyRegion` 切换。

### AppWindow 模态与非模态窗口

```csharp
namespace Square.Hosting;

public sealed class AppWindow
{
    public IntPtr NativeWindow { get; }
    public bool PowerSavingEnabled { get; set; } // 默认 true
    public bool SoftwareDoubleBufferingEnabled { get; set; } // 默认 true，仅用于 Win32 Software 呈现
    public void LoadGlobalCss(params string[] paths);
    public void LoadGlobalCssText(params string[] css);
    public void Open(Element content, Size? size = null);
    public Task<object?> OpenDialog(Element content, Size? size = null);
    public Task<T?> OpenDialog<T>(Element content, Size? size = null);
    public void CloseDialog<T>(T result);
}
```

`LoadGlobalCss` 从文件加载窗口级全局样式。相对路径以 `AppContext.BaseDirectory` 为基准；可一次传入多个路径，也可多次调用。`LoadGlobalCssText` 接收一个或多个 CSS 源文本。两种方法均保持添加顺序，同等 specificity 下后加载规则覆盖先加载规则，并且必须在应用开始运行前调用。

`Load(content)` 把页面内容加入文档 `body`，并以最低优先级级联 `height: 100%`，让页面根默认填满窗口；作者 CSS 显式设置的 `height`/`flex` 覆盖该值。

```csharp
var window = new AppWindow("My App");
window.LoadGlobalCss("Styles/base.css", "Styles/theme.css");
window.LoadGlobalCssText(".debug { outline-width: 1px; }");
window.Load(new Main());
```

组件 `<style>` 在全局样式之后应用，因此同等 specificity 下组件规则优先。内联样式仍保持最高优先级。

文件样式表支持位于顶部的 `@import "file.css"` 与 `@import url("file.css")`。相对地址按当前 CSS 文件解析，递归导入会保持“导入规则先于当前文件规则”的级联顺序，并检测循环引用。当前不支持网络 URL、media、`supports()` 和 `layer` 条件；`LoadGlobalCssText` 没有基础文件地址，因此不能使用相对导入。

```csharp
IReadOnlyList<DocumentStyleSheet> sheets = window.Document.StyleSheets;
IReadOnlyList<DocumentStyleSheet> imports = sheets[0].Imports;
```

`Document.StyleSheets` 只包含通过窗口加载的顶层全局样式表。导入表通过父样式表的 `Imports` 访问；组件 `<style>` 保持独立作用域，不加入该集合。

`NativeWindow` 返回当前原生窗口标识：Win32 为 `HWND`，X11 为 `Window`。原生窗口尚未创建或已经释放时返回 `IntPtr.Zero`。该属性只读，不转移句柄所有权，调用方不得释放或销毁它。

非模态窗口立即返回，没有结果值：

```csharp
AppWindow.Open(
    new MyFileDialog(properties),
    new Size(720, 480));
```

模态窗口返回一个在窗口关闭后完成的 `Task`：

```csharp
var result = await AppWindow.OpenDialog<MyFileResult>(
    new MyFileDialog(properties),
    new Size(720, 480));
```

对话框内容通过所属子窗口返回结果并关闭：

```csharp
private void Confirm()
{
    AppWindow?.CloseDialog(new MyFileResult(SelectedPath));
}

private void Cancel()
{
    AppWindow?.Close();
}
```

- `Open` 创建非模态原生子窗口并立即返回。
- `OpenDialog` 创建模态原生子窗口；Win32 会禁用 owner，X11 设置 transient/modal 窗口管理器提示。
- 用户直接关闭模态窗口时结果为 `null`/`default`。
- `CloseDialog(result)` 只能在通过 `OpenDialog` 打开的窗口中调用。
- `size` 省略时默认使用 `480 x 320`；宽高必须大于零。
- 子窗口继承 owner 的渲染后端、背景、渲染模式、标题栏样式和边框样式。
- 每个子窗口拥有独立 `UIDocument`、Dispatcher、渲染上下文和原生消息线程。

`PowerSavingEnabled` 默认开启：空闲时停止帧时钟，动画使用正常宿主节拍，延迟控件帧与光标按截止时间唤醒。关闭后恢复连续 Tick；子窗口创建时继承此设置。最小化仍停止绘制，但可处理 Dispatcher 工作。完整平台行为与自定义宿主接入见 [节能与按需调度](Power-Saving.md)。

`SoftwareDoubleBufferingEnabled` 在 `Run()` 前设置，子窗口继承此设置。设为 `false` 后，Win32 Software 将完成的帧直接复制到窗口 DC。直接创建平台宿主时可设置同名的 `PlatformHostCreateInfo` 属性。

### ApplicationSession — 外部事件循环宿主

`new ApplicationSession(AppWindow window, IPlatformHost host)` 复用桌面运行内核，由 Android Activity/Looper 等宿主驱动，不调用 `PumpEvents()`。

| 成员 | 契约 |
|---|---|
| `Window` / `IsAttached` / `IsSuspended` / `IsDetached` | 窗口及会话生命周期状态 |
| `Attach()` | 附加、加载并提交首帧；重复调用不重复附加；Detach 后不可重新 Attach |
| `ProcessFrame()` | 处理更新与必要的布局、绘制和提交；暂停或未附加时不执行 |
| `Tick()` | 推进动画、控件帧请求和 caret，需要时直接提交；暂停或未附加时不执行 |
| `HasPendingFrame` | 兼容的工作查询，包含未来控件帧；暂停时返回 `false`，不宜用作连续 Tick 的判断 |
| `NextFrameDelay` | UI 线程查询；`null` 为空闲/暂停，零为下个原生帧节拍，正值为最早延迟截止时间 |
| `FrameRequested` | 帧需求变化事件，宿主应合并并在 UI 线程读取 `NextFrameDelay`；Tick/输入绘制结束后同样通知重新排程 |
| `Suspend()` / `Resume()` | 保留文档与控件待处理帧请求；恢复时重置动画时间基线并请求重绘 |
| `ReleaseRenderContext()` | 释放失效原生目标的渲染上下文，不卸载文档或释放 host；已附加且未暂停时抛 `InvalidOperationException`，未附加时不执行 |
| `FramePresented` | `event Action?`；每次成功提交到后端后通知宿主刷新原生 View，不表示系统已将帧显示到屏幕 |
| `HasTextEditorFocus` / `FocusedTextEditor` / `FocusedTextInputClient` | 查询时同步当前元素树焦点；分别返回编辑焦点、`ITextEditor` 身份和可选的 `ITextInputClient`；未附加或暂停时为 `false` / `null` / `null` |
| `BackRequested` / `HandleBack()` | Popup 优先，然后调用应用路由后退；返回是否消费 Back |
| `Detach()` / `Dispose()` | 幂等卸载、分离并释放会话拥有的资源 |

Vulkan Surface 更换顺序：取消输入连接、暂停调度和会话 → `ReleaseRenderContext()` → 释放旧原生窗口并更新 host 目标及上下文缓存 → 新 Surface 就绪且 Activity resumed → `Resume()` 并处理帧。不能把已销毁的 Surface 或 renderer 留给后续 `Present()`。

### Android 文本输入

`AndroidPlatformHost` 通过 `TextEditorQuery` 查询焦点 `ITextEditor` 身份，通过 `TextInputClientQuery` 查询可选的组合输入客户端。`SquareActivity` 自动将其连接到 `ApplicationSession` 的查询；自行组合 host/session 时也应设置两者，尤其是只实现 `ITextEditor` 的 CodeEditor/Terminal，单独的 `TextEditorFocusQuery` 布尔值不足以区分两个编辑器。

`AndroidInputConnection` 绑定创建时的编辑器。切换编辑器、重建连接、`CancelInput()`、Activity 暂停、Vulkan Surface 丢失和宿主释放都会使旧连接永久失效；关闭连接结束原客户端的组合文本，后续文本提交、删除、选区和按键调用不会转发给新焦点。失效连接的写操作返回 `false`，文本查询返回 `null`。

两个 Android View 共用 `EditorInfo` 配置：普通文本、密码（关闭建议并请求禁止个性化学习）、带符号小数、多行文本，以及初始选区。编辑器身份或类型改变时执行 `RestartInput`；提交、组合、选区、硬件输入和帧提交后通过 `UpdateSelection` 同步当前选区与组合范围。没有焦点编辑器时不创建连接。

`ITextInputClient.CompositionLength` 表示当前组合范围的 UTF-16 长度，默认接口实现为 `0`，已有自定义客户端保持源码兼容；支持组合范围的客户端应实现此属性。`Input` / `TextArea` 已提供实际长度，无组合文本时 `CompositionStart == -1`、`CompositionLength == 0`。

### Android 键盘避让、指针与 fling

Android 15（API 35）起对 targetSdk 35+ 强制 edge-to-edge，`adjustResize` 不再因软键盘缩小窗口。`SquareView` 从 API 35 起把 `ime()` insets 并入底部 inset，使客户区在键盘弹出时收缩；客户区尺寸变化后，`AndroidPlatformHost` 会把焦点编辑器依次滚入其 `ScrollViewer` 祖先的视口。页面内容因此超出可用高度时，自动高度项可能被压缩；需要保持内容高度的项应显式声明 `flex-shrink: 0`。

| 成员 | 契约 |
|---|---|
| `AndroidPlatformHost.PointerExited` | `event Action?`；外接鼠标或手写笔离开宿主 View（`ACTION_HOVER_EXIT`）时触发。`SquareActivity` 已连接到 `ApplicationSession.NotifyPointerExited()` 清理悬停状态；自行组合 host/session 时应同样连接 |
| `AndroidPlatformHost.StepFling(float deltaSeconds)` | 按真实帧间隔推进一次 fling，滚动距离和时长与屏幕刷新率无关；`StepFling()` 保持按 1/60 秒推进的兼容形式 |
| `AndroidPlatformHost.HasFling` | 是否仍有待推进的 fling；宿主应在每帧前查询并据此刻意继续调度 |

软键盘在编辑器获得焦点时弹出，不区分指针来源：触摸、鼠标、手写笔和 DevTools 注入的 `/input/pointer` 行为一致。首次附加以及 `CancelInput()`（暂停、Vulkan Surface 丢失）之后的第一次焦点变化不算用户操作，不会弹出键盘；触摸再次点击已聚焦的编辑器仍会请求键盘。

### Android 远程调试

`Square.DevTools` 不依赖桌面 `Run()` 循环。在 `SquareActivity.CreateSquareWindow()` 返回窗口前调用 `window.UseDevToolsServer()`，服务通过 `AppWindow` 的截图、输入注入和 Inspector 转发访问会话，并随 `Detach()` 触发的窗口 `Closed` 一起停止。Android 示例以 `--ez devtools true --ei devtools-port <port>` 启用，主机经 `adb forward` 访问，步骤见 [DevTools](DevTools.md#android-远程调试adb-端口转发)。

---

## 1.1. Square.DevTools — 本地调试与自动化服务

### DevToolsServer

```csharp
namespace Square.DevTools;

public sealed class DevToolsServer : IAsyncDisposable, IDisposable
{
    public const string TokenHeader = "X-Square-DevTools-Token";

    public string AccessToken { get; }
    public int Port { get; }
    public string BaseAddress { get; } // http://127.0.0.1:{Port}

    public static DevToolsServer Start(AppWindow window, DevToolsOptions? options = null);
    public static bool TryStart(
        AppWindow window,
        DevToolsOptions? options,
        out DevToolsServer? server,
        out string? error);
    public void Dispose();
    public ValueTask DisposeAsync();
}
```

| 成员 | 说明 |
|---|---|
| `Start(window, options)` | 在 `127.0.0.1:{Port}` 启动 HTTP 服务；`Port = 0` 时由操作系统分配；loopback 监听失败时抛出 `InvalidOperationException`；所有 endpoint 要求 `TokenHeader` |
| `TryStart(window, options, out server, out error)` | 非抛出版本：只有监听绑定失败返回 `false` 并给出 `error`；参数错误与已关闭窗口仍抛出异常 |
| `AccessToken` | 实际使用的 token；未配置时为自动生成值 |
| `Port` | 实际绑定端口；自动端口模式下以此值为准 |
| `BaseAddress` | 本地服务根地址 |
| `Dispose()` / `DisposeAsync()` | 停止并释放 loopback `HttpListener` 与后台请求循环 |

Endpoint 以 `/api/v1` 为前缀，提供 `/health`、`/screenshot`、`/input/pointer`、`/input/key`、`/input/text` 和 `/input/wheel`。请求/响应格式见 [`DevTools.md`](DevTools.md)。

推荐通过窗口扩展启动服务：

```csharp
var devTools = window.UseDevToolsServer(options); // DevToolsServer?
```

`UseDevToolsServer` 在监听失败时记录警告并返回 `null`，不会中止应用启动；`DevToolsOptions.ThrowOnStartFailure = true` 时改为抛出异常。服务随窗口 `Closed` 自动释放。直接调用 `DevToolsServer.Start()` 仍可用于需要严格失败或自行控制生命周期的场景。

### DevToolsOptions

```csharp
namespace Square.DevTools;

public sealed class DevToolsOptions
{
    public int Port { get; set; } = 0;
    public string? AccessToken { get; set; }
    public bool ThrowOnStartFailure { get; set; } = false;
    public bool AllowInputInjection { get; set; } = false;
    public bool AllowInspector { get; set; } = false;
    public bool AllowMemoryDiagnostics { get; set; } = false;
    public bool AllowChromeInspect { get; set; } = false;
    public bool AllowChromeStyleEditing { get; set; } = false;
    public bool AllowChromeConsole { get; set; } = false;
    public bool IncludeSourcePaths { get; set; } = false;
    public bool IncludeTextContent { get; set; } = false;
}
```

`Port` 语义：

- `0`：由操作系统自动分配空闲端口，是默认和多实例推荐模式。
- `1..65535`：严格绑定指定端口；端口冲突时 `Start` 抛出异常，`UseDevToolsServer` 降级。
- 启动后通过 `DevToolsServer.Port` 和 `DevToolsServer.BaseAddress` 获取实际地址。

`GET /api/v1/health` 返回：

```json
{
    "status": "ok",
    "processId": 12345,
    "port": 54321,
    "baseAddress": "http://127.0.0.1:54321",
    "inputInjection": true
}
```

### DevTools input records

```csharp
namespace Square.Hosting;

public sealed record DevToolsPointerInput(Point Position, MouseAction Action, KeyModifiers Modifiers = KeyModifiers.None);
public sealed record DevToolsKeyInput(int KeyCode, KeyAction Action, KeyModifiers Modifiers = KeyModifiers.None);
public sealed record DevToolsWheelInput(
    Point Position,
    float DeltaX,
    float DeltaY,
    bool IsPrecise = false,
    bool IsInertial = false,
    KeyModifiers Modifiers = KeyModifiers.None);
```

`DevToolsWheelInput` 使用 DOM/content 方向：正 `DeltaX` 向右，正 `DeltaY` 向下。HTTP `/api/v1/input/wheel` 接受 `deltaX` / `deltaY`；仅提供旧版 `delta` 时按原生滚轮方向兼容转换。

`DesktopApplication` 暴露 `InjectPointerAsync`、`InjectKeyAsync`、`InjectTextAsync`、`InjectWheelAsync` 和 `CaptureRendererBitmapAsync()` 供 DevTools 层跨线程投递输入与截图。`CaptureRendererBitmapAsync()` 优先读取活动渲染上下文的实时帧：若 RenderContext 实现 `IRenderBitmapSource` 且 `IsCaptureAvailable` 为 `true`（Vulkan 需设置 `SQUARE_VULKAN_READBACK=1`）则直接读回真实 GPU 输出；否则在 UI 线程将当前 DisplayTree 重放到离屏 Software bitmap。两种路径都不捕获平台窗口边框。

截图请求在 UI 线程排队，并在布局、绘制及后端 `Present` 完成后返回位图；待处理截图本身计入帧工作，空闲窗口也会处理一帧，避免读取首帧或调整窗口尺寸后尚未绘制的缓冲区，无需固定延时或重试。外部 `ApplicationSession` 宿主必须在等待截图期间继续驱动帧处理；会话分离时尚未完成的截图请求以异常结束。

截图请求从 API 调用时起受会话生命周期管理，包括尚未由 Dispatcher 处理的请求。会话分离后再次请求截图会立即返回以 `InvalidOperationException` 失败的 Task，无需继续运行事件循环。渲染器创建、布局、绘制或后端提交失败时，待处理截图收到原始异常，渲染调用也继续抛出该异常；仍保持附加的会话恢复正常渲染后，可以重新请求截图。

---

## 2. Square.Runtime — 应用运行时

### Application

```csharp
namespace Square.Runtime;

public abstract class Application
{
    public static Application Current { get; }
    public static bool IsStarted { get; }
    public Dispatcher Dispatcher { get; }
    public bool IsRunning { get; }

    public void Run();
    public void Shutdown();

    protected abstract void RunCore();
    protected virtual void OnStart() { }
    protected virtual void OnExit() { }
}
```

| 成员 | 说明 |
|---|---|
| `Current` | 当前应用实例，未启动时抛 `InvalidOperationException` |
| `Dispatcher` | UI 线程调度器 |
| `Run()` | 设置 `IsRunning`，调用 `OnStart` → `RunCore` → `OnExit` |
| `RunCore()` | 子类实现核心循环 |
| `OnStart/OnExit` | 应用级生命周期钩子 |

### Dispatcher

```csharp
namespace Square.Runtime;

public sealed class Dispatcher
{
    public bool CheckAccess();
    public void VerifyAccess();
    public void Invoke(Action action);
    public Task InvokeAsync(Action action);
    public void Run();
    public bool HasWork { get; }
}
```

| 成员 | 说明 |
|---|---|
| `CheckAccess()` | 当前线程是否为 Dispatcher 所属线程 |
| `Invoke(action)` | 将操作排入队列 |
| `InvokeAsync(action)` | 同线程直接执行；跨线程排队并返回 `Task` |
| `Run()` | 排空队列（仅所属线程可调用） |
| `HasWork` | 队列是否有待处理操作 |

### ObservableValue\<T\>

```csharp
namespace Square.Runtime.Binding;

public sealed class ObservableValue<T>
{
    public ObservableValue(T value);
    public ObservableValue();

    public T Value { get; set; }
    public IDisposable Subscribe(Action<T> handler);
    public void Notify();

    public static implicit operator ObservableValue<T>(T value);
    public static implicit operator T(ObservableValue<T> ov);
}
```

| 成员 | 说明 |
|---|---|
| `Value` | get 返回当前值；set 在值变化时通知订阅者（相等时不通知） |
| `Subscribe(handler)` | 订阅值变化，返回 `IDisposable` 用于取消 |
| `Notify()` | 强制通知当前值 |
| 隐式转换 | `T` ↔ `ObservableValue<T>` 双向隐式转换 |

### ObservableCollection\<T\>

```csharp
namespace Square.Runtime.Binding;

public sealed class ObservableCollection<T> : IList<T>, IReadOnlyList<T>, INotifyCollectionChanged
{
    public T this[int index] { get; set; }
    public int Count { get; }

    public void Add(T item);
    public void AddRange(IEnumerable<T> items);
    public void Insert(int index, T item);
    public bool Remove(T item);
    public void RemoveAt(int index);
    public void Move(int oldIndex, int newIndex);
    public void Clear();
    public int IndexOf(T item);
    public bool Contains(T item);

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
}
```

| 成员 | 说明 |
|---|---|
| `Add/Insert` | 添加并触发 `CollectionChanged`（Add） |
| `Remove/RemoveAt` | 移除并触发 `CollectionChanged`（Remove） |
| `Move` | 移动并触发 `CollectionChanged`（Move） |
| `Clear` | 清空并触发 `CollectionChanged`（Reset） |
| `CollectionChanged` | 通知事件，`<For>` 原语自动订阅 |

### PropAttribute

```csharp
namespace Square.Runtime.Binding;

[AttributeUsage(AttributeTargets.Property)]
public sealed class PropAttribute : Attribute
{
    public bool Required { get; set; }
    public object? Default { get; set; }
}
```

| 属性 | 说明 |
|---|---|
| `Required` | 标记为必填 Prop，编译期校验 |
| `Default` | 默认值（也可用初始化器） |

### 元素导出与命名空间属性

```csharp
namespace Square.UI;

[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class ElementExportAttribute : Attribute
{
    public ElementExportAttribute(string namespaceUri, string localName, Type elementType);
}

[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class ElementEventContractAttribute : Attribute
{
    public ElementEventContractAttribute(Type elementType, string memberName, string eventName);
}
```

```csharp
namespace Square.Html;

[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class HtmlCustomElementExportAttribute : Attribute
{
    public HtmlCustomElementExportAttribute(string name, Type elementType);
    public string Name { get; }
    public Type ElementType { get; }
    public string? ExtendsTag { get; set; }        // 定制内建：指向 113 内建标签之一
    public string[] ObservedAttributes { get; set; }
}
```

`ElementExportAttribute` 是组件包的编译期公开清单（解析 URI + local name + 类型），不会自动公开程序集中的每个 `Element` 子类；包 URI 只参与模板解析，不写入 DOM `NamespaceURI`。`HtmlCustomElementExportAttribute` 声明自主自定义元素（`name` 需合规小写连字符名称）或定制内建元素（`ExtendsTag` + 类型继承对应 `Square.Html` 具体类），模板据此识别 `<acme-badge>` 与 `<button is="acme-button">`。`ElementEventContractAttribute` 持久化已编译组件的 `ComponentEvent` 名称，使引用 DLL 的强类型事件校验和编辑器补全与源码组件一致。这些属性不注册运行时字符串工厂。

### IComponentLifecycle

```csharp
namespace Square.Runtime;

public interface IComponentLifecycle
{
    void OnPropChanged(string name);
    void OnAttached();
    void OnDetached();
    void OnLoaded();
    void OnUnloaded();
}
```

`Element` 实现此接口。通过显式接口调用触发生命周期。`OnLoaded()` 的顺序为当前元素 `OnLoadedCore()`、加载子树、在当前元素派发 `loaded`；此事件不冒泡、不可取消，SQV 使用 `@loaded`，SQX 使用 `onLoaded`。它表示生命周期加载阶段，不保证首帧布局或异步图片加载已结束；unload 后再次 load 会再次派发。

### SqvObjectBinding.BindClass

```csharp
namespace Square.Runtime.Binding;

public static class SqvObjectBinding
{
    public static IDisposable BindClass(Element target, string staticClasses, string? value);
    public static IDisposable BindClass<T>(Element target, string staticClasses, Func<T> getter);
    public static IDisposable BindClass<T>(Element target, string staticClasses, ObservableValue<T> source);
    public static IDisposable BindClass<T>(Element target, string staticClasses, IReactiveValue<T> source);
}
```

该生成调用协议用于合并模板静态 `class` 与动态字符串 class。每次响应源变化都保留静态 class，空串或 null 仅移除动态部分，重复 class 去重。字符串和 getter 重载只求值一次；响应源重载在元素 Dispatcher 上更新。生成器自动将返回的订阅资源注册到元素，永久丢弃生成子树时释放。普通 `SetProperty("class", ...)` 和 `BindProperty("class", ...)` 仍为替换语义；此入口不解析 Vue 的数组或对象形式 class。

### Signal\<T\>

```csharp
namespace Square.Runtime.Signals;

public sealed class Signal<T>
{
    public Signal(T initialValue);
    public Signal();

    public T Value { get; set; }
    public bool Publish(T value, bool force = false);
    public T Update(Func<T, T> update, bool force = false);
    public IDisposable Subscribe(Action<T> handler, Dispatcher? dispatcher = null, bool emitCurrent = false);
}
```

| 成员 | 说明 |
|---|---|
| `Value` | get 线程安全读取；set 等同 `Publish(value)` |
| `Publish(value, force)` | 更新值并通知订阅者；同值默认不通知，`force: true` 强制通知 |
| `Update(fn, force)` | 在锁内原子计算新值，锁外通知 |
| `Subscribe(handler, dispatcher, emitCurrent)` | 订阅值变化；指定 `dispatcher` 时跨线程回调排队到该 Dispatcher；`emitCurrent: true` 订阅时立即投递当前值 |

### SignalHub

```csharp
namespace Square.Runtime.Signals;

public sealed class SignalHub
{
    public static SignalHub Default { get; }

    public Signal<T> Get<T>(string name, T initialValue = default!);
    public bool Remove<T>(string name);
}
```

| 成员 | 说明 |
|---|---|
| `Default` | 进程级共享实例 |
| `Get<T>(name, initial)` | 按名称获取或创建强类型 Signal；同名类型冲突抛 `InvalidOperationException` |
| `Remove<T>(name)` | 移除指定 Signal |

---

## 3. Square.Events — DOM 事件（Web API）

对齐 MDN：`EventTarget` / `Event` / `addEventListener` / `dispatchEvent`。
**已删除** WPF 风格 `RoutedEvent` / `RaiseEvent` / `Handled` / `RoutingStrategy`（非改名，硬切）。

### EventPhase

```csharp
namespace Square.Events;

public enum EventPhase
{
    None = 0,
    CapturingPhase = 1,
    AtTarget = 2,
    BubblingPhase = 3
}
```

### Event / EventInit

```csharp
namespace Square.Events;

public sealed class EventInit
{
    public bool Bubbles { get; init; }
    public bool Cancelable { get; init; }
    public bool Composed { get; init; }
}

public class Event
{
    public Event(string type, EventInit? init = null);

    public string Type { get; }
    public EventTarget? Target { get; }
    public EventTarget? CurrentTarget { get; }
    public EventPhase EventPhase { get; }
    public bool Bubbles { get; }
    public bool Cancelable { get; }
    public bool Composed { get; }
    public bool DefaultPrevented { get; }
    public bool IsTrusted { get; }
    public double TimeStamp { get; }

    public void PreventDefault();
    public void StopPropagation();
    public void StopImmediatePropagation();
    public IReadOnlyList<EventTarget> ComposedPath();
}
```

| 成员 | 说明 |
|---|---|
| `Target` | 派发目标（原 `OriginalSource`/`Source`） |
| `CurrentTarget` | 当前处理该事件的 `EventTarget` |
| `EventPhase` | 捕获 / 目标 / 冒泡 |
| `StopPropagation` | 停止继续传播（替代旧 `Handled`） |
| `PreventDefault` | 可取消事件上阻止默认行为 |

### EventTarget

```csharp
namespace Square.Events;

public class EventTarget
{
    public void AddEventListener(string type, Action<Event>? listener, AddEventListenerOptions? options = null);
    public void AddEventListener(string type, Action<Event>? listener, bool useCapture);
    public void AddEventListener(string type, Action handler, AddEventListenerOptions? options = null);
    public void AddEventListener<TEvent>(string type, Action<TEvent> handler, AddEventListenerOptions? options = null)
        where TEvent : Event;

    public void RemoveEventListener(string type, Action<Event>? listener, bool useCapture = false);
    public void RemoveEventListener(string type, Action handler, bool useCapture = false);

    public bool DispatchEvent(Event e);
    public bool DispatchTrusted(Event e); // IsTrusted = true（平台输入）
}
```

`AddEventListenerOptions`：`Capture`、`Once`、`Passive`、`Signal`（`CancellationToken`）。

传播：捕获 → 目标 →（若 `Bubbles`）冒泡。父链由 `GetEventParent()` 提供（`Element.Parent`，否则 `OwnerDocument`）。

### ComponentEvent / CustomEvent / Emit

组件自定义事件复用 `EventTarget`，但使用静态契约提供生成期发现与 Detail 类型检查：

```csharp
public sealed class ComponentEvent
{
    public ComponentEvent(string name);
    public string Name { get; }
}

public sealed class ComponentEvent<TDetail>
{
    public ComponentEvent(string name);
    public string Name { get; }
}

public sealed class CustomEvent<TDetail> : Event
{
    public TDetail Detail { get; }
}
```

生成组件继承的 `UIElement` 提供：

```csharp
protected void Emit(ComponentEvent componentEvent);
protected void Emit<TDetail>(ComponentEvent<TDetail> componentEvent, TDetail detail);
```

事件名必须为小写 kebab-case，且要被生成器与语言服务提取时应在契约构造器中使用字符串字面量。组件事件同步派发且默认不可取消，派发路径只有组件自身，不进入祖先捕获或冒泡阶段；父模板 listener 直接注册到子组件实例。已声明事件可使用无参 handler、`Action<Event>` 或匹配的 `Action<CustomEvent<TDetail>>`，生成监听资源在组件生成子树永久丢弃时自动释放。

### StandardEvents

```csharp
namespace Square.Events;

public static class StandardEvents
{
    public const string PointerDown = "pointerdown";
    public const string PointerUp = "pointerup";
    public const string PointerMove = "pointermove";
    public const string Wheel = "wheel";
    public const string KeyDown = "keydown";
    public const string KeyUp = "keyup";
    public const string Click = "click";
    public const string Change = "change";
    public const string Input = "input";
    public const string Focus = "focus";      // 不冒泡
    public const string Blur = "blur";        // 不冒泡
    public const string FocusIn = "focusin";  // 冒泡
    public const string FocusOut = "focusout";
    public const string Loaded = "loaded";           // 生命周期加载，不冒泡
    public const string RequestFrame = "requestframe"; // 框架扩展

    public static Event Create(string type);
    public static Event CreateClick();
    public static Event CreateLoaded();
    public static Event CreatePointerDown();
    // … 其它 Create* 工厂
    public static FrameRequestEvent CreateRequestFrame(double framesPerSecond = 60d);
}
```

### FrameRequestEvent

```csharp
namespace Square.Events;

public sealed class FrameRequestEvent : Event
{
    public double FramesPerSecond { get; }
    public double IntervalSeconds { get; }
}
```

---

## 4. Square.UI — 元素树 API

### ComponentMount — 显式挂载与永久卸载

```csharp
namespace Square.UI;

public static class ComponentMountExtensions
{
    public static ComponentMount Mount(this Element container, UIElement component);
    public static ComponentMount Mount(this Element root, string selector, UIElement component);
}

public sealed class ComponentMount : IDisposable
{
    public UIElement Component { get; }
    public bool IsMounted { get; }
    public void Unmount();
    public void Dispose();
}
```

先用 `window.Load(root)` 或 `document.Body.Children.Add(root)` 赋予目标真实 `UIDocument`，再在所属 Dispatcher 线程调用 `Mount`。它先构建组件，成功后替换目标的全部子节点，保留容器本身、id/class/style 和外部树；失败的构建不会清空旧内容。

句柄仅拥有该组件。`Unmount`/`Dispose` 移除并永久释放生成绑定、事件资源和组件样式，重复调用无效果；再次挂载必须创建新实例。替换会结束旧句柄，旧句柄不能移除新组件。普通原生 `ChildNodes.Remove` 仍只是 soft detach，不推断永久销毁；不要将句柄拥有的组件移到其它容器。用包围应用运行的 `using`/`finally` 释放句柄。

### Element

```csharp
namespace Square.UI;

public abstract class Element : EventTarget, IComponentLifecycle, ILayoutLifecycle
{
    public PropertyStore Properties { get; }
    public StyleAccessor Style { get; }
    public ClassListAccessor ClassList { get; }
    public ChildrenCollection Children { get; }
    public virtual string TagName { get; }
    public string? Id { get; set; }
    public Document? OwnerDocument { get; }
    public Element? Parent { get; }
    public Element? ParentNode { get; }      // 同 Parent
    public Element? ParentElement { get; }   // 同 Parent
    public Element? FirstElementChild { get; }
    public Element? LastElementChild { get; }
    public int ChildElementCount { get; }
    public Rect Geometry { get; set; }
    public bool IsVisible { get; set; }
    public bool IsLayoutDirty { get; }
    public bool NeedsPaint { get; }
    public virtual int ZIndex { get; set; }
    public ElementState State { get; }
    public bool IsAttached { get; }
    public bool IsLoaded { get; }

    public void SetState(ElementState flag, bool on);
    public bool HasState(ElementState flag);

    public Element AppendChild(Element child);
    public Element InsertBefore(Element newChild, Element? referenceChild);
    public Element RemoveChild(Element child);
    public void ReplaceChildren(params Element[] nodes);
    public Rect GetBoundingClientRect();

    public T? GetProperty<T>(string name);
    public void SetProperty<T>(string name, T value);
    public void BindProperty<T>(string name, Func<T> getter);
    public void BindProperty<T>(string name, Func<T> getter, params IReactiveSource[] sources);
    public void BindProperty<T>(string name, ObservableValue<T> source);
    public void BindProperty<T>(string name, IReactiveValue<T> source);
    public void BindProperty(string name, System.Collections.IEnumerable collection); // 集合快照
    public void BindText<T>(T value);                    // 插值：格式化为 TextContent
    public void BindText<T>(ObservableValue<T> source);  // 插值：订阅并格式化
    public void BindText<T>(IReactiveValue<T> source);

    public void SetPointerCapture(int pointerId);
    public void ReleasePointerCapture(int pointerId);
    public bool HasPointerCapture(int pointerId);

    // 事件：继承 EventTarget（AddEventListener / DispatchEvent）

    public virtual Element? HitTest(Point point);\n    public bool ClipsOverflow();
    public Rect GetOverflowClipRect();

    public T? Query<T>(string? className = null) where T : Element;
    public List<T> QueryAll<T>(string? className = null) where T : Element;

    public void InvalidateLayout();
    public void InvalidatePaint();
    public void ClearLayoutDirty();
    public void ClearPaintDirty();

    public virtual Size Measure(Size availableSize);
    public virtual void Arrange(Rect finalRect);
    public virtual void Paint(IRenderContext ctx);
    public virtual void BuildElementTree();

    protected virtual void OnPropertyChanged(string name);
    protected virtual void OnPropChanged(string name);
    protected virtual void OnAttachedCore();
    protected virtual void OnDetachedCore();
}
```

`BindProperty` 按名称写入属性袋，并触发 `OnPropertyChanged` / `OnPropChanged`。给 `[Prop]` 设置 `UseSetter = true` 后，静态名称的模板值绑定生成类型化 CLR setter 调用，在初始化和响应源变化时传值。setter 可调用 `SetProperty` 来发出属性变更通知。模板中的常量表达式（如 `:size="40"`）直接赋值 CLR 属性，并应用 C# 类型转换。普通 `ObservableCollection<T>` 绑定传入集合实例，集合内部变更不会再次赋值。单表达式插值（`{{ Fn(x) }}`、`{{ Count.Value }}`）通过 `BindText` 格式化，直接传入响应源时还会订阅更新。

### Document / UIDocument```csharp
namespace Square.UI;

public abstract class Document : EventTarget
{
    public Element DocumentElement { get; }   // 只读
    public string Title { get; set; }
    public Element? GetElementById(string id);
    public T? GetElementById<T>(string id) where T : Element;
    public List<T> GetElementsByTagName<T>(string tagName) where T : Element;
    public List<T> GetElementsByClassName<T>(string className) where T : Element;
    public T? Query<T>(string? className = null) where T : Element;
    public List<T> QueryAll<T>(string? className = null) where T : Element;
}

public sealed class UIDocument : Document
{
    public UIRootElement Ui { get; }     // documentElement，TagName "UI"
    public UIHeadElement Head { get; }   // 元数据；本阶段不参与布局
    public UIBodyElement Body { get; }   // 窗口客户区内容宿主
    public HtmlCustomElementRegistry CustomElements { get; }   // 自定义元素定义与诊断

    public UIDocument(string defaultElementNamespaceUri = "http://www.w3.org/1999/xhtml");
    public Element CreateElement(string localName, string? isName = null);
    public Element CreateElementNS(string namespaceUri, string localName, string? isName = null);
    public Element CreateComponentElement(string namespaceUri, string localName);
    public T CreateElement<T>() where T : Element, new();
    public void Build();                 // 对 Body 子树 BuildElementTree
}
```

构造时保存不可变的文档默认 URI 并确保 `ControlRegistration.RegisterDefaults()` 执行一次；运行时工厂经 `ElementRegistry.Register(namespaceUri, localName, factory)` 显式注册（AOT 显式表，无反射扫描；同 URI+local 冲突拒绝，同一工厂重注册幂等）。`CreateElement` 按模板相同的默认优先/唯一候选规则解析，未知或歧义名称抛含候选 URI 的异常，拒绝 `prefix:local` 形式；`CreateElementNS` 只处理 XHTML/SVG 真 DOM 命名空间；`CreateComponentElement` 处理 UI/包解析 URI。`CustomElements.DefineAutonomous<T>` / `DefineCustomizedBuiltIn<T>` 程序化登记自定义元素定义。

壳结构：`DocumentElement = UI`（只读）→ 子节点 `Head` + `Body`。应用内容挂在 `Body` 下，**不是** documentElement。

### Range

```csharp
namespace Square.UI;

public sealed class Range
{
    public Range(Document ownerDocument);

    public Document OwnerDocument { get; }
    public Node StartContainer { get; }
    public int StartOffset { get; }
    public Node EndContainer { get; }
    public int EndOffset { get; }
    public bool Collapsed { get; }

    public void SetStart(Node node, int offset);
    public void SetEnd(Node node, int offset);
    public void SelectNodeContents(Node node);
    public void Collapse(bool toStart);
}
```

| 成员 | 说明 |
|---|---|
| `StartContainer` / `StartOffset` | 起始边界点（节点 + 偏移） |
| `EndContainer` / `EndOffset` | 结束边界点 |
| `Collapsed` | 起始与结束边界点重合 |
| `SetStart` / `SetEnd` | 设置边界点；越界或跨文档抛异常，起>终时自动折叠 |
| `SelectNodeContents` | 选中某节点的全部内容 |
| `Collapse(toStart)` | 折叠到起始或结束边界点 |
| `ToString()` | 提取范围内文本（遍历公共根下的文本节点） |

最小 DOM Range 模型，用于文本选择。边界点按文档顺序比较，支持祖先/兄弟关系判定。

### HTMLElement / XMLDocument / SVGElement

```csharp
namespace Square.Html;

public abstract class HTMLElement : Square.UI.Element
{
    protected HTMLElement(string localName);   // TagName/LocalName 固定为小写

    public override string? NamespaceURI => "http://www.w3.org/1999/xhtml";

    public bool HasAttribute(string name);
    public string? GetAttribute(string name);
    public void SetAttribute(string name, string value);
    public void RemoveAttribute(string name);

    protected virtual void ConnectedCallback();
    protected virtual void DisconnectedCallback();
    protected virtual void AttributeChangedCallback(string name, string? oldValue, string? newValue);
}
```

`Square.Html` 含 113 个具体元素类（每个 WHATWG 标签一个，如 `HTMLButtonElement`、`HTMLInputElement`）和共享抽象基类 `HTMLHeadingElement`、`HTMLQuoteElement`、`HTMLTableColElement`、`HTMLModElement`、`HTMLTableSectionElement`、`HTMLTableCellElement`；全部继承 `HTMLElement` 而非 `UIElement`，完整映射见 [HTML-Element-Types-and-Namespaces.md](HTML-Element-Types-and-Namespaces.md)。HTML 混合文本是 `Square.UI.Text` DOM 子节点；响应式文本经 `HtmlTextBinding.Bind`。包导出与已定义自定义元素实现 `IHtmlStaticRepresentation` 提供安全静态 Web 表示。旧的 `Square.UI.HTMLElement` 扩展点已删除。

```csharp
namespace Square.UI;

public abstract class XMLDocument : Document
{
    public string ContentType { get; }
    public string XmlVersion { get; set; }
    public string XmlEncoding { get; set; }
    public bool XmlStandalone { get; set; }
}

namespace Square.UI.Svg;

public abstract class SVGElement : Element
{
    public override string? NamespaceURI => "http://www.w3.org/2000/svg";
}
```

`SVGElement` 已用于真实 SVG DOM；具体元素及 `SVGDocument` 见“SVGDocument 与模板 SVG”。

### UIElement

```csharp
namespace Square.UI;

public abstract class UIElement : Element
{
    public SlotCollection Slots { get; }
    public HorizontalAlignment HorizontalAlign { get; set; }
    public VerticalAlignment VerticalAlign { get; set; }

    public float Width { get; set; }       // float.NaN = auto
    public float Height { get; set; }      // float.NaN = auto
    public float MinWidth { get; set; }
    public float MinHeight { get; set; }
    public float MaxWidth { get; set; }
    public float MaxHeight { get; set; }

    public float MarginLeft { get; set; }
    public float MarginTop { get; set; }
    public float MarginRight { get; set; }
    public float MarginBottom { get; set; }

    public float PaddingLeft { get; set; }
    public float PaddingTop { get; set; }
    public float PaddingRight { get; set; }
    public float PaddingBottom { get; set; }

    public bool IsDisabled { get; set; }
    public bool IsEnabled { get; set; }
    public bool IsFocused { get; }
    public string? Tooltip { get; set; }

    public void Focus();
    public void Unfocus();
}
```

### ElementState

```csharp
namespace Square.UI;

[Flags]
public enum ElementState : ushort
{
    None = 0, Hover = 1, Focus = 2, Active = 4, Disabled = 8, Checked = 16, Empty = 32,
    Open = 64, FocusVisible = 128, Indeterminate = 256
}
```

为容纳 `Indeterminate`，底层类型由 byte 扩为 ushort；原有标志值保持不变。持久化或传输状态时应保留完整的 ushort 位宽。

### StyleAccessor

```csharp
namespace Square.UI.ElementApi;

public sealed class StyleAccessor
{
    public void Set(string property, string value);
    public bool SetCascaded(string property, string value, int specificity);
    public string? Get(string property);
    public void Remove(string property);
    public void Clear();
    public void ClearCascaded();
    public IReadOnlyDictionary<string, string> GetAll();
}
```

### ClassListAccessor

```csharp
namespace Square.UI.ElementApi;

public sealed class ClassListAccessor
{
    public void Add(string className);
    public void Remove(string className);
    public void Toggle(string className);
    public void Toggle(string className, bool force);
    public bool Contains(string className);
    public string ToClassString();
    public void Clear();
    public IReadOnlyCollection<string> GetAll();
}
```

### ChildrenCollection

```csharp
namespace Square.UI.ElementApi;

public sealed class ChildrenCollection : IList<Element>
{
    public Element this[int index] { get; }
    public int Count { get; }

    public void Add(Element item);
    public void AddRange(IEnumerable<Element> items);
    public void Insert(int index, Element item);
    public void InsertBefore(Element newChild, Element refChild);
    public bool Remove(Element item);
    public void RemoveAt(int index);
    public void Clear();
    public int IndexOf(Element item);
    public bool Contains(Element item);
    public Enumerator GetEnumerator();

    public struct Enumerator : IEnumerator<Element>
    {
        public Element Current { get; }
        public bool MoveNext();
        public void Dispose();
    }
}
```

> 添加子节点时自动触发 `OnAttached`/`OnLoaded`；移除时触发 `OnUnloaded`/`OnDetached`。

`Children` 只枚举元素，`ChildNodes` 还包含文本等节点。直接 `foreach` 使用结构体枚举器；转为 `IEnumerable<Element>` / `IEnumerable<Node>` 后仍支持接口枚举。`Children` 在首次 `MoveNext()` 时捕获底层列表版本，遍历开始后的结构修改会使枚举失败；`ChildNodes` 在获取枚举器时捕获版本。`Children.Count` 与索引器不分配临时迭代器，但仍按元素过滤进行线性扫描。`Children.Clear()` 按原有元素顺序卸载快照中的节点，保留文本和卸载回调中新添加的节点。

`ChildrenCollection.GetEnumerator()` 返回 `ChildrenCollection.Enumerator`，`ChildNodeCollection.GetEnumerator()` 返回 `List<Node>.Enumerator`；这是返回类型的二进制契约变更，使用旧程序集编译的消费者需要重新编译。

### SlotCollection

```csharp
namespace Square.UI;

public delegate void RenderFragment(Element parent);

public sealed class SlotCollection
{
    public void Set(string? name, RenderFragment fragment);
    public bool Contains(string? name);
    public bool Render(string? name, Element parent);
}
```

### PropertyStore

```csharp
namespace Square.UI.Properties;

public sealed class PropertyStore
{
    public bool TryGetValue<T>(string name, out T value);
    public void SetValue<T>(string name, T value);
    public bool HasValue(string name);
    public void MarkBound(string name);
}
```

---

## 4.1. Square.Native.Html — 语义 HTML 与共享页面会话

### HtmlLoader — 桌面本地 HTML 加载

```csharp
namespace Square.Native.Html;

public static class HtmlLoader
{
    public static Square.Html.HTMLElement LoadFile(string path);
}
```

可选包中的同步文件入口；相对路径基于 `AppContext.BaseDirectory`。返回标准 HTML parser 纠正后的真实 html/head/body 原生树，保留有序 `Square.UI.Text` 与已有 SVG 类型。CSS link 与内联 style 的相对 `@import` 基于 HTML 文件目录；作者样式由返回根的生成资源生命周期管理。无 script/on*、无运行时 SQX/SQV 编译；未知标签/namespace、远程 stylesheet URL 和条件 stylesheet media 明确失败。先 `window.Load(root)`，再按 `ComponentMount` API 挂载编译组件。详见 [本地静态 HTML 外壳](Web-Hosting.md#8-本地静态-html-外壳与编译组件挂载)。

### HtmlExporter / HtmlPageSession

```csharp
namespace Square.Native.Html;

public static class HtmlExporter
{
    public static HtmlExportResult Export(Square.UI.Element root, HtmlExportOptions? options = null);
    public static HtmlExportResult Export(Square.UI.Document document, HtmlExportOptions? options = null);
}

public sealed class HtmlPageSession : IDisposable
{
    public HtmlPageSession(Square.UI.Element page);
    public Square.UI.Element Page { get; }
    public long Revision { get; }
    public HtmlExportResult Render(HtmlExportOptions? options = null);
    public HtmlPageUpdate? Dispatch(HtmlPageEvent request, HtmlExportOptions? options = null);
    public void Dispose();
}

public sealed record HtmlPageEvent(
    long Revision, int ElementId, string Type, string? Value = null, bool? Checked = null);
public sealed record HtmlPageUpdate(HtmlExportResult Export, long Revision, bool DefaultPrevented);
```

`HtmlExporter` 生成 `Html`、`BodyHtml`、`Css` 与 `Diagnostics`，调用方管理树的生命周期。`HtmlExportOptions` 控制标题、语言、完整文档、基线 CSS、inline style、外部 stylesheet、附加 CSS 与交互元数据；默认导出完整静态文档。

`HtmlPageSession` 独占新的页面实例，构建并触发 Attached/Loaded。`Render` 排空文档 Dispatcher、Reconciler 与 CSS 待处理工作；`Dispatch` 依据 `data-square-id` 同步表单值、派发 `click`/`input`/`change` 并返回更新。过期修订号、禁用节点、未知目标或无监听的事件返回 null，不消耗修订号；成功交互递增 `Revision`，`DefaultPrevented` 表示 handler 是否阻止默认动作。两者都复制传入的 options，固定输出交互片段（`EnableInteractions=true`、`IncludeDocument=false`、`StylesheetHref=null`）。

所有会话操作由宿主串行执行；会话不创建专用线程或事件循环。`Dispose` 卸载页面并永久释放绑定、生成资源、CSS scope 与文档 Store，重复调用无效果；释放后 `Render` 抛 `ObjectDisposedException`，`Dispatch` 返回 null。浏览器和服务器宿主复用此类，文件加载入口仍按桌面文件系统语义工作。

## 4.2. Square.Hosting.WebAssembly — 浏览器 DOM 宿主

```csharp
namespace Square.Hosting.WebAssembly;

[System.Runtime.Versioning.SupportedOSPlatform("browser")]
public static partial class SquareWebAssemblyHost
{
    public static void Mount(Square.UI.Element page, Square.Native.Html.HtmlExportOptions? options = null);
    public static void Refresh();
    public static void Unmount();
    public static bool Dispatch(int elementId, string type, string? value, string? checkedValue);
}
```

API 在浏览器主线程调用；一个 .NET runtime 同时持有一个页面会话。`Mount` 先卸载旧会话再挂载新页面，`Refresh` 显式刷新异步任务或外部状态变更，`Unmount` 释放会话并清空 DOM 容器。`Dispatch` 供桥接脚本同步调用，`checkedValue` 为 `"true"`/`"false"` 或 null，返回是否阻止浏览器默认动作。

宿主启动由 `square.js` 的 `await runSquare(dotnet, root = document.getElementById("app"))` 完成；它注册 `square-dom` JS 模块、运行 C# 入口并返回 `{ refresh, dispose }`。事件直接进入浏览器内的 C#，不经过 HTTP POST 或服务器 token；DOM/CSS 更新在当前事件及浏览器原生激活完成后批量提交，恢复可匹配节点的焦点、selection 与滚动。`dispose()` 同时释放会话、移除委托监听器与样式。当前使用语义 HTML/SVG 和浏览器布局，不等价于桌面 Canvas 或完整 WASM AOT。

`Square.Hosting.Web` 的 `MapSquarePage`、`MapSquareStylesheet` 与 `MapSquareInteractivePage` 仍保留，分别提供服务器静态 HTML、CSS 和基于 POST/token 的服务端会话。构建、部署、浏览器验证与兼容路径见 [Web Hosting](Web-Hosting.md)。

## 5. Square.Controls — 控件

### 内置控件一览

| 控件 | 基类 | 关键属性 |
|---|---|---|
| `View` | `UIElement` | — |
| `ScrollViewer` | `View` | `HorizontalOffset`, `VerticalOffset`, `ExtentWidth/Height`, `ViewportWidth/Height`, `ScrollableWidth/Height`, `ScrollTo()` |
| `Popup` | `View` | `Anchor`, `Placement`, `Alignment`, `IsOpen`, `DismissOnPointerDownOutside`, `Open()`, `Close()` |
| `Dialog` | `Popup` | `IsModal`, `CloseOnBackdropClick`, `CloseOnEscape`, `BackdropColor` |
| `MenuBar` | `View` | `ActiveIndex`, `IsMenuModeActive`, `CloseMenus()` |
| `Menu` | `Popup` | `OwnerItem`, `ActiveItem`, `Items`, `OpenFor()`, `OpenAt()`, `CloseMenuTree()` |
| `ContextMenu` | `Menu` | `OpenAt(Point)` |
| `MenuItem` | `UIElement` | `TextContent`, `ShortcutText`, `Icon`, `IsCheckable`, `IsChecked`, `GroupName`, `StaysOpenOnClick`, `Command`, `Submenu` |
| `MenuSeparator` | `UIElement` | — |
| `Text` | `UIElement` | `TextContent`, `Color`, `FontSize` |
| `FontIcon` | `Text` | `Glyph`, `FontFamily` |
| `Splitter` | `UIElement` | `Value`, `Minimum`, `Maximum`, `IsVertical`, `IsReversed` |
| `SplitContainer` | `View` | `First`, `Second`, `Splitter`, `Value`, `Minimum`, `Maximum`, `SplitterThickness`, `IsVertical`, `IsSeamless` |
| `ListItem` | `UIElement` | `TextContent`, `Marker`, `Color`, `FontSize`（类似 HTML `li`） |
| `Link` | `UIElement` | `TextContent`, `Href`, `Color`, `FontSize`, `Underline`（类似 HTML `a`；应用内路由导航见 `Square.Extensions.Routing.RouterLink`） |
| `Button` | `UIElement` | `TextContent`, `Background`, `Foreground` |
| `CheckBox` | `UIElement` | `IsChecked`, `TextContent` |
| `TriStateCheckBox` | `UIElement` | `IsChecked`（`bool?`）、`TextContent` |
| `Radio` | `UIElement` | `IsChecked`, `TextContent`, `GroupName` |
| `Select` | `UIElement` | `Value`, `Options`, `Placeholder` |
| `Image` | `UIElement` | `Source`, `ImageContent` |
| `Canvas` | `UIElement` | `DrawContent` |
| `Input` | `TextEditorBase` | `Value`, `Placeholder` |
| `TextArea` | `TextEditorBase` | `Value`, `Placeholder` |

### ScrollViewer

`ScrollViewer` 复用通用 CSS overflow 管线，默认 `overflow-x: hidden`、`overflow-y: auto`。滚轮默认动作会滚动最近仍可继续滚动的祖先容器；偏移变化派发不冒泡的 `scroll` 事件。普通 `ScrollViewer` 可获得焦点，支持方向键、PageUp/PageDown、Home/End。

滚动条作为 UA chrome 绘制，不会出现在 `Children` 中。桌面 profile 默认预留 15 DIP gutter，支持 thumb 拖拽、track 分页、按钮和按住重复；移动 profile 使用 4 DIP overlay thumb，不占用 viewport，并在滚动停止后淡出。`scrollbar-width`、`scrollbar-color` 和 `scrollbar-gutter: stable | stable both-edges` 可分别控制宽度、颜色和稳定预留空间；`stable` 在无溢出时只保留空 gutter，不绘制或命中 scrollbar chrome。

`ScrollbarVisibility` 提供 `Auto`、`Always`、`Hover`、`Scroll` 和 `Hidden`。`Hidden` 只隐藏 chrome，不关闭滚动能力；`ScrollTo(Element)` / `ScrollIntoView(Element)` 会在当前容器内把后代元素滚动到可视区域。

```csharp
public class ScrollViewer : View
{
    public ScrollbarVisibilityMode ScrollbarVisibility { get; set; }
    public float HorizontalOffset { get; }
    public float VerticalOffset { get; }
    public float ExtentWidth { get; }
    public float ExtentHeight { get; }
    public float ViewportWidth { get; }
    public float ViewportHeight { get; }
    public float ScrollableWidth { get; }
    public float ScrollableHeight { get; }

    public void ScrollTo(float horizontalOffset, float verticalOffset);
    public void ScrollTo(Element element);
    public void ScrollIntoView(Element element);
    public void ScrollToTop();
    public void ScrollToBottom();
}
```

```csharp
public enum ScrollbarVisibilityMode { Auto, Always, Hover, Scroll, Hidden }
public enum ScrollbarDeviceProfile { Auto, Desktop, Mobile }

window.ScrollbarProfile = ScrollbarDeviceProfile.Mobile;
```

### Popup

`Popup` 的内容保留在 Element Tree 中参与样式和布局，但由 DisplayTree 在顶层 popup layer 重放，不占用其锚点附近的普通布局空间。当前支持相对锚点的上、下、左、右定位，起始、居中、结束对齐，命令式打开关闭和可配置的点击外部关闭。

```csharp
public enum PopupPlacement { Bottom, Top, Left, Right }
public enum PopupAlignment { Start, Center, End }

public class Popup : View
{
    public Element? Anchor { get; set; }
    public PopupPlacement Placement { get; set; }
    public PopupAlignment Alignment { get; set; }
    public float HorizontalOffset { get; set; }
    public float VerticalOffset { get; set; }
    public bool DismissOnPointerDownOutside { get; set; }
    public bool IsOpen { get; set; }

    public Rect PopupBounds { get; }
    public void Open();
    public void Close();
}
```

状态变化分别派发不冒泡的 `open` / `close` 事件。当前阶段不包含视口边缘自动翻转、悬停触发和弹出动画。

Popup 后代的 `Geometry`、文本选择和光标矩形均使用内容局部坐标。`DisplayTree` 负责顶层绘制和命中，桌面宿主负责指针与 IME 矩形的窗口坐标转换；应用代码不应手动叠加 `PopupBounds`。

### Dialog

`Dialog` 基于 `Popup` 顶层渲染。默认以 `UIDocument.Body` 为视口居中，绘制 modal backdrop 并阻断下层命中。打开时保存当前焦点并聚焦对话框内第一个可交互控件；关闭时恢复原焦点。

```csharp
public class Dialog : Popup
{
    public bool IsModal { get; set; }                 // 默认 true
    public bool CloseOnBackdropClick { get; set; }    // 默认 false
    public bool CloseOnEscape { get; set; }           // 默认 true
    public Color BackdropColor { get; set; }
}
```

Escape 关闭由宿主选择最上层允许关闭的 popup；关闭遮罩的 pointerdown 使用关闭前的 popup 命中结果，因此不会点击穿透到背景控件。当前阶段不包含 Tab 焦点陷阱、拖拽和打开/关闭动画。

### Splitter

`Splitter` 是可拖动调整数值的布局分隔条：按住拖动时更新 `Value` 并派发 `input`（拖动中）与 `change`（松开）事件，值被 `Minimum`/`Maximum` 钳制。自身只负责拖动与数值，不调整任何布局——相邻面板的尺寸联动由 `SplitContainer` 或调用方监听事件完成。

```csharp
public class Splitter : UIElement
{
    public float Value { get; set; }        // 当前分隔值，通常表示相邻面板尺寸
    public float Minimum { get; set; }      // 默认 160
    public float Maximum { get; set; }      // 默认 640
    public bool IsVertical { get; set; }    // 默认 true（垂直条调宽度）
    public bool IsReversed { get; set; }    // 反转拖动方向
}
```

样式：`Splitter` 自身不绘制内容，仅通过 CSS `background`（含 `rgba` 半透明与 `:hover`/`:active` 伪类）和 `::before`/`::after` 伪元素（支持 `content: ""` 装饰盒子）定制外观；光标随 `IsVertical` 自动切换 `col-resize` / `row-resize`。

### SplitContainer

`SplitContainer` 是带内置分隔条的两栏容器：拖动分隔条自动调整两侧面板尺寸，无需手动同步布局。

```xml
<SplitContainer value="340" minimum="200" maximum="470" splitter-thickness="8">
  <View slot="first" ...>…</View>
  <View slot="second" ...>…</View>
</SplitContainer>
```

```csharp
public class SplitContainer : View
{
    public View First { get; }              // 左/上面板（slot="first"）
    public View Second { get; }             // 右/下面板（slot="second"）
    public Splitter Splitter { get; }       // 中间分隔条
    public bool IsVertical { get; set; }    // 默认 true（左右分栏）
    public float Value { get; set; }        // 第一面板尺寸
    public float Minimum { get; set; }
    public float Maximum { get; set; }
    public float SplitterThickness { get; set; }  // 分隔条厚度，默认 8px
    public bool IsSeamless { get; set; }    // 默认 true
}
```

- **无缝模式（`IsSeamless="true"`，默认）**：两侧面板各向分隔条延伸一半厚度，覆盖接缝实现无缝相接；分隔条置顶（`z-index: 2`），透明时面板直接相连，`hover` 高亮等样式覆盖在接缝上。拖动时两面板同步伸缩并始终填满容器。
- **有缝模式（`IsSeamless="false"`）**：分隔条独立显示在面板之间，可见间隙等于 `SplitterThickness`，可直接用 `splitter-thickness` 控制缝隙大小。
- 水平分栏用 `vertical="false"`，面板高度由 `Value` 控制。
- 面板内容通过 sqx 插槽 `slot="first"` / `slot="second"` 注入；内部 `Splitter` 带有 `splitter` class，可用类型选择器 `Splitter`、伪类 `Splitter:hover` 与伪元素 `Splitter::after` 设置样式。

### MenuBar / Menu / ContextMenu

菜单使用显式嵌套结构。顶级 `MenuBar` 项的 `Menu` 向下展开，普通 `MenuItem` 的嵌套 `Menu` 向右展开；空间不足时自动翻转。

```xml
<MenuBar>
  <MenuItem text="File">
    <Menu>
      <MenuItem text="New" shortcut="Ctrl+N" onClick={CreateDocument} />
      <MenuSeparator />
      <MenuItem text="Export">
        <Menu>
          <MenuItem text="PNG" onClick={ExportPng} />
          <MenuItem text="SVG" onClick={ExportSvg} />
        </Menu>
      </MenuItem>
    </Menu>
  </MenuItem>
</MenuBar>
```

MenuItem 角色由属性推导：

| 属性 | 角色 |
|---|---|
| 无 `checkable` / `group` | 普通命令 |
| `checkable="true"` | 独立 Check，可与其他项同时选中 |
| `group="name"` | Radio，同一根菜单树内同 GroupName 互斥 |
| 内含 `<Menu>` | 子菜单入口 |

叶子项先派发可取消的 `click`；未取消时更新 Check/Radio 状态、派发 `change`、执行可选 `Command`，并默认关闭整条菜单链。`StaysOpenOnClick` 可保持菜单展开。`ShortcutText` 当前只负责显示，不注册全局快捷键。

键盘支持 Up/Down/Home/End、Left/Right、Enter/Space、Escape 和 Tab。`ContextMenu.OpenAt(point)` 已可命令式使用；自动右键触发将在平台输入增加鼠标按键字段后接入。

### Text

```csharp
namespace Square.Controls;

public class Text : UIElement
{
    public string TextContent { get; set; }
    public Color Color { get; set; }        // 默认 Black
    public float FontSize { get; set; }     // 默认 16f

    public Text() { }
    public Text(string text);

    public override Size Measure(Size availableSize);
    public override void Render(IRenderContext ctx);
}
```

### Button

```csharp
namespace Square.Controls;

public class Button : UIElement
{
    public string TextContent { get; set; }
    public Color Background { get; set; }   // 默认 #0078d4
    public Color Foreground { get; set; }   // 默认 White

    public Button() { }
    public Button(string text);

    public override Size Measure(Size availableSize);
    public override void Render(IRenderContext ctx);
}
```

默认 UA `appearance: auto`，对齐 Chrome `html.css` 浅色表单控件：`ButtonFace` 背景、`2px outset ButtonBorder`；`:active` 把边框改成 `inset`；`:disabled` 用半透明灰。Chrome UA 没有 `button:hover` 颜色规则。`appearance: none` 不自动清掉 UA 边框/背景。组件 CSS 仍可覆盖这些规则。

### CheckBox

```csharp
namespace Square.Controls;

public class CheckBox : UIElement
{
    public bool IsChecked { get; set; }
    public string TextContent { get; set; }
}
```

点击时自动切换 `IsChecked` 并触发 `change` 事件。

### TriStateCheckBox

```csharp
namespace Square.Controls;

public class TriStateCheckBox : UIElement
{
    public bool? IsChecked { get; set; }  // false（默认）、true、null（半选）
    public string TextContent { get; set; }
}
```

`TriStateCheckBox` 是独立的三态组件，`CheckBox.IsChecked` 仍为 `bool`。点击或获得焦点后按 Space，按 `false → true → null → false` 循环，每次用户切换派发一次 `change`；程序赋值和绑定更新不派发 `change`。长按 Space 不会重复切换，禁用时不响应激活，`click` 的 `PreventDefault()` 可取消切换。

`true` 显示勾选，`null` 显示半选横线；`:checked` 仅匹配 `true`，`:indeterminate` 仅匹配 `null`。默认 UA `appearance: auto`，`appearance: none` 隐藏内置指示框。当前可通过鼠标或 `Focus()` 获取焦点，宿主尚未提供通用 Tab 焦点遍历。

SQV 可直接双向绑定可空布尔源，半选不会被转换为 false：

```vue
<template xmlns="urn:square:ui">
  <TriStateCheckBox text="选择全部" v-model="Selection" />
</template>
<script lang="csharp">
  public ObservableValue<bool?> Selection = new(null);
</script>
```

SQX 使用 `checked={Selection}` 并在 `onChange` 中将控件 `IsChecked` 写回源。状态与行头组合示例见 `samples/Square.Sample.Vue/Components/ControlsSamplesPage.sqv`。

### Radio

```csharp
namespace Square.Controls;

public class Radio : UIElement
{
    public bool IsChecked { get; set; }
    public string TextContent { get; set; }
    public string GroupName { get; set; }
}
```

同组 `GroupName` 内互斥选中。

### Select

```csharp
namespace Square.Controls;

public class Select : UIElement
{
    public string Value { get; set; }
    public string[] Options { get; set; }
    public string Placeholder { get; set; }  // 默认 "Select"
    public bool IsOpen { get; }

    public override int ZIndex { get; set; }  // 打开时自动提升到 1000

    public void HandlePointerDown(Point point);
    public bool HandlePointerMove(Point point);
    public void CloseDropDown();
}
```

### Image

```csharp
namespace Square.Controls;

public class Image : UIElement
{
    public string Source { get; set; }
    public Square.Graphics.Image? ImageContent { get; set; }
    public Exception? Error { get; }
    protected bool SourceLoadingEnabled { get; set; }
    protected virtual void InvalidateImageSize();
}
```

`Source` 通过 `ImageSourceLoaderRegistry` 异步解析。核心 `Square` 只定义 `IImageFrameSource`、`IImageSourceLoader` 和注册表；引用 `Square.Images` 后会注册本地文件加载器，原有相对路径解析行为保持不变。HTTP(S) 和嵌入资源加载器须显式注册：

```csharp
ImageSourceRegistration.RegisterHttp(httpClient, decoderOptions);
ImageSourceRegistration.RegisterEmbeddedResources(typeof(App).Assembly, decoderOptions);

image.Source = "https://example.com/image.png";
image.Source = "embedded://My.App/My.App.Assets.image.png";
```

HTTP 加载器使用但不释放调用方注入的 `HttpClient`。嵌入资源 URI 的主机名必须匹配显式注册程序集的简单名称，路径是完整 manifest resource name；实现不会按名称动态加载程序集，兼容 NativeAOT。两种加载器都会在读取时执行 `ImageDecoderOptions.MaxEncodedBytes` 限制并传播取消。`data:` URI 仍不支持。

通过 `Source` 加载的图片资源由控件拥有，改变 `Source` 或卸载控件会取消旧请求并释放旧文档。动画在控件挂载且可见时自动播放，隐藏时暂停并从剩余帧时长恢复。成功派发冒泡的 `load`，失败设置只读 `Error` 并派发冒泡的 `loaderror`；失败不会在 UI Dispatcher 上抛出。

`ImageContent` 仍可直接接收调用方管理的 `Bitmap` 或 `VectorImage`，不会转移所有权。手动内容优先显示并禁用 `Source` 自动加载，此时 `Source` 仅作为替代文本；清空 `ImageContent` 后会重新加载非空 `Source`。

派生控件可将 `SourceLoadingEnabled` 设为 `false`，取消当前源请求并释放已解码的帧。恢复为 `true` 会在控件挂载时加载当前 `Source`。源图像尺寸变化默认触发布局失效。由外框固定尺寸的缩略图可重写 `InvalidateImageSize()`，只调用 `InvalidatePaint()`。

`Image` 支持 CSS `object-fit: fill | contain | cover | none | scale-down`（默认 `fill`）。图片按控件内容盒绘制，扣除 CSS border 和 padding；`contain` 保持比例完整显示，`cover` 保持比例铺满并裁剪，`none` 使用固有尺寸，`scale-down` 仅等比缩小。位图、Source 动画帧与矢量图使用相同规则，固定居中（暂未支持 `object-position`）。该属性不继承，仅影响绘制，不改变控件测量或布局尺寸。

```xml
<Image source="Assets/photo.png" style="width: 160px; height: 100px; object-fit: cover;" />
```

### Canvas

```csharp
namespace Square.Controls;

public class Canvas : UIElement
{
    public Action<IRenderContext, Rect>? DrawContent { get; set; }

    public void RequestFrame(double fps = 30d);
    public void RequestAnimationFrame(Action<IRenderContext, Rect> callback);
    public void RequestAnimationFrame(Action<IRenderContext, Rect> callback, double fps);
}
```

`RequestFrame()` 通过 `StandardEvents.RequestFrame` 冒泡并合并，只登记后续帧，不立即标记绘制失效或请求渲染。`DesktopApplication` 在 Tick 中到期后才标记目标重绘，因此在绘制回调中继续请求帧不会绕过 FPS 上限。`RequestFrame()` 和无 FPS 参数的 `RequestAnimationFrame()` 均默认 30 FPS；实际频率受宿主 Tick 节奏与绘制耗时影响。需要立即刷新时使用 `InvalidatePaint()`。

`FrameRequestEvent` 同时支持 FPS 构造和精确 `TimeSpan` 延迟。图片动画使用精确延迟，以保留不规则或长帧时长。

### ITextEditor / TextEditorBase

```csharp
namespace Square.Controls;

public interface ITextEditor
{
    int CaretIndex { get; }
    int SelectionStart { get; }
    int SelectionLength { get; }
    string SelectedText { get; }
    Rect CaretRect { get; }

    void HandleTextInput(string text);
    void HandleKey(int keyCode, bool shift = false, bool control = false);
    void HandlePointerDown(Point point, bool extendSelection = false);
    void HandlePointerMove(Point point);
    void HandlePointerUp(Point point);
    void SelectAll();
    bool DeleteSelection();
    TimeSpan? CaretBlinkDelay => TimeSpan.Zero; // null 为无闪烁，内置编辑器返回实际截止延时
    bool ToggleCaretBlink();
    void ResetCaretBlink();
}

public abstract class TextEditorBase : UIElement, ITextEditor
{
    public string Value { get; set; }
    public string Placeholder { get; set; }
    public Color SelectionBackground { get; set; }
    public Color SelectionForeground { get; set; }
}

public class Input : TextEditorBase { protected override bool IsMultiline => false; }
public class TextArea : TextEditorBase { protected override bool IsMultiline => true; }
```

光标与选择高亮共享同一视觉行盒，其高度为 CSS `line-height` 与字体自然行高的较大值，因此单行和多行编辑器中的光标、高亮及 IME 定位保持一致。

`change` 事件的触发时机与 HTML 文本输入一致：只对用户编辑派发（程序赋值和绑定更新不派发），比较基准是获得焦点时或上一次提交时的 `Value`。单行 `Input` 在失焦或按 Enter 时提交；多行 `TextArea` 的 Enter 插入换行、只在失焦时提交；没有实际改动时不重复派发。`input` 事件仍然在每次用户输入时派发。

### 结构原语

```csharp
namespace Square.Controls.Primitives;

public sealed class ShowNode : IDisposable
{
    public ShowNode(ObservableValue<bool> source, Func<Element?> build);
    public ShowNode(Func<bool> condition, Func<Element?> build);
    public void AttachTo(Element parent);
    public void Update();
    public void Dispose();
}

public static class ForNode
{
    public static IForNode Create<T>(ObservableCollection<T> source, Func<T, Element?> build);
    public static IForNode Create<T>(IEnumerable<T> source, Func<T, Element?> build);
}

public sealed class SwitchNode : IDisposable
{
    public SwitchNode(Func<int> selector);
    public void AddBranch(Func<bool> condition, Func<Element?> build);
    public void AddDefault(Func<Element?> build);
    public void AttachTo(Element parent);
    public void Update();
    public void Dispose();
}
```

---

## 6. Square.Graphics — 绘图抽象

### IRenderContext

```csharp
namespace Square.Graphics;

public interface IRenderContext : IDisposable
{
    Size CanvasSize { get; }
    float DpiScale { get; }

    void PushTransform(Matrix3x2 matrix);
    void PopTransform();

    void PushClip(Rect rect);
    void PushClip(Geometry geometry);
    void PopClip();

    void FillRect(Rect rect, Brush brush);
    void DrawRect(Rect rect, Pen pen);
    void FillPath(PathGeometry path, Brush brush);
    void DrawPath(PathGeometry path, Pen pen);
    void FillGeometry(Geometry geometry, Brush brush);
    void DrawGeometry(Geometry geometry, Pen pen);
    void DrawText(TextLayout text, Point origin, Brush brush);
    void DrawImage(Image image, Rect dest, Rect? source = null);

    void PushLayer(Rect bounds, float opacity);
    void PopLayer();

    void Clear(Color color);
    void Flush();
    void Present();
}
```

### Color

```csharp
namespace Square.Graphics;

public readonly struct Color : IEquatable<Color>
{
    public readonly byte R, G, B, A;

    public Color(byte r, byte g, byte b, byte a = 255);

    public static Color FromRgb(byte r, byte g, byte b);
    public static Color FromRgba(byte r, byte g, byte b, byte a);
    public static Color Parse(string hex);

    public static readonly Color Transparent, Black, White, Red, Green, Blue;

    public uint ToPackedBgra();
}
```

`Parse` 支持 `#RGB`、`#RRGGBB`、`#AARRGGBB` 格式。

### Rect / Size / Point

```csharp
namespace Square.Graphics;

public readonly struct Rect : IEquatable<Rect>
{
    public readonly float X, Y, Width, Height;

    public Rect(float x, float y, float width, float height);
    public Rect(Point pos, Size size);

    public float Left { get; }
    public float Top { get; }
    public float Right { get; }
    public float Bottom { get; }
    public Point Position { get; }
    public Size Size { get; }
    public Point Center { get; }
    public bool IsEmpty { get; }

    public bool Contains(Point p);
    public bool Contains(float px, float py);
    public bool IntersectsWith(Rect other);

    public static Rect Union(Rect a, Rect b);
    public static Rect Intersect(Rect a, Rect b);

    public Rect Offset(float dx, float dy);
    public Rect Inflate(float dx, float dy);

    public static readonly Rect Empty;
}

public readonly struct Size
{
    public readonly float Width, Height;
    public Size(float width, float height);
    public static readonly Size Zero;
}

public readonly struct Point
{
    public readonly float X, Y;
    public Point(float x, float y);
}
```

### Brush

```csharp
namespace Square.Graphics;

public abstract class Brush
{
    public static SolidColorBrush FromColor(Color color);
}

public sealed class SolidColorBrush : Brush
{
    public Color Color { get; set; }
    public SolidColorBrush(Color color);
    public SolidColorBrush(byte r, byte g, byte b, byte a = 255);
}

public sealed class LinearGradientBrush : Brush
{
    public Point Start { get; set; }
    public Point End { get; set; }
    public GradientStop[] Stops { get; set; }
    public GradientSpreadMethod SpreadMethod { get; set; }
}

public sealed class RadialGradientBrush : Brush
{
    public Point Center { get; set; }
    public float Radius { get; set; }
    public GradientStop[] Stops { get; set; }
    public GradientSpreadMethod SpreadMethod { get; set; }
}

public sealed class GradientStop
{
    public float Offset { get; set; }
    public Color Color { get; set; }
}
```

### Pen

```csharp
namespace Square.Graphics;

public sealed class Pen
{
    public Brush Brush { get; set; }
    public float Width { get; set; }
    public StrokeStyle? StrokeStyle { get; set; }

    public Pen(Brush brush, float width = 1f, StrokeStyle? style = null);
    public static Pen FromColor(Color color, float width = 1f);
}
```

### Font

```csharp
namespace Square.Graphics;

public sealed class Font
{
    public string Family { get; set; }
    public float Size { get; set; }
    public FontWeight Weight { get; set; }
    public FontStyle Style { get; set; }
    public IReadOnlyList<string> FallbackFamilies { get; init; }

    public Font();
    public Font(string family, float size);
    public Font(string family, float size, FontWeight weight, FontStyle style = FontStyle.Normal);

    public Font WithSize(float size);
    public Font WithWeight(FontWeight weight);
    public Font WithStyle(FontStyle style);
}

public enum FontWeight : ushort { Thin=100, ExtraLight=200, Light=300, Normal=400, Medium=500, SemiBold=600, Bold=700, ExtraBold=800, Black=900 }
public enum FontStyle : byte { Normal, Italic, Oblique }
public enum TextAlignment : byte { Left, Center, Right, Justify }
```

Square 的字形栅格器先查找 `Font.Family`，缺字时依次查询 `Font.FallbackFamilies`、`Square.Text.FontManager.Instance.DefaultFallbackFamilies` 和系统候选字体。建议在创建窗口前设置应用级列表。CSS `font-family` 列表也可为局部文本指定候选族。原生文字后端使用各自的字体匹配规则，详见 [字体回退](Text.md#9-font-fallback)。

### Geometry / PathGeometry

```csharp
namespace Square.Graphics;

public abstract class Geometry { }

public sealed class RectGeometry : Geometry { public Rect Rect { get; set; } }
public sealed class RoundedRectGeometry : Geometry { public Rect Rect; public float RadiusX; public float RadiusY; }
public sealed class EllipseGeometry : Geometry { public Point Center; public float RadiusX; public float RadiusY; }

public sealed class PathGeometry : Geometry
{
    public IReadOnlyList<PathCommand> Commands { get; }

    public PathGeometry MoveTo(Point p);
    public PathGeometry LineTo(Point p);
    public PathGeometry ArcTo(Rect oval, float startAngle, float sweepAngle);
    public PathGeometry Close();

    public static PathGeometry Create();
}
```

### TextLayout

```csharp
namespace Square.Graphics;

public sealed class TextLayout
{
    public string Text { get; set; }
    public Font Font { get; set; }
    public Size MaxSize { get; set; }
    public TextAlignment Alignment { get; set; }
    public float LineHeight { get; set; }   // 倍数，默认 DefaultLineHeight

    public Size Measure();
    public float MeasureOffset(int utf16Offset);
    public int HitTestOffset(float x);
    public int HitTestPoint(Point point);
    public Point GetCaretPoint(int utf16Offset, bool trailing = false);
    public IReadOnlyList<Rect> GetSelectionRects(int start, int length);
    public bool TryGetAuthoritativeSnapshot(out ITextLayoutSnapshot snapshot);
    public static float DefaultLineHeight { get; }
    public static float MeasureRuneAdvance(Rune rune, float fontSize);
}
```

渲染后端可通过 `ITextLayoutProviderSource` 在应用运行 scope 中提供 `ITextLayoutProvider`。
同一 `ITextLayoutSnapshot` 同时承载测量、line/cluster、ink bounds、hit test、caret 和 selection rect，
避免布局与绘制分别使用不同字体度量。Direct2D 后端使用有界 DirectWrite snapshot cache；不支持的
布局选项返回 `false` 并整体回退 Square 默认实现。

桌面 `SkiaBackendFactory.TextLayoutProvider` 提供 HarfBuzz 整形布局。使用 `UseSkiaBackend()` 的桌面应用由宿主启用该提供器。直接创建离屏上下文时，用 `using var scope = TextLayoutProviderContext.Push(factory.TextLayoutProvider);` 包住测量、显示树构建和绘制，即可让三者共用字形位置。

### IRenderBackendFactory / RenderBackendRegistry

```csharp
namespace Square.Graphics;

public interface IRenderBackendFactory
{
    string Name { get; }
    IRenderContext CreateContext(RenderContextCreateInfo info);
}

public static class RenderBackendRegistry
{
    public static void Register(IRenderBackendFactory factory);
    public static IRenderBackendFactory Get(string name);
    public static IRenderBackendFactory Default { get; }
    public static bool TryGet(string name, out IRenderBackendFactory? factory);
    public static IReadOnlyCollection<string> AvailableNames { get; }
}
```

`Square.Backends.RenderBackendFactory` 的 `UseBlend2DText` 启用 Blend2D 排版与轮廓绘制。该模式下，`AliasedTextMaxDevicePixels` 指定关闭字形抗锯齿的最大设备字号，包含边界，默认值为 `0`。应用也可通过 `Square.Software.AliasedTextMaxDevicePixels` 运行时配置指定该值。

`RenderBackendFactory.SkiaTextMaxDevicePixels` 选择使用 C# 灰度掩码绘制的最大设备字号，包含边界，默认值为 `0`。对应的运行时配置为 `Square.Software.SkiaTextMaxDevicePixels`。该路径使用 Blend2D 的字形索引、位置和基线，以及移植自 Skia 的亚像素定位、字形伽马和 A8 像素合成。

### BitmapPngEncoder

```csharp
namespace Square.Graphics.Codecs;

public static class BitmapPngEncoder
{
    public static void Save(Bitmap bitmap, string path);
    public static void Save(Bitmap bitmap, Stream stream);
}
```

| 成员 | 说明 |
|---|---|
| `Save(bitmap, path)` | 将 `Bitmap` 编码为 PNG 写入文件 |
| `Save(bitmap, stream)` | 将 `Bitmap` 编码为 PNG 写入流 |

输出 8 位 RGBA PNG（IHDR + zlib 压缩 IDAT + IEND），纯 C# 实现，含 CRC32 校验。

### SvgImage

```csharp
namespace Square.Graphics.Svg;

public sealed class SvgImage : VectorImage
{
    public static SvgImage Load(string path);
    public static SvgImage Load(Stream stream);
    public static SvgImage Parse(string svg);
}
```

`SvgImage` 是核心 `Square.Graphics` 中的纯 C# 静态 SVG 实现，可直接赋给 `Square.Controls.Image.ImageContent`。当前支持 `svg`、`g`、`rect`、`circle`、`ellipse`、`line`、`polyline`、`polygon`、`path`，以及 `viewBox`、基础变换、填充、描边、透明度和内联 `style`。路径支持直线、三次贝塞尔和二次贝塞尔命令；脚本、外部资源、滤镜、文本、渐变和动画暂不支持。

```csharp
using var icon = SvgImage.Load("icon.svg");
image.ImageContent = icon;
```

SVG 通过现有矢量绘制命令渲染，不依赖反射、动态代码或原生库，支持 trimming 和 NativeAOT。PNG、JPEG、GIF、WebP 等其他图片格式归属独立的 `Square.Images` 模块。

### SVGDocument 与模板 SVG

```csharp
namespace Square.UI;

public abstract class XMLDocument : Document
{
    public string ContentType { get; }
    public string XmlVersion { get; set; }
    public string XmlEncoding { get; set; }
    public bool XmlStandalone { get; set; }
}

namespace Square.UI.Svg;

public sealed class SVGDocument : XMLDocument;
public abstract class SVGElement : Element;
public sealed class SVGSVGElement : SVGElement;
public sealed class SVGGElement : SVGElement;
public sealed class SVGPathElement : SVGElement;
public sealed class SVGRectElement : SVGElement;
public sealed class SVGCircleElement : SVGElement;
public sealed class SVGEllipseElement : SVGElement;
public sealed class SVGLineElement : SVGElement;
public sealed class SVGPolylineElement : SVGElement;
public sealed class SVGPolygonElement : SVGElement;
```

SQX 与 SQV 模板可以直接声明 SVG DOM：

```xml
<svg viewBox="0 0 100 100" width="100" height="100">
  <g transform="translate(10 10)" fill="#2b78ee">
    <rect x="0" y="0" width="80" height="80" rx="8" />
    <circle cx="40" cy="40" r="18" fill="#ffffff" />
    <path d="M 25 40 L 36 51 L 58 29" fill="none" stroke="#152241" stroke-width="5" />
  </g>
</svg>
```

模板编译器将标签直接生成为 `Square.UI.Svg` 下对应的浏览器式 SVG 元素类型。每个根 `SVGSVGElement` 持有独立的 `SvgDocument`，该文档继承 `XMLDocument`，`ContentType` 为 `image/svg+xml`，并管理 SVG 内部节点、查询、样式继承、变换、viewBox 与渲染。宿主 UI 文档仅负责根 `<svg>` 的盒布局。

### BmpPngConverter

```csharp
namespace Square.Graphics.Codecs;

public static class BmpPngConverter
{
    public static void Convert(string bmpPath, string pngPath);
    public static Bitmap LoadBmp(string path);
}
```

| 成员 | 说明 |
|---|---|
| `Convert(bmpPath, pngPath)` | 读取 BMP 并写出为 PNG |
| `LoadBmp(path)` | 加载非压缩 24/32 位 BMP 为 `Bitmap`（自上而下/自下而上均支持） |

### Square.Images.ImageDecoder

`Square.Images` 是独立可选包，不由核心 `Square` 反向依赖。包加载时会向核心 `ImageSourceLoaderRegistry` 注册本地文件加载器，使 `<Image source="...">` 能直接显示并播放支持的格式。

```csharp
namespace Square.Images;

public static class ImageDecoder
{
    public static ImageDocument Decode(string path, ImageDecoderOptions? options = null);
    public static ImageDocument Decode(Stream stream, ImageDecoderOptions? options = null);
    public static ImageDocument Decode(ReadOnlySpan<byte> data, ImageDecoderOptions? options = null);
    public static ImageDocument Decode(string path, ImageDecoderOptions? options, CancellationToken cancellationToken);
    public static ImageDocument Decode(Stream stream, ImageDecoderOptions? options, CancellationToken cancellationToken);
    public static ImageDocument Decode(ReadOnlySpan<byte> data, ImageDecoderOptions? options, CancellationToken cancellationToken);
}

public sealed class ImageDocument : IDisposable
{
    public ImageFormat Format { get; }
    public ImageDocumentKind Kind { get; }
    public IReadOnlyList<ImageItem> Items { get; }
    public int PrimaryIndex { get; }
    public ImageItem PrimaryItem { get; }
    public Bitmap PrimaryBitmap { get; }
    public ImageAnimationInfo? Animation { get; }
    public ImageMetadata Metadata { get; }
    public bool IsDisposed { get; }

    public Bitmap GetBitmap(int index);
}

public sealed class ImageItem
{
    public int Index { get; }
    public int Width { get; }
    public int Height { get; }
    public int BitDepth { get; }
    public int SourceBitDepth { get; }
    public TimeSpan Duration { get; }
    public Point? Hotspot { get; }
}

public sealed class ImageAnimationInfo
{
    public bool LoopsForever { get; }
    public int PlayCount { get; }
    public TimeSpan TotalDuration { get; }
}

public sealed class ImageMetadata
{
    public ImageOrientation OriginalOrientation { get; }
    public bool OrientationApplied { get; }
}

public sealed class ImageDecoderOptions
{
    public int MaxWidth { get; init; }
    public int MaxHeight { get; init; }
    public long MaxPixelCount { get; init; }
    public long MaxDecodedBytes { get; init; }
    public long MaxEncodedBytes { get; init; }
    public int MaxChunkBytes { get; init; }
    public int MaxItemCount { get; init; }
    public long MaxTotalDecodedBytes { get; init; }
    public long MaxMetadataBytes { get; init; }
    public int MaxExifTagCount { get; init; }
    public int MaxIfdDepth { get; init; }
    public PngCrcPolicy PngCrcPolicy { get; init; }
    public ExifOrientationPolicy ExifOrientationPolicy { get; init; }
}

public enum PngCrcPolicy
{
    AllChunks,
    CriticalChunksOnly,
    Ignore
}

public enum ExifOrientationPolicy
{
    Apply,
    Ignore
}

public enum ImageDocumentKind
{
    Still,
    Animation,
    Pages,
    Variants
}
```

解码器按文件签名自动识别格式，不依赖扩展名。`ImageDocument` 统一表示单张图片、动画、页面集合和尺寸变体；所有已解码像素均为 top-down、紧密排列、straight-alpha BGRA `Bitmap`。

`ImageDocument` 拥有其全部位图。调用方不应单独释放 `PrimaryBitmap` 或 `GetBitmap(index)` 的返回值；释放文档会统一释放所有项目位图。

自动控件加载：

```xml
<Image source="Assets/animation.webp" />
```

手动解码：

```csharp
using var document = ImageDecoder.Decode("photo.jpg");
image.ImageContent = document.PrimaryBitmap;
```

当前格式支持：

| 格式 | 文档类型 | 支持范围 |
|---|---|---|
| PNG/APNG | `Still` / `Animation` | PNG 灰度、RGB、indexed、Alpha、Adam7；APNG `acTL`/`fcTL`/`fdAT`、帧矩形、时长、循环、source/over blend 和 dispose none/background/previous |
| JPEG | `Still` | 8 位基线顺序与渐进式 JPEG，支持灰度、YCbCr 和 RGB，以及 Huffman 多扫描、重启标记和 Exif Orientation |
| BMP | `Still` | Windows BMP，未压缩 24 位 BGR 和 32 位 BGRA，top-down / bottom-up |
| GIF | `Still` / `Animation` | GIF87a/GIF89a 全部帧；完整逻辑画布合成、时长、循环、透明索引、全局/局部调色板、交错、12 位 LZW、disposal 0–3 |
| ICO | `Variants` | 全部目录变体；1/4/8/24/32 位 BMP 嵌入和 PNG 嵌入；主变体选择 |
| CUR | `Variants` | ICO 同类变体解码，并公开热点 |
| WebP | `Still` / `Animation` | simple/VP8X 静态 VP8L、VP8 lossy 关键帧、`ALPH+VP8`，以及 `ANIM`/`ANMF` 内嵌 VP8L、VP8 或 `ALPH+VP8` 动画；EXIF Orientation、ICCP/XMP、帧矩形、时长、循环、blend 和 dispose-to-background |
| TIFF | `Pages` | Classic TIFF 42，大小端，多 IFD 页面，未压缩/LZW/Deflate/Adobe Deflate/PackBits Strip，8 位 Predictor 2，1/8 位灰度、Palette、8 位 RGB/RGBA、ExtraSamples Alpha 与页面 Orientation |

JPEG 在分配分量缓冲前，用 `MaxDecodedBytes` 检查所有补齐到块边界的系数与输出 BGRA 位图的合计字节数。应用 Exif 方向时也会检查源和目标位图的合计大小。图片加载器会将取消请求传入 JPEG 解码，在扫描、逆变换与写出像素时按行检查。

NativeAOT 应用可以在构建时移除不需要的解码器。所有开关默认继承 `SquareImagesEnableAllFormats=true`，因此现有项目行为不变：

| MSBuild 属性 | 控制格式 |
|---|---|
| `SquareImagesEnableAllFormats` | 所有格式的默认值 |
| `SquareImagesEnablePng` | PNG 与 APNG |
| `SquareImagesEnableJpeg` | JPEG |
| `SquareImagesEnableBmp` | BMP |
| `SquareImagesEnableGif` | GIF |
| `SquareImagesEnableIcon` | ICO 与 CUR |
| `SquareImagesEnableTiff` | TIFF |
| `SquareImagesEnableWebp` | WebP |

例如，只保留 PNG/APNG：

```bash
dotnet publish -c Release -r win-x64 \
  -p:PublishAot=true \
  -p:SquareImagesEnableAllFormats=false \
  -p:SquareImagesEnablePng=true
```

格式开关在编译 `Square.Images` 时生效。关闭的格式由 `ImageDecoder` 报告为不支持；关闭 PNG 时，ICO/CUR 仍可解码内嵌 BMP 的变体，但不能解码内嵌 PNG 的变体。

GIF、APNG 和动画 WebP 的每个 `ImageItem` 都是完整画布的合成快照。`Duration` 是该帧原始时长；`ImageAnimationInfo.PlayCount` 表示总播放次数，`LoopsForever` 表示无限循环。

```csharp
using var animation = ImageDecoder.Decode("animation.gif");

foreach (var frame in animation.Items)
{
    Bitmap bitmap = animation.GetBitmap(frame.Index);
    TimeSpan duration = frame.Duration;
}
```

ICO/CUR 中的项目是尺寸/位深变体，不是动画帧。`PrimaryIndex` 按像素面积优先、源位深次优选择；CUR 的 `Hotspot` 非空。

```csharp
using var icon = ImageDecoder.Decode("app.ico");
Bitmap preferred = icon.PrimaryBitmap;

foreach (var variant in icon.Items)
    Console.WriteLine($"{variant.Width}x{variant.Height}, {variant.SourceBitDepth} bit");
```

JPEG、TIFF 页面与 WebP EXIF Orientation 默认应用到像素。`Metadata.OriginalOrientation` 保留文件原始值，`Metadata.OrientationApplied` 表示是否发生方向变换。设置 `ExifOrientationPolicy.Ignore` 可保留原始像素方向。

TIFF 每个 IFD 页面对应一个 `ImageItem`，页面可具有不同尺寸、源位深和 Orientation。页面元数据位于 `ImageItem.Metadata`，文档级 `Metadata` 对应主页面。当前 TIFF 支持 Chunky 的未压缩、LZW、Deflate、Adobe Deflate 与 PackBits Strip；8 位样本支持水平差分 `Predictor=2`。Tile、Planar Separate、CMYK、YCbCr、Lab 和 BigTIFF 尚未支持。

---

## 7. Square.Platform — 平台宿主

### IPlatformHost

```csharp
namespace Square.Platform;

public readonly struct WheelInput
{
    public Point Position { get; }
    public float DeltaX { get; }
    public float DeltaY { get; }
    public bool IsPrecise { get; }
    public bool IsInertial { get; }
}

public interface IPlatformHost
{
    Size ClientSize { get; }
    float DpiScale { get; }
    bool IsRunning { get; }
    CursorKind Cursor { get; set; }
    KeyModifiers Modifiers { get; }

    event Action<Size>? SizeChanged;
    event Action<Point, MouseAction, MouseButton>? MouseEvent;
    event Action<WheelInput>? WheelEvent;
    event Action<int, KeyAction>? KeyEvent;
    event Action<string>? TextInput;
    event Action? Tick;
    event Action? RenderRequested;

    void Show();
    void Close();
    IRenderContext CreateRenderContext();
    Func<TimeSpan?>? FrameDelayQuery { get; set; } // 宿主 UI 线程读取，默认接口实现不存储
    void Wake(); // 线程安全，请求一次 Tick；默认接口实现为空
    void PumpEvents();
    void SetTextInputRect(Rect rect);
    string GetClipboardText();
    void SetClipboardText(string text);
}
```

| 成员 | 说明 |
|---|---|
| `ClientSize` | 窗口客户区逻辑像素尺寸 |
| `DpiScale` | 当前 DPI 缩放 |
| `Modifiers` | 当前键盘修饰键状态 |
| `MouseEvent` | `(point, action, button)` 鼠标事件 |
| `WheelEvent` | `WheelInput`；浮点 DeltaX/DeltaY 使用内容方向，附带精确滚动和惯性阶段标记 |
| `KeyEvent` | `(keyCode, action)` 键盘事件 |
| `TextInput` | `(text)` 文本输入（IME） |
| `Tick` | 到期帧或显式唤醒时的 UI 工作回调；启用节能后空闲不持续触发 |
| `FrameDelayQuery` | 委托返回 `null` 时等待原生事件；零为下个正常帧节拍；正值等待最早截止时间；未设置委托时内置桌面宿主保留旧连续节拍 |
| `Wake()` | 从任意线程唤醒原生等待并请求一次 Tick；不等于重绘，也不得递归触发 `RenderRequested` |
| `RenderRequested` | 平台曝光或原生后端 target 重建后请求应用重新提交完整画面 |
| `PumpEvents()` | 阻塞消息循环，直到窗口关闭 |
| `SetTextInputRect` | 设置 IME 候选框位置 |

### PlatformHostCreateInfo

```csharp
namespace Square.Platform;

public sealed class PlatformHostCreateInfo
{
    public required string Title { get; set; }
    public int Width { get; set; } = 800;
    public int Height { get; set; } = 600;
}
```

### 枚举

```csharp
public enum MouseAction { Down, Up, Move, Wheel }
public enum KeyAction { Down, Up }
public enum CursorKind { Arrow, Text }

[Flags]
public enum KeyModifiers { None = 0, Shift = 1, Control = 2, Alt = 4 }
```

### IPlatformFactory / PlatformRegistry

```csharp
namespace Square.Platform;

public interface IPlatformFactory
{
    string Name { get; }
    IPlatformHost CreateHost(PlatformHostCreateInfo info);
}

public static class PlatformRegistry
{
    public static void Register(IPlatformFactory factory);
    public static bool TryGet(out IPlatformFactory? factory);
    public static IPlatformFactory Get();
}
```

### 平台实现注册

```csharp
using Square.Platform;
using Square.Platform.Win32;

PlatformRegistry.Register(new Win32PlatformFactory());
```

桌面平台包通过模块初始化器注册默认工厂。Linux Wayland 使用 `Wuldas.Square.Platform.Wayland`，也可在 `Run()` 前显式调用 `PlatformRegistry.Register(new WaylandPlatformFactory())`。Software 和 Skia 通过 SDL2 窗口表面呈现。Vulkan 从 `WaylandVulkanRenderTarget(DisplayHandle, WindowHandle)` 获取由宿主持有的 `wl_display` 和 `wl_surface`，使用 `VK_KHR_wayland_surface` 呈现。

Wayland 宿主目前支持单个顶层窗口，应用内容截图可使用 `AppWindow.CaptureRendererBitmapAsync()`。`Open`、`OpenDialog` 和按进程 ID 截取窗口在此宿主上暂不支持。

### PlatformScreenshot

```csharp
namespace Square.Platform;

public static class PlatformScreenshot
{
    public static Bitmap CaptureByProcessId(int processId);
    public static bool TryCaptureByProcessId(int processId, out Bitmap? bitmap);
}
```

| 成员 | 说明 |
|---|---|
| `CaptureByProcessId(pid)` | 按进程 ID 捕获其顶层窗口位图；找不到可捕获窗口时抛 `InvalidOperationException` |
| `TryCaptureByProcessId(pid, out bitmap)` | 尝试捕获，返回是否成功 |

截图由当前注册的平台工厂提供。配合 `BitmapPngEncoder` 可将截图保存为 PNG。

`PlatformScreenshot` 用于捕获真实平台窗口，与 `DesktopApplication.CaptureRendererBitmapAsync()` 的进程内 renderer 截图区分。自动化和 DevTools 默认使用后者，以避免 PID 查找、遮挡、窗口边框和桌面合成器差异。

---

## 8. Square.Rendering — 布局引擎

### LayoutEngine

```csharp
namespace Square.Rendering;

public sealed class LayoutEngine
{
    public void Measure(Element element, Size availableSize);
    public void Arrange(Element element, Rect finalRect);
}
```

布局流程：`Measure`（计算期望尺寸） → `Arrange`（确定最终位置与尺寸） → 写入 `Element.Geometry`。

### ComputedStyle

```csharp
namespace Square.Rendering;

public sealed class ComputedStyle
{
    public DisplayMode Display { get; set; }
    public FlexDirection FlexDirection { get; set; }
    public JustifyContent JustifyContent { get; set; }
    public AlignItems AlignItems { get; set; }
    public float FlexGrow { get; set; }
    public float FlexShrink { get; set; }
    public float FlexBasis { get; set; }
    public float Gap { get; set; }
    public float Width { get; set; }
    public float Height { get; set; }
    public float Padding { get; set; }
    public float Margin { get; set; }
    public string GridTemplateColumns { get; set; }
    public string GridTemplateRows { get; set; }
    public int GridColumn { get; set; }
    public int GridRow { get; set; }
    public int GridColumnSpan { get; set; }
    public int GridRowSpan { get; set; }
    public string GridArea { get; set; }
}

public enum DisplayMode { Block, Flex, Grid, None }
public enum FlexDirection { Row, Column, RowReverse, ColumnReverse }
public enum JustifyContent { FlexStart, Center, FlexEnd, SpaceBetween, SpaceAround }
public enum AlignItems { Stretch, FlexStart, Center, FlexEnd }
```

支持的 CSS 属性读取自 `Element.Style.Get(...)`：`display`、`flex-direction`、`justify-content`、`align-items`、`gap`、`padding`、`margin`、`width`、`height`、`flex-grow`、`flex-shrink`、`flex-basis`、`grid-template-columns`、`grid-template-rows`、`grid-column`、`grid-row`、`grid-area`、`font-size`。

长度单位：`px`、`%`、`rem`、`em`、`vw`、`vh`、`rp`、`auto`、`min-content`、`max-content`、`fit-content`。

---

## 9. Square.Rendering — Display Tree

### DisplayTree

```csharp
namespace Square.Rendering;

public sealed class DisplayTree
{
    public void BuildFrom(Element element);
    public void Invalidate(Rect rect);
    public void UpdateDirty();
    public void Render(IRenderContext ctx);
}
```

| 成员 | 说明 |
|---|---|
| `BuildFrom(element)` | 从 Element Tree 全量构建 Display Tree |
| `UpdateDirty()` | 按 `NeedsPaint` 增量标记脏节点 |
| `Render(ctx)` | 遍历 DisplayNode，收集并提交 DrawCommand |

`DesktopApplication` 在 `RenderFrame()` 中按需调用 `BuildFrom` 或 `UpdateDirty`，随后 `Render`。`DisplayNode.Source` / `Element` 指向对应文档元素。

### TextFragment

```csharp
namespace Square.Rendering;

public sealed record TextFragment(
    Element Element, string Text, Font Font, Rect Bounds,
    IReadOnlyList<TextCharacterFragment> Characters)
{
    public int HitTestOffset(Point point);
}

public readonly record struct TextCharacterFragment(int StartOffset, int EndOffset, Rect Bounds);
```

| 成员 | 说明 |
|---|---|
| `Element` | 该文本片段所属的元素 |
| `Text` | 片段文本内容 |
| `Font` | 渲染字体 |
| `Bounds` | 片段整体边界矩形 |
| `Characters` | 逐字符边界信息，用于精确命中 |
| `HitTestOffset(point)` | 返回点对应的文本偏移量；命中字符内时按中点判定左右，否则取最近字符的起/止偏移 |

为富文本编辑、光标定位与选择提供字符级几何信息。配合 `Square.UI.Range` 构建文本选择模型。


---

## 10. Square.Extensions.Routing — 路由

### Router

```csharp
namespace Square.Extensions.Routing;

public sealed class Router : IDisposable
{
    public AppWindow Window { get; }
    public IReadOnlyList<RouteDefinition> Routes { get; }
    public INavigationHistory History { get; set; }
    public RouteLocation? Current { get; }
    public event Action<RouteLocation>? Navigated;

    public bool Navigate(string location, bool replace = false);
    public bool Replace(string location);
    public bool Back();
    public bool Forward();
    public IDisposable BeforeEach(Func<RouteLocation, RouteLocation?, RouteGuardResult> guard);
    public void ClearCache();
    public void RemoveCache(string matchedPath);
}
```

| 成员 | 说明 |
|---|---|
| `Routes` | 路由声明列表 |
| `History` | 导航历史；默认 `MemoryNavigationHistory` |
| `Current` | 当前 `RouteLocation` |
| `Navigate(location, replace)` | 导航到指定路径；路径不匹配返回 false |
| `Back/Forward` | 历史导航 |

### AppWindow.UseRouter

```csharp
var router = window.UseRouter(routes =>
{
    routes.Map("/", static () => new HomePage());
    routes.Map("users", static () => new UsersLayout(), route =>
    {
        route.KeepAlive = true;
        route.Map(":id", static () => new UserPage(), child => child.KeepAlive = true);
    });
});
```

### RouterView / RouterLink

```csharp
namespace Square.Extensions.Routing;

public sealed class RouterView : View
{
    public Router Router { get; }
    public RouteLocation? Current { get; }
    public void ConfigureOnce(Action<RouteCollectionBuilder> configure, string initialPath = "/");
}

public sealed class RouterLink : Square.Controls.Link
{
    public string To { get; set; }
    public bool Replace { get; set; }
}
```

### RouteLocation

```csharp
namespace Square.Extensions.Routing;

public sealed class RouteLocation
{
    public string FullPath { get; }
    public string Path { get; }
    public IReadOnlyDictionary<string, string> Parameters { get; }
    public IReadOnlyDictionary<string, string> Query { get; }
    public IReadOnlyList<RouteMatchEntry> Matched { get; }
    public T? GetMeta<T>(int depth = -1);
    public static RouteLocation? Find(Element element);
}
```

### RouteDefinition

```csharp
namespace Square.Extensions.Routing;

public sealed class RouteDefinition
{
    public string Path { get; }
    public string? Name { get; set; }
    public bool KeepAlive { get; set; }
    public object? Meta { get; set; }
    public Func<RouteLocation, string>? CacheKeySelector { get; set; }
    public List<RouteDefinition> Children { get; }
}
```

### INavigationHistory

```csharp
namespace Square.Extensions.Routing;

public interface INavigationHistory
{
    string Current { get; }
    event Action<string> Changed;

    void Push(string location);
    void Replace(string location);
    bool Back();
    bool Forward();
}
```

### Link（控件，类似 `a`）

```csharp
namespace Square.Controls;

public class Link : UIElement
{
    public string TextContent { get; set; }
    public string Href { get; set; }
    public Color Color { get; set; }      // 默认 #0066CC
    public float FontSize { get; set; }   // 默认 16
    public bool Underline { get; set; }   // 默认 true
}
```

### ListItem（类似 `li`）

```csharp
namespace Square.Controls;

public class ListItem : UIElement
{
    public string TextContent { get; set; }
    public string Marker { get; set; }    // 默认 "• "
    public Color Color { get; set; }
    public float FontSize { get; set; }
    public bool IsSelected { get; set; }
}
```

### List

```csharp
namespace Square.Controls;

public enum SelectionMode { None, Single, Multiple }

public class List : ScrollViewer
{
    public string[] Items { get; set; }
    public SelectionMode SelectionMode { get; set; }
    public int SelectedIndex { get; set; }
    public ListItem? SelectedItem { get; }
    public IReadOnlyList<int> SelectedIndices { get; }
    public IReadOnlyList<ListItem> SelectedItems { get; }

    public void SetItemsSource(ObservableCollection<string>? source);
    public bool SelectIndex(int index, bool control = false, bool shift = false);
    public void ClearSelection();
    public bool HandleKey(int keyCode, bool shift = false, bool control = false);
}
```

`List` 默认单选并复用 `ScrollViewer` 的纵向滚动。选择变化派发冒泡的 `selectionchange` 和 `change` 事件；多选模式支持 Control 切换与 Shift 范围选择。既可声明 `<ListItem>` 子项，也可通过 `Items` 或 `SetItemsSource(ObservableCollection<string>)` 生成文本项。

### VirtualList

```csharp
public sealed class VirtualList : ScrollViewer
{
    public float ItemHeight { get; set; }       // 默认 28
    public int OverscanCount { get; set; }      // 默认 3
    public SelectionMode SelectionMode { get; set; }
    public int ItemCount { get; }
    public int RealizedItemCount { get; }
    public int SelectedIndex { get; set; }
    public IReadOnlyList<int> SelectedIndices { get; }
    public object? SelectedValue { get; }

    public void SetItemsSource<T>(
        IReadOnlyList<T>? source,
        Func<T, int, ListItem>? itemTemplate = null);
    public void ScrollIntoView(int index);
}
```

`VirtualList` 使用固定行高，只创建视口和 overscan 范围内的 `ListItem`。选择以逻辑索引保存，行控件滚出视口后不会丢失选择；`SelectedItem` / `SelectedItems` 只返回当前已实现的容器，完整数据选择应读取 `SelectedValue` / `SelectedValues`。实现使用上下 spacer 保持完整滚动范围，数据源实现 `INotifyCollectionChanged` 时会响应增删、移动、替换与重置。

### Tree / TreeItem

```csharp
namespace Square.Controls;

public class Tree : ScrollViewer
{
    public TreeItem? SelectedItem { get; }
    public bool SelectItem(TreeItem? item);
    public void ClearSelection();
    public bool HandleKey(int keyCode);
}

public class TreeItem : UIElement
{
    public string TextContent { get; set; }
    public Element? Header { get; set; }
    public bool IsExpanded { get; set; }
    public bool IsSelected { get; set; }
    public IReadOnlyList<TreeItem> Items { get; }
    public bool HasItems { get; }

    public bool Expand();
    public bool Collapse();
    public bool Toggle();
}
```

`Tree` 使用嵌套 `<TreeItem>` 表达层级。上下键在可见节点间移动，右键展开或进入第一个子项，左键折叠或返回父项，Enter/Space 切换展开状态。选择变化派发 `selectionchange` 和 `change`，节点展开/折叠分别派发 `expand` 和 `collapse`。

`TreeItem.Header` 可设置任意无父节点的 Element，组合行头通常使用横向 flex 的 View。SQV 的 `<template #header>` 或 SQX 的 `slot="header"` 使用相同的具名插槽。行头最低 28px，并随内容自然增高；子 TreeItem 保持直接孩子关系，折叠仅隐藏子项。Header 为空时继续绘制原有 TextContent/LeadingIcon。

```vue
<template xmlns="urn:square:ui">
  <Tree>
    <TreeItem text="资源" expanded="true">
      <template #header>
        <View style="display: flex; align-items: center; gap: 8px;">
          <Image :image="FolderIcon" style="width: 16px; height: 16px; object-fit: contain;" />
          <Text text="资源" />
          <Text text="2" />
          <Button @click="OpenFolder">打开</Button>
        </View>
      </template>
      <TreeItem text="源代码" />
      <TreeItem text="图片" />
    </TreeItem>
  </Tree>
</template>
```

示例中的 FolderIcon 为调用方提供的图像，OpenFolder 为事件处理函数。行头中的按钮、编辑器、复选框、链接等交互控件独立处理输入；它们的点击不会默认改变树选择或展开状态，普通行头区域仍遵循行点击行为。`@click.stop` 可进一步阻止事件传播。

C# 的 Header 设置和替换立即更新元素树，无需手动 Build。Build 时已有显式 Header 则优先使用该值；否则 header 插槽投影一次。投影后清空 Header 会恢复文字行头，不重新播放插槽。行头与节点自身或其祖先之间不允许成环，已属于其他父节点的元素应先从原树移除再用作 Header。

### VirtualTree

```csharp
public sealed class VirtualTree : ScrollViewer
{
    public float ItemHeight { get; set; }       // 默认 28
    public int OverscanCount { get; set; }      // 默认 3
    public float IndentSize { get; set; }       // 默认 18
    public int VisibleItemCount { get; }
    public int RealizedItemCount { get; }
    public object? SelectedValue { get; }

    public void SetItemsSource<T, TKey>(
        IReadOnlyList<T>? roots,
        Func<T, IReadOnlyList<T>?> childSelector,
        Func<T, TKey> keySelector,
        Func<T, int, TreeItem>? itemTemplate = null);
    public bool ExpandIndex(int index);
    public bool CollapseIndex(int index);
    public void ScrollIntoView(int index);
}
```

`VirtualTree` 将已展开的逻辑层级扁平化，只实现视口附近的 `TreeItem`，并按深度应用缩进。展开和选择状态按 key 保存，不依赖对应行是否已实现；键盘方向键保持普通 `Tree` 的父子导航语义。当前版本采用固定行高，根集合可通过 `INotifyCollectionChanged` 通知更新，子集合变化后可重新设置数据源刷新。

`itemTemplate` 可以返回设置了 Header 的 TreeItem。虚拟行仍严格使用 ItemHeight（默认 28px），超高的行头内容在该行内裁剪，背景、箭头、命中区域与此高度一致；需要更高的组合行时显式增大 ItemHeight。退休行会卸载并永久释放绑定及生成资源，下一次实现时由 itemTemplate 重建；itemTemplate 不应返回已退休的旧实例，否则抛出 InvalidOperationException。同一轮继续使用的行及整个 VirtualTree 的普通 detach/reattach 保留绑定。行头控件的业务状态应保存在数据模型或响应源中。

### Swiper

```csharp
namespace Square.Controls;

public class Swiper : View
{
    public int SelectedIndex { get; set; }
    public bool Loop { get; set; }
    public int Count { get; }
    public Element? SelectedItem { get; }
    public bool CanGoPrevious { get; }
    public bool CanGoNext { get; }

    public bool GoTo(int index);
    public bool Previous();
    public bool Next();
    public bool HandleKey(int keyCode);
}
```

`Swiper` 将直接子元素作为页面，同时只显示当前页。左右键导航，Home/End 跳到首尾页；`Loop` 开启时首尾循环。当前基础版本提供离散分页与 `change` 事件，不包含拖拽手势或过渡动画。

模板中的 `<Link>` 始终映射为普通 `Square.Controls.Link`；应用内导航使用可选扩展的 `<RouterLink>`。

---

## 11. Square.Controls.Animation — 动画

### Animation\<T\>

```csharp
namespace Square.Controls.Animation;

public sealed class Animation<T>
{
    public Animation(
        Func<T, T, float, T> interpolate,
        T from, T to, float duration,
        Func<float, float> easing,
        Action<T> onUpdate);

    public bool IsComplete { get; }
    public void Start();
    public void Stop();
    public void Update(float deltaSeconds);
}
```

### Easing

```csharp
namespace Square.Controls.Animation;

public static class Easing
{
    public static float Linear(float t);
    public static float EaseIn(float t);
    public static float EaseOut(float t);
    public static float EaseInOut(float t);
    public static float EaseInQuad(float t);
    public static float EaseOutQuad(float t);
    public static float EaseInOutQuad(float t);
}
```

### Clock

```csharp
namespace Square.Controls.Animation;

public sealed class Clock
{
    public double ElapsedSeconds { get; }
    public double DeltaSeconds { get; }
    public void Start();
    public void Stop();
}
```

---

## 12. Square.Extensions — 扩展模块

可选扩展组件与第三方集成。引用 `Square.Extensions` 后调用 `ExtensionRegistration.RegisterDefaults()` 注册扩展控件标签。

### ExtensionRegistration

```csharp
namespace Square.Extensions;

public static class ExtensionRegistration
{
    public static void RegisterDefaults();
}
```

| 成员 | 说明 |
|---|---|
| `RegisterDefaults()` | 注册 `RichTextEditor`、`RouterView` 等扩展标签。幂等，重复调用安全 |

应用启动时调用一次即可让扩展控件在 `.sqx` / `.sqv` 中按标签使用：

```csharp
ExtensionRegistration.RegisterDefaults();
var app = new DesktopApplication(document, createInfo);
app.Run();
```

### MarkdownViewer

`MarkdownViewer` 位于独立包 `Square.Extensions.Markdown`。应用启动时先调用：

```csharp
MarkdownRegistration.RegisterDefaults();
```

```csharp
namespace Square.Extensions.Markdown;

public sealed class MarkdownViewer : UIElement
{
    [Prop] public string Content { get; set; }   // Markdown 文本
    [Prop] public string Markdown { get; set; }  // Content 的别名
    [Prop] public MarkdownDocument? SourceDocument { get; set; }
    public MarkdownDocument Document { get; }   // 当前解析后的文档模型
}
```

| 成员 | 说明 |
|---|---|
| `Content` | Markdown 源文本；设置后自动重建子元素 |
| `Markdown` | `Content` 的语义别名，二者同步 |
| `SourceDocument` | 可选的预解析文档；非空时优先于 `Content`，不会再次经过 Markdig |
| `Document` | 当前解析后的只读 Markdown 文档模型；不暴露 Markdig 类型 |

`MarkdownDocument.Parse(string?)` 将源文本解析为 `Square.Extensions.Markdown` 自有的块和行内模型。Markdig 仅作为 `Square.Extensions.Markdown` 内部解析器，不会出现在公开模型或核心 `Square` 项目的依赖中。围栏代码块通过 TextMate grammar 数据库进行语法高亮。

代码高亮首次使用时只建立内置 grammar 的语言与 scope 索引，不加载代码编辑器专用的 language configuration 或 snippets。grammar 文件及其依赖仍按需加载并由 TextMate registry 缓存；既有主题、scope 着色、语言别名和未知语言的纯文本回退保持不变，不通过应用启动预热转移首次加载成本。

`MarkdownViewer` 将该模型渲染为 Square 元素树（标题 H1–H6、段落、嵌套有序/无序列表、任务列表、引用、代码块、分隔线、表格、图片、链接、强调与行内代码）。容器默认 `display:flex; flex-direction:column; gap:8px`，各块带 `markdown-*` class，可在 `<style>` 中定制。挂载（`OnAttached`）或 Prop 变化时自动重新渲染。

需要复用解析结果时可直接传入文档：

```csharp
var document = MarkdownDocument.Parse(source);
var viewer = new MarkdownViewer { SourceDocument = document };
```

### CodeEditor

`CodeEditor` 位于独立包 `Square.Extensions.CodeEditor`。应用启动时先注册：

```csharp
using Square.Extensions.CodeEditor;

CodeEditorRegistration.RegisterDefaults();
```

随后可在代码或模板中使用：

```csharp
var editor = new CodeEditor
{
    Language = "csharp",
    ThemeId = "default-dark",
    ShowLineNumbers = true,
    ShowFolding = true,
    WordWrap = false,
};
editor.Value = "public class App { }";
```

```xml
<CodeEditor Language="json" ThemeId="default-dark" ShowLineNumbers="true" />
```

核心能力包括 PieceTable 编辑模型、增量撤销/重做、视口虚拟化、多光标、查找替换、行装饰、overview ruler 与代码折叠。编辑器 scrollbar 复用核心 geometry/painter，支持 `ScrollbarVisibilityMode`、`scrollbar-width`、`scrollbar-color` 和 `scrollbar-gutter`；`ShowScrollBars` 仍可作为显式开关。`EditorScrollOffset`、`HorizontalScrollOffset` / `VerticalScrollOffset`、`HorizontalScrollRange` / `VerticalScrollRange` 暴露私有编辑器滚动状态，偏移变化派发不冒泡的 `scroll` 事件。Mobile profile 下 wheel 滚动后显示 overlay thumb，并在 500ms + 200ms 后淡出。语法高亮使用 `TextMateSharp` / `TextMateSharp.Grammars`；未知 languageId 回退为纯文本。

`TextMateLanguageProvider.RegisterExtension(path)` 可加载包含 `package.json` 和 `syntaxes/*.tmLanguage.json` 的 VS Code 扩展目录。`LanguageRegistry.GuessLanguage(path)` 可按文件扩展名推断 languageId。

折叠占位规则：花括号显示 `{...}`，多行数组或列表显示 `[...]`，XML/HTML 保留开始标签首行并显示 ` ...>`，Python 冒号缩进块显示 `...`。

---

## 13. 枚举与对齐辅助

### HorizontalAlignment / VerticalAlignment

```csharp
namespace Square.UI;

public enum HorizontalAlignment { Left, Center, Right, Stretch }
public enum VerticalAlignment { Top, Center, Bottom, Stretch }
```

---

## 14. 注册与初始化

应用启动时的注册行为：

| 注册器 | 方法 | 条件 |
|---|---|---|
| `BackendRegistration` | `RegisterDefaults()` | `BACKEND_SOFTWARE` 等编译常量 |
| `Direct2DRegistration` | `Register()` / `UseDirect2DBackend()` | Windows 应用引用 `Square.Backends.Direct2D` 后显式调用 |
| `PlatformRegistry` | 平台包调用 `RegisterDefault(...)`，应用可调用 `Register(...)` 覆盖 | 在 `Run()` 前完成 |
| `ExtensionRegistration` | `RegisterDefaults()` | 手动调用（引用 `Square.Extensions` 后） |
| `MarkdownRegistration` | `RegisterDefaults()` | 手动调用（引用 `Square.Extensions.Markdown` 后） |

应用代码通常使用默认后端和平台工厂。扩展注册器不由 `DesktopApplication` 自动调用：`Square.Extensions` 使用 `ExtensionRegistration`，Markdown 使用独立的 `MarkdownRegistration`。

---

## 15. 事件签名约定

SQX 中的事件处理方法支持（由 Source Generator 适配）：

```csharp
private void OnClick() { }
private void OnClick(Event e) { }
```

事件名映射规则：DOM 风格小写 → SQX `on` 前缀 + PascalCase。例如 `click` → `onClick`、`textinput` → `onTextInput`、`requestframe` → `onRequestFrame`。

---

## 16. 命名空间速查

| 命名空间 | 主要类型 |
|---|---|
| `Square.Hosting` | `DesktopApplication`, `RenderMode` |
| `Square.Native.Html` | `HtmlLoader`, `HtmlExporter`, `HtmlExportOptions`, `HtmlExportResult`, `HtmlPageSession`, `HtmlPageEvent`, `HtmlPageUpdate` |
| `Square.Hosting.WebAssembly` | `SquareWebAssemblyHost` |
| `Square.Hosting.Web` | `SquareWebEndpointRouteBuilderExtensions`, `SquareWebPageOptions`, `SquareWebInteractivePageOptions` |
| `Square.Runtime` | `Application`, `Dispatcher`, `IComponentLifecycle` |
| `Square.Runtime.Binding` | `ObservableValue<T>`, `ObservableCollection<T>`, `PropAttribute` |
| `Square.Runtime.Signals` | `Signal<T>`, `SignalHub` |
| `Square.Events` | `EventTarget`, `Event`, `WheelEvent`, `KeyboardEvent`, `EventInit`, `EventPhase`, `StandardEvents`, `FrameRequestEvent` |
| `Square.Directives` | `SqxDirectiveAttribute`（编译期指令发现） |
| `Square.UI` | `Node`, `Element`, `UIElement`, `ElementState`, `Document`, `UIDocument`, `XMLDocument`, `Range`, `UIRootElement`, `UIHeadElement`, `UIBodyElement`, `Text`, `CharacterData`, `SlotCollection`, `RenderFragment` |
| `Square.Html` | `HTMLElement` 与 113 个具体元素类（`HTMLButtonElement`、`HTMLInputElement`…），共享基类 `HTMLHeadingElement`/`HTMLQuoteElement`/`HTMLTableColElement`/`HTMLModElement`/`HTMLTableSectionElement`/`HTMLTableCellElement`，`HtmlTextBinding`、`IHtmlStaticRepresentation`、`HtmlCustomElementExportAttribute`、`HtmlCustomElementRegistry` |
| `Square.UI.Scrolling` | `ScrollbarGeometry`, `ScrollbarMetrics`, `ScrollbarVisibilityMode`, `ScrollbarDeviceProfile`, `ScrollbarPart` |
| `Square.UI.Svg` | `SVGDocument`, `SVGElement`, `SVGSVGElement`, `SVGGElement`, `SVGPathElement`, `SVGRectElement`, `SVGCircleElement`, `SVGEllipseElement`, `SVGLineElement`, `SVGPolylineElement`, `SVGPolygonElement` |
| `Square.UI.ElementApi` | `StyleAccessor`, `ClassListAccessor`, `ChildrenCollection` |
| `Square.UI.Properties` | `PropertyStore` |
| `Square.Controls` | `View`, `ScrollViewer`, `List`, `VirtualList`, `ListItem`, `Tree`, `VirtualTree`, `TreeItem`, `Swiper`, `Popup`, `Dialog`, `MenuBar`, `Menu`, `ContextMenu`, `MenuItem`, `MenuSeparator`, `Text`, `Link`, `Button`, `Input`, `TextArea`, `CheckBox`, `TriStateCheckBox`, `Radio`, `Select`, `Image`, `Canvas` |
| `Square.Controls.Primitives` | `ShowNode`, `ForNode`, `SwitchNode` |
| `Square.Graphics` | `IRenderContext`, `Color`, `Rect`, `Size`, `Point`, `Brush`, `Pen`, `Font`, `PathGeometry`, `TextLayout`, `Bitmap`, `RenderBackendRegistry` |
| `Square.Graphics.Svg` | `SvgImage` |
| `Square.Images` | `ImageDecoder`, `ImageDocument`, `ImageItem`, `ImageAnimationInfo`, `ImageMetadata`, `ImageDecoderOptions`, `ImageFormat`, `ImageDocumentKind`, `ImageOrientation`, `ExifOrientationPolicy`, `PngCrcPolicy` |
| `Square.Graphics.Codecs` | `BitmapPngEncoder`, `BmpPngConverter`, `Crc32` |
| `Square.Rendering` | `LayoutEngine`, `ComputedStyle`, `DisplayMode`, `FlexDirection`, `DisplayTree`, `DisplayNode`, `TextFragment`, `TextCharacterFragment` |
| `Square.Platform` | `WheelInput`, `IPlatformHost`, `IPlatformFactory`, `IPlatformScreenshotProvider`, `PlatformHostCreateInfo`, `PlatformRegistry`, `PlatformScreenshot` |
| `Square.Platform.Win32` | `Win32PlatformFactory` |
| `Square.Platform.X11` | `X11PlatformFactory` |
| `Square.Platform.Wayland` | `WaylandPlatformFactory` |
| `Square.Backends.Direct2D` | `Direct2DBackendFactory`, `Direct2DRegistration`, `UseDirect2DBackend` |
| `Square.Extensions.Routing` | `Router`, `RouterView`, `RouterLink`, `RouteLocation`, `RouteDefinition`, `INavigationHistory` |
| `Square.Controls.Animation` | `Animation<T>`, `Clock`, `Easing` |
| `Square.Extensions.Markdown` | `MarkdownViewer` |
| `Square.Extensions.CodeEditor` | `CodeEditor`, `CodeEditorRegistration`, `LanguageRegistry`, `TextMateLanguageProvider`, `CodeEditorThemeRegistry` |
| `Square.Extensions` | `ExtensionRegistration` |
