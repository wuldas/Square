using System.Globalization;
using System.Buffers;
using Square.Rendering.Yoga;
using Square.Graphics;
using Square.Html;
using Square.UI;
using Square.UI.ElementApi;
using Square.Controls;
using static Square.Rendering.Yoga.YGConfigAPI;
using static Square.Rendering.Yoga.YGNodeAPI;
using static Square.Rendering.Yoga.YGNodeLayoutAPI;
using static Square.Rendering.Yoga.YGNodeStyleAPI;
using YogaNode = Square.Rendering.Yoga.Node;

namespace Square.Rendering;

/// <summary>显示模式（对齐 CSS <c>display</c> 子集）。</summary>
public enum DisplayMode
{
    Block,
    Flex,
    Grid,
    None,
    Table,
    InlineTable,
    TableRowGroup,
    TableHeaderGroup,
    TableFooterGroup,
    TableRow,
    TableCell,
    TableCaption
}

/// <summary>Flex 主轴方向（对齐 <c>flex-direction</c>）。</summary>
public enum FlexDirection { Row, Column, RowReverse, ColumnReverse }

/// <summary>主轴对齐（对齐 <c>justify-content</c> 子集）。</summary>
public enum JustifyContent { FlexStart, Center, FlexEnd, SpaceBetween, SpaceAround }

/// <summary>交叉轴对齐（对齐 <c>align-items</c> 子集）。</summary>
public enum AlignItems { Stretch, FlexStart, Center, FlexEnd }

/// <summary>CSS 盒尺寸计算方式。</summary>
public enum BoxSizing { BorderBox, ContentBox }

/// <summary>从 CSS 推导的布局样式快照。</summary>
public sealed class ComputedStyle
{
    /// <summary>显示模式。</summary>
    public DisplayMode Display { get; set; } = DisplayMode.Block;
    /// <summary>Flex 主轴方向。</summary>
    public FlexDirection FlexDirection { get; set; } = FlexDirection.Row;
    /// <summary>主轴对齐方式。</summary>
    public JustifyContent JustifyContent { get; set; } = JustifyContent.FlexStart;
    /// <summary>交叉轴对齐方式。</summary>
    public AlignItems AlignItems { get; set; } = AlignItems.Stretch;
    /// <summary>放大因子。</summary>
    public float FlexGrow { get; set; }
    /// <summary>收缩因子。</summary>
    public float FlexShrink { get; set; } = 1f;
    /// <summary>基准尺寸（NaN 表示自动）。</summary>
    public float FlexBasis { get; set; } = float.NaN;
    /// <summary>子项间距。</summary>
    public float Gap { get; set; }
    /// <summary>行间距。</summary>
    public float RowGap { get; set; }
    /// <summary>列间距。</summary>
    public float ColumnGap { get; set; }
    /// <summary>宽度（NaN 表示自动）。</summary>
    public float Width { get; set; } = float.NaN;
    /// <summary>高度（NaN 表示自动）。</summary>
    public float Height { get; set; } = float.NaN;
    /// <summary>四向内边距简写值。</summary>
    public float Padding { get; set; }
    /// <summary>左内边距。</summary>
    public float PaddingLeft { get; set; }
    /// <summary>上内边距。</summary>
    public float PaddingTop { get; set; }
    /// <summary>右内边距。</summary>
    public float PaddingRight { get; set; }
    /// <summary>下内边距。</summary>
    public float PaddingBottom { get; set; }
    /// <summary>四向外边距简写值。</summary>
    public float Margin { get; set; }
    /// <summary>左外边距。</summary>
    public float MarginLeft { get; set; }
    /// <summary>上外边距。</summary>
    public float MarginTop { get; set; }
    /// <summary>右外边距。</summary>
    public float MarginRight { get; set; }
    /// <summary>下外边距。</summary>
    public float MarginBottom { get; set; }
    /// <summary>盒尺寸计算方式。</summary>
    public BoxSizing BoxSizing { get; set; } = BoxSizing.BorderBox;
    /// <summary>Grid 列模板。</summary>
    public string GridTemplateColumns { get; set; } = "";
    /// <summary>Grid 行模板。</summary>
    public string GridTemplateRows { get; set; } = "";
    /// <summary>Grid 起始列号。</summary>
    public int GridColumn { get; set; } = 1;
    /// <summary>Grid 起始行号。</summary>
    public int GridRow { get; set; } = 1;
    /// <summary>Grid 列跨度。</summary>
    public int GridColumnSpan { get; set; } = 1;
    /// <summary>Grid 行跨度。</summary>
    public int GridRowSpan { get; set; } = 1;
    /// <summary>Grid 区域名称。</summary>
    public string GridArea { get; set; } = "";
}

/// <summary>
/// 布局引擎：Flex/Block 由内置的 Meta Yoga C# 移植计算；Grid 使用内置实现。
/// CSS 经 <see cref="Element.Style"/> 映射到 Yoga 样式或 Grid 算法。
/// </summary>
public sealed partial class LayoutEngine
{
    [ThreadStatic]
    private static int _layoutDepth;
    [ThreadStatic]
    private static float _viewportWidth;
    [ThreadStatic]
    private static float _viewportHeight;

    private readonly Config _yogaConfig;
    private readonly HashSet<Element> _pendingFixedElements = [];

    // ——— 保留式外部 Flex 缓存（plan step 3）———
    // 仅在 DesktopApplication.PrepareSession 显式 EnableRetainedFlexLayout() 后开启；
    // 默认 new LayoutEngine() 保持每次 BuildYogaTree 的临时 YogaSession/using 生命周期。
    private bool _retainFlexLayout;
    private readonly Dictionary<Element, FlexYogaCache> _flexCaches = new();
    // 滚动条 gutter 收敛快照：按引擎复用的候选字典，LIFO 深度对应 ArrangeCore 的嵌套递归，
    // 避免每次收敛 pass 分配新字典；仅在排列入口的最外层复位深度以自愈异常路径。
    private readonly List<Dictionary<Element, Size>> _gutterSnapshotPool = new();
    private int _gutterSnapshotDepth;

    /// <summary>为当前引擎开启保留式外部 Flex 缓存（内部 opt-in；由应用会话准备阶段调用）。</summary>
    internal void EnableRetainedFlexLayout() => _retainFlexLayout = true;

    /// <summary>释放全部保留缓存中的 Yoga 节点与元素映射（内部；由会话分离阶段调用）。</summary>
    internal void ClearCachedYoga()
    {
        foreach (var cache in _flexCaches.Values)
            cache.Dispose();
        _flexCaches.Clear();
        // 收敛快照字典即使比较后已清空，也一并复位，确保会话分离后不留任何元素引用。
        foreach (var snapshot in _gutterSnapshotPool)
            snapshot.Clear();
        _gutterSnapshotDepth = 0;
    }

    /// <summary>创建布局引擎实例。</summary>
    public LayoutEngine()
    {
        _yogaConfig = YGConfigNew();
        YGConfigSetUseWebDefaults(_yogaConfig, true);
    }

    /// <summary>返回已布局元素的真实 content/padding/border/margin 四层几何。</summary>
    internal LayoutBoxModel? GetInspectionBoxModel(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var parentSize = element.Parent is { } parent
            ? GetInspectionBoxModel(parent)?.Content.Size ?? parent.Geometry.Size
            : element.Geometry.Size;
        if (!CanProveInspectionEdges(element)) return null;
        var box = ResolveCssBox(element, parentSize.Width, parentSize.Height);
        var border = element.Geometry;
        var padding = Inset(border, box.BorderLeft, box.BorderTop, box.BorderRight, box.BorderBottom);
        var content = Inset(padding, box.PaddingLeft, box.PaddingTop, box.PaddingRight, box.PaddingBottom);
        var margin = new Rect(
            border.X - box.MarginLeft,
            border.Y - box.MarginTop,
            border.Width + box.MarginLeft + box.MarginRight,
            border.Height + box.MarginTop + box.MarginBottom);
        return new LayoutBoxModel(content, padding, border, margin);
    }

    private static bool CanProveInspectionEdges(Element element)
    {
        foreach (var property in new[]
                 {
                     "padding", "padding-top", "padding-right", "padding-bottom", "padding-left",
                     "border-width", "border-top-width", "border-right-width", "border-bottom-width", "border-left-width",
                     "margin", "margin-top", "margin-right", "margin-bottom", "margin-left"
                 })
        {
            var value = element.Style.Get(property);
            if (value == null) continue;
            foreach (var token in value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (token.Equals("auto", StringComparison.OrdinalIgnoreCase) || token.EndsWith('%'))
                    return false;
            }
        }
        return true;
    }

    /// <summary>测量元素在给定可用尺寸下的期望尺寸。</summary>
    public void Measure(Element element, Size availableSize)
    {
        var outermost = _layoutDepth++ == 0;
        if (outermost)
        {
            _viewportWidth = availableSize.Width;
            _viewportHeight = availableSize.Height;
            _pendingFixedElements.Clear();
        }
        try
        {
            MeasureCore(element, availableSize);
        }
        finally
        {
            _layoutDepth--;
            if (outermost)
            {
                _gutterSnapshotDepth = 0;
                if (_retainFlexLayout) SweepRetainedFlexCaches(element);
            }
        }
    }

    private void MeasureCore(Element element, Size availableSize)
    {
        var style = GetComputedStyle(element, availableSize.Width, availableSize.Height);
        if (!element.IsVisible || style.Display == DisplayMode.None)
        {
            element.ClearLayoutDirty();
            return;
        }

        if (style.Display == DisplayMode.Grid)
        {
            MeasureGrid(element, style, DeflateScrollbarGutter(availableSize, element.GetReservedScrollbarGutter()));
            element.ClearLayoutDirty();
            return;
        }

        if (IsTableRoot(style.Display))
        {
            new TableLayoutEngine(this).Measure(element, availableSize, element.GetReservedScrollbarGutter());
            element.ClearLayoutDirty();
            return;
        }

        if (UsesCssNormalFlow(element))
        {
            MeasureCssNormalFlow(element, availableSize);
            ClearDirtyRecursive(element);
            return;
        }

        // Flex / Block：Yoga 一次计算
        using var session = BuildYogaTree(element, availableSize.Width, availableSize.Height);
        element.ClearLayoutDirty();
        foreach (var child in element.Children)
            ClearDirtyRecursive(child);
    }

    /// <summary>按最终矩形排列元素及其子树。</summary>
    public void Arrange(Element element, Rect finalRect)
    {
        var outermost = _layoutDepth++ == 0;
        if (outermost)
        {
            _viewportWidth = finalRect.Width;
            _viewportHeight = finalRect.Height;
        }
        try
        {
            ArrangeCore(element, finalRect);
        }
        finally
        {
            _layoutDepth--;
            if (outermost)
            {
                LayoutPendingFixedElements();
                _gutterSnapshotDepth = 0;
                if (_retainFlexLayout) SweepRetainedFlexCaches(element);
            }
        }
    }

    /// <summary>
    /// 按视口布局 Yoga 路径中跳过的 fixed 元素。CSS normal flow 在自身计划里处理 fixed；
    /// 这里复用同一套绝对定位代码，避免 flex 容器中的 fixed 弹层/遮罩塌缩为 0×0。
    /// </summary>
    private void LayoutPendingFixedElements()
    {
        if (_pendingFixedElements.Count == 0) return;
        var viewport = new Rect(0, 0, Math.Max(0, _viewportWidth), Math.Max(0, _viewportHeight));
        foreach (var fixedElement in _pendingFixedElements)
        {
            if (!fixedElement.IsVisible) continue;
            var plan = new CssLayoutPlan();
            plan.FixedRoots.Add(fixedElement);
            LayoutAbsolute(fixedElement, viewport, plan);
            foreach (var entry in plan.Entries)
                entry.Element.Arrange(entry.Bounds);
            foreach (var external in plan.ExternalLayouts)
                ArrangeCore(external.Element, external.Bounds);
            foreach (var fixedRoot in plan.FixedRoots)
                ElementLayoutStore.Get(fixedRoot).IsFixedRoot = true;
        }
        _pendingFixedElements.Clear();
    }

    private void ArrangeCore(Element element, Rect finalRect)
    {
        var style = GetComputedStyle(element, finalRect.Width, finalRect.Height);
        if (!element.IsVisible || style.Display == DisplayMode.None)
        {
            element.Arrange(finalRect);
            return;
        }

        if (style.Display == DisplayMode.Grid)
        {
            var gridGutter = element.GetReservedScrollbarGutter();
            for (var pass = 0; pass < 4; pass++)
            {
                var inner = Inset(finalRect, style.PaddingLeft, style.PaddingTop, style.PaddingRight, style.PaddingBottom);
                inner = DeflateScrollbarGutter(inner, element);
                ArrangeGrid(element, style, inner);
                element.Arrange(finalRect);
                UpdateScrollContentSize(element, finalRect);
                var nextGutter = element.GetReservedScrollbarGutter();
                if (nextGutter.Equals(gridGutter)) break;
                gridGutter = nextGutter;
            }
            ClearDirtyRecursive(element);
            return;
        }

        if (IsTableRoot(style.Display))
        {
            var tableGutter = element.GetReservedScrollbarGutter();
            for (var pass = 0; pass < 4; pass++)
            {
                new TableLayoutEngine(this).Arrange(element, finalRect, tableGutter);
                UpdateScrollContentSize(element, finalRect);
                var nextGutter = element.GetReservedScrollbarGutter();
                if (nextGutter.Equals(tableGutter)) break;
                tableGutter = nextGutter;
            }
            ClearDirtyRecursive(element);
            return;
        }

        if (UsesCssNormalFlow(element))
        {
            for (var pass = 0; pass < 4; pass++)
            {
                var gutterSnapshot = CaptureReservedScrollbarGutters(element);
                ArrangeCssNormalFlow(element, finalRect);
                if (ReservedScrollbarGuttersEqual(gutterSnapshot)) break;
            }
            ArrangePopupSubtrees(element);
            ClearDirtyRecursive(element);
            return;
        }

        ArrangeYogaRoot(element, finalRect);
        ArrangePopupSubtrees(element);
        ClearDirtyRecursive(element);
    }

    /// <summary>在可用尺寸等于最终尺寸时复用同一棵 Yoga 树完成测量和排列。</summary>
    public void MeasureAndArrange(Element element, Size availableSize)
        => MeasureAndArrange(element, new Rect(0, 0, availableSize.Width, availableSize.Height));

