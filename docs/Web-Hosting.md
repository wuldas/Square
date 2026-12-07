# 浏览器 WebAssembly、Web Server 与静态 HTML

> Document Revision: 0.3

Square 的浏览器交互路线使用 WebAssembly：编译好的 C# 组件、响应式状态与事件 handler 在浏览器中的 .NET runtime 执行，生成语义 HTML/CSS 并提交到真实 DOM。浏览器负责布局、文字和原生表单外观；当前路线不使用 Canvas 绘制桌面界面。

仓库中的相关工程分工如下：

- `Square.Native.Html`：从已求值的 `Element Tree` 生成语义 HTML/CSS，提供无窗口共享页面会话；另保留桌面本地 HTML/CSS 文件加载。
- `Square.Hosting.WebAssembly`：浏览器主线程宿主与 DOM 桥接脚本。当前按仓库项目引用使用，本文不代表新增宿主已发布到 NuGet。
- `Square.Hosting.Web`：兼容现有 ASP.NET Core 静态页面和服务端交互 endpoint。

`.sqx` / `.sqv` 仍由 Source Generator 编译为 C# 组件；浏览器桥接脚本不解释模板，也不引入 Vue 运行时。

## 1. 浏览器 WebAssembly

### 启动与挂载

浏览器应用使用 `Microsoft.NET.Sdk.WebAssembly`，引用 `Square.Hosting.WebAssembly`，并按现有方式引用编译器 Analyzer 和模板 `AdditionalFiles`。仓库项目引用另需导入宿主的 [buildTransitive targets](../src/Square.Hosting.WebAssembly/buildTransitive/Square.Hosting.WebAssembly.targets)，把 `square.js` 复制到静态资源根目录；完整配置见 [WASM 样例工程](../samples/Square.Sample.WebAssembly/Square.Sample.WebAssembly.csproj)。

C# 入口挂载新的编译组件实例：

```csharp
using Square.Hosting.WebAssembly;
using Square.Sample.WebServer.Components;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("browser")]

SquareWebAssemblyHost.Mount(new Main());
```

入口程序集显式标注 `SupportedOSPlatform("browser")`，使平台分析器识别浏览器专属 API 调用；当前 SDK 不会替应用自动添加此注解。静态 HTML 提供 `<div id="app"></div>` 和 `<script type="module" src="./main.js"></script>`；`main.js` 先创建 runtime 并注册 DOM 导入，再执行 C# 入口：

```javascript
import { dotnet } from "./_framework/dotnet.js";
import { runSquare } from "./square.js";

const square = await runSquare(dotnet);
```

`runSquare` 的第二个参数可指定实际挂载容器，默认查找 `#app`。一个 runtime 当前持有一个页面会话；再次 `Mount` 会释放旧页面。`click`、`input`、`change` 同步进入 C#，同步表单值、执行 handler 并刷新 Dispatcher/Reconciler/CSS，在当前事件及浏览器原生激活完成后，批量替换根 DOM 并更新 CSS，恢复可匹配元素的焦点、文本 selection 和滚动位置。页面事件不发 JSON POST，也没有服务端会话 token。

事件返回后才完成的异步任务、定时器或其他外部状态变更，需要在浏览器主线程显式调用 `SquareWebAssemblyHost.Refresh()`；JS 可调用返回控制器的 `square.refresh()`。当前没有自动帧循环。C# `Unmount()` 释放页面生命周期、绑定、生成资源、Store 与 CSS scope；宿主退出时调用 `square.dispose()`，同时移除 DOM 监听器和宿主样式。

状态保存在浏览器内存，刷新页面重新创建组件。运行资源加载完成后，本地 UI 交互不依赖事件服务器；业务 HTTP 请求、图片获取和完整页面导航仍按浏览器网络行为执行，当前不包含离线缓存安装机制。

### 发布与浏览器测试

