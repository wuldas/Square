# 字体与排版

> Document Revision: 0.3
> 配套：`Architecture.md`、`Graphics.md`

---

## 1. 定位

`Square.Text` 为独立文本模块，负责文本测量、排版、渲染支持。

字体系统优先采用纯 C# 实现。

---

## 2. 职责

| 功能 | M1 | M7 |
|---|---|---|
| Unicode | ✅ | ✅ |
| Font Manager | ✅ 基础 | ✅ 完整 |
| Glyph 缓存 | ✅ | ✅ |
| 单行排版 | ✅ | ✅ |
| 多行排版 | ✅ 基础 | ✅ 完整 |
| 文本测量 | ✅ | ✅ |
| 命中测试 | ✅ 基础 | ✅ 完整 |
| Caret | M3 | ✅ |
| Selection | M3 | ✅ |
| Line Break | ✅ 基础 | ✅ 完整 |
| Font Fallback | ✅ Software 按标量回退 | 完整 cluster 回退 |
| BiDi | M7 | ✅ |

---

## 3. Font Manager

### 3.1 职责

- 加载系统字体
- 字体匹配（family / weight / style）
- 字体缓存

### 3.2 M1 实现

- 读取系统字体目录
- 按 family name 匹配
- 最小缓存

### 3.3 接口

```csharp
public sealed class FontManager
{
    public static FontManager Instance { get; }
    public Font Match(string family, float size, FontWeight weight, FontStyle style);
    public IReadOnlyList<string> AvailableFamilies { get; }
}
```

---

## 4. Glyph

### 4.1 Glyph 缓存

- 按 family、物理字号、weight、style 和字符码点建立键
- Software Backend 缓存 glyph coverage，DPI 变化或 RenderContext 释放时清理上下文缓存
- Vulkan Backend 使用独立 atlas 元数据缓存；coverage 上传 GPU 后不在 `SystemGlyphRasterizer` 中长期缓存
- Direct2D Backend 的主文本路径缓存有界 DirectWrite layout；只有暂不支持选项的回退路径使用有界 A8 glyph cache
- 缓存边界和跨子系统共享仍在演进，当前不是全局 LRU

### 4.2 Glyph 信息

```csharp
public readonly struct GlyphInfo
{
    public int CodePoint;
    public float AdvanceWidth;
    public float AdvanceHeight;
    public Rect Bounds;
    public float LeftBearing;
    public float TopBearing;
}
```

---

## 5. Text Layout

### 5.1 单行（M1）

```csharp
public sealed class TextLayout
{
    public string Text;
    public Font Font;
    public Size MaxSize;
    public TextAlignment Alignment;
    public Size Measure();
    public IReadOnlyList<GlyphRun> GetRuns();
}
```

### 5.2 多行（M1 基础）

- 按宽度自动换行
- 换行宽度比较采用与 DirectWrite 一致的 `1/64px` 容差，避免字形 advance 和字距的浮点累加误差导致刚好容纳的文本意外换行。
- CSS 文本折叠仅针对 ASCII 空格、tab、换行、回车和 form-feed；全角空格（U+3000）、NBSP 等 Unicode 排版空格保留字符和测量宽度。`pre` / `pre-wrap` 继续保留普通空白；文本控件与 HTML normal-flow 使用相同的可折叠空白集合。
- 行高 = `font.Size * line-height`
- 对齐：left / center / right

桌面 Skia、Software、Vulkan、Direct2D、Godot 和 AndroidCanvas 共用整形与断行逻辑。文字先按方向、脚本和字体分段，用 HarfBuzz 生成字形编号、位移和步进，再按整形后的字形簇宽度换行。绘制、选区和光标共用这次布局，偏移保留为原文的 UTF-16 索引。正 `letter-spacing` 关闭可选的 `liga` 连字。公共断行器和 HTML 窄栏在词太长时按字素簇换行，组合音标、旗帜和 ZWJ emoji 可以作为一个单元移到下一行。