    /// <summary>
    /// 组合布局入口：一次完成测量与排列，根及全部后代以 <paramref name="finalRect"/> 的
    /// X/Y 为绝对原点（与 <see cref="Arrange(Element, Rect)"/> 的最终矩形语义一致）。
    /// </summary>
    internal void MeasureAndArrange(Element element, Rect finalRect)
    {
        var outermost = _layoutDepth++ == 0;
        if (outermost)
        {
            _viewportWidth = finalRect.Width;
            _viewportHeight = finalRect.Height;
            _pendingFixedElements.Clear();
        }

        try
        {
            var style = GetComputedStyle(element, finalRect.Width, finalRect.Height);
            if (!element.IsVisible || style.Display == DisplayMode.None)
            {
                element.ClearLayoutDirty();
                element.Arrange(new Rect(finalRect.X, finalRect.Y, 0, 0));
                return;
            }

            if (outermost && _retainFlexLayout && element.PendingLayoutDirtyKind == LayoutDirtyKind.FlexOverlay &&
                element.Geometry == finalRect)
            {
                ArrangePopupSubtrees(element, dirtyOnly: true);
                ClearDirtyRecursive(element);
                return;
            }

            if (style.Display == DisplayMode.Grid)
            {
                var gridGutter = element.GetReservedScrollbarGutter();
                for (var pass = 0; pass < 4; pass++)
                {
                    MeasureGrid(element, style, DeflateScrollbarGutter(finalRect.Size, gridGutter));
                    var inner = Inset(finalRect, style.PaddingLeft, style.PaddingTop, style.PaddingRight, style.PaddingBottom);
                    ArrangeGrid(element, style, DeflateScrollbarGutter(inner, element));
                    element.Arrange(finalRect);
                    UpdateScrollContentSize(element, finalRect);
                    var nextGutter = element.GetReservedScrollbarGutter();
                    if (nextGutter.Equals(gridGutter)) break;
                    gridGutter = nextGutter;
                }
                ClearDirtyRecursive(element);
                return;
            }

            if (IsTableRoot(style.Display))
            {
                var tableLayout = new TableLayoutEngine(this);
                var tableGutter = element.GetReservedScrollbarGutter();
                for (var pass = 0; pass < 4; pass++)
                {
                    tableLayout.Measure(element, finalRect.Size, tableGutter);
                    tableLayout.Arrange(element, finalRect, tableGutter);
                    UpdateScrollContentSize(element, finalRect);
                    var nextGutter = element.GetReservedScrollbarGutter();
                    if (nextGutter.Equals(tableGutter)) break;
                    tableGutter = nextGutter;
                }
                ClearDirtyRecursive(element);
                return;
            }

            if (UsesCssNormalFlow(element))
            {
                // ArrangeCssNormalFlow 在最终 Rect 上构建唯一 plan，测量与期望尺寸在同一次
                // 构建中完成并写入 CssDesiredSize；独立的 MeasureCssNormalFlow 预测量只会被
                // 随后的 arrange 结果覆盖，这里不再重复建 plan。
                for (var pass = 0; pass < 4; pass++)
                {
                    var gutterSnapshot = CaptureReservedScrollbarGutters(element);
                    ArrangeCssNormalFlow(element, finalRect);
                    if (ReservedScrollbarGuttersEqual(gutterSnapshot)) break;
                }
                ArrangePopupSubtrees(element);
                ClearDirtyRecursive(element);
                return;
            }

            ArrangeYogaRoot(element, finalRect);
            ArrangePopupSubtrees(element);
            ClearDirtyRecursive(element);
        }
        finally
        {
            _layoutDepth--;
            if (outermost)
            {
                LayoutPendingFixedElements();
                _gutterSnapshotDepth = 0;
                if (_retainFlexLayout) SweepRetainedFlexCaches(element);
            }
        }
    }

    // ——— Yoga Flex/Block ———

    private YogaSession BuildYogaTree(Element root, float width, float height)
    {
        var session = new YogaSession();
        BuildYogaSession(session, root, width, height);
        return session;
    }

    /// <summary>
    /// 在 <paramref name="session"/> 内为 <paramref name="root"/> 建立 Yoga 子树并执行一次
    /// calculate。临时路径与保留缓存的重建共用此入口。
    /// </summary>
    private void BuildYogaSession(YogaSession session, Element root, float width, float height, FlexYogaCache? retained = null)
    {
        var rootFontSize = GetRootFontSize(root);
        var yogaRoot = CreateYogaSubtree(root, retained, width, height, rootFontSize, layoutParent: null);
        session.Root = yogaRoot;
        if (retained != null) retained.NaturalRootHeightStyle = YGNodeStyleGetHeight(yogaRoot);

        if (!float.IsNaN(width) && !float.IsInfinity(width) && width >= 0)
            YGNodeStyleSetWidth(yogaRoot, width);
        if (!float.IsNaN(height) && !float.IsInfinity(height) && height >= 0)
            YGNodeStyleSetHeight(yogaRoot, height);

        YGNodeCalculateLayout(
            yogaRoot,
            float.IsNaN(width) || float.IsInfinity(width) ? float.NaN : width,
            float.IsNaN(height) || float.IsInfinity(height) ? float.NaN : height,
            YGDirection.LTR);
    }

    private YogaNode CreateYogaSubtree(
        Element element, FlexYogaCache? retained, float parentW, float parentH, float rem, Element? layoutParent)
    {
        if (element is ILayoutPreparingElement preparing)
            preparing.PrepareLayout(new Size(parentW, parentH));

        var node = YGNodeNewWithConfig(_yogaConfig);
        YGNodeSetContext(node, element);

        var em = GetFontSize(element);
        // 保留缓存重建时记录每节点构建上下文，宽度原位更新需要以相同父尺寸重解析 px 声明。
        if (retained != null)
        {
            retained.Nodes.Add(element, node);
            retained.BuildContext.Add(element, (parentW, parentH, em, rem));
        }
        var display = element.Style.Get("display")?.Trim();

        if (string.Equals(display, "none", StringComparison.OrdinalIgnoreCase))
        {
            YGNodeStyleSetDisplay(node, YGDisplay.None);
            return node;
        }

        if (CanUseTemplateRootAsFlexItem(element, layoutParent, out var templateRoot))
        {
            YGNodeStyleSetDisplay(node, YGDisplay.Contents);
            var rootNode = CreateYogaSubtree(templateRoot, retained, parentW, parentH, rem, layoutParent);
            YGNodeInsertChild(node, rootNode, 0);
            return node;
        }

        if (string.Equals(display, "grid", StringComparison.OrdinalIgnoreCase))
        {
            // Grid 子树：作为叶子，用内置 Grid 引擎在 measure 中排版
            YGNodeStyleSetDisplay(node, YGDisplay.Flex);
            YGNodeStyleSetFlexDirection(node, YGFlexDirection.Column);
            ApplyBoxModel(element, node, parentW, parentH, em, rem, layoutParent == null);
            YGNodeSetMeasureFunc(node, GridHostMeasureCallback);
            return node;
        }

        if (IsTableRoot(ParseDisplayMode(display)))
        {
            YGNodeStyleSetDisplay(node, YGDisplay.Flex);
            YGNodeStyleSetFlexDirection(node, YGFlexDirection.Column);
            ApplyBoxModel(element, node, parentW, parentH, em, rem, layoutParent == null);
            YGNodeSetMeasureFunc(node, TableHostMeasureCallback);
            return node;
        }

        if (element is HTMLElement { HasDirectTextContent: true, AcceptsDirectTextContent: true } &&
            UsesCssNormalFlow(element))
        {
            // DOM Text only exists in the CSS line engine: the host becomes a measure leaf and
            // ArrangeCore runs the normal-flow pass at arrange time (see ApplyYogaLayout).
            // No intrinsic min sizes: block hosts must keep wrapping at the stretched width.
            // The host is still a regular box of its parent: flex item sizing, border, position
            // and overflow must match sibling nodes, or row items fall back to their intrinsic
            // text width instead of honoring flex-grow/flex-basis.
            YGNodeStyleSetDisplay(node, YGDisplay.Flex);
            YGNodeStyleSetFlexDirection(node, YGFlexDirection.Column);
            ApplyFlexItem(element, node, layoutParent, parentW, parentH, em, rem);
            ApplyDirectionAndAspectRatio(element, node);
            ApplyBoxModel(element, node, parentW, parentH, em, rem, layoutParent == null);
            ApplyBorder(element, node, parentW, parentH, em, rem);
            ApplyPosition(element, node, parentW, parentH, em, rem);
            ApplyOverflow(element, node);
            YGNodeSetMeasureFunc(node, LeafMeasureCallback);
            return node;
        }

        if (string.Equals(display, "flex", StringComparison.OrdinalIgnoreCase))
        {
            YGNodeStyleSetDisplay(node, YGDisplay.Flex);
            ApplyFlexContainer(element, node);
        }
        else
        {
            // block → column flex
            YGNodeStyleSetDisplay(node, YGDisplay.Flex);
            YGNodeStyleSetFlexDirection(node, YGFlexDirection.Column);
            YGNodeStyleSetAlignItems(node, YGAlign.Stretch);
            YGNodeStyleSetJustifyContent(node, YGJustify.FlexStart);
        }

        ApplyFlexItem(element, node, layoutParent, parentW, parentH, em, rem);
        ApplyDirectionAndAspectRatio(element, node);
        ApplyBoxModel(element, node, parentW, parentH, em, rem, layoutParent == null);
        ApplyBorder(element, node, parentW, parentH, em, rem);
        ApplyGap(element, node, parentW, parentH, em, rem);
        ApplyPosition(element, node, parentW, parentH, em, rem);
        ApplyOverflow(element, node);

        var (visibleChildren, visibleCount) = RentVisibleChildren(element);
        if (element is Square.UI.Svg.SVGSVGElement) visibleCount = 0;
        try
        {
            if (visibleCount == 0)
            {
                YGNodeSetMeasureFunc(node, LeafMeasureCallback);
                if (element is Square.Controls.Text or Link)
                    YGNodeSetBaselineFunc(node, TextBaselineCallback);
            }
            else
            {
                var refW = ResolveRefSize(element.Style.Get("width"), parentW, parentH, em, rem, parentW);
                var refH = ResolveRefSize(element.Style.Get("height"), parentW, parentH, em, rem, parentH);
                uint i = 0;
                for (var j = 0; j < visibleCount; j++)
                {
                    var child = visibleChildren[j];
                    if (child is IPopupElement { IsLayoutOverlay: true }) continue;
                    // fixed 子元素不参与文档流：测量阶段先登记，排列完成后按视口独立布局，
                    // 与 CSS normal flow 的 fixedPositioned 处理保持一致。
                    if (child.IsFixedPositioned())
                    {
                        _pendingFixedElements.Add(child);
                        continue;
                    }
                    if (ElementLayoutStore.TryGet(child, out var childLayout) && childLayout.IsFixedRoot)
                        childLayout.IsFixedRoot = false;
                    var childNode = CreateYogaSubtree(child, retained, refW, refH, rem, element);
                    if (element.IsScrollContainer())
                    {
                        var itemNode = YGNodeStyleGetDisplay(childNode) == YGDisplay.Contents
                            ? YGNodeGetChild(childNode, 0)!
                            : childNode;
                        if (YGNodeGetContext(itemNode) is Element item && item.Style.Get("flex-shrink") == null)
                            YGNodeStyleSetFlexShrink(itemNode, 0);
                    }
                    YGNodeInsertChild(node, childNode, i++);
                }
            }
        }
        finally
        {
            ReturnVisibleChildren(visibleChildren);
        }
        ApplyIntrinsicLeafMinSize(element, node, layoutParent);
        ApplyIntrinsicRowItemSize(element, node, layoutParent);

        return node;
    }

    private static bool CanUseTemplateRootAsFlexItem(Element element, Element? layoutParent, out Element templateRoot)
    {
        templateRoot = null!;
        if (!element.HasGeneratedTemplateBox || layoutParent == null || CssKeyword(layoutParent, "display") != "flex" ||
            element.Children.Count != 1 || element.VisualSidecars.Count != 0 || element is ILayoutPreparingElement)
            return false;

        var root = element.Children[0];
        if (!root.IsVisible || !root.IsCssDisplayed() || root.IsFixedPositioned() ||
            CssKeyword(root, "position") == "absolute" || root is IPopupElement { IsLayoutOverlay: true })
            return false;

        var grow = root.Style.Get("flex-grow");
        if (grow == null)
        {
            var flex = root.Style.Get("flex")?.Trim();
            grow = string.Equals(flex, "auto", StringComparison.OrdinalIgnoreCase)
                ? "1"
                : flex?.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        }
        if (!float.TryParse(grow, NumberStyles.Float, CultureInfo.InvariantCulture, out var factor) || !(factor > 0))
            return false;

        // Keep an independently styled host box. Paint/composite styles can still use the root's
        // bounds, and inherited CSS and events keep the original element-tree parent.
        foreach (var property in element.Style.GetAll().Keys)
            if ((StyleInvalidation.ForProperty(property) & ElementInvalidation.Layout) != 0)
                return false;

        templateRoot = root;
        return true;
    }

    private static void ApplyIntrinsicRowItemSize(Element element, YogaNode node, Element? layoutParent)
    {
        if (!element.HasCustomMeasure || element is Square.Controls.Button ||
            element.Style.Get("width") != null || layoutParent == null) return;
        if (!string.Equals(layoutParent.Style.Get("flex-direction")?.Trim(), "row", StringComparison.OrdinalIgnoreCase)) return;
        foreach (var child in element.Children)
        {
            if (child.IsVisible && !string.Equals(child.Style.Get("position")?.Trim(), "absolute", StringComparison.OrdinalIgnoreCase))
                return;
        }

        var measured = element.Measure(new Size(float.MaxValue, float.MaxValue));
        if (IsFiniteLayoutSize(measured.Width)) YGNodeStyleSetWidth(node, measured.Width);
    }

    private static void ApplyIntrinsicLeafMinSize(Element element, YogaNode node, Element? layoutParent)
    {
        if (!element.HasCustomMeasure) return;

        var measured = element.Measure(new Size(float.MaxValue, float.MaxValue));
        var preservesIntrinsicWidth = element is not Square.Controls.Text || IsDirectRowItem(layoutParent);
        if (preservesIntrinsicWidth && element.Style.Get("min-width") == null &&
            element.Style.Get("width") == null && IsFiniteLayoutSize(measured.Width))
            YGNodeStyleSetMinWidth(node, measured.Width);
        if (element.Style.Get("min-height") == null && element.Style.Get("height") == null && IsFiniteLayoutSize(measured.Height))
            YGNodeStyleSetMinHeight(node, measured.Height);
    }

    private static bool IsDirectRowItem(Element? layoutParent) =>
        layoutParent != null && CssKeyword(layoutParent, "flex-direction") is "row" or "row-reverse";

    private static bool IsFiniteLayoutSize(float value) =>
        !float.IsNaN(value) && !float.IsInfinity(value) && value >= 0 && value < 1_000_000f;