安装仓库 `global.json` 对应的 .NET SDK、匹配根构建配置所固定版本的 .NET 10 servicing 运行时，以及 WebAssembly workload。发布工具和 ILLink 也需要能找到匹配的运行时，仅安装较早的 .NET 10 运行时可能不足。

```powershell
dotnet workload install wasm-tools
dotnet publish samples/Square.Sample.WebAssembly/Square.Sample.WebAssembly.csproj -c Release
$wasmRoot = (Resolve-Path samples/Square.Sample.WebAssembly/bin/Release/net10.0/publish/wwwroot).Path
dotnet run --project samples/Square.Sample.WebServer/Square.Sample.WebServer.csproj -c Release -- --wasm-dir $wasmRoot
```

默认发布静态根目录为 `samples/Square.Sample.WebAssembly/bin/Release/net10.0/publish/wwwroot`，包含 `index.html`、`main.js`、`square.js` 和 `_framework`。上面的 `--wasm-dir` 分支只托管静态产物，不创建服务器交互会话。也可通过其他 HTTP 静态服务器部署整个目录；需提供 `.wasm` 的 `application/wasm` MIME 类型和 `.dat` 的 `application/octet-stream` 类型，不直接用 `file://` 打开 HTML。访问 `/` 打开主页，`/?page=/html-elements` 打开混合 HTML/SVG/UI 对照页，`/?page=/hello/WASM` 打开参数页面。样例复用 WebServer 的全部 `.sqv`，GIF 作为静态资源复制。

默认使用 Mono WebAssembly runtime 执行托管 IL，不代表组件代码已经完整编译为 WASM AOT。`-p:RunAOTCompilation=true` 是显式可选的 SDK AOT 路线，目前未验证；桌面 NativeAOT 的发布结果不能作为浏览器 AOT 验证。

`Square.Web.slnx` 包含 WASM 样例和浏览器测试。普通 `Square.slnx` 只纳入宿主库，不要求安装 `wasm-tools` 来构建浏览器样例。浏览器集成测试需要先发布应用、构建测试工程并安装 Playwright Chromium：

```powershell
dotnet build tests/Square.Hosting.WebAssembly.Tests/Square.Hosting.WebAssembly.Tests.csproj -c Release
pwsh tests/Square.Hosting.WebAssembly.Tests/bin/Release/net10.0/playwright.ps1 install chromium
$env:SQUARE_WASM_APP = (Resolve-Path samples/Square.Sample.WebAssembly/bin/Release/net10.0/publish/wwwroot).Path
dotnet test tests/Square.Hosting.WebAssembly.Tests/Square.Hosting.WebAssembly.Tests.csproj -c Release --no-build --filter "Category=ChromiumIntegration"
```

测试覆盖表单、响应式文本与列表、焦点、HTML/SVG 页面及浏览器导航；还在资源加载后停止静态服务器并置为离线，检查本地交互产生零网络请求。测试依赖环境缺失时应报告未执行，不能据此认定浏览器链路已通过。

### 1.1 兼容的服务器静态页面

```csharp
using Square.Hosting.Web;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapSquarePage<Main>("/", options =>
{
    options.Html.Title = "Square Web";
    options.Html.Language = "zh-CN";
});

app.MapSquarePage("/users/{id}", context => new UserPage
{
    UserId = context.Request.RouteValues["id"]?.ToString() ?? ""
});

app.Run();
```

每个请求都会创建新的组件实例。Element Tree、绑定、响应式状态和 CSS scope 不会跨请求共享，请勿返回全局单例组件。

### 1.2 兼容的服务器交互页面

需要让浏览器事件回到服务端 C# handler 时，继续使用显式的服务器交互页面 API：

```csharp
app.MapSquareInteractivePage<Main>("/app", options =>
{
    options.Html.Title = "Square Interactive";
    options.SessionIdleTimeout = TimeSpan.FromMinutes(20);
});
```