实现参考 SkiaSharp 4.150.1 的字体缩放与字形偏移，以及 SkParagraph 的断行顺序。非 Skia 后端使用独立的 HarfBuzzSharp。Software 和 Vulkan 的像素对齐路径采用 Skia 的四档横向亚像素位置。Direct2D 在共享布局的字形簇基线上用 DirectWrite 绘制彩色字体。系统字体匹配、彩色字形、字体 hinting 和抗锯齿仍随平台及后端而异。双向分段使用 Square 的 `BidiText`，断行机会使用 Square 的空白和 CJK 规则。完整的 ICU 双向控制符和语言词典断行仍属 M7。[SKShaper 源码](https://github.com/mono/SkiaSharp/blob/c3e4f4c20e1f23ab74d31a8838a5bd6dc55365f2/source/SkiaSharp.HarfBuzz/SkiaSharp.HarfBuzz/SKShaper.cs#L54-L100) · [SkParagraph 断行源码](https://github.com/mono/skia/blob/0aa2d542e833ffd1d4d1b68a5152375e7f65ce11/modules/skparagraph/src/TextWrapper.cpp#L52-L74) · [Skia 字形掩码定位源码](https://github.com/mono/skia/blob/0aa2d542e833ffd1d4d1b68a5152375e7f65ce11/src/core/SkGlyphRunPainter.cpp#L120-L150)

共享字形路径通过 HarfBuzz 读取 TrueType 和 CFF 轮廓，再由 C# 按 Skia 的解析抗锯齿思路积分扫描带，生成 8 位灰度掩码。对同一字体文件、字形编号、设备像素字号和位置，各平台计算同一份覆盖率。绘制时按前景亮度，从八档 sRGB gamma 和对比度表中选择一档修正边缘覆盖率。共享路径按设备像素字号和 `gasp` 表对静态 TrueType 字形执行网格拟合，包括复合字形的组件与父字形指令，并沿用 HarfBuzz 的字形步进。可变 TrueType、CFF 和无法执行指令的字形使用原始轮廓。 [Skia 解析抗锯齿源码](https://github.com/mono/skia/blob/0aa2d542e833ffd1d4d1b68a5152375e7f65ce11/src/core/SkScan_AAAPath.cpp#L34-L88) · [Skia 字形 gamma 源码](https://github.com/mono/skia/blob/0aa2d542e833ffd1d4d1b68a5152375e7f65ce11/src/core/SkMaskGamma.cpp#L74-L131)

TrueType 字体程序通过 `GETINFO` 获得亚像素定位、灰度输出和当前字号的平滑模式。跟随参考点移动的指令以 1/64 像素精度计算位移。拟合后两个轮廓可以共享边缘。如果一条原本有面积的轮廓被压成一条直线，就恢复该轮廓的点，其余轮廓保留拟合结果。

非对称模式用 1/64 像素精度的拟合轮廓判断笔画是否覆盖像素行中心，恰好落在中心的边缘也计入。细笔画从两个空的行中心之间穿过时，内部笔画按实际面积计入一行。若相邻候选行只有一行在字形的有效行范围内，末端竖钩等细笔画按水平覆盖长度计入该行。对称模式按像素面积积分。文字布局使用拟合轮廓的像素边界计算可见字迹的位置，光标和换行继续使用整形后的步进。

桌面应用可以设置 .NET 运行时开关 `Square.Software.Blend2DText`，或在创建软件后端时设置 `RenderBackendFactory.UseBlend2DText`。该模式按 Blend2D 0.21.2 的 `latn` / `DFLT` 默认特性处理常见横排文本，包括单字替换、连字、字偶调整和传统字偶距。它保留字体设计单位的步进和偏移，在绘制时变换到设备坐标。复杂文字、变体选择符、彩色字形和此路径尚未实现的 OpenType 查找使用已有的 HarfBuzz 整形。字体回退、段落换行、光标和选区由 Square 负责。[上游排版源码](https://github.com/blend2d/blend2d/blob/def0d1238c3e5d0983bb848e5676049d829e435b/blend2d/opentype/otlayout.cpp)

此模式从未拟合的 TrueType 与 CFF 轮廓生成边，在设备空间以 0.20 px 的容差细分曲线，按 1/256 px 坐标累计有向面积，一次填充同一字体连续字形的非零绕组。小字号和分数基线直接使用灰度覆盖率。着色与合成使用软件后端的目标表面。[上游光栅源码](https://github.com/blend2d/blend2d/blob/def0d1238c3e5d0983bb848e5676049d829e435b/blend2d/raster/analyticrasterizer_p.h) · [C# 移植与许可证](../src/Square/ThirdParty/Blend2D/)

设置 `Square.Software.AliasedTextMaxDevicePixels` 可按设备字号关闭抗锯齿。例如设为 `15` 时，12 px 字在 125% 缩放下使用单色字形，在 150% 缩放下使用灰度覆盖率。Windows 已安装字体按整形选定的字体、字重和字形索引取 GDI 单色位图。自定义字体和其他桌面平台使用可用的 TrueType 单色网格拟合，并对错过采样中心的细笔画进行双向扫描。单色绘制将每个字形的落点对齐到设备像素，文字排版继续使用原有步进和基线。

启用 Blend2D 排版的桌面应用可将 `Square.Software.SkiaTextMaxDevicePixels` 设为 `15`。设备字号小于或等于 15 时，软件后端按原有字形索引和坐标，以 C# 执行静态 TrueType 网格拟合、灰度扫描转换、前景伽马修正和 A8 掩码合成。静态 TrueType 的原始轮廓也可通过 C# 读取。CFF、可变字体及部分嵌入位图的字体数据沿用 HarfBuzz 服务。原生 Windows Skia 使用 DirectWrite 生成覆盖率，两种实现的边缘像素可能不同。[Skia A8 合成源码](https://github.com/mono/skia/blob/0aa2d542e833ffd1d4d1b68a5152375e7f65ce11/src/opts/SkBlitMask_opts.h#L356-L393) · [C# 实现和许可证](../src/Square/ThirdParty/Skia/)

### 5.3 完整排版（M7）

- BiDi 算法
- Font Fallback
- 复杂脚本整形
- 段落分割

---

## 6. 命中测试

### 6.1 M1 基础

- 文本坐标 → 字符索引
- 字符索引 → 文本坐标

### 6.2 M7 完整

- 多行命中测试
- 跨行选择

---

## 7. Caret 与 Selection

### 7.1 当前实现

- Caret 位置计算
- Caret 绘制
- Caret 闪烁仅在显示/隐藏状态切换时重绘光标矩形，不再逐帧更新透明度；获得焦点或输入后立即恢复显示
- 单行和多行编辑器选择
- DOM `Range` 文本选择
- CSS `selection-background` / `selection-background-color` / `selection-color`
- 选择背景使用逻辑 advance，并扩展到首尾 glyph 的实际墨迹边界
- Caret、命中测试、水平滚动和选择区共享同一套 glyph advance

### 7.2 后续完整排版

- 复杂脚本整形后的 cluster 级选择
- BiDi 视觉顺序选择
- 跨 fallback font run 的统一 cluster 边界

---

## 8. Line Break

### 6.1 M1 基础

- 按宽度断行
- 空格断词

### 8.2 M7 完整

- Unicode Line Break Algorithm (UAX #14)
- CJK 断行规则
- 非断行字符

---

## 9. Font Fallback

Software 后端按 Unicode 标量为缺失字形选字体。已有字形保留在主族，后续按局部列表、应用级列表和系统回退查找。测量和绘制使用同一顺序与字形步进，补充平面字符仍对应原始的两个 UTF-16 单元。Windows 保留日文、CJK 和韩文脚本候选，并尝试 `Segoe UI Symbol` 与 `Segoe UI Emoji`。

配置方式

- 用可继承的 CSS `font-family` 为整棵窗口子树或局部控件设置顺序，例如 `font-family: 'Segoe UI', 'Segoe UI Symbol', 'Segoe UI Emoji', sans-serif;`。`Text.FontFamily` 等控件属性也接受 CSS 字体列表。
- 用 `FontManager.Instance.FromCss(...)` 或 `new Font("Segoe UI", 16) { FallbackFamilies = ["Segoe UI Symbol", "Segoe UI Emoji"] }` 构造绘图字体。`WithSize`、`WithWeight` 和 `WithStyle` 会保留局部列表。
- 在创建窗口之前用 `FontManager.Instance.DefaultFallbackFamilies = ["My Symbols", "Segoe UI Emoji"];` 配置应用级候选。自定义族可先用 `FontFace` 加载，再明确写入列表。自定义主族和私用区码位仅按显式设置的族查找，避免误用其他图标字体。

Win32 Software 已验证 `♡ ● ○ ■ □ ⚙ ≡ ▶` 以及 `🎵`（U+1F3B5）都有可绘制的字形。Software 使用单色灰度覆盖。颜色字形、ZWJ emoji 组合、变体选择符组合、仅有位图或彩色图层的码位，以及已安装候选字体中没有轮廓的码位，仍可能缺字或分开呈现。跨平台覆盖取决于可用字体。DirectWrite 和 Skia 的原生文本路径各自解析字体。

Vulkan、Godot 和 Direct2D 的回退文字路径也会把完整的 Unicode 标量交给同一字体回退逻辑。

---

## 10. BiDi（M7）

- Unicode BiDi Algorithm (UAX #9)
- 段落方向自动检测
- 嵌入方向覆盖

---

## 11. 与渲染集成

- `IRenderContext.DrawText(TextLayout, Point, Brush)`
- Software Backend：读取灰度 coverage，并直接混合到整数物理像素
- Vulkan Backend：将 coverage 上传为白色 RGB、coverage alpha 的 atlas 区域；glyph 周围使用透明白 padding，避免线性过滤产生暗边
- Direct2D Backend：DirectWrite snapshot 同时提供测量、换行、cluster、BiDi、命中、selection/caret 和 `DrawTextLayout`
- DirectWrite selection rect 会按同一视觉行的连续 cluster 合并，避免逐字符背景矩形在亚像素边界产生可见接缝
- Direct2D 暂不支持选项的回退路径才将 coverage 上传为 A8 bitmap，并继续按物理像素对齐 baseline
- Software 与 Vulkan 按逻辑 glyph advance 累计字符位置；DirectWrite 使用 shaped cluster advance，三者都保持逻辑 DPI 坐标
- Vulkan 普通 DPI 文本保持物理像素对齐的 glyph 原点和 bearing，使 atlas texel 与 framebuffer pixel 保持一对一映射
- Vulkan 旋转、斜切或额外缩放文本保留浮点 quad 与线性过滤，以支持任意变换

---

## 12. 字体清晰度约束

系统字体和 `FontFace` 优先使用共享轮廓栅格器。对于仅提供 PNG 位图的字形（如 Noto Color Emoji），共享路径按设备字号选择 `CBDT` 或 `sbix` 位图，将其透明度转为灰度掩码并用文字颜色绘制。空格保留字体给出的步进。旧版逐字绘制路径在缺少可用字形时仍可向 Windows GDI 或 Android 请求平台字形。Direct2D 的彩色字形继续由 DirectWrite 绘制。

已经抗锯齿的 coverage 不应在一对一显示时再次落在半像素位置，否则线性采样会把相邻 coverage 再平均一次，使笔画变软。为保持 Software/Vulkan 一致：

- 布局继续使用逻辑像素，glyph 按 `font.Size * DpiScale` 栅格化
- 普通 DPI 文本使用逻辑 advance 累计位置，并在每个 glyph 落点映射到 framebuffer 时舍入
- glyph bearing 和 coverage 使用物理字号栅格器结果，advance 不直接使用逐字符物理整数值
- atlas UV 使用 allocation 边界，不额外添加全局半 texel 偏移
- 不对整个共享 atlas 强制使用 nearest filter，以免降低 Bitmap 缩放质量