    private static YGSize LeafMeasureCallback(
        YogaNode node, float availableWidth, MeasureMode widthMode,
        float availableHeight, MeasureMode heightMode)
    {
        var element = YGNodeGetContext(node) as Element;
        if (element == null) return new YGSize { Width = 0, Height = 0 };

        var availW = widthMode == MeasureMode.Undefined ? float.MaxValue : Math.Max(0, availableWidth);
        var availH = heightMode == MeasureMode.Undefined ? float.MaxValue : Math.Max(0, availableHeight);
        var measured = element.Measure(new Size(availW, availH));

        // float.MaxValue stands for an unconstrained axis in Element.Measure. Returning that
        // same sentinel does not give Yoga a usable intrinsic base size (e.g. a fill-width track).
        var w = measured.Width == float.MaxValue ? 0 : measured.Width;
        var h = measured.Height == float.MaxValue ? 0 : measured.Height;
        if (widthMode == MeasureMode.Exactly) w = availableWidth;
        else if (widthMode == MeasureMode.AtMost) w = Math.Min(w, availableWidth);
        if (heightMode == MeasureMode.Exactly) h = availableHeight;
        else if (heightMode == MeasureMode.AtMost) h = Math.Min(h, availableHeight);

        return new YGSize
        {
            Width = Sanitize(w),
            Height = Sanitize(h)
        };
    }

    // Text and Link paint from the first line's baseline, including when a run wraps.
    private static float TextBaselineCallback(YogaNode node, float width, float height)
    {
        var element = (Element)YGNodeGetContext(node)!;
        var defaultSize = element is Square.Controls.Text text ? text.FontSize : ((Link)element).FontSize;
        var font = ControlDrawing.ResolveFont(element, defaultSize);
        return TextMetrics.GetBaselineOffset(font, ControlDrawing.GetStyledLineHeight(element, font.Size));
    }

    private YGSize GridHostMeasureCallback(
        YogaNode node, float availableWidth, MeasureMode widthMode,
        float availableHeight, MeasureMode heightMode)
    {
        var element = YGNodeGetContext(node) as Element;
        if (element == null) return new YGSize { Width = 0, Height = 0 };

        var w = widthMode == MeasureMode.Undefined ? 0 : availableWidth;
        var h = heightMode == MeasureMode.Undefined ? 0 : availableHeight;
        if (widthMode == MeasureMode.Undefined || heightMode == MeasureMode.Undefined)
        {
            // 尽量给出合理默认
            if (widthMode == MeasureMode.Undefined) w = 0;
            if (heightMode == MeasureMode.Undefined) h = 0;
        }

        var style = GetComputedStyle(element, w, h);
        MeasureGrid(element, style, new Size(
            widthMode == MeasureMode.Undefined ? float.MaxValue : w,
            heightMode == MeasureMode.Undefined ? float.MaxValue : h));

        // 用子项排布估算占位尺寸
        return new YGSize
        {
            Width = widthMode == MeasureMode.Exactly ? availableWidth : Sanitize(w),
            Height = heightMode == MeasureMode.Exactly ? availableHeight : Sanitize(h)
        };
    }

    private YGSize TableHostMeasureCallback(
        YogaNode node, float availableWidth, MeasureMode widthMode,
        float availableHeight, MeasureMode heightMode)
    {
        var element = YGNodeGetContext(node) as Element;
        if (element == null) return new YGSize { Width = 0, Height = 0 };

        var available = new Size(
            widthMode == MeasureMode.Undefined ? float.PositiveInfinity : Math.Max(0, availableWidth),
            heightMode == MeasureMode.Undefined ? float.PositiveInfinity : Math.Max(0, availableHeight));
        var measured = new TableLayoutEngine(this).Measure(element, available);
        return new YGSize
        {
            Width = widthMode == MeasureMode.Exactly ? availableWidth :
                widthMode == MeasureMode.AtMost ? Math.Min(measured.Width, availableWidth) : measured.Width,
            Height = heightMode == MeasureMode.Exactly ? availableHeight :
                heightMode == MeasureMode.AtMost ? Math.Min(measured.Height, availableHeight) : measured.Height
        };
    }

    /// <summary>
    /// Whether the element must run the CSS line engine at arrange because it carries DOM Text
    /// (Yoga cannot see text nodes). Used by the Yoga apply pass and the table engine to
    /// delegate those hosts to the normal-flow layout.
    /// </summary>
    internal bool ArrangesAsCssNormalFlow(Element element) =>
        element is HTMLElement { HasDirectTextContent: true, AcceptsDirectTextContent: true } &&
        UsesCssNormalFlow(element);

    private void ApplyYogaLayout(Element element, YogaNode yoga, float parentAbsX, float parentAbsY)
    {
        if (YGNodeStyleGetDisplay(yoga) == YGDisplay.Contents && YGNodeGetChild(yoga, 0) is { } rootNode &&
            YGNodeGetContext(rootNode) is Element templateRoot)
        {
            ApplyYogaLayout(templateRoot, rootNode, parentAbsX, parentAbsY);
            element.Arrange(templateRoot.Geometry);
            return;
        }

        var left = YGNodeLayoutGetLeft(yoga);
        var top = YGNodeLayoutGetTop(yoga);
        var width = YGNodeLayoutGetWidth(yoga);
        var height = YGNodeLayoutGetHeight(yoga);
        var absX = parentAbsX + left;
        var absY = parentAbsY + top;
        var rect = new Rect(absX, absY, width, height);

        var display = element.Style.Get("display")?.Trim();
        if (string.Equals(display, "grid", StringComparison.OrdinalIgnoreCase))
        {
            var style = GetComputedStyle(element, width, height);
            var inner = Inset(rect, style.PaddingLeft, style.PaddingTop, style.PaddingRight, style.PaddingBottom);
            ArrangeGrid(element, style, DeflateScrollbarGutter(inner, element));
            element.Arrange(rect);
            UpdateScrollContentSize(element, rect);
            return;
        }

        if (IsTableRoot(ParseDisplayMode(display)))
        {
            new TableLayoutEngine(this).Arrange(element, rect, element.GetReservedScrollbarGutter());
            UpdateScrollContentSize(element, rect);
            return;
        }

        if (ArrangesAsCssNormalFlow(element))
        {
            // DOM Text hosts run their CSS line layout here; their children are not Yoga nodes.
            ArrangeCore(element, rect);
            UpdateScrollContentSize(element, rect);
            return;
        }

        element.Arrange(rect);

        var (visibleChildren, visibleCount) = RentVisibleChildren(element);
        try
        {
            var count = (int)YGNodeGetChildCount(yoga);
            var yogaIndex = 0;
            for (var i = 0; i < visibleCount && yogaIndex < count; i++)
            {
                if (visibleChildren[i] is IPopupElement { IsLayoutOverlay: true } ||
                    visibleChildren[i].IsFixedPositioned()) continue;
                var childYoga = YGNodeGetChild(yoga, (nuint) yogaIndex++);
                if (childYoga != null)
                    ApplyYogaLayout(visibleChildren[i], childYoga, absX, absY);
            }
        }
        finally
        {
            ReturnVisibleChildren(visibleChildren);
        }
        UpdateScrollContentSize(element, rect);
    }

    // ——— 滚动条 gutter 收敛快照 ———
    //
    // 快照覆盖全部节点（与旧实现同等的检测力），但只为“当前”滚动条候选
    // （display 允许滚动条布局且至少一条 overflow 轴为 auto/scroll，由
    // Element.HasScrollbarGutterPotential 给出）计算 scrollbar metrics，其余节点按
    // 零 gutter 记录与比较——候选资格在捕获与比较时各自重新求值，不假定单次排列内
    // 样式不变：自定义 Measure/ILayoutPreparingElement 回调在排列中途改变
    // display/overflow 时，该节点会从 default 变为真实 gutter（或反向），比较必然
    // 失配并触发下一 pass 重新捕获。字典按引擎复用、按嵌套深度 LIFO 出栈，比较结束后
    // 立即清空，避免快照在两帧之间根引用元素树。
    private static bool IsScrollbarGutterCandidate(Element element) =>
        element.HasScrollbarGutterPotential;

    private static Size ResolveStampGutter(Element element) =>
        IsScrollbarGutterCandidate(element) ? element.GetReservedScrollbarGutter() : default;

    private Dictionary<Element, Size> CaptureReservedScrollbarGutters(Element element)
    {
        if (_gutterSnapshotDepth == _gutterSnapshotPool.Count)
            _gutterSnapshotPool.Add(new Dictionary<Element, Size>());
        var snapshot = _gutterSnapshotPool[_gutterSnapshotDepth++];
        snapshot.Clear();
        Capture(element, snapshot);
        return snapshot;

        static void Capture(Element current, Dictionary<Element, Size> target)
        {
            target[current] = ResolveStampGutter(current);
            foreach (var child in current.Children)
                Capture(child, target);
        }
    }

    private bool ReservedScrollbarGuttersEqual(Dictionary<Element, Size> snapshot)
    {
        var equal = true;
        foreach (var pair in snapshot)
        {
            if (ResolveStampGutter(pair.Key).Equals(pair.Value)) continue;
            equal = false;
            break;
        }

        snapshot.Clear();
        _gutterSnapshotDepth--;
        return equal;
    }

    private void ArrangePopupSubtrees(Element element, bool dirtyOnly = false)
    {
        foreach (var child in element.Children)
        {
            if (dirtyOnly && !child.IsLayoutDirty) continue;
            if (child is IPopupElement { IsLayoutOverlay: true })
            {
                var measured = child.Measure(new Size(float.MaxValue, float.MaxValue));
                var width = ResolvePopupDimension(child.Style.Get("width"), measured.Width);
                var height = ResolvePopupDimension(child.Style.Get("height"), measured.Height);
                for (var pass = 0; pass < 4; pass++)
                {
                    var gutterSnapshot = CaptureReservedScrollbarGutters(child);
                    using var session = BuildYogaTree(child, width, height);
                    ApplyYogaLayout(child, session.Root, 0, 0);
                    if (ReservedScrollbarGuttersEqual(gutterSnapshot)) break;
                }
                ArrangePopupSubtrees(child);
            }
            else ArrangePopupSubtrees(child, dirtyOnly);
        }
    }

    private static float ResolvePopupDimension(string? value, float measured)
    {
        if (TryParsePoints(value, float.MaxValue, float.MaxValue, 16, 16, out var points)) return points;
        return IsFiniteLayoutSize(measured) ? measured : 0;
    }

    // ——— 保留式外部 Flex 缓存 ———
    //
    // 缓存以外部 CSS flex 根（display:flex 且进入 Yoga 排列分支的元素）为键，持有整棵
    // Yoga 树、每节点修订戳与上下文快照。自然测高（LayoutBlock）与绝对排列（Yoga 分支）
    // 共用同一会话：约束与修订戳未变化时零 Yoga 工作复用；仅 Rect 原点变化时只重放
    // 绝对坐标；宽度点数变化（LayoutDirtyKind.WidthPoints 且叶子形态合格）在旧节点上
    // 原位写宽度后统一一次 calculate；其余一切（结构、可见性、字体/rem/viewport、
    // gutters、min/max、声明移除、未知上下文）保守整棵重建，绝不遗留旧样式字段。
    // 固定/绝对/popup/网格/表格/文本路径保持既有临时路径。

    private void ArrangeYogaRoot(Element element, Rect finalRect)
    {
        if (IsRetainedFlexRoot(element))
        {
            var cache = ObtainRetainedFlexCache(element);
            for (var pass = 0; pass < 4; pass++)
            {
                var action = ClassifyRetainedFlex(cache, element, finalRect.Width, out var widthChanges);
                if (action == RetainedFlexAction.UpToDate && IsRetainedFlexApplyCurrent(cache, finalRect))
                {
                    // 稳态：分类证明全部承载输入（修订戳/结构/候选 gutter/字体 rem 视口上下文）
                    // 未变化，且几何已按同一 Rect 应用。本轮不会有任何 Yoga/几何工作，
                    // gutter 状态与上次收敛结果必然一致，整体跳过收敛快照遍历。
                    return;
                }
                var gutterSnapshot = CaptureReservedScrollbarGutters(element);
                switch (action)
                {
                    case RetainedFlexAction.Rebuild:
                        RebuildRetainedFlex(cache, element, finalRect.Width, finalRect.Height, heightExact: true);
                        break;
                    case RetainedFlexAction.UpdateWidths:
                        ApplyRetainedFlexWidthUpdates(cache, widthChanges!);
                        CalculateRetainedFlex(cache, element, finalRect.Width, finalRect.Height, heightExact: true);
                        RefreshRetainedFlexStamps(cache, element, captureContext: false);
                        break;
                    default:
                        // 仅约束/原点变化：约束未变时 Yoga 结果仍有效，只重放或重算一次。
                        if (!IsRetainedFlexConstraintsMatch(cache, finalRect))
                            CalculateRetainedFlex(cache, element, finalRect.Width, finalRect.Height, heightExact: true);
                        break;
                }
                ApplyRetainedFlexGeometry(cache, element, finalRect);
                if (ReservedScrollbarGuttersEqual(gutterSnapshot)) break;
            }
            return;
        }

        for (var pass = 0; pass < 4; pass++)
        {
            var gutterSnapshot = CaptureReservedScrollbarGutters(element);
            using var session = BuildYogaTree(element, finalRect.Width, finalRect.Height);
            ApplyYogaLayout(element, session.Root, finalRect.X, finalRect.Y);
            if (ReservedScrollbarGuttersEqual(gutterSnapshot)) break;
        }
    }

    /// <summary>约束宽高与上次 calculate 一致（含自然高度可复用为精确高的情形）。</summary>
    private static bool IsRetainedFlexConstraintsMatch(FlexYogaCache cache, Rect rect) =>
        cache.CalcWidth.Equals(rect.Width) &&
        (cache.CalcHeightExact && cache.CalcHeight.Equals(rect.Height) ||
         !cache.CalcHeightExact && cache.CanReuseNaturalAtExactHeight &&
         cache.NaturalHeightValid && cache.NaturalHeight.Equals(rect.Height));

    /// <summary>约束一致且缓存的 Yoga 布局结果已按同一 Rect 应用，无需任何工作。</summary>
    private static bool IsRetainedFlexApplyCurrent(FlexYogaCache cache, Rect rect) =>
        IsRetainedFlexConstraintsMatch(cache, rect) &&
        cache.ApplyValid && cache.AppliedRect.Equals(rect);

    private bool IsRetainedFlexRoot(Element element) =>
        _retainFlexLayout && ParseDisplayMode(element.Style.Get("display")) == DisplayMode.Flex;

    private FlexYogaCache ObtainRetainedFlexCache(Element element)
    {
        if (!_flexCaches.TryGetValue(element, out var cache))
        {
            cache = new FlexYogaCache();
            _flexCaches[element] = cache;
        }
        return cache;
    }