交互页面首次 GET 创建独立的服务端组件会话。浏览器通过同一路由的 JSON POST 回传 `click`、`input` 和 `change`；服务端同步原生表单值、派发 Square 事件、刷新 Dispatcher/Reconciler/CSS，再返回新的根节点 HTML 与 CSS。客户端替换 `.square-root`，并恢复焦点、文本 selection 和滚动位置。

模板无需使用另一套事件 API：`@click`、`@input`、`@change` 和 `v-model` 继续编译为现有 C# 监听器与绑定。例如：

```vue
<template>
  <View>
    <Input v-model="Name" />
    <Button @click="Save">Save</Button>
    <Text v-if="Saved" text="Saved" />
  </View>
</template>
```

不同页面加载使用随机 capability token 隔离状态。空闲会话默认保留 20 分钟，可通过 `SessionIdleTimeout` 调整；`MaxSessions` 控制单个 endpoint 同时保留的会话上限。应用停止时会释放生命周期、响应式绑定、Store 与 CSS scope。

## 2. 与桌面平台共存

`Square.Hosting.Web` 不实现或注册 `IPlatformFactory`，不读取或修改 `PlatformRegistry`，也不定义任何 `PLATFORM_*` 编译常量。应用可以同时引用 Win32、X11、macOS 平台包和 Web 包。

同一进程同时提供桌面窗口和 HTTP 服务：

```csharp
using Square.Hosting;
using Square.Hosting.Web;

var webBuilder = WebApplication.CreateBuilder(args);
var web = webBuilder.Build();
web.MapSquarePage<WebMain>("/");
await web.StartAsync();

try
{
    var window = new AppWindow("Square Desktop");
    window.Load(new DesktopMain());
    new DesktopApplication(window).Run();
}
finally
{
    await web.StopAsync();
    await web.DisposeAsync();
}
```

桌面和 Web 必须分别创建组件实例。不要把已经挂载到 `AppWindow` 的元素树同时交给 Web endpoint。

## 3. 输出模型

首版使用浏览器语义布局，不将 `Element.Geometry` 输出为绝对定位：

| Square | HTML |
|---|---|
| `View` / `ScrollViewer` | `div` |
| `Text` | `span` |
| `Button` | `button` |
| `Input` | `input` |
| `TextArea` | `textarea` |
| `CheckBox` / `Radio` | `label` + `input` |
| `Select` | `select` + `option` |
| `Link` | `a` |
| `Image.Source` / `Bitmap` | `img` / PNG data URI |
| `List` / `ListItem` | `ul` / `li` |
| 内联 SVG DOM | 原生 SVG 标签 |
| `Square.Html` 元素（113 个 WHATWG 标签） | 对应原生语义标签，按 [HTML5-Elements.md](HTML5-Elements.md) 矩阵输出与禁用；混合文本按 `ChildNodes` 原序编码为裸文本 |

包导出与已定义的自定义元素仅输出 `IHtmlStaticRepresentation` 返回的安全静态表示；本轮不输出浏览器 `customElements.define` 注册脚本或可升级的 `is` 标记。

最终已应用样式默认按完整声明集去重为 head 中的 `sq-style-*` CSS class，原始 class 仍保留；不同元素即使共享原始 class，也不会串用背景或边框。也可通过 `UseInlineStyles` 输出 inline `style`。静态/服务器页面在服务端计算 Square selector/cascade，WASM 页面在浏览器的 .NET runtime 中计算，再交由浏览器布局。两种交互宿主每次更新都提交当前页面 CSS，不使用共享 stylesheet endpoint 表达会话动态状态。

组件 `<style>` 中被 `animation-name` 引用的数值关键帧（含 `width` / `opacity`）会被安全归一化、重命名为作用域化 `sq-kf-*` 并写入 Web CSS；`UseInlineStyles` 模式同样保留关键帧定义。其他关键帧属性不会作为原始 CSS 导出。