    /// <summary>自然测高入口：与 ArrangeCssNormalFlow 的外部排列共享缓存会话。</summary>
    private float MeasureRetainedFlexNaturalHeight(Element element, float width)
    {
        var cache = ObtainRetainedFlexCache(element);
        var action = ClassifyRetainedFlex(cache, element, width, out var widthChanges);
        switch (action)
        {
            case RetainedFlexAction.Rebuild:
                RebuildRetainedFlex(cache, element, width, float.NaN, heightExact: false);
                return cache.NaturalHeight;
            case RetainedFlexAction.UpdateWidths:
                ApplyRetainedFlexWidthUpdates(cache, widthChanges!);
                CalculateRetainedFlex(cache, element, width, float.NaN, heightExact: false);
                RefreshRetainedFlexStamps(cache, element, captureContext: false);
                return cache.NaturalHeight;
            default:
                if (cache.NaturalHeightValid && cache.NaturalWidth.Equals(width))
                    return cache.NaturalHeight;
                CalculateRetainedFlex(cache, element, width, float.NaN, heightExact: false);
                return cache.NaturalHeight;
        }
    }

    /// <summary>
    /// 校验缓存与当前修订戳/上下文，决定复用、宽度原位更新或整棵重建。
    /// 约束宽度变化同样触发重建：构建期的 content-box 百分比换算依赖当时的父尺寸，
    /// 与临时路径的每帧重建语义保持一致。
    /// </summary>
    private RetainedFlexAction ClassifyRetainedFlex(
        FlexYogaCache cache, Element root, float constraintWidth, out List<(Element Element, float Width)>? widthChanges)
    {
        widthChanges = null;
        if (cache.Session.Root == null || !cache.HasKnownMeasureContext)
            return RetainedFlexAction.Rebuild;
        if (!float.IsNaN(cache.CalcWidth) && !cache.CalcWidth.Equals(constraintWidth))
            return RetainedFlexAction.Rebuild;

        var rem = GetRootFontSize(root);
        var rootEm = GetFontSize(root);
        if (!cache.ViewportWidth.Equals(_viewportWidth) || !cache.ViewportHeight.Equals(_viewportHeight) ||
            !cache.RemFontSize.Equals(rem) || !cache.RootFontSize.Equals(rootEm) ||
            !cache.InheritedStyle.Equals(GetFlexInheritedStyle(root)))
            return RetainedFlexAction.Rebuild;

        var selfChanged = cache.WidthChanges;
        selfChanged.Clear();
        foreach (var pair in cache.Stamps)
        {
            var element = pair.Key;
            var stamp = pair.Value;
            if (element.StructureRevision != stamp.Structure)
                return RetainedFlexAction.Rebuild;
            // gutter 逐节点重新求值但不为非候选计算 metrics：非候选按零比较（其 gutter
            // 恒为零），候选资格在任何方向发生变化时（例如排列中途的回调改写样式），
            // 记录值与重新求值必然失配并保守重建。
            if (!ResolveStampGutter(element).Equals(stamp.ReservedGutter))
                return RetainedFlexAction.Rebuild;
            var self = element.SelfLayoutRevision;
            if (self == stamp.Self)
                continue;
            // 会话根节点的 Yoga 宽度由约束宽度接管（BuildYogaSession/CalculateRetainedFlex
            // 强制覆盖其声明宽度），原位写入声明值会与 CalcWidth 追踪脱钩，必须整棵重建。
            if (ReferenceEquals(element, root))
                return RetainedFlexAction.Rebuild;
            if (element.PendingLayoutDirtyKind != LayoutDirtyKind.WidthPoints ||
                !CanUpdateYogaWidthInPlace(element) ||
                !TryGetPointWidth(element, out var width) ||
                !cache.WidthPaddingAdjust.TryGetValue(element, out var paddingAdjust))
                return RetainedFlexAction.Rebuild;
            selfChanged.Add((element, width + paddingAdjust));
        }

        if (selfChanged.Count == 0)
        {
            // 无自身变化戳：任何子树戳差异都意味着一个不在映射内的后代（不可见子树）
            // 发生了变化——它对当前可见布局无影响，但为保守起见整棵重建。
            foreach (var pair in cache.Stamps)
                if (pair.Value.Subtree != pair.Key.SubtreeLayoutRevision)
                    return RetainedFlexAction.Rebuild;
            return RetainedFlexAction.UpToDate;
        }

        // 子树戳差异必须能被某个已变化的宽度叶子解释（祖先脏传播短路也会更新父子戳）；
        // 无法解释的差异说明映射外后代变化，保守重建。
        var affected = cache.WidthAffectedNodes;
        affected.Clear();
        foreach (var (changed, _) in selfChanged)
            for (Element? current = changed; current != null; current = current.Parent ?? current.VisualParent)
                if (!affected.Add(current)) break;
        foreach (var pair in cache.Stamps)
        {
            if (pair.Value.Subtree == pair.Key.SubtreeLayoutRevision)
                continue;
            if (!affected.Contains(pair.Key))
                return RetainedFlexAction.Rebuild;
        }
        widthChanges = selfChanged;
        return RetainedFlexAction.UpdateWidths;
    }

    /// <summary>
    /// 宽度原位更新：同一网格全部变化叶子先写完，再由调用方统一执行一次 calculate。
    /// 内容盒 padding 修正使用构建期捕获的值（padding 变化本身会触发重建）。
    /// </summary>
    private static void ApplyRetainedFlexWidthUpdates(FlexYogaCache cache, List<(Element Element, float Width)> changes)
    {
        foreach (var (element, width) in changes)
            YGNodeStyleSetWidth(cache.Nodes[element], width);
    }

    private void RebuildRetainedFlex(FlexYogaCache cache, Element root, float width, float height, bool heightExact)
    {
        cache.ReplaceSession();
        BuildYogaSession(cache.Session, root, width, height, cache);
        cache.CalcWidth = width;
        cache.CalcHeight = height;
        cache.CalcHeightExact = heightExact;
        cache.NaturalHeightValid = !heightExact;
        if (!heightExact)
        {
            cache.NaturalHeight = YGNodeLayoutGetHeight(cache.Session.Root);
            cache.NaturalWidth = width;
        }
        cache.CanReuseNaturalAtExactHeight = CanReuseNaturalFlexHeight(cache);
        cache.HasKnownMeasureContext = true;
        foreach (var node in cache.Nodes.Keys)
            if (node is ILayoutPreparingElement)
            {
                cache.HasKnownMeasureContext = false;
                break;
            }
        RefreshRetainedFlexStamps(cache, root, captureContext: true);
    }

    /// <summary>在既有节点上应用新约束并执行一次 calculate；auto 高度刷新自然高度缓存。</summary>
    private void CalculateRetainedFlex(FlexYogaCache cache, Element root, float width, float height, bool heightExact)
    {
        var yogaRoot = cache.Session.Root;
        if (!float.IsNaN(width) && !float.IsInfinity(width) && width >= 0 && !cache.CalcWidth.Equals(width))
            YGNodeStyleSetWidth(yogaRoot, width);
        if (heightExact)
        {
            if ((!cache.CalcHeightExact || !cache.CalcHeight.Equals(height)) &&
                !float.IsNaN(height) && !float.IsInfinity(height) && height >= 0)
                YGNodeStyleSetHeight(yogaRoot, height);
        }
        else if (cache.CalcHeightExact)
        {
            switch (cache.NaturalRootHeightStyle.Unit)
            {
                case Square.Rendering.Yoga.Unit.Point:
                    YGNodeStyleSetHeight(yogaRoot, cache.NaturalRootHeightStyle.Value);
                    break;
                case Square.Rendering.Yoga.Unit.Percent:
                    YGNodeStyleSetHeightPercent(yogaRoot, cache.NaturalRootHeightStyle.Value);
                    break;
                case Square.Rendering.Yoga.Unit.Undefined:
                    YGNodeStyleSetHeight(yogaRoot, float.NaN);
                    break;
                default:
                    YGNodeStyleSetHeightAuto(yogaRoot);
                    break;
            }
        }
        YGNodeCalculateLayout(
            yogaRoot,
            float.IsNaN(width) || float.IsInfinity(width) ? float.NaN : width,
            !heightExact || float.IsNaN(height) || float.IsInfinity(height) ? float.NaN : height,
            YGDirection.LTR);
        cache.ApplyValid = false;
        cache.CalcWidth = width;
        cache.CalcHeight = height;
        cache.CalcHeightExact = heightExact;
        if (!heightExact)
        {
            cache.NaturalHeight = YGNodeLayoutGetHeight(yogaRoot);
            cache.NaturalWidth = width;
            cache.NaturalHeightValid = true;
        }
        cache.ViewportWidth = _viewportWidth;
        cache.ViewportHeight = _viewportHeight;
        cache.RemFontSize = GetRootFontSize(root);
        cache.RootFontSize = GetFontSize(root);
    }

    private void ApplyRetainedFlexGeometry(FlexYogaCache cache, Element root, Rect rect)
    {
        ApplyYogaLayout(root, cache.Session.Root, rect.X, rect.Y);
        cache.ApplyValid = true;
        cache.AppliedRect = rect;
    }

    private void RefreshRetainedFlexStamps(FlexYogaCache cache, Element root, bool captureContext)
    {
        cache.ViewportWidth = _viewportWidth;
        cache.ViewportHeight = _viewportHeight;
        cache.RemFontSize = GetRootFontSize(root);
        cache.RootFontSize = GetFontSize(root);
        cache.InheritedStyle = GetFlexInheritedStyle(root);
        if (captureContext)
        {
            cache.Stamps.Clear();
            cache.WidthPaddingAdjust.Clear();
            foreach (var pair in cache.BuildContext)
            {
                var element = pair.Key;
                var context = pair.Value;
                var adjust = 0f;
                if (ParseBoxSizing(element.Style.Get("box-sizing")) == BoxSizing.ContentBox &&
                    YGNodeStyleGetBoxSizing(cache.Nodes[element]) != YGBoxSizing.ContentBox)
                {
                    var padding = ResolvePadding(element, context.ParentW, context.ParentH, context.Em, context.Rem);
                    adjust = padding.Left + padding.Right;
                }
                cache.WidthPaddingAdjust[element] = adjust;
                cache.Stamps[element] = new FlexNodeStamp(
                    element.SelfLayoutRevision,
                    element.SubtreeLayoutRevision,
                    element.StructureRevision,
                    ResolveStampGutter(element));
            }
            return;
        }

        // 宽度原位更新路径：拓扑未变，逐节点刷新戳即可（不重建映射，不改 padding 修正）。
        // 非候选元素的 gutter 恒为零，直接落 default，避免逐节点 scrollbar metrics 计算。
        foreach (var pair in cache.Stamps)
        {
            var element = pair.Key;
            cache.Stamps[element] = new FlexNodeStamp(
                element.SelfLayoutRevision,
                element.SubtreeLayoutRevision,
                element.StructureRevision,
                ResolveStampGutter(element));
        }
    }

    /// <summary>
    /// 驱逐已脱离当前文档根的外部 flex 缓存（结构移除/换根）。以文档根连通性判定，
    /// Head/Body 各自排列不会误删同一文档根下仍连接的其他网格缓存。
    /// </summary>
    private void SweepRetainedFlexCaches(Element flowRoot)
    {
        if (_flexCaches.Count == 0) return;
        var documentRoot = flowRoot;
        while ((documentRoot.Parent ?? documentRoot.VisualParent) is { } parent)
            documentRoot = parent;
        List<Element>? detached = null;
        foreach (var key in _flexCaches.Keys)
        {
            var top = key;
            while ((top.Parent ?? top.VisualParent) is { } owner)
                top = owner;
            if (!ReferenceEquals(top, documentRoot))
                (detached ??= new List<Element>()).Add(key);
        }
        if (detached == null) return;
        foreach (var key in detached)
        {
            _flexCaches[key].Dispose();
            _flexCaches.Remove(key);
        }
    }

    /// <summary>
    /// 宽度原位更新仅接受纯点数叶子：非替换型、无直接 DOM Text、无语义/视觉子节点、
    /// 无 <see cref="ILayoutPreparingElement"/> 依赖的空 HTML 叶子
    /// （<see cref="HTMLElement.HasCustomMeasure"/> 恒为 true，故按形态判定而非该标志），
    /// 或无自定义测量的等价纯叶。
    /// </summary>
    internal static bool CanUpdateYogaWidthInPlace(Element element)
    {
        if (element is ILayoutPreparingElement) return false;
        if (element is HTMLElement host)
        {
            // 替换/表单宿主与按钮具有与内容相关的自绘代理或文本语义，保守重建。
            if (!host.AcceptsDirectTextContent || host.TagName is "button" or "details") return false;
            foreach (var child in host.ChildNodes)
                if (child is Square.UI.Text) return false;
            if (host.Children.Count > 0 || host.VisualSidecars.Count > 0) return false;
            return true;
        }
        return !element.HasCustomMeasure &&
               element.Children.Count == 0 &&
               element.VisualSidecars.Count == 0;
    }

    private static readonly string[] HeightDependentProperties =
    ["height", "min-height", "max-height", "flex-basis", "top", "bottom", "padding", "padding-top", "padding-bottom", "margin", "margin-top", "margin-bottom", "gap", "row-gap"];

    private static bool CanReuseNaturalFlexHeight(FlexYogaCache cache)
    {
        foreach (var element in cache.Nodes.Keys)
        {
            if (element is ILayoutPreparingElement || element.VisualSidecars.Count != 0) return false;
            if (element is HTMLElement host)
            {
                if (!host.AcceptsDirectTextContent || host.TagName is "button" or "details") return false;
                foreach (var child in host.ChildNodes)
                    if (child is Square.UI.Text) return false;
            }
            else if (element.HasCustomMeasure) return false;
            var display = element.Style.Get("display")?.Trim();
            if (display is "grid" or "table" or "inline-table") return false;
            foreach (var property in HeightDependentProperties)
            {
                var value = element.Style.Get(property);
                if (value != null && (value.Contains('%') || value.Contains("calc(", StringComparison.OrdinalIgnoreCase)))
                    return false;
            }
        }
        return true;
    }

    private static FlexInheritedStyle GetFlexInheritedStyle(Element root) => new(
        root.Style.Get("font-family"), root.Style.Get("font-weight"), root.Style.Get("font-style"),
        root.Style.Get("line-height"), root.Style.Get("letter-spacing"), root.Style.Get("word-spacing"),
        root.Style.Get("white-space"), root.Style.Get("direction"));

    private readonly record struct FlexInheritedStyle(
        string? Family, string? Weight, string? Style, string? LineHeight,
        string? LetterSpacing, string? WordSpacing, string? WhiteSpace, string? Direction);

    /// <summary>宽度声明必须是无单位/px 纯点数才允许原位更新（与 WidthPoints 分类一致）。</summary>
    private static bool TryGetPointWidth(Element element, out float width)
    {
        if (element.Style.TryGetEffectiveAnimatedNumeric("width", out var animated) && animated.IsPlainPixelPoints)
        {
            width = animated.Value;
            return true;
        }
        return StyleAccessor.TryGetFinitePixelPoints(element.Style.Get("width"), out width);
    }

    private enum RetainedFlexAction
    {
        UpToDate,
        UpdateWidths,
        Rebuild
    }

    private readonly record struct FlexNodeStamp(
        long Self,
        long Subtree,
        long Structure,
        Size ReservedGutter);

    private sealed class FlexYogaCache : IDisposable
    {
        public YogaSession Session { get; private set; } = new();
        public readonly Dictionary<Element, YogaNode> Nodes = new();
        public readonly Dictionary<Element, FlexNodeStamp> Stamps = new();
        public readonly Dictionary<Element, (float ParentW, float ParentH, float Em, float Rem)> BuildContext = new();
        public readonly Dictionary<Element, float> WidthPaddingAdjust = new();
        public readonly List<(Element Element, float Width)> WidthChanges = new();
        public readonly HashSet<Element> WidthAffectedNodes = new();
        public float ViewportWidth = float.NaN;
        public float ViewportHeight = float.NaN;
        public float RemFontSize = float.NaN;
        public float RootFontSize = float.NaN;
        public YGValue NaturalRootHeightStyle;
        public FlexInheritedStyle InheritedStyle;
        public bool CanReuseNaturalAtExactHeight;
        public bool HasKnownMeasureContext;
        public bool NaturalHeightValid;
        public float NaturalHeight;
        public float NaturalWidth = float.NaN;
        public float CalcWidth = float.NaN;
        public float CalcHeight = float.NaN;
        public bool CalcHeightExact;
        public bool ApplyValid;
        public Rect AppliedRect;

        /// <summary>释放旧 Yoga 树并重置派生状态，准备整体重建（不遗留任何旧样式字段）。</summary>
        public void ReplaceSession()
        {
            FreeSession();
            Session = new YogaSession();
            Stamps.Clear();
            BuildContext.Clear();
            WidthPaddingAdjust.Clear();
            NaturalHeightValid = false;
            ApplyValid = false;
            CalcWidth = float.NaN;
            CalcHeight = float.NaN;
            CalcHeightExact = false;
        }

        private void FreeSession()
        {
            foreach (var node in Nodes.Values) YGNodeSetContext(node, null!);
            Session.Dispose();
            Nodes.Clear();
            Session.Root = null!;
        }

        public void Dispose()
        {
            FreeSession();
            Stamps.Clear();
            BuildContext.Clear();
            WidthPaddingAdjust.Clear();
            WidthChanges.Clear();
            WidthAffectedNodes.Clear();
        }
    }

    private static void UpdateScrollContentSize(Element element, Rect rect)
    {
        if (!element.IsScrollLayoutContainer())
        {
            element.SetScrollContentSize(rect.Size);
            return;
        }

        // 自绘内容的滚动容器（如 TextArea）没有子元素几何，由控件在绘制/输入路径
        // 里自行调用 SetScrollContentSize 上报内在内容尺寸；布局阶段保留该值。
        if (element is TextEditorBase { ReportsIntrinsicScrollContent: true })
            return;

        var viewport = element.GetScrollViewportRect();
        var right = viewport.Width;
        var bottom = viewport.Height;
        foreach (var child in element.Children)
        {
            // display:none 子元素不参与排列，Geometry 是陈旧值，与 !IsVisible 同理跳过。
            if (!IsNormalLayoutChild(child) || child.IsFixedPositioned() ||
                CssKeyword(child, "display") == "none") continue;
            right = Math.Max(right, child.Geometry.Right - viewport.X);
            bottom = Math.Max(bottom, child.Geometry.Bottom - viewport.Y);
        }

        element.SetScrollContentSize(new Size(right, bottom));
    }

    private static void ApplyFlexContainer(Element element, YogaNode node)
    {
        YGNodeStyleSetFlexDirection(node, element.Style.Get("flex-direction")?.Trim() switch
        {
            "column" => YGFlexDirection.Column,
            "column-reverse" => YGFlexDirection.ColumnReverse,
            "row-reverse" => YGFlexDirection.RowReverse,
            _ => YGFlexDirection.Row
        });
        YGNodeStyleSetJustifyContent(node, element.Style.Get("justify-content")?.Trim() switch
        {
            "center" => YGJustify.Center,
            "flex-end" or "end" => YGJustify.FlexEnd,
            "space-between" => YGJustify.SpaceBetween,
            "space-around" => YGJustify.SpaceAround,
            "space-evenly" => YGJustify.SpaceEvenly,
            _ => YGJustify.FlexStart
        });
        YGNodeStyleSetAlignItems(node, element.Style.Get("align-items")?.Trim() switch
        {
            "center" => YGAlign.Center,
            "flex-start" or "start" => YGAlign.FlexStart,
            "flex-end" or "end" => YGAlign.FlexEnd,
            "baseline" => YGAlign.Baseline,
            _ => YGAlign.Stretch
        });
        YGNodeStyleSetAlignContent(node, element.Style.Get("align-content")?.Trim() switch
        {
            "center" => YGAlign.Center,
            "flex-start" or "start" => YGAlign.FlexStart,
            "flex-end" or "end" => YGAlign.FlexEnd,
            "space-between" => YGAlign.SpaceBetween,
            "space-around" => YGAlign.SpaceAround,
            "space-evenly" => YGAlign.SpaceEvenly,
            "stretch" => YGAlign.Stretch,
            _ => YGAlign.Auto
        });
        YGNodeStyleSetFlexWrap(node, element.Style.Get("flex-wrap")?.Trim() switch
        {
            "wrap" => YGWrap.Wrap,
            "wrap-reverse" => YGWrap.WrapReverse,
            _ => YGWrap.NoWrap
        });
    }

    private static void ApplyFlexItem(Element element, YogaNode node, Element? layoutParent, float parentW, float parentH, float em, float rem)
    {
        var flex = element.Style.Get("flex");
        ApplyFlexShorthand(flex, node, parentW, parentH, em, rem);

        var grow = element.Style.Get("flex-grow");
        if (grow != null && float.TryParse(grow, NumberStyles.Float, CultureInfo.InvariantCulture, out var g))
            YGNodeStyleSetFlexGrow(node, g);
        var shrink = element.Style.Get("flex-shrink");
        if (shrink != null && float.TryParse(shrink, NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
            YGNodeStyleSetFlexShrink(node, s);
        else if (flex == null && HasExplicitMainAxisSize(element, layoutParent))
            YGNodeStyleSetFlexShrink(node, 0);
        var basis = element.Style.Get("flex-basis");
        if (basis != null)
        {
            var t = basis.Trim();
            if (string.Equals(t, "auto", StringComparison.OrdinalIgnoreCase))
                YGNodeStyleSetFlexBasisAuto(node);
            else if (t.EndsWith('%') && float.TryParse(t[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
                YGNodeStyleSetFlexBasisPercent(node, pct);
            else if (TryParsePoints(t, parentW, parentH, em, rem, out var pts))
                YGNodeStyleSetFlexBasis(node, pts);
        }
        var alignSelf = element.Style.Get("align-self")?.Trim();
        if (alignSelf != null)
        {
            YGNodeStyleSetAlignSelf(node, alignSelf switch
            {
                "center" => YGAlign.Center,
                "flex-start" or "start" => YGAlign.FlexStart,
                "flex-end" or "end" => YGAlign.FlexEnd,
                "stretch" => YGAlign.Stretch,
                "baseline" => YGAlign.Baseline,
                _ => YGAlign.Auto
            });
        }
    }

    private static bool HasExplicitMainAxisSize(Element element, Element? layoutParent)
    {
        var parentDirection = layoutParent?.Style.Get("flex-direction")?.Trim();
        var isRow = parentDirection is "row" or "row-reverse" ||
            parentDirection == null && layoutParent != null && CssKeyword(layoutParent, "display") == "flex";
        var mainAxisSize = isRow ? "width" : "height";
        var value = element.Style.Get(mainAxisSize)?.Trim();
        return !string.IsNullOrEmpty(value) && !string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase);
    }

    private static void ApplyFlexShorthand(string? value, YogaNode node, float parentW, float parentH, float em, float rem)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var text = value.Trim();
        if (string.Equals(text, "none", StringComparison.OrdinalIgnoreCase))
        {
            YGNodeStyleSetFlexGrow(node, 0);
            YGNodeStyleSetFlexShrink(node, 0);
            YGNodeStyleSetFlexBasisAuto(node);
            return;
        }
        if (string.Equals(text, "auto", StringComparison.OrdinalIgnoreCase))
        {
            YGNodeStyleSetFlexGrow(node, 1);
            YGNodeStyleSetFlexShrink(node, 1);
            YGNodeStyleSetFlexBasisAuto(node);
            return;
        }

        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 1 && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var singleGrow))
        {
            YGNodeStyleSetFlexGrow(node, singleGrow);
            YGNodeStyleSetFlexShrink(node, 1);
            YGNodeStyleSetFlexBasisPercent(node, 0);
            return;
        }

        var numericIndex = 0;
        foreach (var part in parts)
        {
            if (float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                if (numericIndex == 0) YGNodeStyleSetFlexGrow(node, number);
                else if (numericIndex == 1) YGNodeStyleSetFlexShrink(node, number);
                else ApplyFlexBasis(part, node, parentW, parentH, em, rem);
                numericIndex++;
                continue;
            }

            ApplyFlexBasis(part, node, parentW, parentH, em, rem);
        }
    }

    private static void ApplyFlexBasis(string? value, YogaNode node, float parentW, float parentH, float em, float rem)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var t = value.Trim();
        if (string.Equals(t, "auto", StringComparison.OrdinalIgnoreCase))
        {
            YGNodeStyleSetFlexBasisAuto(node);
            return;
        }
        if (TryParsePercent(t, out var pct))
        {
            YGNodeStyleSetFlexBasisPercent(node, pct);
            return;
        }
        if (string.Equals(t, "0", StringComparison.Ordinal))
        {
            YGNodeStyleSetFlexBasis(node, 0);
            return;
        }
        if (TryParsePoints(t, parentW, parentH, em, rem, out var pts))
            YGNodeStyleSetFlexBasis(node, pts);
    }

    private static void ApplyDirectionAndAspectRatio(Element element, YogaNode node)
    {
        var direction = element.Style.Get("direction")?.Trim();
        if (string.Equals(direction, "rtl", StringComparison.OrdinalIgnoreCase))
            YGNodeStyleSetDirection(node, YGDirection.RTL);
        else if (string.Equals(direction, "ltr", StringComparison.OrdinalIgnoreCase))
            YGNodeStyleSetDirection(node, YGDirection.LTR);

        var aspectRatio = element.Style.Get("aspect-ratio")?.Trim();
        if (!string.IsNullOrWhiteSpace(aspectRatio) && TryParseAspectRatio(aspectRatio, out var ratio))
            YGNodeStyleSetAspectRatio(node, ratio);
    }

    private static void ApplyBoxModel(Element element, YogaNode node, float parentW, float parentH, float em, float rem, bool isRoot)
    {
        var padding = ResolvePadding(element, parentW, parentH, em, rem);
        var scrollbarInsets = element.GetReservedScrollbarInsets();
        var leftPadding = padding.Left + scrollbarInsets.Left;
        var topPadding = padding.Top + scrollbarInsets.Top;
        var rightPadding = padding.Right + scrollbarInsets.Right;
        var bottomPadding = padding.Bottom + scrollbarInsets.Bottom;
        var contentBox = ParseBoxSizing(element.Style.Get("box-sizing")) == BoxSizing.ContentBox;
        // Leave percentages to Yoga so a flex item's final allocation, rather than its ancestor's
        // build-time constraint, determines the reference size. Keep exact roots and scrollbar
        // gutters on the existing border-box path because those constraints already include insets.
        var nativeContentBox = contentBox && !isRoot && !element.HasScrollbarGutterPotential &&
            (TryParsePercent(element.Style.Get("width"), out _) || TryParsePercent(element.Style.Get("height"), out _) ||
             TryParsePercent(element.Style.Get("min-width"), out _) || TryParsePercent(element.Style.Get("min-height"), out _) ||
             TryParsePercent(element.Style.Get("max-width"), out _) || TryParsePercent(element.Style.Get("max-height"), out _));
        if (nativeContentBox) YGNodeStyleSetBoxSizing(node, YGBoxSizing.ContentBox);
        var horizontalPadding = contentBox && !nativeContentBox ? padding.Left + padding.Right : 0;
        var verticalPadding = contentBox && !nativeContentBox ? padding.Top + padding.Bottom : 0;

        ApplyBoxDim(element, "width", parentW, parentH, em, rem, horizontalPadding,
            v => YGNodeStyleSetWidth(node, v), v => YGNodeStyleSetWidthPercent(node, v), () => YGNodeStyleSetWidthAuto(node));
        ApplyBoxDim(element, "height", parentW, parentH, em, rem, verticalPadding,
            v => YGNodeStyleSetHeight(node, v), v => YGNodeStyleSetHeightPercent(node, v), () => YGNodeStyleSetHeightAuto(node));
        ApplyBoxMinMax(element, "min-width", parentW, parentH, em, rem, horizontalPadding,
            v => YGNodeStyleSetMinWidth(node, v), v => YGNodeStyleSetMinWidthPercent(node, v));
        ApplyBoxMinMax(element, "min-height", parentW, parentH, em, rem, verticalPadding,
            v => YGNodeStyleSetMinHeight(node, v), v => YGNodeStyleSetMinHeightPercent(node, v));
        ApplyBoxMinMax(element, "max-width", parentW, parentH, em, rem, horizontalPadding,
            v => YGNodeStyleSetMaxWidth(node, v), v => YGNodeStyleSetMaxWidthPercent(node, v));
        ApplyBoxMinMax(element, "max-height", parentW, parentH, em, rem, verticalPadding,
            v => YGNodeStyleSetMaxHeight(node, v), v => YGNodeStyleSetMaxHeightPercent(node, v));

        ApplyBoxShorthand(element.Style.Get("padding"), node, isPadding: true, parentW, parentH, em, rem);
        ApplyEdge(element.Style.Get("padding-left"), YGEdge.Left, true, node, parentW, parentH, em, rem);
        ApplyEdge(element.Style.Get("padding-top"), YGEdge.Top, true, node, parentW, parentH, em, rem);
        ApplyEdge(element.Style.Get("padding-right"), YGEdge.Right, true, node, parentW, parentH, em, rem);
        ApplyEdge(element.Style.Get("padding-bottom"), YGEdge.Bottom, true, node, parentW, parentH, em, rem);
        if (scrollbarInsets.Left > 0)
            YGNodeStyleSetPadding(node, YGEdge.Left, leftPadding);
        if (scrollbarInsets.Top > 0)
            YGNodeStyleSetPadding(node, YGEdge.Top, topPadding);
        if (scrollbarInsets.Right > 0)
            YGNodeStyleSetPadding(node, YGEdge.Right, rightPadding);
        if (scrollbarInsets.Bottom > 0)
            YGNodeStyleSetPadding(node, YGEdge.Bottom, bottomPadding);

        ApplyBoxShorthand(element.Style.Get("margin"), node, isPadding: false, parentW, parentH, em, rem);
        ApplyEdge(element.Style.Get("margin-left"), YGEdge.Left, false, node, parentW, parentH, em, rem);
        ApplyEdge(element.Style.Get("margin-top"), YGEdge.Top, false, node, parentW, parentH, em, rem);
        ApplyEdge(element.Style.Get("margin-right"), YGEdge.Right, false, node, parentW, parentH, em, rem);
        ApplyEdge(element.Style.Get("margin-bottom"), YGEdge.Bottom, false, node, parentW, parentH, em, rem);
    }