表单控件默认 `appearance: auto`：基线 CSS 把它写在 `button,input,select,textarea` 上，Square 的 UA 级默认边框、背景和字体不导出为更高优先级的 author 样式，由浏览器呈现原生控件；作者自定义边框等仍保留。为使按下状态在仅微调边框的浏览器主题中也可见，Web 基线与桌面 UA 同步将默认按钮的 `:active` 背景压暗；Web 仅给未指定作者背景且使用默认外观的按钮附加内部反馈类，不覆盖作者背景。`CheckBox` / `Radio` 的 `appearance` 写在内部 `input` 上，而不是外层 `label`。`appearance: none` 覆盖该基线，关闭原生 chrome。

## 4. 不支持控件

`Canvas`、Popup/Dialog/Menu overlay、富文本编辑器和代码编辑器等复杂控件首版输出占位：

```html
<div data-square-kind="Canvas" data-square-unsupported="true">
  Canvas is not supported by the static HTML target.
</div>
```

`HtmlExportResult.Diagnostics` 提供对应诊断。Web endpoint 默认不把诊断写入响应头；可显式启用：

```csharp
app.MapSquarePage<Main>("/", options =>
{
    options.IncludeDiagnosticHeaders = true;
});
```

## 5. 安全边界

- 文本、属性、class、id 和 style 均使用 HTML 编码。
- 不支持原始 HTML 注入。
- 不生成 `onclick` 等浏览器内联事件；交互页面使用单个委托式脚本监听已声明事件。
- `Link` 仅允许相对 URL、fragment、HTTP、HTTPS 和 mailto。
- `Image` 仅允许相对 URL、HTTP、HTTPS 和 `data:image/*`。
- 不自动序列化任意 `PropertyStore` 值。
- 模板 HTML 元素受相同导出限制：拒绝 `on*`、`srcdoc`、不安全 URL/`srcset`、提供者写入的 `data-square-*` 保留属性与所有 `is` 属性；`script`/`html:script` 内容与 `src` 永不输出。

## 6. 服务器与桌面运行示例

```bash
dotnet run --project samples/Square.Sample.WebServer/Square.Sample.WebServer.csproj
```

访问启动日志中的地址。示例页面由 `.sqv` Source Generator 生成，并包含表单控件、选择框、链接和路由参数页面；`/html-elements` 混合页覆盖 HTML 元素、SVG、Square UI、安全自定义元素静态表示，以及普通流/Flex/Grid、背景颜色、边框和表格的双端对照。

`/html-elements` 还展示同一份 8 帧、4fps 的不透明循环 GIF（`Assets/animated-demo.gif`）：Web 通过固定 `image/gif` 路由返回原文件，桌面由 `Square.Images` 从输出资源目录解码并按帧延迟重绘；无需客户端脚本。

同一页还有一个纯 CSS loading 动画（三条圆角条按 `animation-delay` 错峰循环）：桌面按帧循环 tick，浏览器直接运行 CSS；重复应用样式不会把动画倒回起始帧。

对照桌面渲染时，运行 `dotnet run --project samples/Square.Sample.WebServer/Square.Sample.WebServer.csproj -- --desktop --html-elements`。此模式与浏览器 `/html-elements` 使用同一 `HtmlElementsPage.sqv`，默认窗口为 900×960；比较几何时也把 Chrome 视口设为 900×960。`Square.Sample --html-regression` 是另一份布局回归页，正文内容本来不同。

## 7. 当前边界

- `MapSquarePage` 仍生成请求时静态 HTML，不会保留状态或输出交互 runtime。
- `MapSquareInteractivePage` 当前桥接 `click`、`input` 和 `change`，并通过替换页面根节点更新 DOM；尚不提供细粒度 DOM diff。
- `Square.Hosting.WebAssembly` 将会话保存在浏览器内存；异步外部更新需显式 Refresh，刷新页面会丢失状态。
- `MapSquareInteractivePage` 的会话保存在当前服务进程内。多实例部署需要粘性路由，进程重启会丢失页面状态。
- 服务器交互的页面 token 是同源事件能力凭据；如果组件 handler 执行业务写操作，应用仍须按 ASP.NET Core 常规方式实施认证、授权与输入验证。WASM 中的业务 API 同样由应用服务端校验请求。
- SignalR 主动推送、离线状态恢复、通用 pointer/keyboard 事件、自动异步刷新和细粒度 DOM diff 仍属后续阶段。
- Debug 模板 Hot Reload 首期仅接入 `DesktopApplication`；已经建立的 Web interactive session 不会随 `.sqv` / `.sqx` metadata update 自动重建。
- 浏览器布局是权威来源，输出不保证与 Software Renderer 像素完全一致。