    private static void ApplyGap(Element element, YogaNode node, float parentW, float parentH, float em, float rem)
    {
        if (TryParsePoints(element.Style.Get("gap"), parentW, parentH, em, rem, out var gap))
            YGNodeStyleSetGap(node, YGGutter.All, gap);
        if (TryParsePoints(element.Style.Get("row-gap"), parentW, parentH, em, rem, out var rowGap))
            YGNodeStyleSetGap(node, YGGutter.Row, rowGap);
        if (TryParsePoints(element.Style.Get("column-gap"), parentW, parentH, em, rem, out var colGap))
            YGNodeStyleSetGap(node, YGGutter.Column, colGap);
    }

    private static void ApplyBorder(Element element, YogaNode node, float parentW, float parentH, float em, float rem)
    {
        if (TryParseBoxShorthand(element.Style.Get("border-width"), parentW, parentH, em, rem, allowAuto: false, out var border))
        {
            YGNodeStyleSetBorder(node, YGEdge.Top, border.Top);
            YGNodeStyleSetBorder(node, YGEdge.Right, border.Right);
            YGNodeStyleSetBorder(node, YGEdge.Bottom, border.Bottom);
            YGNodeStyleSetBorder(node, YGEdge.Left, border.Left);
        }
        ApplyBorderEdge(element.Style.Get("border-left-width"), YGEdge.Left, node, parentW, parentH, em, rem);
        ApplyBorderEdge(element.Style.Get("border-top-width"), YGEdge.Top, node, parentW, parentH, em, rem);
        ApplyBorderEdge(element.Style.Get("border-right-width"), YGEdge.Right, node, parentW, parentH, em, rem);
        ApplyBorderEdge(element.Style.Get("border-bottom-width"), YGEdge.Bottom, node, parentW, parentH, em, rem);
    }

    private static void ApplyBorderEdge(string? value, YGEdge edge, YogaNode node, float parentW, float parentH, float em, float rem)
    {
        if (TryParsePoints(value, parentW, parentH, em, rem, out var points))
            YGNodeStyleSetBorder(node, edge, points);
    }

    private static void ApplyPosition(Element element, YogaNode node, float parentW, float parentH, float em, float rem)
    {
        var pos = element.Style.Get("position")?.Trim();
        if (string.Equals(pos, "absolute", StringComparison.OrdinalIgnoreCase))
            YGNodeStyleSetPositionType(node, YGPositionType.Absolute);
        else if (string.Equals(pos, "relative", StringComparison.OrdinalIgnoreCase))
            YGNodeStyleSetPositionType(node, YGPositionType.Relative);

        ApplyInsetShorthand(element.Style.Get("inset"), node, parentW, parentH, em, rem);
        ApplyInset(element.Style.Get("inset-block-start") ?? element.Style.Get("top"), YGEdge.Top, node, parentW, parentH, em, rem);
        ApplyInset(element.Style.Get("inset-inline-end") ?? element.Style.Get("right"), YGEdge.Right, node, parentW, parentH, em, rem);
        ApplyInset(element.Style.Get("inset-block-end") ?? element.Style.Get("bottom"), YGEdge.Bottom, node, parentW, parentH, em, rem);
        ApplyInset(element.Style.Get("inset-inline-start") ?? element.Style.Get("left"), YGEdge.Left, node, parentW, parentH, em, rem);
    }

    private static void ApplyOverflow(Element element, YogaNode node)
    {
        var o = element.Style.Get("overflow")?.Trim();
        if (o is "hidden" or "clip") YGNodeStyleSetOverflow(node, YGOverflow.Hidden);
        else if (o is "scroll" or "auto") YGNodeStyleSetOverflow(node, YGOverflow.Scroll);
    }

    // ——— 原有 Grid 实现（Yoga Grid 暂不可靠）———

    private void MeasureGrid(Element element, ComputedStyle style, Size available)
    {
        var rowGap = style.RowGap;
        var columnGap = style.ColumnGap;
        var cols = ParseGridTemplate(style.GridTemplateColumns, available.Width, columnGap);
        var rows = ParseGridTemplate(style.GridTemplateRows, available.Height, rowGap);
        ApplyIntrinsicGridTracks(element, style.GridTemplateColumns, cols, isColumns: true);
        ApplyIntrinsicGridTracks(element, style.GridTemplateRows, rows, isColumns: false);
        RecomputeFlexibleGridTracks(style.GridTemplateColumns, cols, available.Width, columnGap);
        RecomputeFlexibleGridTracks(style.GridTemplateRows, rows, available.Height, rowGap);

        var colCount = Math.Max(1, cols.Length);
        var rowCount = Math.Max(1, rows.Length);
        var effectiveCols = new float[colCount];
        var effectiveRows = new float[rowCount];
        for (int i = 0; i < colCount; i++)
            effectiveCols[i] = cols.Length > i ? cols[i] : Math.Max(0, available.Width - columnGap * Math.Max(0, colCount - 1)) / colCount;
        for (int i = 0; i < rowCount; i++)
            effectiveRows[i] = rows.Length > i ? rows[i] : Math.Max(0, available.Height - rowGap * Math.Max(0, rowCount - 1)) / rowCount;

        var areas = ParseGridAreas(element.Style.Get("grid-template-areas"));
        var placements = ResolveGridPlacements(element, available.Width, available.Height, colCount, rowCount, areas);
        foreach (var (child, cs) in placements)
        {
            var col = Math.Min(Math.Max(0, cs.GridColumn - 1), colCount - 1);
            var row = Math.Min(Math.Max(0, cs.GridRow - 1), rowCount - 1);
            var colSpan = Math.Min(cs.GridColumnSpan, colCount - col);
            var rowSpan = Math.Min(cs.GridRowSpan, rowCount - row);
            var w = 0f; for (int i = 0; i < colSpan; i++) w += effectiveCols[col + i];
            w += columnGap * Math.Max(0, colSpan - 1);
            var h = 0f; for (int i = 0; i < rowSpan; i++) h += effectiveRows[row + i];
            h += rowGap * Math.Max(0, rowSpan - 1);
            Measure(child, new Size(w, h));
        }
    }

    private void ArrangeGrid(Element element, ComputedStyle style, Rect inner)
    {
        var rowGap = style.RowGap;
        var columnGap = style.ColumnGap;
        var cols = ParseGridTemplate(style.GridTemplateColumns, inner.Width, columnGap);
        var rows = ParseGridTemplate(style.GridTemplateRows, inner.Height, rowGap);
        ApplyIntrinsicGridTracks(element, style.GridTemplateColumns, cols, isColumns: true);
        ApplyIntrinsicGridTracks(element, style.GridTemplateRows, rows, isColumns: false);
        RecomputeFlexibleGridTracks(style.GridTemplateColumns, cols, inner.Width, columnGap);
        RecomputeFlexibleGridTracks(style.GridTemplateRows, rows, inner.Height, rowGap);

        var colCount = Math.Max(1, cols.Length);
        var rowCount = Math.Max(1, rows.Length);
        var colX = new float[colCount + 1];
        colX[0] = inner.Left;
        for (int i = 0; i < colCount; i++)
            colX[i + 1] = colX[i] + (cols.Length > i ? cols[i] : Math.Max(0, inner.Width - columnGap * Math.Max(0, colCount - 1)) / colCount) + columnGap;
        var rowY = new float[rowCount + 1];
        rowY[0] = inner.Top;
        for (int i = 0; i < rowCount; i++)
            rowY[i + 1] = rowY[i] + (rows.Length > i ? rows[i] : Math.Max(0, inner.Height - rowGap * Math.Max(0, rowCount - 1)) / rowCount) + rowGap;

        var areas = ParseGridAreas(element.Style.Get("grid-template-areas"));
        var placements = ResolveGridPlacements(element, inner.Width, inner.Height, colCount, rowCount, areas);
        foreach (var (child, cs) in placements)
        {
            var col = Math.Min(Math.Max(0, cs.GridColumn - 1), colCount - 1);
            var row = Math.Min(Math.Max(0, cs.GridRow - 1), rowCount - 1);
            var colEnd = Math.Min(col + cs.GridColumnSpan, colCount);
            var rowEnd = Math.Min(row + cs.GridRowSpan, rowCount);
            var x = colX[col];
            var y = rowY[row];
            var w = colX[colEnd] - colX[col] - columnGap;
            var h = rowY[rowEnd] - rowY[row] - rowGap;
            Arrange(child, new Rect(x, y, w, h));
        }
    }

    private static float[] ParseGridTemplate(string template, float available, float gap)
    {
        if (string.IsNullOrEmpty(template)) return [];
        var parts = SplitGridTemplate(template);
        var result = new float[parts.Length];
        var fixedSize = 0f;
        var frTotal = 0f;

        foreach (var raw in parts)
        {
            var p = raw.Trim();
            if (TryParseMinMaxLegacy(p, out var min, out var frMax))
            {
                fixedSize += min;
                frTotal += frMax;
            }
            else if (p.EndsWith("fr", StringComparison.OrdinalIgnoreCase))
                frTotal += float.TryParse(p[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var fr) ? fr : 1f;
            else if (p.EndsWith("px", StringComparison.OrdinalIgnoreCase))
            {
                if (float.TryParse(p[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var px)) fixedSize += px;
            }
            else if (p.EndsWith('%'))
            {
                if (float.TryParse(p[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
                    fixedSize += available * pct / 100f;
            }
        }

        var flexible = Math.Max(0, available - gap * Math.Max(0, parts.Length - 1) - fixedSize);
        for (var i = 0; i < parts.Length; i++)
        {
            var p = parts[i].Trim();
            if (TryParseMinMaxLegacy(p, out var min, out var frMax))
                result[i] = min + (frTotal > 0 ? flexible * frMax / frTotal : 0);
            else if (p.EndsWith("fr", StringComparison.OrdinalIgnoreCase))
            {
                var fr = float.TryParse(p[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 1f;
                result[i] = frTotal > 0 ? flexible * fr / frTotal : 0;
            }
            else if (p.EndsWith("px", StringComparison.OrdinalIgnoreCase) &&
                     float.TryParse(p[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var px))
                result[i] = px;
            else if (p.EndsWith('%') &&
                     float.TryParse(p[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
                result[i] = available * pct / 100f;
            else if (p is "min-content" or "max-content" or "fit-content" or "auto")
                result[i] = 0;
            else if (float.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var rawVal))
                result[i] = rawVal;
        }
        return result;
    }

    private static void ApplyIntrinsicGridTracks(Element element, string template, float[] tracks, bool isColumns)
    {
        if (tracks.Length == 0 || !template.Contains("content", StringComparison.OrdinalIgnoreCase)) return;
        var parts = SplitGridTemplate(template);
        for (var i = 0; i < Math.Min(parts.Length, tracks.Length); i++)
        {
            var keyword = parts[i].Trim();
            if (keyword is not ("min-content" or "max-content" or "fit-content")) continue;
            var trackIndex = i + 1;
            var size = 0f;
            foreach (var child in element.Children)
            {
                if (!child.IsVisible) continue;
                var childStyle = GetComputedStyle(child, float.NaN, float.NaN);
                var childTrack = isColumns ? childStyle.GridColumn : childStyle.GridRow;
                if (childTrack != trackIndex && childTrack != 1) continue;
                // 未显式放置的第一个子项落入 track 1
                if (child.Style.Get(isColumns ? "grid-column" : "grid-row") == null &&
                    string.IsNullOrEmpty(childStyle.GridArea) && trackIndex != 1)
                    continue;
                if (child.Style.Get(isColumns ? "grid-column" : "grid-row") == null &&
                    string.IsNullOrEmpty(childStyle.GridArea) && trackIndex == 1)
                {
                    // ok
                }
                else if (childTrack != trackIndex) continue;

                var measured = child.Measure(Size.Zero);
                size = Math.Max(size, isColumns ? measured.Width : measured.Height);
            }
            // 简化：对未指定 grid-column 的项，按文档序落入列
            if (size <= 0)
            {
                var idx = 0;
                foreach (var child in element.Children)
                {
                    if (!child.IsVisible) continue;
                    var cs = GetComputedStyle(child, float.NaN, float.NaN);
                    var explicitTrack = isColumns
                        ? child.Style.Get("grid-column") != null || !string.IsNullOrEmpty(cs.GridArea)
                        : child.Style.Get("grid-row") != null || !string.IsNullOrEmpty(cs.GridArea);
                    var track = explicitTrack
                        ? (isColumns ? cs.GridColumn : cs.GridRow)
                        : (isColumns ? idx % Math.Max(1, tracks.Length) + 1 : idx / Math.Max(1, tracks.Length) + 1);
                    if (!explicitTrack) idx++;
                    if (track != trackIndex) continue;
                    var measured = child.Measure(Size.Zero);
                    size = Math.Max(size, isColumns ? measured.Width : measured.Height);
                }
            }
            tracks[i] = size;
        }
    }

    private static void RecomputeFlexibleGridTracks(string template, float[] tracks, float available, float gap)
    {
        if (tracks.Length == 0) return;
        var parts = SplitGridTemplate(template);
        var frTotal = 0f;
        var fixedSize = 0f;
        for (var i = 0; i < Math.Min(parts.Length, tracks.Length); i++)
        {
            var part = parts[i].Trim();
            if (TryParseMinMaxLegacy(part, out var minMaxMin, out var minMaxFr))
            {
                fixedSize += minMaxMin;
                frTotal += minMaxFr;
            }
            else if (part.EndsWith("fr", StringComparison.OrdinalIgnoreCase))
                frTotal += float.TryParse(part[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var fr) ? fr : 1f;
            else
                fixedSize += tracks[i];
        }
        if (frTotal <= 0) return;

        var flexibleSpace = Math.Max(0, available - gap * Math.Max(0, tracks.Length - 1) - fixedSize);
        for (var i = 0; i < Math.Min(parts.Length, tracks.Length); i++)
        {
            var part = parts[i].Trim();
            if (TryParseMinMaxLegacy(part, out var min, out var minMaxFr))
            {
                tracks[i] = min + flexibleSpace * minMaxFr / frTotal;
                continue;
            }
            if (!part.EndsWith("fr", StringComparison.OrdinalIgnoreCase)) continue;
            var fr = float.TryParse(part[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 1f;
            tracks[i] = flexibleSpace * fr / frTotal;
        }
    }

    private static List<(Element Child, ComputedStyle Style)> ResolveGridPlacements(
        Element element, float width, float height, int colCount, int rowCount,
        Dictionary<string, (int col, int row, int colSpan, int rowSpan)> areas)
    {
        var placements = CollectVisibleChildrenList(element)
            .Select(child => (Child: child, Style: GetComputedStyle(child, width, height)))
            .ToList();
        var occupied = new bool[rowCount, colCount];

        foreach (var (child, style) in placements)
        {
            ApplyAreaPlacement(style, areas);
            if (child.Style.Get("grid-column") == null && child.Style.Get("grid-row") == null &&
                string.IsNullOrWhiteSpace(style.GridArea))
                continue;
            if (child.Style.Get("grid-column") == null || child.Style.Get("grid-row") == null)
                continue;
            MarkOccupied(occupied, style, colCount, rowCount);
        }

        foreach (var (child, style) in placements)
        {
            ApplyAreaPlacement(style, areas);
            var hasColumn = child.Style.Get("grid-column") != null ||
                            !string.IsNullOrWhiteSpace(style.GridArea) && areas.ContainsKey(style.GridArea.Trim());
            var hasRow = child.Style.Get("grid-row") != null ||
                         !string.IsNullOrWhiteSpace(style.GridArea) && areas.ContainsKey(style.GridArea.Trim());
            if (!hasColumn || !hasRow)
            {
                var (column, row) = FindAvailableCell(occupied, style, colCount, rowCount, hasColumn, hasRow);
                style.GridColumn = column + 1;
                style.GridRow = row + 1;
            }
            MarkOccupied(occupied, style, colCount, rowCount);
        }
        return placements;
    }

    private static void ApplyAreaPlacement(ComputedStyle style,
        Dictionary<string, (int col, int row, int colSpan, int rowSpan)> areas)
    {
        if (string.IsNullOrWhiteSpace(style.GridArea) || style.GridArea.Contains('/') ||
            !areas.TryGetValue(style.GridArea.Trim(), out var area)) return;
        style.GridColumn = area.col;
        style.GridRow = area.row;
        style.GridColumnSpan = area.colSpan;
        style.GridRowSpan = area.rowSpan;
    }

    private static (int Column, int Row) FindAvailableCell(bool[,] occupied, ComputedStyle style,
        int colCount, int rowCount, bool hasColumn, bool hasRow)
    {
        for (var row = 0; row < rowCount; row++)
        for (var column = 0; column < colCount; column++)
        {
            if (hasColumn && column != Math.Clamp(style.GridColumn - 1, 0, colCount - 1)) continue;
            if (hasRow && row != Math.Clamp(style.GridRow - 1, 0, rowCount - 1)) continue;
            if (Fits(occupied, column, row, style.GridColumnSpan, style.GridRowSpan))
                return (column, row);
        }
        return (hasColumn ? Math.Clamp(style.GridColumn - 1, 0, colCount - 1) : 0,
            hasRow ? Math.Clamp(style.GridRow - 1, 0, rowCount - 1) : 0);
    }

    private static bool Fits(bool[,] occupied, int column, int row, int columnSpan, int rowSpan)
    {
        var colEnd = Math.Min(occupied.GetLength(1), column + Math.Max(1, columnSpan));
        var rowEnd = Math.Min(occupied.GetLength(0), row + Math.Max(1, rowSpan));
        if (column + Math.Max(1, columnSpan) > occupied.GetLength(1) ||
            row + Math.Max(1, rowSpan) > occupied.GetLength(0)) return false;
        for (var y = row; y < rowEnd; y++)
        for (var x = column; x < colEnd; x++)
            if (occupied[y, x]) return false;
        return true;
    }

    private static void MarkOccupied(bool[,] occupied, ComputedStyle style, int colCount, int rowCount)
    {
        var column = Math.Clamp(style.GridColumn - 1, 0, colCount - 1);
        var row = Math.Clamp(style.GridRow - 1, 0, rowCount - 1);
        var colEnd = Math.Min(colCount, column + Math.Max(1, style.GridColumnSpan));
        var rowEnd = Math.Min(rowCount, row + Math.Max(1, style.GridRowSpan));
        for (var y = row; y < rowEnd; y++)
        for (var x = column; x < colEnd; x++)
            occupied[y, x] = true;
    }

    private static Dictionary<string, (int col, int row, int colSpan, int rowSpan)> ParseGridAreas(string? value)
    {
        var result = new Dictionary<string, (int col, int row, int colSpan, int rowSpan)>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(value)) return result;

        var rows = ParseGridAreaRows(value);
        for (var row = 0; row < rows.Length; row++)
        {
            var cells = rows[row].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var col = 0; col < cells.Length; col++)
            {
                var name = cells[col];
                if (name == ".") continue;
                if (!result.TryGetValue(name, out var area))
                    result[name] = (col + 1, row + 1, 1, 1);
                else
                    result[name] = (
                        Math.Min(area.col, col + 1),
                        Math.Min(area.row, row + 1),
                        Math.Max(area.colSpan, col - area.col + 2),
                        Math.Max(area.rowSpan, row - area.row + 2));
            }
        }
        return result;
    }

    private static string[] ParseGridAreaRows(string value)
    {
        var quoted = new List<string>();
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] is not ('\'' or '"')) continue;
            var quote = value[index++];
            var start = index;
            while (index < value.Length && value[index] != quote) index++;
            quoted.Add(value[start..Math.Min(index, value.Length)]);
        }
        return quoted.Count > 0
            ? quoted.ToArray()
            : value.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    private static string[] SplitGridTemplate(string template)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < template.Length; i++)
        {
            var c = template[i];
            if (c == '(') depth++;
            else if (c == ')') depth = Math.Max(0, depth - 1);
            else if (char.IsWhiteSpace(c) && depth == 0)
            {
                if (i > start) parts.Add(template[start..i]);
                start = i + 1;
            }
        }
        if (start < template.Length) parts.Add(template[start..]);
        return parts.Where(p => p.Length > 0).ToArray();
    }

    private static bool TryParseMinMaxLegacy(string part, out float minPts, out float maxFr)
    {
        minPts = 0;
        maxFr = 0;
        if (!part.StartsWith("minmax(", StringComparison.OrdinalIgnoreCase) || !part.EndsWith(')'))
            return false;
        var inner = part[7..^1];
        var comma = inner.IndexOf(',');
        if (comma < 0) return false;
        var minPart = inner[..comma].Trim();
        var maxPart = inner[(comma + 1)..].Trim();
        if (minPart.EndsWith("px", StringComparison.OrdinalIgnoreCase))
            float.TryParse(minPart[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out minPts);
        if (maxPart.EndsWith("fr", StringComparison.OrdinalIgnoreCase))
            float.TryParse(maxPart[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out maxFr);
        return true;
    }

    // ——— CSS 解析工具 ———

    private static ComputedStyle GetComputedStyle(Element element, float parentWidth, float parentHeight)
    {
        var style = new ComputedStyle();
        style.Display = ParseDisplayMode(element.Style.Get("display"));
        style.BoxSizing = ParseBoxSizing(element.Style.Get("box-sizing"));

        style.FlexDirection = element.Style.Get("flex-direction")?.Trim() switch
        {
            "column" => FlexDirection.Column,
            "row-reverse" => FlexDirection.RowReverse,
            "column-reverse" => FlexDirection.ColumnReverse,
            _ => FlexDirection.Row
        };
        style.JustifyContent = element.Style.Get("justify-content")?.Trim() switch
        {
            "center" => JustifyContent.Center,
            "flex-end" => JustifyContent.FlexEnd,
            "space-between" => JustifyContent.SpaceBetween,
            "space-around" => JustifyContent.SpaceAround,
            _ => JustifyContent.FlexStart
        };
        style.AlignItems = element.Style.Get("align-items")?.Trim() switch
        {
            "center" => AlignItems.Center,
            "flex-start" => AlignItems.FlexStart,
            "flex-end" => AlignItems.FlexEnd,
            _ => AlignItems.Stretch
        };

        var emSize = GetFontSize(element);
        var remSize = GetRootFontSize(element);
        if (TryParsePoints(element.Style.Get("gap"), parentWidth, parentHeight, emSize, remSize, out var gapVal))
            style.Gap = gapVal;
        style.RowGap = style.Gap;
        style.ColumnGap = style.Gap;
        var gapParts = element.Style.Get("gap")?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (gapParts is { Length: 2 })
        {
            if (TryParsePoints(gapParts[0], parentWidth, parentHeight, emSize, remSize, out var rowGap)) style.RowGap = rowGap;
            if (TryParsePoints(gapParts[1], parentWidth, parentHeight, emSize, remSize, out var columnGap)) style.ColumnGap = columnGap;
        }
        if (TryParsePoints(element.Style.Get("row-gap"), parentWidth, parentHeight, emSize, remSize, out var rowGapValue))
            style.RowGap = rowGapValue;
        if (TryParsePoints(element.Style.Get("column-gap"), parentWidth, parentHeight, emSize, remSize, out var columnGapValue))
            style.ColumnGap = columnGapValue;
        if (TryParsePoints(element.Style.Get("padding"), parentWidth, parentHeight, emSize, remSize, out var paddingVal))
            style.Padding = paddingVal;
        if (TryParseBoxShorthand(element.Style.Get("padding"), parentWidth, parentHeight, emSize, remSize, allowAuto: false, out var padding))
        {
            style.PaddingTop = padding.Top;
            style.PaddingRight = padding.Right;
            style.PaddingBottom = padding.Bottom;
            style.PaddingLeft = padding.Left;
        }
        if (TryParsePoints(element.Style.Get("margin"), parentWidth, parentHeight, emSize, remSize, out var marginVal))
            style.Margin = marginVal;
        if (TryParseBoxShorthand(element.Style.Get("margin"), parentWidth, parentHeight, emSize, remSize, allowAuto: false, out var margin))
        {
            style.MarginTop = margin.Top;
            style.MarginRight = margin.Right;
            style.MarginBottom = margin.Bottom;
            style.MarginLeft = margin.Left;
        }
        if (TryParsePoints(element.Style.Get("width"), parentWidth, parentHeight, emSize, remSize, out var widthVal))
            style.Width = widthVal;
        if (TryParsePoints(element.Style.Get("height"), parentWidth, parentHeight, emSize, remSize, out var heightVal))
            style.Height = heightVal;

        var flexGrow = element.Style.Get("flex-grow");
        if (flexGrow != null && float.TryParse(flexGrow, NumberStyles.Float, CultureInfo.InvariantCulture, out var grow))
            style.FlexGrow = grow;
        var flexShrink = element.Style.Get("flex-shrink");
        if (flexShrink != null && float.TryParse(flexShrink, NumberStyles.Float, CultureInfo.InvariantCulture, out var shrink))
            style.FlexShrink = shrink;
        if (TryParsePoints(element.Style.Get("flex-basis"), parentWidth, parentHeight, emSize, remSize, out var basis))
            style.FlexBasis = basis;

        var gridCols = element.Style.Get("grid-template-columns");
        if (gridCols != null) style.GridTemplateColumns = gridCols;
        var gridRows = element.Style.Get("grid-template-rows");
        if (gridRows != null) style.GridTemplateRows = gridRows;

        var gridCol = element.Style.Get("grid-column");
        if (gridCol != null) ApplyGridPlacement(gridCol, v => style.GridColumn = v, v => style.GridColumnSpan = v);
        if (int.TryParse(element.Style.Get("grid-column-span"), out var gridColumnSpan))
            style.GridColumnSpan = Math.Max(1, gridColumnSpan);
        var gridRow = element.Style.Get("grid-row");
        if (gridRow != null) ApplyGridPlacement(gridRow, v => style.GridRow = v, v => style.GridRowSpan = v);
        if (int.TryParse(element.Style.Get("grid-row-span"), out var gridRowSpan))
            style.GridRowSpan = Math.Max(1, gridRowSpan);
        var gridArea = element.Style.Get("grid-area");
        if (gridArea != null) style.GridArea = gridArea;

        return style;
    }

    internal static DisplayMode ParseDisplayMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "flex" => DisplayMode.Flex,
        "grid" => DisplayMode.Grid,
        "none" => DisplayMode.None,
        "table" => DisplayMode.Table,
        "inline-table" => DisplayMode.InlineTable,
        "table-row-group" => DisplayMode.TableRowGroup,
        "table-header-group" => DisplayMode.TableHeaderGroup,
        "table-footer-group" => DisplayMode.TableFooterGroup,
        "table-row" => DisplayMode.TableRow,
        "table-cell" => DisplayMode.TableCell,
        "table-caption" => DisplayMode.TableCaption,
        _ => DisplayMode.Block
    };

    private static bool IsTableRoot(DisplayMode display) => display is DisplayMode.Table or DisplayMode.InlineTable;

    private static void ApplyGridPlacement(string value, Action<int> setStart, Action<int> setSpan)
    {
        var parts = value.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0 && int.TryParse(parts[0], out var start)) setStart(start);
        if (parts.Length <= 1) return;
        var spanPart = parts[1];
        if (spanPart.StartsWith("span ", StringComparison.OrdinalIgnoreCase))
            spanPart = spanPart[5..].Trim();
        if (!int.TryParse(spanPart, out var endOrSpan)) return;
        if (parts[1].StartsWith("span ", StringComparison.OrdinalIgnoreCase))
            setSpan(Math.Max(1, endOrSpan));
        else if (parts.Length > 0 && int.TryParse(parts[0], out var startLine))
            setSpan(Math.Max(1, endOrSpan - startLine));
    }

    // 动画数值 overlay 的像素点值直接供 Yoga（与 ApplyDim/ApplyMinMax 解析量化字符串逐位一致）；
    // 其余单位/值仍走字符串解析路径。
    private static void ApplyBoxDim(Element element, string property, float parentW, float parentH, float em, float rem,
        float paddingAdjustment, Action<float> setPts, Action<float> setPercent, Action setAuto)
    {
        if (element.Style.TryGetEffectiveAnimatedNumeric(property, out var animated) && animated.IsPlainPixelPoints)
        {
            setPts(animated.Value + paddingAdjustment);
            return;
        }
        ApplyDim(element.Style.Get(property), parentW, parentH, em, rem, paddingAdjustment, setPts, setPercent, setAuto);
    }

    private static void ApplyBoxMinMax(Element element, string property, float parentW, float parentH, float em, float rem,
        float paddingAdjustment, Action<float> setPts, Action<float> setPercent)
    {
        if (element.Style.TryGetEffectiveAnimatedNumeric(property, out var animated) && animated.IsPlainPixelPoints)
        {
            setPts(animated.Value + paddingAdjustment);
            return;
        }
        ApplyMinMax(element.Style.Get(property), parentW, parentH, em, rem, paddingAdjustment, setPts, setPercent);
    }

    private static void ApplyDim(string? value, float parentW, float parentH, float em, float rem, float paddingAdjustment,
        Action<float> setPts, Action<float> setPercent, Action setAuto)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var t = value.Trim();
        if (string.Equals(t, "auto", StringComparison.OrdinalIgnoreCase)) { setAuto(); return; }
        if (paddingAdjustment == 0 && TryParsePercent(t, out var pct))
        { setPercent(pct); return; }
        if (TryParsePercent(t, out pct))
        { setPts(parentW * pct / 100f + paddingAdjustment); return; }
        if (TryParsePoints(t, parentW, parentH, em, rem, out var pts)) setPts(pts + paddingAdjustment);
    }

    private static void ApplyBoxShorthand(string? value, YogaNode node, bool isPadding,
        float parentW, float parentH, float em, float rem)
    {
        if (!TryParseBoxShorthand(value, parentW, parentH, em, rem, allowAuto: !isPadding, out var box))
            return;

        ApplyBoxEdge(node, YGEdge.Top, box.Top, box.TopAuto, isPadding);
        ApplyBoxEdge(node, YGEdge.Right, box.Right, box.RightAuto, isPadding);
        ApplyBoxEdge(node, YGEdge.Bottom, box.Bottom, box.BottomAuto, isPadding);
        ApplyBoxEdge(node, YGEdge.Left, box.Left, box.LeftAuto, isPadding);
    }

    private static void ApplyBoxEdge(YogaNode node, YGEdge edge, float value, bool auto, bool isPadding)
    {
        if (auto)
        {
            if (!isPadding) YGNodeStyleSetMarginAuto(node, edge);
            return;
        }

        if (isPadding) YGNodeStyleSetPadding(node, edge, value);
        else YGNodeStyleSetMargin(node, edge, value);
    }

    private static void ApplyMinMax(string? value, float parentW, float parentH, float em, float rem, float paddingAdjustment,
        Action<float> setPts, Action<float> setPercent)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var t = value.Trim();
        if (paddingAdjustment == 0 && TryParsePercent(t, out var pct))
        { setPercent(pct); return; }
        if (TryParsePercent(t, out pct))
        { setPts(parentW * pct / 100f + paddingAdjustment); return; }
        if (TryParsePoints(t, parentW, parentH, em, rem, out var pts)) setPts(pts + paddingAdjustment);
    }

    private static BoxSizing ParseBoxSizing(string? value) => value?.Trim() switch
    {
        "content-box" => BoxSizing.ContentBox,
        _ => BoxSizing.BorderBox
    };

    private static BoxEdges ResolvePadding(Element element, float parentW, float parentH, float em, float rem)
    {
        var result = new BoxEdges(0, 0, 0, 0, false, false, false, false);
        if (TryParseBoxShorthand(element.Style.Get("padding"), parentW, parentH, em, rem, allowAuto: false, out var shorthand))
            result = shorthand;
        ApplyResolvedPaddingEdge(element.Style.Get("padding-top"), parentW, parentH, em, rem, v => result = result with { Top = v });
        ApplyResolvedPaddingEdge(element.Style.Get("padding-right"), parentW, parentH, em, rem, v => result = result with { Right = v });
        ApplyResolvedPaddingEdge(element.Style.Get("padding-bottom"), parentW, parentH, em, rem, v => result = result with { Bottom = v });
        ApplyResolvedPaddingEdge(element.Style.Get("padding-left"), parentW, parentH, em, rem, v => result = result with { Left = v });
        return result;
    }

    private static void ApplyResolvedPaddingEdge(string? value, float parentW, float parentH, float em, float rem, Action<float> set)
    {
        if (TryParsePoints(value, parentW, parentH, em, rem, out var points))
            set(points);
    }

    private static void ApplyEdge(string? value, YGEdge edge, bool isPadding, YogaNode node,
        float parentW, float parentH, float em, float rem)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var t = value.Trim();
        if (string.Equals(t, "auto", StringComparison.OrdinalIgnoreCase) && !isPadding)
        {
            YGNodeStyleSetMarginAuto(node, edge);
            return;
        }
        if (TryParsePercent(t, out var pct))
        {
            if (isPadding) YGNodeStyleSetPaddingPercent(node, edge, pct);
            else YGNodeStyleSetMarginPercent(node, edge, pct);
            return;
        }
        if (!TryParsePoints(t, parentW, parentH, em, rem, out var pts)) return;
        if (isPadding) YGNodeStyleSetPadding(node, edge, pts);
        else YGNodeStyleSetMargin(node, edge, pts);
    }

    private static void ApplyInsetShorthand(string? value, YogaNode node, float parentW, float parentH, float em, float rem)
    {
        if (!TryParseInsetShorthand(value, out var parts)) return;
        ApplyInset(parts.Top, YGEdge.Top, node, parentW, parentH, em, rem);
        ApplyInset(parts.Right, YGEdge.Right, node, parentW, parentH, em, rem);
        ApplyInset(parts.Bottom, YGEdge.Bottom, node, parentW, parentH, em, rem);
        ApplyInset(parts.Left, YGEdge.Left, node, parentW, parentH, em, rem);
    }

    private static void ApplyInset(string? value, YGEdge edge, YogaNode node, float parentW, float parentH, float em, float rem)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var t = value.Trim();
        if (string.Equals(t, "auto", StringComparison.OrdinalIgnoreCase))
        {
            YGNodeStyleSetPositionAuto(node, edge);
            return;
        }
        if (t.EndsWith('%') && float.TryParse(t[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
        {
            YGNodeStyleSetPositionPercent(node, edge, pct);
            return;
        }
        if (TryParsePoints(t, parentW, parentH, em, rem, out var pts))
            YGNodeStyleSetPosition(node, edge, pts);
    }

    private static bool TryParsePoints(string? value, float parentW, float parentH, float em, float rem, out float result)
    {
        result = ParseLength(value, parentW, parentH, em, rem);
        return !float.IsNaN(result);
    }

    private static bool TryParsePercent(string? value, out float percent)
    {
        percent = 0;
        var text = value?.Trim();
        return !string.IsNullOrEmpty(text) &&
            text.EndsWith('%') &&
            float.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out percent);
    }

    private static bool TryParseAspectRatio(string value, out float ratio)
    {
        ratio = 0;
        var parts = value.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 &&
            float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var width) &&
            float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var height) &&
            width > 0 && height > 0)
        {
            ratio = width / height;
            return true;
        }
        return float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out ratio) && ratio > 0;
    }

    private static bool TryParseInsetShorthand(string? value, out InsetValues result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 4) return false;

        var top = parts[0];
        var right = parts.Length > 1 ? parts[1] : top;
        var bottom = parts.Length > 2 ? parts[2] : top;
        var left = parts.Length > 3 ? parts[3] : right;
        result = new InsetValues(top, right, bottom, left);
        return true;
    }