## 8. 本地静态 HTML 外壳与编译组件挂载

桌面程序引用可选 `Square.Native.Html` 后，可加载标准 HTML5 文件，再显式挂载编译好的 SQX/SQV 实例。HTML 只负责静态结构与 CSS，不注册或解释组件类型，也不执行脚本。

```csharp
using Square.Hosting;
using Square.Native.Html;
using Square.UI;

var window = new AppWindow("Static HTML + components");
var root = HtmlLoader.LoadFile("html-mount/shell.html");
window.Load(root); // 先赋予真实 UIDocument 和所属 Dispatcher
var app = new DesktopApplication(window); // 先绑定应用实际使用的 Dispatcher
using var sqx = root.Mount("#sqx-root", new HtmlMountedSqxCounter());
using var sqv = root.Mount("#sqv-root", new HtmlMountedSqvCounter());
app.Run();
```

`LoadFile` 返回实际 HTML `documentElement`，保留 html/head/body、原生 SVG 和有序 DOM Text，不建立运行中的第二套 DOM。相对入口路径基于 `AppContext.BaseDirectory`；link 的本地 CSS、内联 style 的相对 `@import` 与 img 的相对 src 基于 HTML 文件目录。样式沿现有 CSS 引擎和作用域运作，不影响外层 UIDocument 壳；条件 stylesheet media 和远程 stylesheet URL 明确拒绝。

挂载替换容器的全部子节点，保留容器、id/class/style；组件 Props/Slots 在挂载前设置。`Unmount`/`Dispose` 永久释放绑定、生成资源和组件样式，重复调用无效果，重新挂载须 `new` 实例。所有操作在所属 UI Dispatcher 线程执行；直接原生移除仍是 soft detach。独立于窗口管理加载树时，结束其生命周期调用 `root.DiscardGeneratedSubtree()` 释放作者样式作用域。

script（包括 SVG/模板内容）和 on* 属性被拒绝，`{...}` 等模板样字符串保持字面量。未知标签/namespace 不降级；自定义 is 属性不触发自动组件注册。这里只提供 Square 已有原生 HTML/SVG 行为，不引入 JS、浏览器导航或运行时模板编译。

运行仓库中的双组件桌面样例：

```powershell
dotnet run --project samples/Square.Sample/Square.Sample.csproj -c Release -p:SquareSampleUseNativeHtml=true -- --backend Software --html-mount-demo
```

`--html-file <path>` 在 demo 分支指定另一份外壳，默认 `html-mount/shell.html`，必须保留两个挂载 id。`Public/html-mount/` 自动复制为输出/发布目录的 `html-mount/`，无需 Public 前缀。`SquareSampleUseNativeHtml` 默认 false；未编入该包时 demo flag 在创建窗口前抛 `NotSupportedException`。普通启动仍加载原 Main 页面，现有 backend/DevTools flags 不变。


NativeAOT 发布同一真实样例（包含复制后的静态文件）：

```powershell
dotnet publish samples/Square.Sample/Square.Sample.csproj -c Release -f net10.0 -r win-x64 --self-contained true -p:SquareSamplePublishAot=true -p:SquareSampleUseNativeHtml=true -o artifacts/static-html-mount-aot
& ./artifacts/static-html-mount-aot/Square.Sample.exe --backend Software --html-mount-demo
```