    private static bool TryParseBoxShorthand(string? value, float parentW, float parentH, float em, float rem,
        bool allowAuto, out BoxEdges result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value)) return false;

        var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 4) return false;

        Span<float> values = stackalloc float[4];
        Span<bool> autos = stackalloc bool[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (allowAuto && string.Equals(parts[i], "auto", StringComparison.OrdinalIgnoreCase))
            {
                autos[i] = true;
                continue;
            }

            if (!TryParsePoints(parts[i], parentW, parentH, em, rem, out values[i]))
                return false;
        }

        var top = 0;
        var right = parts.Length > 1 ? 1 : 0;
        var bottom = parts.Length > 2 ? 2 : 0;
        var left = parts.Length > 3 ? 3 : right;
        result = new BoxEdges(
            values[top], values[right], values[bottom], values[left],
            autos[top], autos[right], autos[bottom], autos[left]);
        return true;
    }

    private static float ParseLength(string? value, float parentW, float parentH, float em, float rem)
    {
        if (string.IsNullOrWhiteSpace(value)) return float.NaN;
        var text = value.Replace(" ", "", StringComparison.Ordinal).Trim();
        if (text.EndsWith("vw", StringComparison.OrdinalIgnoreCase) &&
            float.TryParse(text[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var vw) &&
            float.IsFinite(_viewportWidth))
            return _viewportWidth * vw / 100f;
        if (text.EndsWith("vh", StringComparison.OrdinalIgnoreCase) &&
            float.TryParse(text[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var vh) &&
            float.IsFinite(_viewportHeight))
            return _viewportHeight * vh / 100f;
        if (text.EndsWith("rp", StringComparison.OrdinalIgnoreCase) &&
            float.TryParse(text[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var rp) &&
            float.IsFinite(parentW))
            return parentW * rp / 100f;
        if (text.EndsWith("rem", StringComparison.OrdinalIgnoreCase) &&
            float.TryParse(text[..^3], NumberStyles.Float, CultureInfo.InvariantCulture, out var remV))
            return remV * rem;
        if (text.EndsWith("em", StringComparison.OrdinalIgnoreCase) &&
            float.TryParse(text[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var emV))
            return emV * em;
        if (text.EndsWith("px", StringComparison.OrdinalIgnoreCase) &&
            float.TryParse(text[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var px))
            return px;
        if (text.EndsWith('%') && float.TryParse(text[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) &&
            !float.IsNaN(parentW))
            return parentW * pct / 100f;
        if (text is "auto" or "min-content" or "max-content" or "fit-content")
            return float.NaN;
        if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var raw))
            return raw;
        return float.NaN;
    }

    private static float ResolveRefSize(string? css, float parentW, float parentH, float em, float rem, float fallback)
    {
        var v = ParseLength(css, parentW, parentH, em, rem);
        return float.IsNaN(v) ? fallback : v;
    }

    private static Rect Inset(Rect rect, float left, float top, float right, float bottom)
    {
        var width = Math.Max(0, rect.Width - left - right);
        var height = Math.Max(0, rect.Height - top - bottom);
        return new Rect(rect.X + left, rect.Y + top, width, height);
    }

    private static Size DeflateScrollbarGutter(Size size, Size gutter) => new(
        DeflateScrollbarLength(size.Width, gutter.Width),
        DeflateScrollbarLength(size.Height, gutter.Height));

    private static Rect DeflateScrollbarGutter(Rect rect, Size gutter) => new(
        rect.X,
        rect.Y,
        DeflateScrollbarLength(rect.Width, gutter.Width),
        DeflateScrollbarLength(rect.Height, gutter.Height));

    private static Rect DeflateScrollbarGutter(Rect rect, Element element)
    {
        var insets = element.GetReservedScrollbarInsets();
        return new Rect(
            rect.X + insets.Left,
            rect.Y + insets.Top,
            DeflateScrollbarLength(rect.Width, insets.Left + insets.Right),
            DeflateScrollbarLength(rect.Height, insets.Top + insets.Bottom));
    }

    private static float DeflateScrollbarLength(float value, float amount) =>
        float.IsFinite(value) ? Math.Max(0, value - Math.Max(0, amount)) : value;

    private static float GetFontSize(Element element)
    {
        var value = element.Style.Get("font-size");
        if (value != null)
        {
            var parsed = ParseLength(value, float.NaN, float.NaN, 16f, 16f);
            if (!float.IsNaN(parsed)) return parsed;
        }
        return 16f;
    }

    private static float GetRootFontSize(Element element)
    {
        var root = element;
        while (root.Parent != null) root = root.Parent;
        return GetFontSize(root);
    }

    private static float Sanitize(float v) =>
        float.IsNaN(v) || float.IsInfinity(v) ? 0 : Math.Max(0, v);

    private static void ClearDirtyRecursive(Element element)
    {
        element.ClearLayoutDirty();
        foreach (var child in element.Children)
            ClearDirtyRecursive(child);
        if (element is HTMLElement host)
            foreach (var sidecar in host.VisualSidecars)
                ClearDirtyRecursive(sidecar);
    }

    private static int CollectVisibleChildren(Element element, Span<Element> destination)
    {
        var count = 0;
        foreach (var child in element.Children)
        {
            if (child.IsVisible)
                destination[count++] = child;
        }
        return count;
    }

    // Select's option list stays in the element tree for hit testing; Select.Arrange owns its popup geometry.
    private static bool IsNormalLayoutChild(Element child) => child.IsVisible && child is not Select.DropdownList;

    private static (Element[] Array, int Count) RentVisibleChildren(Element element)
    {
        Element marker = null!;
        var hasMarker = element is HTMLElement host && host.TryGetListMarker(out marker);
        var total = element.Children.Count + (hasMarker ? 1 : 0);
        if (total == 0) return (Array.Empty<Element>(), 0);
        var array = ArrayPool<Element>.Shared.Rent(total);
        var count = 0;
        if (hasMarker) array[count++] = marker!;
        foreach (var child in element.Children)
        {
            if (IsNormalLayoutChild(child))
                array[count++] = child;
        }
        return (array, count);
    }

    private static void ReturnVisibleChildren(Element[] array)
    {
        if (array.Length > 0) ArrayPool<Element>.Shared.Return(array, clearArray: true);
    }

    private static List<Element> CollectVisibleChildrenList(Element element)
    {
        var result = new List<Element>();
        foreach (var child in element.Children)
        {
            if (IsNormalLayoutChild(child))
                result.Add(child);
        }
        return result;
    }

    private sealed class YogaSession : IDisposable
    {
        public YogaNode Root { get; set; } = null!;
        public void Dispose()
        {
            if (Root != null)
                YGNodeFreeRecursive(Root);
        }
    }

    private readonly record struct BoxEdges(
        float Top,
        float Right,
        float Bottom,
        float Left,
        bool TopAuto,
        bool RightAuto,
        bool BottomAuto,
        bool LeftAuto);

    private readonly record struct InsetValues(string Top, string Right, string Bottom, string Left);
}

internal readonly record struct LayoutBoxModel(
    Rect Content,
    Rect Padding,
    Rect Border,
    Rect Margin);
