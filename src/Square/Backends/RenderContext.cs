using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Square.Graphics;
using Square.Text;
using Square.Text.Glyph;

namespace Square.Backends;

internal sealed class RenderContext : IRenderContext, IDpiResizableRenderContext, IRenderBitmapSource, ISolidLeafOpacityRenderer
{
    public bool SupportsPartialRendering => true;
    private const int CoverageSampleGrid = 4;
    private const int CoverageSampleCount = CoverageSampleGrid * CoverageSampleGrid;
    // Keep small text anchored on the pixel grid; narrow ASCII glyphs can still have fractional advances.
    private const float SmallTextMaxSize = 14f;
    private const uint AlphaMask = 0xFF000000u;

    private readonly ISoftwareRenderSurface _surface;
    private int _bitmapWidth;
    private int _bitmapHeight;
    private int _bitmapStride;
    private bool _hasClip;
    private bool _hasGeometryClip;
    private float _clipLeft, _clipTop, _clipRight, _clipBottom;
    private Func<float, float, bool>? _clipContains;
    private Size _canvasSize;
    private float _dpiScale;
    private readonly Stack<ClipRegion> _clipStack = new();
    private readonly Stack<Matrix3x2> _transformStack = new();
    private readonly Stack<LayerState> _layerStack = new();
    private readonly LayerBufferPool _layerBufferPool = new();
    private readonly byte[] _coverageAlphaLookup = new byte[CoverageSampleCount + 1];
    private int _coverageAlphaSource = -1;
    private float _coverageAlphaOpacity = -1f;
    private readonly byte[] _byteCoverageAlphaLookup = new byte[256];
    private int _byteCoverageAlphaSource = -1;
    private float _byteCoverageAlphaOpacity = -1f;
    private Rect[] _scaledDirtyRects = [];
    private Matrix3x2 _currentTransform;
    private float _currentOpacity = 1f;
    private readonly SystemGlyphRasterizer _glyphRasterizer = SystemGlyphRasterizer.Shared;
    private readonly SoftwareCoverageCache _coverageCache = new();
    private readonly BlendGlyphRasterizer? _blendText;
    private readonly float _aliasedTextMaxDevicePixels;
    private readonly float _skiaTextMaxDevicePixels;
    private SoftwareCoverageBuilder? _coverageRecorder;

    public Size CanvasSize => _canvasSize;
    public float DpiScale => _dpiScale;
    internal int RetainedLayerBufferBytes => _layerBufferPool.RetainedBytes;
    internal int RetainedLayerBufferCount => _layerBufferPool.RetainedBufferCount;
    internal int LayerBufferAllocationCount => _layerBufferPool.AllocationCount;
    internal int LayerBufferReuseCount => _layerBufferPool.ReuseCount;
    internal int RoundedRectStrokeFastPathCount { get; private set; }
    internal int PolygonScanlineFillCount { get; private set; }
    internal int CoverageCacheCount => _coverageCache.Count;
    internal int CoverageProbationCount => _coverageCache.ProbationCount;
    internal long CoverageProbationBytes => _coverageCache.ProbationBytes;
    internal long CoverageCacheBytes => _coverageCache.Bytes;
    internal long CoverageBuildCount => _coverageCache.BuildCount;
    internal long CoverageHitCount => _coverageCache.HitCount;

    internal RenderContext(Bitmap bitmap, float dpiScale, PresentFrameHandler? presentFrame = null)
        : this(
            bitmap,
            new Size(bitmap.Width / NormalizeDpiScale(dpiScale), bitmap.Height / NormalizeDpiScale(dpiScale)),
            dpiScale,
            presentFrame)
    {
    }

    internal RenderContext(Bitmap bitmap, Size canvasSize, float dpiScale, PresentFrameHandler? presentFrame = null)
        : this(new BitmapSoftwareRenderSurface(bitmap, presentFrame), canvasSize, dpiScale)
    {
    }

    internal RenderContext(ISoftwareRenderSurface surface, Size canvasSize, float dpiScale, bool blendText = false,
        float aliasedTextMaxDevicePixels = 0, float skiaTextMaxDevicePixels = 0)
    {
        ArgumentNullException.ThrowIfNull(surface);
        _surface = surface;
        _blendText = blendText ? new BlendGlyphRasterizer() : null;
        _aliasedTextMaxDevicePixels = aliasedTextMaxDevicePixels;
        _skiaTextMaxDevicePixels = skiaTextMaxDevicePixels;
        _bitmapWidth = surface.Width;
        _bitmapHeight = surface.Height;
        _bitmapStride = surface.Stride;
        _canvasSize = canvasSize;
        _dpiScale = NormalizeDpiScale(dpiScale);
        _currentTransform = CreateDpiTransform(_dpiScale);
    }

    /// <summary>测试兼容：仅接收 Bitmap 的 Present 回调包装。</summary>
    internal RenderContext(Bitmap bitmap, float dpiScale, Action<Bitmap>? presentFrame)
        : this(bitmap, dpiScale, presentFrame == null
            ? null
            : (PresentFrameHandler)((frame, _) => presentFrame(frame)))
    {
    }

    public void PushTransform(Matrix3x2 matrix)
    {
        _transformStack.Push(_currentTransform);
        _currentTransform = matrix * _currentTransform;
    }

    public void PopTransform()
    {
        _currentTransform = _transformStack.Count > 0 ? _transformStack.Pop() : CreateDpiTransform(_dpiScale);
    }

    public void PushClip(Rect rect)
    {
        var bounds = TransformRect(rect);
        PushClipRegion(bounds, null, isRect: true);
        UpdateClipCache();
    }

    public void PushClip(Geometry geometry)
    {
        if (geometry is RectGeometry rect) { PushClip(rect.Rect); return; }
        if (!Matrix3x2.Invert(_currentTransform, out var inverse)) { PushClip(Rect.Empty); return; }
        Rect bounds;
        Func<float, float, bool> contains;
        PolygonClipScanline? polygonScanline = null;
        switch (geometry)
        {
            case RoundedRectGeometry rounded:
                bounds = TransformRect(rounded.Rect);
                contains = (x, y) => ContainsRoundedRect(TransformPoint(inverse, x, y), rounded.Rect, rounded.RadiusX, rounded.RadiusY);
                break;
            case EllipseGeometry ellipse:
                bounds = TransformRect(new Rect(
                    ellipse.Center.X - ellipse.RadiusX, ellipse.Center.Y - ellipse.RadiusY,
                    ellipse.RadiusX * 2, ellipse.RadiusY * 2));
                contains = (x, y) => ContainsEllipse(TransformPoint(inverse, x, y), ellipse.Center, ellipse.RadiusX, ellipse.RadiusY);
                break;
            case PathGeometry path:
                var points = FlattenPath(path, Matrix3x2.Identity)
                    .Select(point => new Point((float)point.x, (float)point.y))
                    .ToArray();
                bounds = GetBounds(points, _currentTransform);
                if (inverse.M12 == 0)
                {
                    // Logical Y is constant across a device row. Reuse the original float
                    // intersections; sorting only changes the order of even/odd toggles.
                    var scanline = new PolygonClipScanline(points);
                    polygonScanline = scanline;
                    contains = (x, y) => scanline.Contains(TransformPoint(inverse, x, y));
                }
                else
                {
                    contains = (x, y) => ContainsPolygon(points, TransformPoint(inverse, x, y));
                }
                break;
            default:
                throw new NotSupportedException($"Software rendering does not support geometry clip type '{geometry.GetType().Name}'.");
        }
        var convex = geometry is (RoundedRectGeometry or EllipseGeometry) && inverse.M12 == 0 && inverse.M21 == 0;
        PushClipRegion(bounds, contains, isRect: false, polygonScanline, inverse, convex);
        UpdateClipCache();
    }
    public void PopClip() { if (_clipStack.Count > 0) _clipStack.Pop(); UpdateClipCache(); }

    private void UpdateClipCache()
    {
        if (_clipStack.Count > 0)
        {
            _hasClip = true;
            var region = _clipStack.Peek();
            var clip = region.Bounds;
            _clipLeft = clip.X;
            _clipTop = clip.Y;
            _clipRight = clip.Right;
            _clipBottom = clip.Bottom;
            _hasGeometryClip = !region.IsRect;
            _clipContains = region.Contains;
        }
        else
        {
            _hasClip = false;
            _hasGeometryClip = false;
            _clipContains = null;
        }
    }

    public void Clear(Color color)
    {
        // BGRA packed fill — far cheaper than per-channel byte loop on full window
        var packed = PackBgra(color);
        if (_layerStack.Count == 0)
        {
            for (var y = 0; y < _bitmapHeight; y++)
                FillPackedBgra(MemoryMarshal.Cast<byte, uint>(_surface.GetRowSpan(y).Slice(0, _bitmapWidth * 4)), packed);
            return;
        }

        var layer = _layerStack.Peek();
        if (!layer.HasBuffer) return;
        for (var y = layer.Y; y < layer.Y + layer.Height; y++)
        {
            var row = _surface.GetRowSpan(y).Slice(layer.X * 4, layer.Width * 4);
            FillPackedBgra(MemoryMarshal.Cast<byte, uint>(row), packed);
        }
    }

    public void Clear(Color color, Rect rect)
    {
        var clipped = ClipRect(TransformRect(rect));
        if (clipped.IsEmpty) return;
        var left = MathF.Ceiling(clipped.Left);
        var top = MathF.Ceiling(clipped.Top);
        var right = MathF.Floor(clipped.Right);
        var bottom = MathF.Floor(clipped.Bottom);
        if (left >= right || top >= bottom) return;
        BlendRect(new Rect(left, top, right - left, bottom - top), color);
    }

    public void FillRect(Rect rect, Brush brush)
    {
        if (MathF.Abs(_currentTransform.M12) > 0.0001f || MathF.Abs(_currentTransform.M21) > 0.0001f)
        {
            if (!Matrix3x2.Invert(_currentTransform, out var inverse)) return;
            RasterizeTransformedRect(rect, ClipRect(TransformRect(rect)), brush, inverse);
            return;
        }
        var clipped = ClipRect(TransformRect(rect));
        if (clipped.IsEmpty) return;
        if (brush is SolidColorBrush solid) BlendRect(clipped, solid.Color);
        else BlendBrush(clipped, brush, Matrix3x2.Invert(_currentTransform, out var value) ? value : Matrix3x2.Identity);
    }

    private void RasterizeTransformedRect(Rect source, Rect bounds, Brush brush, Matrix3x2 inverse)
    {
        if (bounds.IsEmpty) return;
        var x0 = Math.Max(0, (int)MathF.Floor(bounds.Left));
        var y0 = Math.Max(0, (int)MathF.Floor(bounds.Top));
        var x1 = Math.Min(_bitmapWidth, (int)MathF.Ceiling(bounds.Right));
        var y1 = Math.Min(_bitmapHeight, (int)MathF.Ceiling(bounds.Bottom));
        if (x0 >= x1 || y0 >= y1) return;
        var left = source.Left;
        var top = source.Top;
        var right = source.Right;
        var bottom = source.Bottom;
        var m11 = inverse.M11;
        var m12 = inverse.M12;
        var m21 = inverse.M21;
        var m22 = inverse.M22;
        var m31 = inverse.M31;
        var m32 = inverse.M32;

        // 每行尝试解出四个 2×2 采样点全部落在源矩形内部的 x 区间，区间内像素直接按
        // covered=4 混合以省去逐采样求值；端点随后沿生产表达式复核（见行循环内注释），
        // 区间外保持原逐采样路径，半开边界与覆盖率语义完全不变。
        var useInteriorSpan = x1 - x0 >= 16 &&
            float.IsFinite(left) && float.IsFinite(top) && float.IsFinite(right) && float.IsFinite(bottom) &&
            float.IsFinite(m11) && float.IsFinite(m12) && float.IsFinite(m21) && float.IsFinite(m22) &&
            float.IsFinite(m31) && float.IsFinite(m32);

        if (brush is SolidColorBrush solid)
        {
            // 纯色：颜色与逆矩阵分量在循环外解析；每行只算 y 采样项，列方向逐步推进 x 采样点。
            var color = solid.Color;
            var canBlendSpan = !_hasGeometryClip && _coverageRecorder == null;
            for (var y = y0; y < y1; y++)
            {
                var topRowX = (y + 0.25f) * m21;
                var topRowY = (y + 0.25f) * m22;
                var bottomRowX = (y + 0.75f) * m21;
                var bottomRowY = (y + 0.75f) * m22;
                var interiorEnd = x0;
                var interiorStart = x0;
                if (useInteriorSpan)
                {
                    (interiorStart, interiorEnd) = ComputeFullInteriorSpan(
                        left, top, right, bottom, m11, m12, m31, m32,
                        topRowX, topRowY, bottomRowX, bottomRowY);
                    if (interiorStart < x0) interiorStart = x0;
                    if (interiorEnd > x1) interiorEnd = x1;
                    // 端点沿生产表达式复核（每约束关于 x 单调 ⇒ 满足集连续，
                    // 两端 covered==4 即整段成立）；最多收缩 8 像素，超出放弃该行提示。
                    var spanOk = interiorStart < interiorEnd;
                    for (var steps = 0; spanOk && CountTransformedCovered(interiorStart, y, m11, m12, m21, m22, m31, m32, left, top, right, bottom) != 4; steps++)
                    {
                        if (++interiorStart >= interiorEnd || steps >= 8) spanOk = false;
                    }
                    for (var steps = 0; spanOk && CountTransformedCovered(interiorEnd - 1, y, m11, m12, m21, m22, m31, m32, left, top, right, bottom) != 4; steps++)
                    {
                        if (--interiorEnd <= interiorStart || steps >= 8) spanOk = false;
                    }
                    if (!spanOk)
                    {
                        interiorStart = x0;
                        interiorEnd = x0;
                    }
                }
                for (var x = x0; x < x1; x++)
                {
                    if (x >= interiorStart && x < interiorEnd)
                    {
                        // Both ends inside a rectangular clip imply every center in the span is visible.
                        if (x == interiorStart && canBlendSpan && IsPointVisible(x + 0.5f, y + 0.5f) &&
                            IsPointVisible(interiorEnd - 0.5f, y + 0.5f))
                        {
                            BlendSolidSpan(y, x, interiorEnd, color);
                            x = interiorEnd - 1;
                            continue;
                        }
                        BlendPixelCoverage(x, y, color, 4, 4);
                        continue;
                    }
                    var covered = CountTransformedCovered(x, y, m11, m12, m21, m22, m31, m32, left, top, right, bottom);
                    if (covered != 0) BlendPixelCoverage(x, y, color, covered, 4);
                }
            }
            return;
        }

        // 渐变：保持按像素中心采样的现有语义，仅把 2×2 覆盖率改为行预计算。
        for (var y = y0; y < y1; y++)
        {
            var topRowX = (y + 0.25f) * m21;
            var topRowY = (y + 0.25f) * m22;
            var bottomRowX = (y + 0.75f) * m21;
            var bottomRowY = (y + 0.75f) * m22;
            var interiorEnd = x0;
            var interiorStart = x0;
            if (useInteriorSpan)
            {
                (interiorStart, interiorEnd) = ComputeFullInteriorSpan(
                    left, top, right, bottom, m11, m12, m31, m32,
                    topRowX, topRowY, bottomRowX, bottomRowY);
                if (interiorStart < x0) interiorStart = x0;
                if (interiorEnd > x1) interiorEnd = x1;
                // 端点沿生产表达式复核（每约束关于 x 单调 ⇒ 满足集连续，
                // 两端 covered==4 即整段成立）；最多收缩 8 像素，超出放弃该行提示。
                var spanOk = interiorStart < interiorEnd;
                for (var steps = 0; spanOk && CountTransformedCovered(interiorStart, y, m11, m12, m21, m22, m31, m32, left, top, right, bottom) != 4; steps++)
                {
                    if (++interiorStart >= interiorEnd || steps >= 8) spanOk = false;
                }
                for (var steps = 0; spanOk && CountTransformedCovered(interiorEnd - 1, y, m11, m12, m21, m22, m31, m32, left, top, right, bottom) != 4; steps++)
                {
                    if (--interiorEnd <= interiorStart || steps >= 8) spanOk = false;
                }
                if (!spanOk)
                {
                    interiorStart = x0;
                    interiorEnd = x0;
                }
            }
            for (var x = x0; x < x1; x++)
            {
                if (x >= interiorStart && x < interiorEnd)
                {
                    var color = SampleBrush(brush, TransformPoint(inverse, x + 0.5f, y + 0.5f));
                    BlendPixelCoverage(x, y, color, 4, 4);
                    continue;
                }
                var covered = CountTransformedCovered(x, y, m11, m12, m21, m22, m31, m32, left, top, right, bottom);
                if (covered != 0)
                {
                    var color = SampleBrush(brush, TransformPoint(inverse, x + 0.5f, y + 0.5f));
                    BlendPixelCoverage(x, y, color, covered, 4);
                }
            }
        }
    }

    /// <summary>
    /// 生产语义的 2×2 覆盖计数：与原逐采样路径完全相同的表达式（(x+u) 乘 m11，
    /// 半开边界）。行循环与内部区间端点复核共用，保证两者永不分叉。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountTransformedCovered(
        float x, float y,
        float m11, float m12, float m21, float m22, float m31, float m32,
        float left, float top, float right, float bottom)
    {
        var topRowX = (y + 0.25f) * m21;
        var topRowY = (y + 0.25f) * m22;
        var bottomRowX = (y + 0.75f) * m21;
        var bottomRowY = (y + 0.75f) * m22;
        var covered = 0;
        var sampleLeft = x + 0.25f;
        var sampleRight = x + 0.75f;
        var logicalX = sampleLeft * m11 + topRowX + m31;
        var logicalY = sampleLeft * m12 + topRowY + m32;
        if (logicalX >= left && logicalX < right && logicalY >= top && logicalY < bottom) covered++;
        logicalX = sampleRight * m11 + topRowX + m31;
        logicalY = sampleRight * m12 + topRowY + m32;
        if (logicalX >= left && logicalX < right && logicalY >= top && logicalY < bottom) covered++;
        logicalX = sampleLeft * m11 + bottomRowX + m31;
        logicalY = sampleLeft * m12 + bottomRowY + m32;
        if (logicalX >= left && logicalX < right && logicalY >= top && logicalY < bottom) covered++;
        logicalX = sampleRight * m11 + bottomRowX + m31;
        logicalY = sampleRight * m12 + bottomRowY + m32;
        if (logicalX >= left && logicalX < right && logicalY >= top && logicalY < bottom) covered++;
        return covered;
    }

    /// <summary>
    /// 解出当前行内四个 2×2 采样点预计落在源矩形内部的 x 区间 [start, end)（开区间端点，
    /// 可能为空）。约束均为 x 的线性函数：对每个采样点求各半平面在 x 轴上的区间再求交。
    /// 结果仅是性能提示——(x+u)×m11 与 x×m11+(u×m11) 不满足 FP 分配律，极大平移或
    /// 近奇异缩放下解出的端点可能偏移，调用方必须沿生产表达式复核端点；区间外回退
    /// 逐采样路径。非有限输入或空区间返回 (0, 0)。
    /// </summary>
    private static (int Start, int End) ComputeFullInteriorSpan(
        float left, float top, float right, float bottom,
        float m11, float m12, float m31, float m32,
        float topRowX, float topRowY, float bottomRowX, float bottomRowY)
    {
        var lo = float.NegativeInfinity;
        var hi = float.PositiveInfinity;
        for (var v = 0; v < 2; v++)
        {
            var rowX = v == 0 ? topRowX : bottomRowX;
            var rowY = v == 0 ? topRowY : bottomRowY;
            for (var u = 0; u < 2; u++)
            {
                var sampleX = u == 0 ? 0.25f : 0.75f;
                var logicalX = sampleX * m11 + rowX + m31;
                var logicalY = sampleX * m12 + rowY + m32;
                if (m11 != 0f)
                {
                    var t1 = (left - logicalX) / m11;
                    var t2 = (right - logicalX) / m11;
                    if (m11 > 0f)
                    {
                        if (t1 > lo) lo = t1;
                        if (t2 < hi) hi = t2;
                    }
                    else
                    {
                        if (t2 > lo) lo = t2;
                        if (t1 < hi) hi = t1;
                    }
                }
                else if (!(logicalX >= left && logicalX < right))
                {
                    return (0, 0);
                }
                if (m12 != 0f)
                {
                    var t1 = (top - logicalY) / m12;
                    var t2 = (bottom - logicalY) / m12;
                    if (m12 > 0f)
                    {
                        if (t1 > lo) lo = t1;
                        if (t2 < hi) hi = t2;
                    }
                    else
                    {
                        if (t2 > lo) lo = t2;
                        if (t1 < hi) hi = t1;
                    }
                }
                else if (!(logicalY >= top && logicalY < bottom))
                {
                    return (0, 0);
                }
            }
        }
        // 收缩到 2^24 内再做整数转换，避免极大区间在 int 转换处回绕；
        // 超出画布范围的部分由调用方裁剪。
        const float spanLimit = 16777216f;
        if (lo < -spanLimit) lo = -spanLimit;
        if (lo > spanLimit) lo = spanLimit;
        if (hi < -spanLimit) hi = -spanLimit;
        if (hi > spanLimit) hi = spanLimit;
        if (!(lo < hi)) return (0, 0);
        var start = (int)MathF.Floor(lo) + 2;
        var end = (int)MathF.Ceiling(hi) - 1;
        return (start, end);
    }

    /// <summary>
    /// 纯色叶子不透明度快速路径：在当前累计变换轴对齐、屏幕矩形物理像素对齐、
    /// 且无环境图层/几何裁剪等覆盖效果时，按 PushLayer+PopLayer 的合成算术
    /// （sourceAlpha = Round(A * opacity)，RGB 直存）直接混合，返回 true；
    /// 其余情况返回 false，由调用方回退到常规透明度图层。
    /// </summary>
    public bool TryFillSolidLeafOpacity(Rect rect, Color color, float opacity)
    {
        // 环境图层与几何裁剪属于覆盖效果，必须保留 PushLayer 合成路径。
        if (_layerStack.Count > 0 || _hasGeometryClip) return false;
        if (rect.IsEmpty) return false;
        // 旋转/斜切累计变换需要 2×2 亚像素覆盖，走原路径。
        if (MathF.Abs(_currentTransform.M12) > 0.0001f || MathF.Abs(_currentTransform.M21) > 0.0001f) return false;
        if (!TryGetPixelAlignedScreenRect(rect, out var screen)) return false;

        opacity = NormalizeOpacity(opacity);
        // 与 CompositeLayerRow 完全一致的组不透明度量化：sourceAlpha = Round(A * opacity)。
        var alpha = (byte)Math.Clamp((int)MathF.Round(color.A * opacity), 0, 255);
        if (alpha == 0) return true; // 与合成透明图层等价：不改变任何像素

        var clipped = ClipRect(screen);
        if (clipped.IsEmpty) return true;
        var x0 = Math.Max(0, (int)Math.Round(clipped.X));
        var y0 = Math.Max(0, (int)Math.Round(clipped.Y));
        var x1 = Math.Min(_bitmapWidth, (int)Math.Round(clipped.Right));
        var y1 = Math.Min(_bitmapHeight, (int)Math.Round(clipped.Bottom));
        if (_hasClip)
        {
            x0 = Math.Max(x0, (int)Math.Ceiling(_clipLeft));
            y0 = Math.Max(y0, (int)Math.Ceiling(_clipTop));
            x1 = Math.Min(x1, (int)Math.Floor(_clipRight));
            y1 = Math.Min(y1, (int)Math.Floor(_clipBottom));
        }
        if (x0 >= x1 || y0 >= y1) return true;

        // 与 CompositeLayerRow 相同的直存 RGB over 合成（截断除法），保证与图层路径逐像素一致。
        var blue = color.B;
        var green = color.G;
        var red = color.R;
        var inverseAlpha = 255 - alpha;

        if (inverseAlpha == 0)
        {
            // alpha=255：输出与目标像素无关（outA=255，通道=(c*255+0)/255=c），
            // 退化为常量 packed 行填充，零除法零分支。
            var packed = (uint)(blue | (green << 8) | (red << 16) | (255 << 24));
            var width = x1 - x0;
            for (var y = y0; y < y1; y++)
                FillPackedBgra(MemoryMarshal.Cast<byte, uint>(_surface.GetRowSpan(y)).Slice(x0, width), packed);
            return true;
        }

        var rowStart = x0 * 4;
        var rowLength = (x1 - x0) * 4;
        for (var y = y0; y < y1; y++)
        {
            var row = _surface.GetRowSpan(y).Slice(rowStart, rowLength);
            BlendSolidRowCore(row, blue, green, red, alpha, groupOpacity: true);
        }
        return true;
    }

    private bool TryGetPixelAlignedScreenRect(Rect rect, out Rect screen)
    {
        var p1 = Vector2.Transform(new Vector2(rect.Left, rect.Top), _currentTransform);
        var p2 = Vector2.Transform(new Vector2(rect.Right, rect.Top), _currentTransform);
        var p3 = Vector2.Transform(new Vector2(rect.Right, rect.Bottom), _currentTransform);
        var p4 = Vector2.Transform(new Vector2(rect.Left, rect.Bottom), _currentTransform);
        var left = MathF.Min(MathF.Min(p1.X, p2.X), MathF.Min(p3.X, p4.X));
        var top = MathF.Min(MathF.Min(p1.Y, p2.Y), MathF.Min(p3.Y, p4.Y));
        var right = MathF.Max(MathF.Max(p1.X, p2.X), MathF.Max(p3.X, p4.X));
        var bottom = MathF.Max(MathF.Max(p1.Y, p2.Y), MathF.Max(p3.Y, p4.Y));
        const float tolerance = 0.0001f;
        if (MathF.Abs(left - MathF.Round(left)) > tolerance ||
            MathF.Abs(top - MathF.Round(top)) > tolerance ||
            MathF.Abs(right - MathF.Round(right)) > tolerance ||
            MathF.Abs(bottom - MathF.Round(bottom)) > tolerance)
        {
            screen = default;
            return false;
        }
        screen = new Rect(left, top, right - left, bottom - top);
        return true;
    }

    public void DrawRect(Rect rect, Pen pen)
    {
        if (pen.Width <= 0) return;
        rect = TransformRect(rect);
        var w = (int)Math.Ceiling(pen.Width * _dpiScale);
        var color = (pen.Brush as SolidColorBrush)?.Color ?? Color.Black;

        BlendRect(new Rect(rect.X, rect.Y, rect.Width, w), color);
        BlendRect(new Rect(rect.X, rect.Bottom - w, rect.Width, w), color);
        BlendRect(new Rect(rect.X, rect.Y + w, w, rect.Height - w * 2), color);
        BlendRect(new Rect(rect.Right - w, rect.Y + w, w, rect.Height - w * 2), color);
    }

    public void FillGeometry(Geometry geometry, Brush brush)
    {
        if (brush is not SolidColorBrush sc)
        {
            var inverse = Matrix3x2.Invert(_currentTransform, out var value) ? value : Matrix3x2.Identity;
            switch (geometry)
            {
                case RectGeometry rect: FillRect(rect.Rect, brush); break;
                case RoundedRectGeometry rounded:
                    FillBrushShape(
                        TransformRect(rounded.Rect), brush, inverse,
                        point => ContainsRoundedRect(point, rounded.Rect, rounded.RadiusX, rounded.RadiusY));
                    break;
                case EllipseGeometry ellipse:
                    FillBrushShape(
                        TransformRect(new Rect(ellipse.Center.X - ellipse.RadiusX, ellipse.Center.Y - ellipse.RadiusY, ellipse.RadiusX * 2, ellipse.RadiusY * 2)),
                        brush, inverse,
                        point => ContainsEllipse(point, ellipse.Center, ellipse.RadiusX, ellipse.RadiusY));
                    break;
            }
            return;
        }
        switch (geometry)
        {
            case RectGeometry rg:
                FillRect(rg.Rect, brush);
                break;
            case RoundedRectGeometry rrg:
                FillRoundedRect(
                    TransformRect(rrg.Rect),
                    rrg.RadiusX * GetTransformScaleX(),
                    rrg.RadiusY * GetTransformScaleY(),
                    sc.Color);
                break;
            case EllipseGeometry eg:
                if (IsDpiOnlyTransform())
                    FillEllipse(TransformPoint(eg.Center), eg.RadiusX * _dpiScale, eg.RadiusY * _dpiScale, sc.Color);
                else
                    RasterizeTransformedEllipse(eg.Center, eg.RadiusX, eg.RadiusY, 0, sc.Color);
                break;
            case PathGeometry path:
                FillPath(path, brush);
                break;
        }
    }

    public void DrawGeometry(Geometry geometry, Pen pen)
    {
        switch (geometry)
        {
            case RectGeometry rg:
                DrawRect(rg.Rect, pen);
                break;
            case RoundedRectGeometry rrg:
                DrawRoundedRect(
                    TransformRect(rrg.Rect),
                    rrg.RadiusX * GetTransformScaleX(),
                    rrg.RadiusY * GetTransformScaleY(),
                    pen,
                    GetStrokeTransformScale());
                break;
            case EllipseGeometry eg:
                if (IsDpiOnlyTransform())
                    DrawEllipse(TransformPoint(eg.Center), eg.RadiusX * _dpiScale, eg.RadiusY * _dpiScale, pen);
                else
                    RasterizeTransformedEllipse(
                        eg.Center, eg.RadiusX, eg.RadiusY, pen.Width, (pen.Brush as SolidColorBrush)?.Color ?? Color.Black);
                break;
            case PathGeometry path:
                DrawPath(path, pen);
                break;
        }
    }

    public void FillPath(PathGeometry path, Brush brush)
    {
        if (brush is not SolidColorBrush sc || sc.Color.A == 0) return;
        var state = GetCoverageState(0, fill: true);
        if (_coverageCache.TryGet(path, in state, out var cached))
        {
            ReplayCoverage(cached, sc.Color);
            return;
        }
        var recorder = _coverageCache.ShouldRecord(path, in state) ? new SoftwareCoverageBuilder() : null;
        _coverageRecorder = recorder;
        try
        {
            var points = FlattenPath(path, _currentTransform);
            if (points.Count >= 3) FillPolygon(points, sc.Color, IsLineContour(path));
        }
        finally { _coverageRecorder = null; }
        if (recorder?.Finish() is { } mask) _coverageCache.Add(path, in state, mask);
    }

    public void DrawPath(PathGeometry path, Pen pen)
    {
        var color = (pen.Brush as SolidColorBrush)?.Color ?? Color.Black;
        var width = pen.Width * GetStrokeTransformScale();
        if (color.A == 0 || width <= 0) return;
        var state = GetCoverageState(width, fill: false);
        if (_coverageCache.TryGet(path, in state, out var cached))
        {
            ReplayCoverage(cached, color);
            return;
        }
        var recorder = _coverageCache.ShouldRecord(path, in state) ? new SoftwareCoverageBuilder() : null;
        _coverageRecorder = recorder;
        try { DrawPathCore(path, width, color); }
        finally { _coverageRecorder = null; }
        if (recorder?.Finish() is { } mask) _coverageCache.Add(path, in state, mask);
    }

    private void DrawPathCore(PathGeometry path, float width, Color color)
    {
        if (path.Commands.Count == 2 && path.Commands[0] is MoveToCmd && path.Commands[1] is LineToCmd)
        {
            var linePoints = FlattenPath(path, _currentTransform);
            DrawLine(linePoints[0].x, linePoints[0].y, linePoints[1].x, linePoints[1].y, width, color);
            return;
        }
        var figureStarts = new List<int>();
        var points = FlattenPath(path, _currentTransform, figureStarts);
        if (points.Count < 2) return;
        DrawPolyline(points, width, color, figureStarts);
    }

    private SoftwareCoverageState GetCoverageState(float width, bool fill) =>
        new(_currentTransform, width, fill, _bitmapWidth, _bitmapHeight, _hasClip,
            _hasClip ? _clipStack.Peek().Bounds : Rect.Empty);

    private void ReplayCoverage(SoftwareCoverageMask mask, Color color)
    {
        foreach (var pixel in mask.Pixels)
            BlendPixelCoverage(pixel.X, pixel.Y, color, pixel.Covered, CoverageSampleCount);
    }

    public void DrawText(TextLayout text, Point origin, Brush brush)
    {
        if (brush is not SolidColorBrush sc) return;
        if (string.IsNullOrEmpty(text.Text)) return;
        using var scope = _blendText != null && TextLayoutProviderContext.Current != OpenTypeTextLayoutProvider.Blend2D
            ? TextLayoutProviderContext.Push(OpenTypeTextLayoutProvider.Blend2D) : null;
        var fontSize = Math.Max(1, text.Font.Size);
        var scale = Math.Max(GetTransformScaleX(), GetTransformScaleY());
        var managedSkia = _blendText != null && fontSize * scale <= _skiaTextMaxDevicePixels;
        if (OpenTypeTextLayoutProvider.GetParagraph(text) is { } paragraph)
        {
            if (_blendText != null && !managedSkia)
            {
                DrawBlendText(paragraph, origin, fontSize, sc.Color, _blendText, scale);
                foreach (var rect in text.GetDecorationRects(origin)) FillRect(rect, brush);
                return;
            }
            if (!Matrix3x2.Invert(_currentTransform, out var inverse)) return;
            // Blend2D supplies the baseline and each glyph origin. Quantize only the final mask position.
            var y = managedSkia ? origin.Y : paragraph.SnapOriginY(origin.Y, _dpiScale);
            // Extreme zoom can be sampled from the normal DPI mask without allocating a viewport-sized glyph.
            var rasterScale = text.Font.Size * scale <= 2048 ? scale : _dpiScale;
            var direct = _currentTransform.M12 == 0 && _currentTransform.M21 == 0 &&
                _currentTransform.M11 == rasterScale && _currentTransform.M22 == rasterScale;
            var size = fontSize * rasterScale;
            var gammaBucket = GlyphMaskGamma.GetBucket(brush);
            SkiaMaskColor? skiaInk = managedSkia ? new SkiaMaskColor(sc.Color, ApplyOpacity(sc.Color.A)) : null;
            foreach (var positioned in paragraph.Glyphs)
            {
                var pen = new Point(origin.X + positioned.Origin.X, y + positioned.Origin.Y);
                var subpixelX = 0f;
                var pixel = direct ? OpenTypeTextLayoutProvider.GetMaskPosition(TransformPoint(pen), out subpixelX) : default;
                var glyph = OpenTypeTextLayoutProvider.Shared.Rasterize(positioned.Face, positioned.Index, size, subpixelX, gammaBucket);
                if (glyph is not { Width: > 0, Height: > 0 }) continue;
                if (direct) DrawSubpixelGlyph(glyph, pixel.X + glyph.OffsetX, (int)pixel.Y + glyph.OffsetY, sc.Color, skiaInk: skiaInk);
                else DrawTransformedGlyph(glyph, pen, rasterScale, inverse, sc.Color, skiaInk: skiaInk);
            }
            foreach (var rect in text.GetDecorationRects(origin)) FillRect(rect, brush);
            return;
        }
        RenderText(text, TransformPoint(origin), sc.Color, managedSkia);
        RenderTextDecorations(text, TransformPoint(origin), sc.Color);
    }

    private void DrawBlendText(ShapedParagraph<FontEntry> paragraph, Point origin, float size, Color color,
        BlendGlyphRasterizer rasterizer, float scale)
    {
        var clip = ClipRect(new Rect(0, 0, _bitmapWidth, _bitmapHeight));
        if (clip.IsEmpty || color.A == 0 || !Matrix3x2.Invert(_currentTransform, out var inverse)) return;
        var aliased = size * scale <= _aliasedTextMaxDevicePixels;
        var ppem = aliased ? Math.Max(1, (int)MathF.Floor(size * scale + 0.5f)) : 0;
        // Blend2D adds all outlines of a face run to one nonzero fill, including overlapping marks.
        FontEntry? previous = null;
        rasterizer.Begin(clip);
        foreach (var glyph in paragraph.Glyphs)
        {
            if (previous != null && previous != glyph.Face)
            {
                rasterizer.Fill(PaintRow, aliased);
                rasterizer.Begin(clip);
            }
            previous = glyph.Face;
            var pen = new Point(origin.X + glyph.Origin.X, origin.Y + glyph.Origin.Y);
            if (aliased && rasterizer.AddMonochromeGlyph(glyph.Face, glyph.Index, ppem, pen, _currentTransform, scale)) continue;
            var face = glyph.Face.AcquireFontInfo()!;
            var bounds = face.GetBounds(glyph.Index, size).Offset(pen.X, pen.Y);
            if (Rect.Intersect(TransformRect(bounds), clip).IsEmpty && !(bounds.IsEmpty && face.BitmapStrikeCacheKey != null)) continue;
            if (!rasterizer.AddGlyph(face, glyph.Index, size, pen, _currentTransform) && face.BitmapStrikeCacheKey is { } key)
            {
                rasterizer.Fill(PaintRow, aliased);
                rasterizer.Begin(clip);
                var bitmap = HarfBuzzGlyphBitmap.Rasterize(face, key, glyph.Index, size * scale, 0, face.GetAdvance(glyph.Index, size * scale));
                if (bitmap != null) DrawTransformedGlyph(bitmap, pen, scale, inverse, color, aliased);
            }
        }
        rasterizer.Fill(PaintRow, aliased);

        void PaintRow(int x, int y, ReadOnlySpan<byte> mask)
        {
            var destination = _surface.GetRowSpan(y);
            GetByteCoverageAlpha(color.A, 255); // Prepare the opacity-adjusted alpha table for this brush.
            for (var i = 0; i < mask.Length; i++)
            {
                var alpha = _byteCoverageAlphaLookup[mask[i]];
                if (alpha == 0 || (_hasGeometryClip && !IsPointVisible(x + i + 0.5f, y + 0.5f))) continue;
                BlendPixelInRow(destination, (x + i) * 4, color.R, color.G, color.B, alpha);
            }
        }
    }

    private void DrawTransformedGlyph(RasterizedGlyph glyph, Point pen, float scale, Matrix3x2 inverse, Color color,
        bool aliased = false, SkiaMaskColor? skiaInk = null)
    {
        var left = pen.X + glyph.OffsetX / scale;
        var top = pen.Y + glyph.OffsetY / scale;
        var bounds = ClipRect(TransformRect(new Rect(left - 0.5f / scale, top - 0.5f / scale,
            (glyph.Width + 1) / scale, (glyph.Height + 1) / scale)));
        for (var y = (int)MathF.Floor(bounds.Top); y < bounds.Bottom; y++)
        for (var x = (int)MathF.Floor(bounds.Left); x < bounds.Right; x++)
        {
            var point = TransformPoint(inverse, x + 0.5f, y + 0.5f);
            var u = (point.X - left) * scale - 0.5f;
            var v = (point.Y - top) * scale - 0.5f;
            if (aliased)
            {
                if (Sample((int)MathF.Floor(u + 0.5f), (int)MathF.Floor(v + 0.5f)) >= 128)
                    BlendPixelCoverage(x, y, color, 255);
                continue;
            }
            var column = (int)MathF.Floor(u);
            var row = (int)MathF.Floor(v);
            var upper = float.Lerp(Sample(column, row), Sample(column + 1, row), u - column);
            var lower = float.Lerp(Sample(column, row + 1), Sample(column + 1, row + 1), u - column);
            var coverage = (byte)MathF.Round(float.Lerp(upper, lower, v - row));
            BlendGlyphCoverage(x, y, color, coverage, skiaInk);
        }

        byte Sample(int column, int row) => (uint)column < (uint)glyph.Width && (uint)row < (uint)glyph.Height
            ? glyph.Coverage[row * glyph.Stride + column] : (byte)0;
    }

    public void DrawImage(Image image, Rect dest, Rect? source = null)
    {
        if (image is not Bitmap src) return;
        var srcRect = source ?? new Rect(0, 0, src.Width, src.Height);
        BlendBitmap(src, srcRect, TransformRect(dest));
    }

    public void PushLayer(Rect bounds, float opacity)
    {
        var pixelBounds = GetLayerPixelBounds(TransformRect(bounds));
        if (pixelBounds.Width == 0 || pixelBounds.Height == 0)
        {
            _layerStack.Push(new LayerState([], 0, 0, 0, 0, NormalizeOpacity(opacity), false));
            return;
        }

        var stride = checked(pixelBounds.Width * 4);
        var length = checked(stride * pixelBounds.Height);
        var background = _layerBufferPool.Rent(length);
        try
        {
            for (var rowIndex = 0; rowIndex < pixelBounds.Height; rowIndex++)
            {
                var surfaceRow = _surface.GetRowSpan(pixelBounds.Y + rowIndex)
                    .Slice(pixelBounds.X * 4, stride);
                surfaceRow.CopyTo(background.AsSpan(rowIndex * stride, stride));
                surfaceRow.Clear();
            }
        }
        catch
        {
            _layerBufferPool.Return(background);
            throw;
        }

        _layerStack.Push(new LayerState(
            background,
            pixelBounds.X,
            pixelBounds.Y,
            pixelBounds.Width,
            pixelBounds.Height,
            NormalizeOpacity(opacity),
            true));
    }

    public void PopLayer()
    {
        if (_layerStack.Count == 0) return;

        var layer = _layerStack.Pop();
        if (!layer.HasBuffer) return;
        var stride = layer.Width * 4;
        try
        {
            for (var rowIndex = 0; rowIndex < layer.Height; rowIndex++)
            {
                var surfaceRow = _surface.GetRowSpan(layer.Y + rowIndex)
                    .Slice(layer.X * 4, stride);
                var background = layer.Background.AsSpan(rowIndex * stride, stride);
                CompositeLayerRow(surfaceRow, background, layer.Opacity);
                background.CopyTo(surfaceRow);
            }
        }
        finally
        {
            _layerBufferPool.Return(layer.Background);
        }
    }

    public void Flush() { }

    public void Present() => Present(null);

    public void Present(IReadOnlyList<Rect>? dirtyRects)
    {
        // 空列表 = 无区域需要上传
        if (dirtyRects is { Count: 0 }) return;
        _surface.Present(ScaleDirtyRects(dirtyRects));
    }

    private static uint PackBgra(Color color)
    {
        var pr = (byte)(color.R * color.A / 255);
        var pg = (byte)(color.G * color.A / 255);
        var pb = (byte)(color.B * color.A / 255);
        return (uint)(pb | (pg << 8) | (pr << 16) | (color.A << 24));
    }

    public void Resize(Size canvasSize)
        => Resize(canvasSize, _dpiScale);

    public void Resize(Size canvasSize, float dpiScale)
    {
        dpiScale = NormalizeDpiScale(dpiScale);
        var width = Math.Max(1, (int)MathF.Ceiling(canvasSize.Width * dpiScale));
        var height = Math.Max(1, (int)MathF.Ceiling(canvasSize.Height * dpiScale));

        _canvasSize = canvasSize;
        _dpiScale = dpiScale;
        _transformStack.Clear();
        _coverageCache.Clear();
        _blendText?.ClearCache();
        ReleaseLayers(restoreBackground: true);
        _currentOpacity = 1f;
        _clipStack.Clear();
        UpdateClipCache();
        _currentTransform = CreateDpiTransform(dpiScale);
        if (_bitmapWidth == width && _bitmapHeight == height) return;

        _surface.Resize(width, height);
        _bitmapWidth = _surface.Width;
        _bitmapHeight = _surface.Height;
        _bitmapStride = _surface.Stride;
    }

    private static float NormalizeDpiScale(float dpiScale)
        => float.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1f;

    private static float NormalizeOpacity(float opacity)
        => float.IsNaN(opacity) ? 1f : Math.Clamp(opacity, 0f, 1f);

    private static Matrix3x2 CreateDpiTransform(float dpiScale)
        => Matrix3x2.CreateScale(dpiScale);

    private TextLayout ScaleTextLayout(TextLayout text)
    {
        if (_dpiScale == 1f) return text;
        return new TextLayout(text.Text, text.Font.WithSize(text.Font.Size * _dpiScale))
        {
            MaxSize = new Size(text.MaxSize.Width * _dpiScale, text.MaxSize.Height * _dpiScale),
            Alignment = text.Alignment,
            LineHeight = text.LineHeight,
            Direction = text.Direction,
            UnicodeBidi = text.UnicodeBidi,
            WhiteSpace = text.WhiteSpace,
            LetterSpacing = text.LetterSpacing * _dpiScale,
            WordSpacing = text.WordSpacing * _dpiScale,
            TextTransform = text.TextTransform,
            TextIndent = text.TextIndent * _dpiScale,
            CollapseNewlines = text.CollapseNewlines,
            TextDecorationLines = text.TextDecorationLines
        };
    }

    private IReadOnlyList<Rect>? ScaleDirtyRects(IReadOnlyList<Rect>? dirtyRects)
    {
        if (dirtyRects == null || _dpiScale == 1f) return dirtyRects;
        if (_scaledDirtyRects.Length < dirtyRects.Count)
            _scaledDirtyRects = new Rect[Math.Max(dirtyRects.Count, _scaledDirtyRects.Length * 2)];
        for (var i = 0; i < dirtyRects.Count; i++)
        {
            var rect = dirtyRects[i];
            _scaledDirtyRects[i] = new Rect(
                MathF.Floor(rect.X * _dpiScale),
                MathF.Floor(rect.Y * _dpiScale),
                MathF.Ceiling(rect.Right * _dpiScale) - MathF.Floor(rect.X * _dpiScale),
                MathF.Ceiling(rect.Bottom * _dpiScale) - MathF.Floor(rect.Y * _dpiScale));
        }
        return new ArraySegment<Rect>(_scaledDirtyRects, 0, dirtyRects.Count);
    }

    public void Dispose()
    {
        _coverageCache.Clear();
        _blendText?.ClearCache();
        _clipStack.Clear();
        _transformStack.Clear();
        ReleaseLayers(restoreBackground: false);
        _layerBufferPool.Clear();
        _scaledDirtyRects = [];
        _surface.Dispose();
        _bitmapWidth = 0;
        _bitmapHeight = 0;
        _bitmapStride = 0;
    }

    internal Bitmap GetBitmap() => _surface is BitmapSoftwareRenderSurface bitmapSurface
        ? bitmapSurface.Bitmap
        : CaptureBitmap();

    public Bitmap CaptureBitmap()
    {
        var copy = new Bitmap(_bitmapWidth, _bitmapHeight);
        for (var y = 0; y < _bitmapHeight; y++)
            _surface.GetRowSpan(y).Slice(0, _bitmapWidth * 4).CopyTo(copy.GetRow(y));
        return copy;
    }

    // ── 核心：像素混合 ──

    private void BlendRect(Rect rect, Color color)
    {
        color = ApplyOpacity(color);
        var alpha = color.A;
        if (alpha == 0) return;

        var pr = (byte)(color.R * alpha / 255);
        var pg = (byte)(color.G * alpha / 255);
        var pb = (byte)(color.B * alpha / 255);

        var x0 = Math.Max(0, (int)Math.Round(rect.X));
        var y0 = Math.Max(0, (int)Math.Round(rect.Y));
        var x1 = Math.Min(_bitmapWidth, (int)Math.Round(rect.Right));
        var y1 = Math.Min(_bitmapHeight, (int)Math.Round(rect.Bottom));
        if (_hasClip)
        {
            x0 = Math.Max(x0, (int)Math.Ceiling(_clipLeft));
            y0 = Math.Max(y0, (int)Math.Ceiling(_clipTop));
            x1 = Math.Min(x1, (int)Math.Floor(_clipRight));
            y1 = Math.Min(y1, (int)Math.Floor(_clipBottom));
        }
        if (x0 >= x1 || y0 >= y1) return;

        if (alpha == 255 && (!_hasGeometryClip || _clipStack.Peek().IsConvex))
        {
            var packed = (uint)(pb | (pg << 8) | (pr << 16) | (255 << 24));
            for (var y = y0; y < y1; y++)
            {
                var start = x0;
                var end = x1;
                if (_hasGeometryClip) TrimConvexClipSpan(y, 0, ref start, ref end);
                var row = MemoryMarshal.Cast<byte, uint>(_surface.GetRowSpan(y));
                FillPackedBgra(row[start..end], packed);
            }
            return;
        }

        if (!_hasGeometryClip)
        {
            for (var y = y0; y < y1; y++)
            {
                var row = _surface.GetRowSpan(y).Slice(x0 * 4, (x1 - x0) * 4);
                BlendSolidRow(row, color.B, color.G, color.R, alpha);
            }
            return;
        }

        for (int y = y0; y < y1; y++)
        {
            var span = _surface.GetRowSpan(y);
            for (int x = x0; x < x1; x++)
            {
                if (!IsPointVisible(x + 0.5f, y + 0.5f)) continue;
                var idx = x * 4;
                var dstA = span[idx + 3];
                var outA = (byte)(alpha + (dstA * (255 - alpha) / 255));
                if (outA == 0) continue;
                span[idx] = (byte)((pb * 255 + span[idx] * dstA * (255 - alpha) / 255) / outA);
                span[idx + 1] = (byte)((pg * 255 + span[idx + 1] * dstA * (255 - alpha) / 255) / outA);
                span[idx + 2] = (byte)((pr * 255 + span[idx + 2] * dstA * (255 - alpha) / 255) / outA);
                span[idx + 3] = outA;
            }
        }
    }

    private void BlendRectCoverage(Rect rect, Color color)
    {
        if (rect.IsEmpty) return;
        var x0 = Math.Max(0, (int)MathF.Floor(rect.Left));
        var y0 = Math.Max(0, (int)MathF.Floor(rect.Top));
        var x1 = Math.Min(_bitmapWidth - 1, (int)MathF.Ceiling(rect.Right));
        var y1 = Math.Min(_bitmapHeight - 1, (int)MathF.Ceiling(rect.Bottom));
        if (_hasClip)
        {
            x0 = Math.Max(x0, (int)MathF.Floor(_clipLeft));
            y0 = Math.Max(y0, (int)MathF.Floor(_clipTop));
            x1 = Math.Min(x1, (int)MathF.Ceiling(_clipRight) - 1);
            y1 = Math.Min(y1, (int)MathF.Ceiling(_clipBottom) - 1);
        }
        if (x0 > x1 || y0 > y1) return;

        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var covered = 0;
                for (var sy = 0; sy < CoverageSampleGrid; sy++)
                for (var sx = 0; sx < CoverageSampleGrid; sx++)
                {
                    var px = x + (sx + 0.5f) / CoverageSampleGrid;
                    var py = y + (sy + 0.5f) / CoverageSampleGrid;
                    if (px >= rect.Left && px < rect.Right && py >= rect.Top && py < rect.Bottom)
                        covered++;
                }

                BlendPixelCoverage(x, y, color, covered, CoverageSampleCount);
            }
        }
    }

    private static void FillPackedBgra(Span<uint> pixels, uint packed)
    {
        pixels.Fill(packed);
    }

    private void BlendPixel(int x, int y, Color color)
    {
        if ((uint)x >= (uint)_bitmapWidth || (uint)y >= (uint)_bitmapHeight) return;
        if (!IsPointVisible(x + 0.5f, y + 0.5f)) return;
        color = ApplyOpacity(color);
        BlendPixelCore(x, y, color.R, color.G, color.B, color.A);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BlendPixelCore(int x, int y, byte red, byte green, byte blue, byte alpha)
    {
        if (alpha == 0) return;
        BlendPixelInRow(_surface.GetRowSpan(y), x * 4, red, green, blue, alpha);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendPixelInRow(Span<byte> row, int idx, byte red, byte green, byte blue, byte alpha)
    {
        if (alpha == 255)
        {
            row[idx] = blue;
            row[idx + 1] = green;
            row[idx + 2] = red;
            row[idx + 3] = 255;
        }
        else
        {
            var dstA = row[idx + 3];
            var inverseAlpha = 255 - alpha;
            if (dstA == 255)
            {
                row[idx] = BlendOpaqueDestination(blue, alpha, row[idx], inverseAlpha);
                row[idx + 1] = BlendOpaqueDestination(green, alpha, row[idx + 1], inverseAlpha);
                row[idx + 2] = BlendOpaqueDestination(red, alpha, row[idx + 2], inverseAlpha);
                return;
            }
            var outA = (byte)(alpha + (dstA * inverseAlpha / 255));
            if (outA == 0) return;
            var pr = (byte)(red * alpha / 255);
            var pg = (byte)(green * alpha / 255);
            var pb = (byte)(blue * alpha / 255);
            row[idx] = (byte)((pb * 255 + row[idx] * dstA * inverseAlpha / 255) / outA);
            row[idx + 1] = (byte)((pg * 255 + row[idx + 1] * dstA * inverseAlpha / 255) / outA);
            row[idx + 2] = (byte)((pr * 255 + row[idx + 2] * dstA * inverseAlpha / 255) / outA);
            row[idx + 3] = outA;
        }
    }

    private static void BlendSolidRow(Span<byte> row, byte blue, byte green, byte red, byte alpha) =>
        BlendSolidRowCore(row, blue, green, red, alpha, groupOpacity: false);

    private static void BlendSolidRowCore(Span<byte> row, byte blue, byte green, byte red, byte alpha, bool groupOpacity)
    {
        var offset = 0;
        if (Vector.IsHardwareAccelerated && row.Length >= Vector<byte>.Count)
        {
            var alphaMask = new Vector<uint>(AlphaMask);
            var source = Vector.AsVectorByte(new Vector<uint>((uint)(blue | green << 8 | red << 16) | AlphaMask));
            Vector.Widen(source, out var sourceLow, out var sourceHigh);
            var sourceAlpha = new Vector<ushort>(alpha);
            var inverseAlpha = new Vector<ushort>((ushort)(255 - alpha));
            // Layer composition truncates opaque channels. A normal solid fill rounds them.
            var rounding = new Vector<ushort>((ushort)(groupOpacity ? 0 : 127));
            sourceLow = sourceLow * sourceAlpha + rounding;
            sourceHigh = sourceHigh * sourceAlpha + rounding;
            for (; offset <= row.Length - Vector<byte>.Count; offset += Vector<byte>.Count)
            {
                var destination = new Vector<byte>(row.Slice(offset, Vector<byte>.Count));
                if (!Vector.EqualsAll(Vector.AsVectorUInt32(destination) & alphaMask, alphaMask))
                {
                    BlendSolidRowScalar(row.Slice(offset, Vector<byte>.Count), blue, green, red, alpha, groupOpacity);
                    continue;
                }
                Vector.Widen(destination, out var low, out var high);
                low = low * inverseAlpha + sourceLow;
                high = high * inverseAlpha + sourceHigh;
                // Exact floor(n/255) for 0 <= n <= 65152, without ushort overflow.
                low = (low + Vector<ushort>.One + (low >> 8)) >> 8;
                high = (high + Vector<ushort>.One + (high >> 8)) >> 8;
                Vector.Narrow(low, high).CopyTo(row.Slice(offset, Vector<byte>.Count));
            }
        }
        BlendSolidRowScalar(row[offset..], blue, green, red, alpha, groupOpacity);
    }

    private static void BlendSolidRowScalar(Span<byte> row, byte blue, byte green, byte red, byte alpha, bool groupOpacity)
    {
        if (groupOpacity)
        {
            for (var i = 0; i < row.Length; i += 4)
                BlendStraightBitmapPixel(row, i, blue, green, red, alpha);
            return;
        }
        var inverseAlpha = 255 - alpha;
        var offset = 0;
        for (; offset < row.Length; offset += 4)
        {
            var destinationAlpha = row[offset + 3];
            if (destinationAlpha == 255)
            {
                row[offset] = BlendOpaqueDestination(blue, alpha, row[offset], inverseAlpha);
                row[offset + 1] = BlendOpaqueDestination(green, alpha, row[offset + 1], inverseAlpha);
                row[offset + 2] = BlendOpaqueDestination(red, alpha, row[offset + 2], inverseAlpha);
                continue;
            }

            var outputAlpha = (byte)(alpha + destinationAlpha * inverseAlpha / 255);
            if (outputAlpha == 0) continue;
            row[offset] = (byte)((blue * alpha + row[offset] * destinationAlpha * inverseAlpha / 255) / outputAlpha);
            row[offset + 1] = (byte)((green * alpha + row[offset + 1] * destinationAlpha * inverseAlpha / 255) / outputAlpha);
            row[offset + 2] = (byte)((red * alpha + row[offset + 2] * destinationAlpha * inverseAlpha / 255) / outputAlpha);
            row[offset + 3] = outputAlpha;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte BlendOpaqueDestination(byte source, byte sourceAlpha, byte destination, int inverseAlpha)
        => (byte)((source * sourceAlpha + destination * inverseAlpha + 127) / 255);

    // ── 裁剪 ──

    private Rect ClipRect(Rect rect)
    {
        if (_hasClip) rect = Rect.Intersect(rect, _clipStack.Peek().Bounds);
        if (_layerStack.Count > 0)
        {
            var layer = _layerStack.Peek();
            rect = Rect.Intersect(rect, new Rect(layer.X, layer.Y, layer.Width, layer.Height));
        }
        return rect;
    }

    private void PushClipRegion(Rect bounds, Func<float, float, bool>? contains, bool isRect,
        PolygonClipScanline? polygonScanline = null, Matrix3x2 inverse = default, bool convex = false)
    {
        convex |= isRect;
        if (_clipStack.Count > 0)
        {
            polygonScanline = null;
            var parent = _clipStack.Peek();
            convex &= parent.IsConvex;
            bounds = Rect.Intersect(parent.Bounds, bounds);
            if (!parent.IsRect || !isRect)
            {
                var childContains = contains;
                contains = (x, y) => parent.ContainsPoint(x, y) &&
                    (childContains == null || childContains(x, y));
                isRect = false;
            }
        }
        _clipStack.Push(new ClipRegion(bounds, contains, isRect)
        {
            IsConvex = convex,
            PolygonScanline = polygonScanline,
            PolygonInverse = inverse
        });
    }

    private bool IsPointVisible(float x, float y)
    {
        if (_layerStack.Count > 0)
        {
            var layer = _layerStack.Peek();
            if (x < layer.X || x >= layer.X + layer.Width || y < layer.Y || y >= layer.Y + layer.Height)
                return false;
        }
        if (!_hasClip) return true;
        if (x < _clipLeft || x >= _clipRight || y < _clipTop || y >= _clipBottom) return false;
        return !_hasGeometryClip || _clipContains?.Invoke(x, y) == true;
    }

    // The intersection of convex clips has at most one visible span on a device row.
    private void TrimConvexClipSpan(int y, int originX, ref int start, ref int end)
    {
        while (start < end && !IsPointVisible(originX + start + 0.5f, y + 0.5f)) start++;
        while (end > start && !IsPointVisible(originX + (end - 1) + 0.5f, y + 0.5f)) end--;
    }

    private void BlendBrush(Rect bounds, Brush brush, Matrix3x2 inverse)
    {
        if (brush is not LinearGradientBrush linear || inverse.M12 != 0 ||
            linear.Start.X != linear.End.X || !float.IsFinite(linear.Start.X))
        {
            FillBrushShape(bounds, brush, inverse, static _ => true);
            return;
        }

        var clipped = ClipRect(bounds);
        var x0 = Math.Max(0, (int)MathF.Floor(clipped.Left));
        var y0 = Math.Max(0, (int)MathF.Floor(clipped.Top));
        var x1 = Math.Min(_bitmapWidth, (int)MathF.Ceiling(clipped.Right));
        var y1 = Math.Min(_bitmapHeight, (int)MathF.Ceiling(clipped.Bottom));
        if (x0 >= x1 || y0 >= y1) return;
        var singleClip = _clipStack.Count == 1 && _layerStack.Count == 0 ? _clipStack.Peek() : null;
        for (var y = y0; y < y1; y++)
        {
            var first = TransformPoint(inverse, x0 + 0.5f, y + 0.5f);
            var last = TransformPoint(inverse, x1 - 0.5f, y + 0.5f);
            // The original dot product still includes (logicalX - Start.X) * 0.
            // Preserve its NaN behavior for non-finite transformed coordinates.
            if (!float.IsFinite(first.X - linear.Start.X) || !float.IsFinite(last.X - linear.Start.X))
            {
                for (var x = x0; x < x1; x++)
                    BlendPixel(x, y, SampleBrush(brush, TransformPoint(inverse, x + 0.5f, y + 0.5f)));
                continue;
            }
            var color = SampleBrush(brush, first);
            if (singleClip?.PolygonScanline is { } scanline)
            {
                if (y + .5f < singleClip.Bounds.Top || y + .5f >= singleClip.Bounds.Bottom) continue;
                var visibleStart = x0;
                var visibleEnd = x1;
                while (visibleStart < visibleEnd && visibleStart + .5f < singleClip.Bounds.Left) visibleStart++;
                while (visibleEnd > visibleStart && visibleEnd - 1 + .5f >= singleClip.Bounds.Right) visibleEnd--;
                if (scanline.TryGetSpans(y, visibleStart, visibleEnd, singleClip.PolygonInverse, out var spans))
                {
                    foreach (var span in spans) BlendSolidSpan(y, span.Start, span.End, color);
                    continue;
                }
            }
            for (var x = x0; x < x1; x++)
                BlendPixel(x, y, color);
        }
    }

    private void BlendSolidSpan(int y, int start, int end, Color color)
    {
        color = ApplyOpacity(color);
        var alpha = color.A;
        if (alpha == 0) return;
        var row = _surface.GetRowSpan(y);
        if (alpha == 255)
        {
            FillPackedBgra(MemoryMarshal.Cast<byte, uint>(row.Slice(start * 4, (end - start) * 4)), PackBgra(color));
            return;
        }

        var inverseAlpha = 255 - alpha;
        var blueProduct = color.B * alpha + 127;
        var greenProduct = color.G * alpha + 127;
        var redProduct = color.R * alpha + 127;
        for (var x = start; x < end; x++)
        {
            var offset = x * 4;
            if (row[offset + 3] == 255)
            {
                // Same rounded arithmetic as BlendPixelCore's opaque destination path.
                row[offset] = (byte)((blueProduct + row[offset] * inverseAlpha) / 255);
                row[offset + 1] = (byte)((greenProduct + row[offset + 1] * inverseAlpha) / 255);
                row[offset + 2] = (byte)((redProduct + row[offset + 2] * inverseAlpha) / 255);
            }
            else
            {
                // Keep the premultiplication/truncation rules for transparent targets.
                BlendPixelCore(x, y, color.R, color.G, color.B, alpha);
            }
        }
    }

    private void FillBrushShape(Rect bounds, Brush brush, Matrix3x2 inverse, Func<Point, bool> contains)
    {
        var clipped = ClipRect(bounds);
        var x0 = Math.Max(0, (int)MathF.Floor(clipped.Left));
        var y0 = Math.Max(0, (int)MathF.Floor(clipped.Top));
        var x1 = Math.Min(_bitmapWidth, (int)MathF.Ceiling(clipped.Right));
        var y1 = Math.Min(_bitmapHeight, (int)MathF.Ceiling(clipped.Bottom));
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var logical = TransformPoint(inverse, x + 0.5f, y + 0.5f);
                if (!contains(logical)) continue;
                BlendPixel(x, y, SampleBrush(brush, logical));
            }
        }
    }

    private static Color SampleBrush(Brush brush, Point point)
    {
        GradientStop[] stops;
        float offset;
        GradientSpreadMethod spread;
        switch (brush)
        {
            case LinearGradientBrush linear:
                var dx = linear.End.X - linear.Start.X;
                var dy = linear.End.Y - linear.Start.Y;
                var lengthSquared = dx * dx + dy * dy;
                offset = lengthSquared <= float.Epsilon
                    ? 0
                    : ((point.X - linear.Start.X) * dx + (point.Y - linear.Start.Y) * dy) / lengthSquared;
                stops = linear.Stops;
                spread = linear.SpreadMethod;
                break;
            case RadialGradientBrush radial:
                offset = radial.Radius <= 0
                    ? 0
                    : MathF.Sqrt(MathF.Pow(point.X - radial.Center.X, 2) + MathF.Pow(point.Y - radial.Center.Y, 2)) / radial.Radius;
                stops = radial.Stops;
                spread = radial.SpreadMethod;
                break;
            case SolidColorBrush solid:
                return solid.Color;
            default:
                return Color.Transparent;
        }
        if (stops.Length == 0) return Color.Transparent;
        offset = ApplySpread(offset, spread);
        GradientStop? minimum = null;
        GradientStop? maximum = null;
        GradientStop? lower = null;
        GradientStop? upper = null;
        foreach (var stop in stops)
        {
            if (minimum == null || stop.Offset < minimum.Offset) minimum = stop;
            if (maximum == null || stop.Offset >= maximum.Offset) maximum = stop;
            if (stop.Offset < offset && (lower == null || stop.Offset >= lower.Offset)) lower = stop;
            if (stop.Offset >= offset && (upper == null || stop.Offset < upper.Offset)) upper = stop;
        }
        if (offset <= minimum!.Offset) return minimum.Color;
        if (offset >= maximum!.Offset) return maximum.Color;
        lower ??= minimum;
        upper ??= maximum;
        var range = upper.Offset - lower.Offset;
        var amount = range <= float.Epsilon ? 0 : (offset - lower.Offset) / range;
        return Lerp(lower.Color, upper.Color, amount);
    }

    private static float ApplySpread(float offset, GradientSpreadMethod spread)
    {
        if (spread == GradientSpreadMethod.Repeat) return offset - MathF.Floor(offset);
        if (spread == GradientSpreadMethod.Reflect)
        {
            offset -= MathF.Floor(offset / 2f) * 2f;
            return offset <= 1f ? offset : 2f - offset;
        }
        return Math.Clamp(offset, 0, 1);
    }

    private static Color Lerp(Color start, Color end, float amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return new Color(
            (byte)MathF.Round(start.R + (end.R - start.R) * amount),
            (byte)MathF.Round(start.G + (end.G - start.G) * amount),
            (byte)MathF.Round(start.B + (end.B - start.B) * amount),
            (byte)MathF.Round(start.A + (end.A - start.A) * amount));
    }

    private static bool ContainsRoundedRect(Point point, Rect rect, float radiusX, float radiusY)
    {
        if (!rect.Contains(point)) return false;
        radiusX = Math.Clamp(radiusX, 0, rect.Width / 2f);
        radiusY = Math.Clamp(radiusY, 0, rect.Height / 2f);
        if (radiusX <= 0 || radiusY <= 0) return true;
        var nearestX = Math.Clamp(point.X, rect.Left + radiusX, rect.Right - radiusX);
        var nearestY = Math.Clamp(point.Y, rect.Top + radiusY, rect.Bottom - radiusY);
        var dx = (point.X - nearestX) / radiusX;
        var dy = (point.Y - nearestY) / radiusY;
        return dx * dx + dy * dy <= 1;
    }

    private static bool ContainsEllipse(Point point, Point center, float radiusX, float radiusY)
    {
        if (radiusX <= 0 || radiusY <= 0) return false;
        var dx = (point.X - center.X) / radiusX;
        var dy = (point.Y - center.Y) / radiusY;
        return dx * dx + dy * dy <= 1;
    }

    private static bool ContainsPolygon(IReadOnlyList<Point> points, Point point)
    {
        var inside = false;
        for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
        {
            var a = points[i];
            var b = points[j];
            if ((a.Y > point.Y) == (b.Y > point.Y)) continue;
            if (point.X < (b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
        }
        return inside;
    }

    private sealed class PolygonClipScanline(Point[] points)
    {
        private readonly float[] _intersections = new float[points.Length];
        private readonly (int Start, int End)[] _spans = new (int, int)[points.Length / 2];
        private float _y = float.NaN;
        private int _count;

        private void PrepareRow(float y)
        {
            if (y == _y) return;
            _y = y;
            _count = 0;
            for (int i = 0, j = points.Length - 1; i < points.Length; j = i++)
            {
                var a = points[i];
                var b = points[j];
                if ((a.Y > y) == (b.Y > y)) continue;
                var intersection = (b.X - a.X) * (y - a.Y) / (b.Y - a.Y) + a.X;
                // NaN comparisons never toggle the original predicate.
                if (!float.IsNaN(intersection)) _intersections[_count++] = intersection;
            }
            Array.Sort(_intersections, 0, _count);
        }

        public bool Contains(Point point)
        {
            if (float.IsNaN(point.X) || float.IsNaN(point.Y)) return false;
            PrepareRow(point.Y);
            var lower = 0;
            var upper = _count;
            while (lower < upper)
            {
                var middle = lower + (upper - lower) / 2;
                if (_intersections[middle] <= point.X) lower = middle + 1;
                else upper = middle;
            }
            return ((_count - lower) & 1) != 0;
        }

        public bool TryGetSpans(int y, int x0, int x1, Matrix3x2 inverse,
            out ReadOnlySpan<(int Start, int End)> spans)
        {
            spans = default;
            if (inverse.M12 != 0 || inverse.M21 != 0 || inverse.M11 == 0 ||
                !float.IsFinite(inverse.M11) || !float.IsFinite(inverse.M22) ||
                !float.IsFinite(inverse.M31) || !float.IsFinite(inverse.M32)) return false;
            var first = TransformPoint(inverse, x0 + .5f, y + .5f);
            var last = TransformPoint(inverse, x1 - .5f, y + .5f);
            if (!float.IsFinite(first.X) || !float.IsFinite(last.X) || !float.IsFinite(first.Y)) return false;
            PrepareRow(first.Y);
            if ((_count & 1) != 0) return false;
            var spanCount = 0;
            var ascending = inverse.M11 > 0;
            for (var i = 0; i < _count; i += 2)
            {
                var left = _intersections[i];
                var right = _intersections[i + 1];
                if (!float.IsFinite(left) || !float.IsFinite(right)) return false;
                // Locate transitions using the original float transform, rather than
                // inverting/rounding the crossings and changing half-open boundaries.
                var start = FindBoundary(x0, x1, y, ascending ? left : right, inverse, ascending);
                var end = FindBoundary(x0, x1, y, ascending ? right : left, inverse, ascending);
                if (start >= end) continue;
                if (!ContainsPolygon(points, TransformPoint(inverse, start + .5f, y + .5f)) ||
                    !ContainsPolygon(points, TransformPoint(inverse, end - 1 + .5f, y + .5f))) return false;
                _spans[spanCount++] = (start, end);
            }
            spans = _spans.AsSpan(0, spanCount);
            return true;
        }

        private static int FindBoundary(int lower, int upper, int y, float crossing, Matrix3x2 inverse, bool ascending)
        {
            while (lower < upper)
            {
                var middle = lower + (upper - lower) / 2;
                var logicalX = TransformPoint(inverse, middle + .5f, y + .5f).X;
                if (ascending ? logicalX >= crossing : logicalX < crossing) upper = middle;
                else lower = middle + 1;
            }
            return lower;
        }
    }

    private static Rect GetBounds(IReadOnlyList<Point> points, Matrix3x2 transform)
    {
        if (points.Count == 0) return Rect.Empty;
        var first = Vector2.Transform(new Vector2(points[0].X, points[0].Y), transform);
        var left = first.X;
        var top = first.Y;
        var right = first.X;
        var bottom = first.Y;
        for (var i = 1; i < points.Count; i++)
        {
            var point = Vector2.Transform(new Vector2(points[i].X, points[i].Y), transform);
            left = Math.Min(left, point.X);
            top = Math.Min(top, point.Y);
            right = Math.Max(right, point.X);
            bottom = Math.Max(bottom, point.Y);
        }
        return new Rect(left, top, right - left, bottom - top);
    }

    private static Point TransformPoint(Matrix3x2 matrix, float x, float y)
    {
        var transformed = Vector2.Transform(new Vector2(x, y), matrix);
        return new Point(transformed.X, transformed.Y);
    }

    private sealed record ClipRegion(Rect Bounds, Func<float, float, bool>? Contains, bool IsRect)
    {
        public bool IsConvex { get; init; }
        public PolygonClipScanline? PolygonScanline { get; init; }
        public Matrix3x2 PolygonInverse { get; init; }

        public bool ContainsPoint(float x, float y) =>
            x >= Bounds.Left && x < Bounds.Right && y >= Bounds.Top && y < Bounds.Bottom &&
            (IsRect || Contains?.Invoke(x, y) == true);
    }

    private Point TransformPoint(Point point)
    {
        if (_currentTransform.IsIdentity) return point;
        var transformed = Vector2.Transform(new Vector2(point.X, point.Y), _currentTransform);
        return new Point(transformed.X, transformed.Y);
    }

    private Rect TransformRect(Rect rect)
    {
        if (rect.IsEmpty || _currentTransform.IsIdentity) return rect;

        var p1 = Vector2.Transform(new Vector2(rect.Left, rect.Top), _currentTransform);
        var p2 = Vector2.Transform(new Vector2(rect.Right, rect.Top), _currentTransform);
        var p3 = Vector2.Transform(new Vector2(rect.Right, rect.Bottom), _currentTransform);
        var p4 = Vector2.Transform(new Vector2(rect.Left, rect.Bottom), _currentTransform);
        var left = MathF.Min(MathF.Min(p1.X, p2.X), MathF.Min(p3.X, p4.X));
        var top = MathF.Min(MathF.Min(p1.Y, p2.Y), MathF.Min(p3.Y, p4.Y));
        var right = MathF.Max(MathF.Max(p1.X, p2.X), MathF.Max(p3.X, p4.X));
        var bottom = MathF.Max(MathF.Max(p1.Y, p2.Y), MathF.Max(p3.Y, p4.Y));
        return new Rect(left, top, right - left, bottom - top);
    }

    private float GetTransformScaleX()
        => MathF.Sqrt(_currentTransform.M11 * _currentTransform.M11 + _currentTransform.M12 * _currentTransform.M12);

    private float GetTransformScaleY()
        => MathF.Sqrt(_currentTransform.M21 * _currentTransform.M21 + _currentTransform.M22 * _currentTransform.M22);

    private float GetStrokeTransformScale()
        => MathF.Max(GetTransformScaleX(), GetTransformScaleY());

    private bool IsDpiOnlyTransform()
    {
        const float tolerance = 0.0001f;
        return MathF.Abs(_currentTransform.M11 - _dpiScale) < tolerance &&
               MathF.Abs(_currentTransform.M22 - _dpiScale) < tolerance &&
               MathF.Abs(_currentTransform.M12) < tolerance &&
               MathF.Abs(_currentTransform.M21) < tolerance &&
               MathF.Abs(_currentTransform.M31) < tolerance &&
               MathF.Abs(_currentTransform.M32) < tolerance;
    }

    // ── 圆角矩形 ──

    private void FillRoundedRect(Rect rect, float rx, float ry, Color color)
    {
        RasterizeRoundedRect(rect, rx, ry, strokeWidth: 0, color);
    }

    private void DrawRoundedRect(Rect rect, float rx, float ry, Pen pen, float strokeScale)
    {
        var color = (pen.Brush as SolidColorBrush)?.Color ?? Color.Black;
        if (pen.Width <= 0) return;
        // 描边以几何边缘为中心（与 Skia/Vulkan 一致）：外侧膨胀半宽后按内侧描边光栅化。
        var width = pen.Width * strokeScale;
        var half = width / 2f;
        RasterizeRoundedRect(rect.Inflate(half, half), rx + half, ry + half, width, color);
    }

    private void RasterizeRoundedRect(Rect rect, float rx, float ry, float strokeWidth, Color color)
    {
        if (rect.IsEmpty) return;
        rx = Math.Clamp(rx, 0, rect.Width / 2f);
        ry = Math.Clamp(ry, 0, rect.Height / 2f);
        if (rx <= 0 || ry <= 0)
        {
            if (strokeWidth > 0) DrawRectPixels(rect, strokeWidth, color);
            else BlendRect(rect, color);
            return;
        }

        if (strokeWidth <= 0)
        {
            FillRoundedRectFast(rect, rx, ry, color);
            return;
        }

        DrawRoundedRectFast(rect, rx, ry, strokeWidth, color);
    }

    private void FillRoundedRectFast(Rect rect, float rx, float ry, Color color)
    {
        var left = rect.X;
        var top = rect.Y;
        var right = left + rect.Width;
        var bottom = top + rect.Height;
        var innerLeft = left + rx;
        var innerTop = top + ry;
        var innerRight = right - rx;
        var innerBottom = bottom - ry;
        var invRx2 = 1f / (rx * rx);
        var invRy2 = 1f / (ry * ry);
        var sampleInset = 0.5f / CoverageSampleGrid;
        var sampleMaxInset = 1f - sampleInset;

        var x0 = Math.Max(0, (int)MathF.Floor(left));
        var y0 = Math.Max(0, (int)MathF.Floor(top));
        var x1 = Math.Min(_bitmapWidth, (int)MathF.Ceiling(right));
        var y1 = Math.Min(_bitmapHeight, (int)MathF.Ceiling(bottom));
        if (_hasClip)
        {
            x0 = Math.Max(x0, (int)MathF.Floor(_clipLeft));
            y0 = Math.Max(y0, (int)MathF.Floor(_clipTop));
            x1 = Math.Min(x1, (int)MathF.Ceiling(_clipRight));
            y1 = Math.Min(y1, (int)MathF.Ceiling(_clipBottom));
        }
        if (x0 >= x1 || y0 >= y1) return;

        for (var y = y0; y < y1; y++)
        {
            var sampleTop = y + sampleInset;
            var sampleBottom = y + sampleMaxInset;
            var fullStart = x1;
            var fullEnd = x1;
            if (sampleTop >= top && sampleBottom <= bottom)
            {
                var inVerticalBody = sampleTop >= innerTop && sampleBottom <= innerBottom;
                var fullLeft = inVerticalBody ? left : innerLeft;
                var fullRight = inVerticalBody ? right : innerRight;
                fullStart = Math.Clamp((int)MathF.Ceiling(fullLeft - sampleInset), x0, x1);
                fullEnd = Math.Clamp((int)MathF.Floor(fullRight - sampleMaxInset) + 1, fullStart, x1);
            }

            for (var x = x0; x < x1; x++)
            {
                if (x == fullStart && fullStart < fullEnd)
                {
                    BlendRect(new Rect(fullStart, y, fullEnd - fullStart, 1), color);
                    x = fullEnd - 1;
                    continue;
                }

                var coverage = GetRoundedRectFeatherCoverage(x + 0.5f, y + 0.5f, rect, rx, ry);
                BlendPixelCoverage(x, y, color, coverage);
            }
        }
    }

    private static byte GetRoundedRectFeatherCoverage(float px, float py, Rect rect, float rx, float ry)
    {
        var edgeCoverage = MathF.Min(
            MathF.Min(px - rect.Left + 0.5f, rect.Right - px + 0.5f),
            MathF.Min(py - rect.Top + 0.5f, rect.Bottom - py + 0.5f));
        if (edgeCoverage <= 0) return 0;

        var innerLeft = rect.Left + rx;
        var innerRight = rect.Right - rx;
        var innerTop = rect.Top + ry;
        var innerBottom = rect.Bottom - ry;
        var inCorner = (px < innerLeft || px > innerRight) && (py < innerTop || py > innerBottom);
        if (!inCorner)
            return (byte)Math.Clamp((int)(edgeCoverage * 255f), 0, 255);

        var cx = px < innerLeft ? innerLeft : innerRight;
        var cy = py < innerTop ? innerTop : innerBottom;
        var dx = px - cx;
        var dy = py - cy;
        var distance = MathF.Sqrt(dx * dx + dy * dy);
        if (distance <= float.Epsilon) return 255;

        var ux = dx / distance;
        var uy = dy / distance;
        var radius = 1f / MathF.Sqrt(ux * ux / (rx * rx) + uy * uy / (ry * ry));
        return (byte)Math.Clamp((int)((radius + 0.5f - distance) * 255f), 0, 255);
    }

    private void DrawRoundedRectFast(Rect rect, float rx, float ry, float strokeWidth, Color color)
    {
        RoundedRectStrokeFastPathCount++;
        var width = Math.Min(strokeWidth, Math.Min(rect.Width, rect.Height) / 2f);
        var inner = rect.Inflate(-width, -width);
        var innerRx = Math.Max(0, rx - width);
        var innerRy = Math.Max(0, ry - width);
        var x0 = Math.Max(0, (int)MathF.Floor(_hasClip ? Math.Max(rect.Left, _clipLeft) : rect.Left));
        var x1 = Math.Min(_bitmapWidth, (int)MathF.Ceiling(_hasClip ? Math.Min(rect.Right, _clipRight) : rect.Right));
        var y0 = Math.Max(0, (int)MathF.Floor(_hasClip ? Math.Max(rect.Top, _clipTop) : rect.Top));
        var y1 = Math.Min(_bitmapHeight, (int)MathF.Ceiling(_hasClip ? Math.Min(rect.Bottom, _clipBottom) : rect.Bottom));
        if (x0 >= x1 || y0 >= y1) return;

        // Each sample row cuts the outline into an outer span minus an inner span.
        // Composite once per pixel, including where a tangent crosses the pixel.
        Span<(int Start, int End)> outerSpans = stackalloc (int, int)[CoverageSampleGrid];
        Span<(int Start, int End)> innerSpans = stackalloc (int, int)[CoverageSampleGrid];
        for (var y = y0; y < y1; y++)
        {
            var holeStart = x0 * CoverageSampleGrid;
            var holeEnd = x1 * CoverageSampleGrid;
            for (var sy = 0; sy < CoverageSampleGrid; sy++)
            {
                var py = y + (sy + 0.5f) / CoverageSampleGrid;
                outerSpans[sy] = RoundedRectSampleSpan(rect, rx, ry, py);
                innerSpans[sy] = RoundedRectSampleSpan(inner, innerRx, innerRy, py);
                holeStart = Math.Max(holeStart, innerSpans[sy].Start);
                holeEnd = Math.Min(holeEnd, innerSpans[sy].End);
            }

            var skipStart = (holeStart + CoverageSampleGrid - 1) / CoverageSampleGrid;
            var skipEnd = holeEnd / CoverageSampleGrid;
            for (var x = x0; x < x1; x++)
            {
                if (x == skipStart && x < skipEnd)
                {
                    x = skipEnd - 1;
                    continue;
                }
                var start = x * CoverageSampleGrid;
                var covered = 0;
                for (var sy = 0; sy < CoverageSampleGrid; sy++)
                    covered += SamplesInPixel(outerSpans[sy], start) - SamplesInPixel(innerSpans[sy], start);
                BlendPixelCoverage(x, y, color, covered, CoverageSampleCount);
            }
        }
    }

    private (int Start, int End) RoundedRectSampleSpan(Rect rect, float rx, float ry, float y)
    {
        if (rect.IsEmpty || y < rect.Top || y >= rect.Bottom) return default;
        var left = rect.Left;
        var right = rect.Right;
        var dy = Math.Max(rect.Top + ry - y, y - (rect.Bottom - ry));
        if (dy > 0 && ry > 0 && rx > 0)
        {
            var normalizedY = dy / ry;
            var inset = rx * (1f - MathF.Sqrt(Math.Max(0, 1f - normalizedY * normalizedY)));
            left += inset;
            right -= inset;
        }
        // The sample at index i is centered at (i + 0.5) / CoverageSampleGrid.
        return ((int)MathF.Ceiling(Math.Clamp(left, 0, _bitmapWidth) * CoverageSampleGrid - 0.5f),
                (int)MathF.Ceiling(Math.Clamp(right, 0, _bitmapWidth) * CoverageSampleGrid - 0.5f));
    }

    private static int SamplesInPixel((int Start, int End) span, int start)
        => Math.Max(0, Math.Min(span.End, start + CoverageSampleGrid) - Math.Max(span.Start, start));

    private void DrawRectPixels(Rect rect, float width, Color color)
    {
        var w = (int)Math.Ceiling(width);
        BlendRectCoverage(new Rect(rect.X, rect.Y, rect.Width, w), color);
        BlendRectCoverage(new Rect(rect.X, rect.Bottom - w, rect.Width, w), color);
        BlendRectCoverage(new Rect(rect.X, rect.Y + w, w, rect.Height - w * 2), color);
        BlendRectCoverage(new Rect(rect.Right - w, rect.Y + w, w, rect.Height - w * 2), color);
    }

    // ── 椭圆 ──

    private void FillEllipse(Point center, float rx, float ry, Color color)
    {
        if (rx <= 0 || ry <= 0) return;
        RasterizeEllipse(center, rx, ry, 0, color);
    }

    private void DrawEllipse(Point center, float rx, float ry, Pen pen)
    {
        var color = (pen.Brush as SolidColorBrush)?.Color ?? Color.Black;
        if (rx <= 0 || ry <= 0 || pen.Width <= 0) return;
        RasterizeEllipse(center, rx, ry, pen.Width * _dpiScale, color);
    }

    // ── 线段 ──

    private void DrawLine(double x0, double y0, double x1, double y1, float width, Color color)
    {
        var dx = (float)(x1 - x0);
        var dy = (float)(y1 - y0);
        var lengthSquared = dx * dx + dy * dy;
        if (lengthSquared < 0.0001 || width <= 0) return;

        // Axis-aligned fast path
        if (Math.Abs(dx) < 0.01)
        {
            var x = (float)x0 - width / 2f;
            var top = (float)Math.Min(y0, y1);
            var h = (float)Math.Abs(dy);
            BlendRectCoverage(new Rect(x, top, width, Math.Max(1, h)), color);
            return;
        }
        if (Math.Abs(dy) < 0.01)
        {
            var y = (float)y0 - width / 2f;
            var left = (float)Math.Min(x0, x1);
            var w = (float)Math.Abs(dx);
            BlendRectCoverage(new Rect(left, y, Math.Max(1, w), width), color);
            return;
        }

        // Thick line: distance field with 4x4 samples.
        var radius = MathF.Max(0.5f, width / 2f);
        var radiusSquared = radius * radius;
        var inverseLengthSquared = 1f / lengthSquared;
        var startX = (float)x0;
        var startY = (float)y0;
        var sampleOffsets = new Vector4(0.125f, 0.375f, 0.625f, 0.875f);
        var lineDx = new Vector4(dx);
        var lineDy = new Vector4(dy);
        var inverseLength = new Vector4(inverseLengthSquared);
        var zero = Vector4.Zero;
        var one = Vector4.One;
        var minX = (int)Math.Floor(Math.Min(x0, x1) - radius - 1);
        var maxX = (int)Math.Ceiling(Math.Max(x0, x1) + radius + 1);
        var minY = (int)Math.Floor(Math.Min(y0, y1) - radius - 1);
        var maxY = (int)Math.Ceiling(Math.Max(y0, y1) + radius + 1);
        minX = Math.Max(0, minX);
        minY = Math.Max(0, minY);
        maxX = Math.Min(_bitmapWidth - 1, maxX);
        maxY = Math.Min(_bitmapHeight - 1, maxY);
        if (_hasClip)
        {
            minX = Math.Max(minX, (int)MathF.Floor(_clipLeft));
            minY = Math.Max(minY, (int)MathF.Floor(_clipTop));
            maxX = Math.Min(maxX, (int)MathF.Ceiling(_clipRight) - 1);
            maxY = Math.Min(maxY, (int)MathF.Ceiling(_clipBottom) - 1);
        }
        if (minX > maxX || minY > maxY) return;

        for (var y = minY; y <= maxY; y++)
        {
            var sampleXBase = new Vector4(minX - startX) + sampleOffsets;
            for (var x = minX; x <= maxX; x++)
            {
                var covered = 0;
                for (var sy = 0; sy < CoverageSampleGrid; sy++)
                {
                    var sampleY = y + (sy + 0.5f) / CoverageSampleGrid - startY;
                    var sampleYVector = new Vector4(sampleY);
                    var t = Vector4.Clamp(
                        (sampleXBase * lineDx + sampleYVector * lineDy) * inverseLength,
                        zero,
                        one);
                    var distanceX = sampleXBase - t * lineDx;
                    var distanceY = sampleYVector - t * lineDy;
                    var distanceSquared = distanceX * distanceX + distanceY * distanceY;
                    if (distanceSquared.X <= radiusSquared) covered++;
                    if (distanceSquared.Y <= radiusSquared) covered++;
                    if (distanceSquared.Z <= radiusSquared) covered++;
                    if (distanceSquared.W <= radiusSquared) covered++;
                }
                BlendPixelCoverage(x, y, color, covered, CoverageSampleCount);
                sampleXBase += Vector4.One;
            }
        }
    }

    private void RasterizeEllipse(Point center, float rx, float ry, float strokeWidth, Color color)
    {
        if (rx <= 0 || ry <= 0) return;

        // Solid fill: scanline (no supersampling) — dominant path for clock face
        if (strokeWidth <= 0)
        {
            FillEllipseScanline(center, rx, ry, color);
            return;
        }

        var halfStroke = strokeWidth / 2f;
        var outerRx = rx + halfStroke;
        var outerRy = ry + halfStroke;
        var innerRx = Math.Max(0, rx - halfStroke);
        var innerRy = Math.Max(0, ry - halfStroke);
        var x0 = Math.Max(0, (int)Math.Floor(center.X - outerRx - 1));
        var x1 = Math.Min(_bitmapWidth - 1, (int)Math.Ceiling(center.X + outerRx + 1));
        var y0 = Math.Max(0, (int)Math.Floor(center.Y - outerRy - 1));
        var y1 = Math.Min(_bitmapHeight - 1, (int)Math.Ceiling(center.Y + outerRy + 1));
        var hasInner = innerRx > 0 && innerRy > 0;
        var invOuterRx2 = 1f / (outerRx * outerRx);
        var invOuterRy2 = 1f / (outerRy * outerRy);
        var invInnerRx2 = hasInner ? 1f / (innerRx * innerRx) : 0f;
        var invInnerRy2 = hasInner ? 1f / (innerRy * innerRy) : 0f;

        for (var y = y0; y <= y1; y++)
        {
            var py0 = y + 0.125f - center.Y;
            var py1 = y + 0.375f - center.Y;
            var py2 = y + 0.625f - center.Y;
            var py3 = y + 0.875f - center.Y;
            var outerY0 = py0 * py0 * invOuterRy2;
            var outerY1 = py1 * py1 * invOuterRy2;
            var outerY2 = py2 * py2 * invOuterRy2;
            var outerY3 = py3 * py3 * invOuterRy2;
            if (outerY0 > 1f && outerY1 > 1f && outerY2 > 1f && outerY3 > 1f) continue;
            var rowExtent = 0f;
            if (outerY0 <= 1f) rowExtent = Math.Max(rowExtent, outerRx * MathF.Sqrt(1f - outerY0));
            if (outerY1 <= 1f) rowExtent = Math.Max(rowExtent, outerRx * MathF.Sqrt(1f - outerY1));
            if (outerY2 <= 1f) rowExtent = Math.Max(rowExtent, outerRx * MathF.Sqrt(1f - outerY2));
            if (outerY3 <= 1f) rowExtent = Math.Max(rowExtent, outerRx * MathF.Sqrt(1f - outerY3));
            var rowX0 = Math.Max(x0, (int)MathF.Floor(center.X - rowExtent - 1));
            var rowX1 = Math.Min(x1, (int)MathF.Ceiling(center.X + rowExtent + 1));
            var innerY0 = hasInner ? py0 * py0 * invInnerRy2 : 0f;
            var innerY1 = hasInner ? py1 * py1 * invInnerRy2 : 0f;
            var innerY2 = hasInner ? py2 * py2 * invInnerRy2 : 0f;
            var innerY3 = hasInner ? py3 * py3 * invInnerRy2 : 0f;

            for (var x = rowX0; x <= rowX1; x++)
            {
                var coverage = GetEllipseStrokeFeatherCoverage(
                    x + 0.5f - center.X,
                    y + 0.5f - center.Y,
                    outerRx,
                    outerRy,
                    innerRx,
                    innerRy,
                    hasInner);
                BlendPixelCoverage(x, y, color, coverage);
            }
        }
    }

    private void RasterizeTransformedEllipse(Point center, float rx, float ry, float strokeWidth, Color color)
    {
        if (rx <= 0 || ry <= 0) return;
        if (!Matrix3x2.Invert(_currentTransform, out var inverse)) return;

        var halfStroke = strokeWidth / 2f;
        var bounds = TransformRect(new Rect(
            center.X - rx - halfStroke,
            center.Y - ry - halfStroke,
            (rx + halfStroke) * 2,
            (ry + halfStroke) * 2));
        if (bounds.IsEmpty) return;

        var x0 = Math.Max(0, (int)MathF.Floor(bounds.Left - 1));
        var x1 = Math.Min(_bitmapWidth - 1, (int)MathF.Ceiling(bounds.Right + 1));
        var y0 = Math.Max(0, (int)MathF.Floor(bounds.Top - 1));
        var y1 = Math.Min(_bitmapHeight - 1, (int)MathF.Ceiling(bounds.Bottom + 1));

        var outerRx = rx + halfStroke;
        var outerRy = ry + halfStroke;
        var innerRx = rx - halfStroke;
        var innerRy = ry - halfStroke;
        var hasInner = strokeWidth > 0 && innerRx > 0 && innerRy > 0;
        var invOuterRx2 = 1f / (outerRx * outerRx);
        var invOuterRy2 = 1f / (outerRy * outerRy);
        var invInnerRx2 = hasInner ? 1f / (innerRx * innerRx) : 0f;
        var invInnerRy2 = hasInner ? 1f / (innerRy * innerRy) : 0f;
        var sampleInset = 0.5f / CoverageSampleGrid;

        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                if (strokeWidth <= 0 && IsTransformedEllipsePixelFullyCovered(
                        x, y, sampleInset, inverse, center, invOuterRx2, invOuterRy2))
                {
                    BlendPixelCoverage(x, y, color, CoverageSampleCount, CoverageSampleCount);
                    continue;
                }

                var covered = 0;
                for (var sy = 0; sy < CoverageSampleGrid; sy++)
                {
                    for (var sx = 0; sx < CoverageSampleGrid; sx++)
                    {
                        var px = x + (sx + 0.5f) / CoverageSampleGrid;
                        var py = y + (sy + 0.5f) / CoverageSampleGrid;
                        var dx = px * inverse.M11 + py * inverse.M21 + inverse.M31 - center.X;
                        var dy = px * inverse.M12 + py * inverse.M22 + inverse.M32 - center.Y;
                        var insideOuter = dx * dx * invOuterRx2 + dy * dy * invOuterRy2 <= 1f;
                        var insideInner = hasInner && dx * dx * invInnerRx2 + dy * dy * invInnerRy2 < 1f;
                        if (insideOuter && !insideInner) covered++;
                    }
                }

                BlendPixelCoverage(x, y, color, covered, CoverageSampleCount);
            }
        }
    }

    private static bool IsTransformedEllipsePixelFullyCovered(
        int x, int y, float sampleInset, Matrix3x2 inverse, Point center, float invRx2, float invRy2)
    {
        return IsTransformedEllipseSampleInside(x + sampleInset, y + sampleInset, inverse, center, invRx2, invRy2) &&
               IsTransformedEllipseSampleInside(x + 1f - sampleInset, y + sampleInset, inverse, center, invRx2, invRy2) &&
               IsTransformedEllipseSampleInside(x + sampleInset, y + 1f - sampleInset, inverse, center, invRx2, invRy2) &&
               IsTransformedEllipseSampleInside(x + 1f - sampleInset, y + 1f - sampleInset, inverse, center, invRx2, invRy2);
    }

    private static bool IsTransformedEllipseSampleInside(
        float x, float y, Matrix3x2 inverse, Point center, float invRx2, float invRy2)
    {
        var dx = x * inverse.M11 + y * inverse.M21 + inverse.M31 - center.X;
        var dy = x * inverse.M12 + y * inverse.M22 + inverse.M32 - center.Y;
        return dx * dx * invRx2 + dy * dy * invRy2 <= 1f;
    }

    private void FillEllipseScanline(Point center, float rx, float ry, Color color)
    {
        var y0 = Math.Max(0, (int)Math.Floor(center.Y - ry - 1));
        var y1 = Math.Min(_bitmapHeight - 1, (int)Math.Ceiling(center.Y + ry + 1));
        var invRy2 = 1f / (ry * ry);
        if (float.IsInfinity(invRy2) || float.IsNaN(invRy2)) return;
        var sampleInset = 0.5f / CoverageSampleGrid;

        for (var y = y0; y <= y1; y++)
        {
            var maxExtent = 0f;
            var minExtent = float.MaxValue;
            for (var sy = 0; sy < CoverageSampleGrid; sy++)
            {
                var dy = y + (sy + 0.5f) / CoverageSampleGrid - center.Y;
                var normalizedY = dy * dy * invRy2;
                var extent = normalizedY <= 1f ? rx * MathF.Sqrt(1f - normalizedY) : 0f;
                maxExtent = Math.Max(maxExtent, extent);
                minExtent = Math.Min(minExtent, extent);
            }

            if (maxExtent <= 0) continue;

            var edgeStart = Math.Max(0, (int)MathF.Floor(center.X - maxExtent - 1));
            var edgeEnd = Math.Min(_bitmapWidth, (int)MathF.Ceiling(center.X + maxExtent + 1));
            var fillStart = Math.Clamp(
                (int)MathF.Ceiling(center.X - minExtent - sampleInset), edgeStart, edgeEnd);
            var fillEnd = Math.Clamp(
                (int)MathF.Floor(center.X + minExtent - (1f - sampleInset)) + 1, fillStart, edgeEnd);

            for (var x = edgeStart; x < fillStart; x++)
                BlendEllipseFeatherEdgePixel(center, rx, ry, color, x, y);

            if (fillStart < fillEnd)
                BlendRect(new Rect(fillStart, y, fillEnd - fillStart, 1), color);

            for (var x = fillEnd; x < edgeEnd; x++)
                BlendEllipseFeatherEdgePixel(center, rx, ry, color, x, y);
        }
    }

    private void BlendEllipseFeatherEdgePixel(Point center, float rx, float ry, Color color, int x, int y)
    {
        if (x < 0 || x >= _bitmapWidth || y < 0 || y >= _bitmapHeight) return;
        var coverage = GetEllipseFeatherCoverage(x + 0.5f - center.X, y + 0.5f - center.Y, rx, ry);
        BlendPixelCoverage(x, y, color, coverage);
    }

    private static byte GetEllipseStrokeFeatherCoverage(
        float dx, float dy, float outerRx, float outerRy, float innerRx, float innerRy, bool hasInner)
    {
        var outer = GetEllipseFeatherCoverage(dx, dy, outerRx, outerRy);
        if (!hasInner || outer == 0) return outer;

        var inner = 255 - GetEllipseFeatherCoverage(dx, dy, innerRx, innerRy);
        return (byte)Math.Min(outer, inner);
    }

    private static byte GetEllipseFeatherCoverage(float dx, float dy, float rx, float ry)
    {
        var distance = MathF.Sqrt(dx * dx + dy * dy);
        if (distance <= float.Epsilon) return 255;

        var ux = dx / distance;
        var uy = dy / distance;
        var radius = 1f / MathF.Sqrt(ux * ux / (rx * rx) + uy * uy / (ry * ry));
        return (byte)Math.Clamp((int)((radius + 0.5f - distance) * 255f), 0, 255);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BlendPixelCoverage(int x, int y, Color color, int coveredSamples, int sampleCount)
    {
        if (coveredSamples <= 0) return;
        _coverageRecorder?.Record(x, y, coveredSamples);
        if ((uint)x >= (uint)_bitmapWidth || (uint)y >= (uint)_bitmapHeight) return;
        if (!IsPointVisible(x + 0.5f, y + 0.5f)) return;
        var alpha = sampleCount == CoverageSampleCount
            ? GetCoverageAlpha(color.A, coveredSamples)
            : ApplyOpacity((byte)Math.Clamp(
                (color.A * coveredSamples + sampleCount / 2) / sampleCount, 0, 255));
        BlendPixelCore(x, y, color.R, color.G, color.B, alpha);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BlendGlyphCoverage(int x, int y, Color color, byte coverage, SkiaMaskColor? skiaInk)
    {
        if (skiaInk is not { } ink) { BlendPixelCoverage(x, y, color, coverage); return; }
        if (coverage == 0 || (uint)x >= (uint)_bitmapWidth || (uint)y >= (uint)_bitmapHeight) return;
        if (IsPointVisible(x + 0.5f, y + 0.5f)) ink.Blend(_surface.GetRowSpan(y).Slice(x * 4, 4), coverage);
    }

    private void BlendPixelCoverage(int x, int y, Color color, byte coverage)
    {
        if (coverage == 0) return;
        if ((uint)x >= (uint)_bitmapWidth || (uint)y >= (uint)_bitmapHeight) return;
        if (!IsPointVisible(x + 0.5f, y + 0.5f)) return;
        var alpha = coverage == 255 ? ApplyOpacity(color.A) : GetByteCoverageAlpha(color.A, coverage);
        BlendPixelCore(x, y, color.R, color.G, color.B, alpha);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte GetCoverageAlpha(byte sourceAlpha, int coveredSamples)
    {
        if (_coverageAlphaSource != sourceAlpha || _coverageAlphaOpacity != _currentOpacity)
        {
            _coverageAlphaSource = sourceAlpha;
            _coverageAlphaOpacity = _currentOpacity;
            for (var covered = 1; covered <= CoverageSampleCount; covered++)
            {
                var coverageAlpha = (byte)(sourceAlpha * covered / CoverageSampleCount);
                _coverageAlphaLookup[covered] = ApplyOpacity(coverageAlpha);
            }
        }
        return _coverageAlphaLookup[coveredSamples];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte GetByteCoverageAlpha(byte sourceAlpha, byte coverage)
    {
        if (_byteCoverageAlphaSource != sourceAlpha || _byteCoverageAlphaOpacity != _currentOpacity)
        {
            _byteCoverageAlphaSource = sourceAlpha;
            _byteCoverageAlphaOpacity = _currentOpacity;
            for (var value = 1; value < _byteCoverageAlphaLookup.Length; value++)
            {
                var coverageAlpha = (byte)(sourceAlpha * value / 255);
                _byteCoverageAlphaLookup[value] = ApplyOpacity(coverageAlpha);
            }
        }
        return _byteCoverageAlphaLookup[coverage];
    }

    private void DrawPolyline(List<(double x, double y)> points, float width, Color color, List<int> figureStarts)
    {
        if (width <= 0 || color.A == 0) return;
        if (points.Count == 2 && !figureStarts.Contains(1))
        {
            DrawLine(points[0].x, points[0].y, points[1].x, points[1].y, width, color);
            return;
        }

        var segments = new List<StrokeSegment>(points.Count - 1);
        var minX = _bitmapWidth;
        var minY = _bitmapHeight;
        var maxX = -1;
        var maxY = -1;
        var nextFigure = 0;
        var onlySegmentIndex = -1;
        var onlySegmentEnd = -1;
        for (var i = 0; i < points.Count - 1; i++)
        {
            while (nextFigure < figureStarts.Count && figureStarts[nextFigure] < i + 1) nextFigure++;
            if (nextFigure < figureStarts.Count && figureStarts[nextFigure] == i + 1) continue;
            var startIndex = i;
            var endIndex = i + 1;
            var figureEnd = nextFigure < figureStarts.Count ? figureStarts[nextFigure] : points.Count;
            // Exact, same-direction collinear vertices carry no stroke geometry. Merge
            // them before the old minimum-length rules so subdivision stays invariant.
            while (endIndex + 1 < figureEnd &&
                IsRedundantStrokeVertex(points[startIndex], points[endIndex], points[endIndex + 1])) endIndex++;
            i = endIndex - 1;
            if (!TryPrepareStrokeSegment(points[startIndex], points[endIndex], width, out var segment)) continue;
            segments.Add(segment);
            onlySegmentIndex = startIndex;
            onlySegmentEnd = endIndex;
            minX = Math.Min(minX, segment.MinX);
            minY = Math.Min(minY, segment.MinY);
            maxX = Math.Max(maxX, segment.MaxX);
            maxY = Math.Max(maxY, segment.MaxY);
        }
        if (segments.Count == 0) return;
        if (segments.Count == 1)
        {
            var start = points[onlySegmentIndex];
            var end = points[onlySegmentEnd];
            DrawLine(start.x, start.y, end.x, end.y, width, color);
            return;
        }

        // A mask stores the identity of all 4x4 samples, not just a coverage count.
        // Tile it so a large/sparse path never rents a full-canvas coverage buffer.
        const int maxTilePixels = 64 * 1024;
        var tileWidth = Math.Min(maxX - minX + 1, maxTilePixels);
        var tileHeight = Math.Min(maxY - minY + 1, maxTilePixels / tileWidth);
        var buffer = ArrayPool<ushort>.Shared.Rent(tileWidth * tileHeight);
        try
        {
            for (var top = minY; top <= maxY; top += tileHeight)
            for (var left = minX; left <= maxX; left += tileWidth)
            {
                var w = Math.Min(tileWidth, maxX - left + 1);
                var h = Math.Min(tileHeight, maxY - top + 1);
                var mask = buffer.AsSpan(0, w * h);
                mask.Clear();
                foreach (var segment in segments)
                    UnionStrokeSegment(segment, left, top, w, h, mask);
                for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    var samples = mask[y * w + x];
                    if (samples != 0)
                        BlendPixelCoverage(left + x, top + y, color, BitOperations.PopCount((uint)samples), CoverageSampleCount);
                }
            }
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(buffer);
        }
    }

    private static bool IsRedundantStrokeVertex((double x, double y) a, (double x, double y) b, (double x, double y) c)
    {
        var dx = b.x - a.x;
        var dy = b.y - a.y;
        var nextDx = c.x - b.x;
        var nextDy = c.y - b.y;
        return double.IsFinite(dx) && double.IsFinite(dy) && double.IsFinite(nextDx) && double.IsFinite(nextDy) &&
            dx * nextDy == dy * nextDx && dx * nextDx + dy * nextDy >= 0;
    }

    private readonly record struct StrokeSegment(
        int MinX, int MinY, int MaxX, int MaxY, Rect? AxisRect,
        float StartX, float StartY, float Dx, float Dy, float InverseLengthSquared, float RadiusSquared);

    private bool TryPrepareStrokeSegment((double x, double y) start, (double x, double y) end, float width, out StrokeSegment segment)
    {
        segment = default;
        var dx = (float)(end.x - start.x);
        var dy = (float)(end.y - start.y);
        var lengthSquared = dx * dx + dy * dy;
        if (lengthSquared < 0.0001 || width <= 0) return false;
        Rect? axisRect = null;
        if (Math.Abs(dx) < .01)
            axisRect = new Rect((float)start.x - width / 2f, (float)Math.Min(start.y, end.y), width, Math.Max(1, Math.Abs(dy)));
        else if (Math.Abs(dy) < .01)
            axisRect = new Rect((float)Math.Min(start.x, end.x), (float)start.y - width / 2f, Math.Max(1, Math.Abs(dx)), width);
        var radius = MathF.Max(.5f, width / 2f);
        int minX, minY, maxX, maxY;
        if (axisRect is { } rect)
        {
            minX = (int)MathF.Floor(rect.Left);
            minY = (int)MathF.Floor(rect.Top);
            maxX = (int)MathF.Ceiling(rect.Right);
            maxY = (int)MathF.Ceiling(rect.Bottom);
        }
        else
        {
            minX = (int)Math.Floor(Math.Min(start.x, end.x) - radius - 1);
            minY = (int)Math.Floor(Math.Min(start.y, end.y) - radius - 1);
            maxX = (int)Math.Ceiling(Math.Max(start.x, end.x) + radius + 1);
            maxY = (int)Math.Ceiling(Math.Max(start.y, end.y) + radius + 1);
        }
        minX = Math.Max(0, minX);
        minY = Math.Max(0, minY);
        maxX = Math.Min(_bitmapWidth - 1, maxX);
        maxY = Math.Min(_bitmapHeight - 1, maxY);
        if (_hasClip)
        {
            minX = Math.Max(minX, (int)MathF.Floor(_clipLeft));
            minY = Math.Max(minY, (int)MathF.Floor(_clipTop));
            maxX = Math.Min(maxX, (int)MathF.Ceiling(_clipRight) - 1);
            maxY = Math.Min(maxY, (int)MathF.Ceiling(_clipBottom) - 1);
        }
        if (minX > maxX || minY > maxY) return false;
        segment = new StrokeSegment(minX, minY, maxX, maxY, axisRect,
            (float)start.x, (float)start.y, dx, dy, 1f / lengthSquared, radius * radius);
        return true;
    }

    private static void UnionStrokeSegment(StrokeSegment segment, int left, int top, int width, int height, Span<ushort> mask)
    {
        var minX = Math.Max(segment.MinX, left);
        var minY = Math.Max(segment.MinY, top);
        var maxX = Math.Min(segment.MaxX, left + width - 1);
        var maxY = Math.Min(segment.MaxY, top + height - 1);
        if (minX > maxX || minY > maxY) return;
        if (segment.AxisRect is { } rect)
        {
            for (var y = minY; y <= maxY; y++)
            {
                var rows = 0;
                for (var sy = 0; sy < CoverageSampleGrid; sy++)
                {
                    var py = y + (sy + .5f) / CoverageSampleGrid;
                    if (py >= rect.Top && py < rect.Bottom) rows |= 1 << (sy * CoverageSampleGrid);
                }
                if (rows == 0) continue;
                for (var x = minX; x <= maxX; x++)
                {
                    var columns = 0;
                    for (var sx = 0; sx < CoverageSampleGrid; sx++)
                    {
                        var px = x + (sx + .5f) / CoverageSampleGrid;
                        if (px >= rect.Left && px < rect.Right) columns |= 1 << sx;
                    }
                    mask[(y - top) * width + x - left] |= (ushort)(rows * columns);
                }
            }
            return;
        }

        // Match DrawLine's Vector4 arithmetic and incremental sample-X sequence.
        // In particular, restarting with x-StartX at a tile boundary changes rounding.
        var offsets = new Vector4(.125f, .375f, .625f, .875f);
        var lineDx = new Vector4(segment.Dx);
        var lineDy = new Vector4(segment.Dy);
        var inverseLength = new Vector4(segment.InverseLengthSquared);
        var radiusSquared = new Vector4(segment.RadiusSquared);
        var firstX = new Vector4(segment.MinX - segment.StartX) + offsets;
        for (var skippedX = segment.MinX; skippedX < minX; skippedX++)
        {
            var next = firstX + Vector4.One;
            if (next == firstX) break;
            firstX = next;
        }
        for (var y = minY; y <= maxY; y++)
        {
            var sampleX = firstX;
            for (var x = minX; x <= maxX; x++)
            {
                var index = (y - top) * width + x - left;
                var samples = mask[index];
                if (samples != ushort.MaxValue)
                {
                    for (var sy = 0; sy < CoverageSampleGrid; sy++)
                    {
                        var sampleY = new Vector4(y + (sy + .5f) / CoverageSampleGrid - segment.StartY);
                        var t = Vector4.Clamp((sampleX * lineDx + sampleY * lineDy) * inverseLength, Vector4.Zero, Vector4.One);
                        var distanceX = sampleX - t * lineDx;
                        var distanceY = sampleY - t * lineDy;
                        var distanceSquared = distanceX * distanceX + distanceY * distanceY;
                        var bit = sy * CoverageSampleGrid;
                        var covered = Vector4.LessThanOrEqual(distanceSquared, radiusSquared);
                        samples |= (ushort)(covered.ExtractMostSignificantBits() << bit);
                    }
                    mask[index] = samples;
                }
                sampleX += Vector4.One;
            }
        }
    }

    // ── 多边形填充（扫描线） ──

    private static bool IsLineContour(PathGeometry path)
    {
        if (path.Commands.Count < 3 || path.Commands[0] is not MoveToCmd) return false;
        for (var index = 1; index < path.Commands.Count; index++)
            if (path.Commands[index] is not LineToCmd &&
                (index != path.Commands.Count - 1 || path.Commands[index] is not CloseCmd)) return false;
        return true;
    }

    private void FillPolygon(List<(double x, double y)> points, Color color, bool scanline)
    {
        FillPolygonPoints(points, color, scanline);
    }

    private void FillPolygonPoints(List<(double x, double y)> points, Color color, bool scanline)
    {
        if (points.Count < 3) return;
        var minY = (int)Math.Floor(points.Min(p => p.y));
        var maxY = (int)Math.Ceiling(points.Max(p => p.y));
        var minX = (int)Math.Floor(points.Min(p => p.x));
        var maxX = (int)Math.Ceiling(points.Max(p => p.x));
        minX = Math.Max(0, minX - 1);
        minY = Math.Max(0, minY);
        maxX = Math.Min(_bitmapWidth - 1, maxX + 1);
        maxY = Math.Min(_bitmapHeight - 1, maxY);
        if (_hasClip)
        {
            minX = Math.Max(minX, (int)MathF.Floor(_clipLeft));
            minY = Math.Max(minY, (int)MathF.Floor(_clipTop));
            maxX = Math.Min(maxX, (int)MathF.Ceiling(_clipRight) - 1);
            maxY = Math.Min(maxY, (int)MathF.Ceiling(_clipBottom) - 1);
        }
        if (minX > maxX || minY > maxY) return;
        if (scanline && TryFillPolygonScanlines(points, color, minX, minY, maxX, maxY)) return;

        for (var y = minY; y <= maxY; y++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                var covered = 0;
                for (var sy = 0; sy < CoverageSampleGrid; sy++)
                for (var sx = 0; sx < CoverageSampleGrid; sx++)
                    if (IsPointInPolygon(points, x + (sx + 0.5) / CoverageSampleGrid, y + (sy + 0.5) / CoverageSampleGrid))
                        covered++;

                BlendPixelCoverage(x, y, color, covered, CoverageSampleCount);
            }
        }
    }

    private bool TryFillPolygonScanlines(List<(double x, double y)> points, Color color, int minX, int minY, int maxX, int maxY)
    {
        foreach (var point in points)
            if (!double.IsFinite(point.x) || !double.IsFinite(point.y)) return false;
        var width = maxX - minX + 1;
        double[]? rentedCrossings = null;
        byte[]? rentedCoverage = null;
        Span<double> crossings = points.Count <= 64 ? stackalloc double[points.Count]
            : (rentedCrossings = ArrayPool<double>.Shared.Rent(points.Count)).AsSpan(0, points.Count);
        Span<byte> coverage = width <= 256 ? stackalloc byte[width]
            : (rentedCoverage = ArrayPool<byte>.Shared.Rent(width)).AsSpan(0, width);
        try
        {
            PolygonScanlineFillCount++;
            for (var y = minY; y <= maxY; y++)
            {
                coverage.Clear();
                for (var sy = 0; sy < CoverageSampleGrid; sy++)
                {
                    var sampleY = y + (sy + 0.5) / CoverageSampleGrid;
                    var count = 0;
                    for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
                    {
                        var (xi, yi) = points[i];
                        var (xj, yj) = points[j];
                        if ((yi > sampleY) == (yj > sampleY)) continue;
                        // Keep IsPointInPolygon's exact arithmetic and half-open edge test.
                        crossings[count++] = (xj - xi) * (sampleY - yi) / (yj - yi) + xi;
                    }
                    crossings[..count].Sort();
                    for (var pair = 0; pair < count; pair += 2)
                    {
                        var start = FindPolygonSampleBoundary(crossings[pair], minX, width * CoverageSampleGrid);
                        var end = FindPolygonSampleBoundary(crossings[pair + 1], minX, width * CoverageSampleGrid);
                        // Each span covers the very same horizontal sample indices [start,end).
                        while (start < end && (start & (CoverageSampleGrid - 1)) != 0)
                            coverage[start++ / CoverageSampleGrid]++;
                        while (start + CoverageSampleGrid <= end)
                        {
                            coverage[start / CoverageSampleGrid] += CoverageSampleGrid;
                            start += CoverageSampleGrid;
                        }
                        while (start < end) coverage[start++ / CoverageSampleGrid]++;
                    }
                }
                // Preserve original row-major blending/recording and independent source-over calls.
                for (var x = 0; x < width; x++)
                    if (coverage[x] != 0) BlendPixelCoverage(minX + x, y, color, coverage[x], CoverageSampleCount);
            }
            return true;
        }
        finally
        {
            if (rentedCrossings is not null) ArrayPool<double>.Shared.Return(rentedCrossings);
            if (rentedCoverage is not null) ArrayPool<byte>.Shared.Return(rentedCoverage);
        }
    }

    private static int FindPolygonSampleBoundary(double crossing, int minX, int sampleCount)
    {
        var lower = 0;
        var upper = sampleCount;
        while (lower < upper)
        {
            var middle = lower + (upper - lower) / 2;
            var sampleX = minX + middle / CoverageSampleGrid + (middle % CoverageSampleGrid + 0.5) / CoverageSampleGrid;
            if (sampleX >= crossing) upper = middle;
            else lower = middle + 1;
        }
        return lower;
    }

    private static bool IsPointInPolygon(List<(double x, double y)> points, double x, double y)
    {
        var inside = false;
        for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
        {
            var (xi, yi) = points[i];
            var (xj, yj) = points[j];
            if ((yi > y) == (yj > y)) continue;
            var intersectionX = (xj - xi) * (y - yi) / (yj - yi) + xi;
            if (x < intersectionX) inside = !inside;
        }
        return inside;
    }

    // ── 路径展开 ──

    private static List<(double x, double y)> FlattenPath(PathGeometry path, Matrix3x2 transform, List<int>? figureStarts = null)
    {
        var points = new List<(double x, double y)>();
        double curX = 0, curY = 0;
        foreach (var cmd in path.Commands)
        {
            switch (cmd)
            {
                case MoveToCmd m:
                    figureStarts?.Add(points.Count);
                    curX = m.Point.X; curY = m.Point.Y;
                    points.Add((curX, curY));
                    break;
                case LineToCmd l:
                    curX = l.Point.X; curY = l.Point.Y;
                    points.Add((curX, curY));
                    break;
                case ArcToCmd a:
                    var steps = 16;
                    for (int i = 0; i <= steps; i++)
                    {
                        var t = (double)i / steps;
                        var angle = a.StartAngle + t * a.SweepAngle;
                        var x = a.Oval.X + a.Oval.Width / 2 + a.Oval.Width / 2 * Math.Cos(angle * Math.PI / 180);
                        var y = a.Oval.Y + a.Oval.Height / 2 + a.Oval.Height / 2 * Math.Sin(angle * Math.PI / 180);
                        points.Add((x, y));
                        curX = x; curY = y;
                    }
                    break;
                case CloseCmd:
                    if (points.Count > 0)
                        points.Add(points[figureStarts is { Count: > 0 } ? figureStarts[^1] : 0]);
                    break;
            }
        }
        if (!transform.IsIdentity)
        {
            for (var i = 0; i < points.Count; i++)
            {
                var point = Vector2.Transform(new Vector2((float)points[i].x, (float)points[i].y), transform);
                points[i] = (point.X, point.Y);
            }
        }
        return points;
    }

    // ── 位图混合 ──

    private void BlendBitmap(Bitmap src, Rect srcRect, Rect dest)
    {
        var dx0 = (int)Math.Round(dest.X);
        var dy0 = (int)Math.Round(dest.Y);
        var dw = (int)Math.Round(dest.Width);
        var dh = (int)Math.Round(dest.Height);
        var sx0 = (int)Math.Round(srcRect.X);
        var sy0 = (int)Math.Round(srcRect.Y);
        var sw = (int)Math.Round(srcRect.Width);
        var sh = (int)Math.Round(srcRect.Height);
        if (sw <= 0 || sh <= 0 || dw <= 0 || dh <= 0) return;

        if (dw == sw && dh == sh && TryBlendBitmapUnscaled(src, sx0, sy0, sw, sh, dx0, dy0))
            return;

        var destBounds = ClipRect(new Rect(dx0, dy0, dw, dh));
        var startX = Math.Max(0, (int)MathF.Floor(destBounds.Left) - dx0);
        var startY = Math.Max(0, (int)MathF.Floor(destBounds.Top) - dy0);
        var endX = Math.Min(dw, (int)MathF.Ceiling(destBounds.Right) - dx0);
        var endY = Math.Min(dh, (int)MathF.Ceiling(destBounds.Bottom) - dy0);
        var canClipSpan = _hasGeometryClip && _clipStack.Peek().IsConvex;
        var needsPointClip = _hasGeometryClip && !canClipSpan;

        for (int dy = startY; dy < endY; dy++)
        {
            var sy = sy0 + dy * sh / dh;
            if (sy < 0 || sy >= src.Height) continue;
            var dstY = dy0 + dy;
            if (dstY < 0 || dstY >= _bitmapHeight) continue;
            var dstSpan = _surface.GetRowSpan(dstY);
            var first = startX;
            var end = endX;
            if (canClipSpan) TrimConvexClipSpan(dstY, dx0, ref first, ref end);
            for (int dx = first; dx < end; dx++)
            {
                var sx = sx0 + dx * sw / dw;
                if (sx < 0 || sx >= src.Width) continue;
                var dstX = dx0 + dx;
                if (dstX < 0 || dstX >= _bitmapWidth) continue;
                if (needsPointClip && !IsPointVisible(dstX + 0.5f, dstY + 0.5f)) continue;
                var srcIdx = sy * src.Stride + sx * 4;
                var di = dstX * 4;
                var sa = ApplyOpacity(src.Pixels[srcIdx + 3]);
                if (sa == 0) continue;
                var sr = src.Pixels[srcIdx + 2];
                var sg = src.Pixels[srcIdx + 1];
                var sb = src.Pixels[srcIdx];
                if (sa == 255)
                {
                    dstSpan[di] = sb;
                    dstSpan[di + 1] = sg;
                    dstSpan[di + 2] = sr;
                    dstSpan[di + 3] = 255;
                }
                else
                {
                    BlendStraightBitmapPixel(dstSpan, di, sb, sg, sr, sa);
                }
            }
        }
    }

    private bool TryBlendBitmapUnscaled(Bitmap src, int sx0, int sy0, int width, int height, int dx0, int dy0)
    {
        if (_hasGeometryClip) return false;
        var copyX0 = Math.Max(0, Math.Max(-dx0, -sx0));
        var copyY0 = Math.Max(0, Math.Max(-dy0, -sy0));
        var copyX1 = Math.Min(width, Math.Min(_bitmapWidth - dx0, src.Width - sx0));
        var copyY1 = Math.Min(height, Math.Min(_bitmapHeight - dy0, src.Height - sy0));
        var clipped = ClipRect(new Rect(dx0, dy0, width, height));
        copyX0 = Math.Max(copyX0, (int)MathF.Floor(clipped.Left) - dx0);
        copyY0 = Math.Max(copyY0, (int)MathF.Floor(clipped.Top) - dy0);
        copyX1 = Math.Min(copyX1, (int)MathF.Ceiling(clipped.Right) - dx0);
        copyY1 = Math.Min(copyY1, (int)MathF.Ceiling(clipped.Bottom) - dy0);
        if (copyX0 >= copyX1 || copyY0 >= copyY1) return true;
        if (_currentOpacity < 1f) return false;

        var copyWidthBytes = (copyX1 - copyX0) * 4;
        for (var y = copyY0; y < copyY1; y++)
        {
            var srcOffset = (sy0 + y) * src.Stride + (sx0 + copyX0) * 4;
            var srcSpan = src.Pixels.AsSpan(srcOffset, copyWidthBytes);
            var dstSpan = _surface.GetRowSpan(dy0 + y).Slice((dx0 + copyX0) * 4, copyWidthBytes);

            if (IsOpaqueBgraRow(srcSpan))
                srcSpan.CopyTo(dstSpan);
            else
                BlendBitmapRow(srcSpan, dstSpan);
        }
        return true;
    }

    private static bool IsOpaqueBgraRow(ReadOnlySpan<byte> row)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(row);
        var offset = 0;
        if (Vector.IsHardwareAccelerated && pixels.Length >= Vector<uint>.Count)
        {
            var alphaMask = new Vector<uint>(AlphaMask);
            for (; offset <= pixels.Length - Vector<uint>.Count; offset += Vector<uint>.Count)
            {
                var values = new Vector<uint>(pixels.Slice(offset, Vector<uint>.Count));
                if (!Vector.EqualsAll(values & alphaMask, alphaMask)) return false;
            }
        }
        for (; offset < pixels.Length; offset++)
            if ((pixels[offset] & AlphaMask) != AlphaMask) return false;
        return true;
    }

    private Color ApplyOpacity(Color color)
    {
        if (_currentOpacity >= 1f) return color;
        return new Color(color.R, color.G, color.B, ApplyOpacity(color.A));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte ApplyOpacity(byte alpha) =>
        (byte)Math.Clamp((int)MathF.Round(alpha * _currentOpacity), 0, 255);

    private static void BlendBitmapRow(ReadOnlySpan<byte> srcSpan, Span<byte> dstSpan)
    {
        for (var i = 0; i < srcSpan.Length; i += 4)
        {
            var sa = srcSpan[i + 3];
            if (sa == 0) continue;
            var sb = srcSpan[i];
            var sg = srcSpan[i + 1];
            var sr = srcSpan[i + 2];
            if (sa == 255)
            {
                dstSpan[i] = sb;
                dstSpan[i + 1] = sg;
                dstSpan[i + 2] = sr;
                dstSpan[i + 3] = 255;
                continue;
            }

            BlendStraightBitmapPixel(dstSpan, i, sb, sg, sr, sa);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendStraightBitmapPixel(Span<byte> destination, int offset, byte blue, byte green, byte red, byte sourceAlpha)
    {
        var destinationAlpha = destination[offset + 3];
        var inverseAlpha = 255 - sourceAlpha;
        if (destinationAlpha == 0)
        {
            destination[offset] = blue;
            destination[offset + 1] = green;
            destination[offset + 2] = red;
            destination[offset + 3] = sourceAlpha;
            return;
        }
        if (destinationAlpha == 255)
        {
            // Keep the existing opaque-root truncation exactly.
            destination[offset] = (byte)((blue * sourceAlpha + destination[offset] * inverseAlpha) / 255);
            destination[offset + 1] = (byte)((green * sourceAlpha + destination[offset + 1] * inverseAlpha) / 255);
            destination[offset + 2] = (byte)((red * sourceAlpha + destination[offset + 2] * inverseAlpha) / 255);
            return;
        }
        var alphaNumerator = sourceAlpha * 255 + destinationAlpha * inverseAlpha;
        if (alphaNumerator == 0) return;
        // Straight BGRA: normalize by the unquantized alpha, not the final stored byte.
        destination[offset] = (byte)((blue * sourceAlpha * 255 + destination[offset] * destinationAlpha * inverseAlpha) / alphaNumerator);
        destination[offset + 1] = (byte)((green * sourceAlpha * 255 + destination[offset + 1] * destinationAlpha * inverseAlpha) / alphaNumerator);
        destination[offset + 2] = (byte)((red * sourceAlpha * 255 + destination[offset + 2] * destinationAlpha * inverseAlpha) / alphaNumerator);
        destination[offset + 3] = (byte)((alphaNumerator + 127) / 255);
    }

    private static void CompositeLayerRow(Span<byte> layer, Span<byte> background, float opacity)
    {
        for (var i = 0; i < layer.Length; i += 4)
        {
            var sourceAlpha = (byte)Math.Clamp((int)MathF.Round(layer[i + 3] * opacity), 0, 255);
            if (sourceAlpha == 0) continue;

            BlendStraightBitmapPixel(background, i, layer[i], layer[i + 1], layer[i + 2], sourceAlpha);
        }
    }

    private LayerPixelBounds GetLayerPixelBounds(Rect bounds)
    {
        if (_hasClip) bounds = Rect.Intersect(bounds, _clipStack.Peek().Bounds);
        if (_layerStack.Count > 0)
        {
            var parent = _layerStack.Peek();
            bounds = Rect.Intersect(bounds, new Rect(parent.X, parent.Y, parent.Width, parent.Height));
        }
        if (bounds.IsEmpty) return default;

        var left = Math.Clamp((int)MathF.Floor(bounds.Left), 0, _bitmapWidth);
        var top = Math.Clamp((int)MathF.Floor(bounds.Top), 0, _bitmapHeight);
        var right = Math.Clamp((int)MathF.Ceiling(bounds.Right), left, _bitmapWidth);
        var bottom = Math.Clamp((int)MathF.Ceiling(bounds.Bottom), top, _bitmapHeight);
        return new LayerPixelBounds(left, top, right - left, bottom - top);
    }

    private void ReleaseLayers(bool restoreBackground)
    {
        while (_layerStack.Count > 0)
        {
            var layer = _layerStack.Pop();
            if (!layer.HasBuffer) continue;
            if (restoreBackground)
            {
                var stride = layer.Width * 4;
                for (var rowIndex = 0; rowIndex < layer.Height; rowIndex++)
                {
                    layer.Background.AsSpan(rowIndex * stride, stride).CopyTo(
                        _surface.GetRowSpan(layer.Y + rowIndex).Slice(layer.X * 4, stride));
                }
            }
            _layerBufferPool.Return(layer.Background);
        }
    }

    private readonly record struct LayerPixelBounds(int X, int Y, int Width, int Height);
    private readonly record struct LayerState(
        byte[] Background,
        int X,
        int Y,
        int Width,
        int Height,
        float Opacity,
        bool HasBuffer);

    // ── 文字光栅化（简易字形） ──

    private void RenderText(TextLayout textLayout, Point origin, Color color, bool managedSkia)
    {
        if (managedSkia ? FontCollection.Shared.HasAnyFont : _glyphRasterizer.IsAvailable)
        {
            RenderSystemText(textLayout, origin, color, managedSkia);
            return;
        }

        textLayout = ScaleTextLayout(textLayout);
        var fontSize = textLayout.Font.Size;
        var lineHeight = fontSize * textLayout.LineHeight;
        var pixelSize = Math.Max(1, (int)MathF.Ceiling(fontSize / 8f));
        var charWidth = pixelSize * 6;

        var lines = TextWrapping.Wrap(textLayout.Text, textLayout.MaxSize.Width,
            (_, _) => charWidth, textLayout.WrappingOptions);
        for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            var line = lines[lineIndex];
            var x = (int)Math.Round(textLayout.GetLineOriginX(origin.X, lineIndex, line.Width));
            var y = (int)Math.Round(origin.Y + lineIndex * lineHeight);
            foreach (var rune in textLayout.EnumerateVisualRunes(line))
            {
                if (rune.Rune.Value != ' ')
                    DrawGlyph(rune.Glyph.IsBmp ? (char)rune.Glyph.Value : '?', x, y, pixelSize, color);
                x += charWidth;
            }
        }
    }

    private void RenderSystemText(TextLayout textLayout, Point origin, Color color, bool managedSkia)
    {
        var lineHeight = TextMetrics.GetLineHeight(textLayout.Font, textLayout.LineHeight) * _dpiScale;
        var physicalFont = textLayout.Font.WithSize(textLayout.Font.Size * _dpiScale);
        var baselineOffset = TextMetrics.GetBaselineOffset(physicalFont, lineHeight);
        var descent = textLayout.UsesNaturalLineHeight
            ? (int)MathF.Ceiling(TextMetrics.GetFontMetrics(physicalFont).Descent) : 0;
        // Match measurement in logical coordinates; scale only glyph rasterization and placement.
        var lines = textLayout.GetPortableVisualLines();
        var smallText = textLayout.Font.Size <= SmallTextMaxSize;
        SkiaMaskColor? skiaInk = managedSkia ? new SkiaMaskColor(color, ApplyOpacity(color.A)) : null;
        var gammaBucket = managedSkia ? GlyphMaskGamma.GetBucket(Brush.FromColor(color)) : (byte)0;

        for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            var line = lines[lineIndex];
            var x = origin.X + textLayout.GetLineOriginX(0, lineIndex, line.Width) * _dpiScale;
            // Anchor small text as a run so moving it preserves the gaps between glyphs.
            if (smallText) x = MathF.Floor(x + 0.5f);
            // Snap the shared baseline before adding glyph bearings: at a half pixel,
            // rounding each glyph's top separately can move neighbors in opposite directions.
            var lineTop = origin.Y + lineIndex * lineHeight;
            var baselineY = (int)MathF.Round(lineTop + baselineOffset);
            if (descent > 0)
            {
                // The clip includes pixel centers strictly above the bottom. Hinted glyphs
                // at fractional DPI can descend further than the scaled logical metrics.
                var bottom = (int)MathF.Ceiling(lineTop + lineHeight - 0.5f);
                baselineY = Math.Min(baselineY, bottom - descent);
            }
            foreach (var visualRune in line.Runes)
            {
                var rune = visualRune.Glyph;
                var advance = visualRune.Advance * _dpiScale;
                var pixel = new Point(x, baselineY);
                RasterizedGlyph? glyph;
                if (managedSkia)
                {
                    pixel = OpenTypeTextLayoutProvider.GetMaskPosition(pixel, out var phase);
                    var entry = FontCollection.Shared.ResolveGlyph(physicalFont, rune, allowSystemFallback: true);
                    glyph = entry?.AcquireFontInfo() is { } face ? OpenTypeTextLayoutProvider.Shared.Rasterize(
                        entry, face.GetGlyph(rune.Value), physicalFont.Size, phase, gammaBucket) : null;
                }
                else glyph = _glyphRasterizer.Rasterize(physicalFont, rune);
                if (glyph != null)
                    DrawSubpixelGlyph(glyph, pixel.X + glyph.OffsetX, baselineY + glyph.OffsetY, color,
                        blendSubpixels: !smallText || rune.IsAscii, skiaInk: skiaInk);
                x += advance;
            }
        }
    }

    // GDI advances are fractional at non-integral DPI. Snapping every origin to a whole pixel turns
    // a 13.75px advance into alternating 14/13/14 gaps, so blend each column into the two pixels it
    // actually covers. At integral DPI the fraction is zero and the snapped path runs unchanged.
    private void DrawSubpixelGlyph(RasterizedGlyph glyph, float originX, int baseY, Color color,
        bool blendSubpixels = true, SkiaMaskColor? skiaInk = null)
    {
        var baseX = (int)MathF.Floor(originX);
        var fraction = originX - baseX;
        if (!blendSubpixels || fraction < 0.02f || fraction > 0.98f)
        {
            // Resolve ties consistently: ties-to-even alternates gaps for odd-pixel advances.
            var snappedX = fraction < 0.5f ? baseX : baseX + 1;
            var fullyVisible = (!_hasGeometryClip || _clipStack.Peek().IsConvex) &&
                snappedX >= 0 && snappedX <= _bitmapWidth - glyph.Width &&
                baseY >= 0 && baseY <= _bitmapHeight - glyph.Height &&
                IsPointVisible(snappedX + 0.5f, baseY + 0.5f) &&
                IsPointVisible(snappedX + glyph.Width - 0.5f, baseY + glyph.Height - 0.5f) &&
                (!_hasGeometryClip || IsPointVisible(snappedX + 0.5f, baseY + glyph.Height - 0.5f) &&
                    IsPointVisible(snappedX + glyph.Width - 0.5f, baseY + 0.5f));
            for (var row = 0; row < glyph.Height; row++)
            {
                var y = baseY + row;
                if ((uint)y >= (uint)_bitmapHeight) continue;
                var destination = _surface.GetRowSpan(y);
                for (var column = 0; column < glyph.Width; column++)
                {
                    var coverageIndex = row * glyph.Stride + column;
                    if (coverageIndex >= glyph.Coverage.Length) continue;
                    var coverage = glyph.Coverage[coverageIndex];
                    if (coverage == 0) continue;
                    var x = snappedX + column;
                    if (!fullyVisible && ((uint)x >= (uint)_bitmapWidth || !IsPointVisible(x + 0.5f, y + 0.5f))) continue;
                    if (skiaInk is { } ink) ink.Blend(destination.Slice(x * 4, 4), coverage);
                    else BlendPixelInRow(destination, x * 4, color.R, color.G, color.B, GetByteCoverageAlpha(color.A, coverage));
                }
            }
            return;
        }

        // Adjacent mask columns cover disjoint parts of a destination pixel. Sum their
        // coverage before compositing so a solid stroke stays solid at every X position.
        var leftWeight = 1f - fraction;
        for (var row = 0; row < glyph.Height; row++)
        {
            var y = baseY + row;
            if ((uint)y >= (uint)_bitmapHeight) continue;
            var rowStart = row * glyph.Stride;
            byte previous = 0;
            for (var column = 0; column <= glyph.Width; column++)
            {
                // The zero sample after the last column emits the trailing edge.
                var current = column < glyph.Width && rowStart + column < glyph.Coverage.Length
                    ? glyph.Coverage[rowStart + column] : (byte)0;
                var coverage = (byte)MathF.Round(previous * fraction + current * leftWeight);
                BlendGlyphCoverage(baseX + column, y, color, coverage, skiaInk);
                previous = current;
            }
        }
    }

    private void RenderTextDecorations(TextLayout textLayout, Point origin, Color color)
    {
        var scaled = ScaleTextLayout(textLayout);
        foreach (var rect in scaled.GetDecorationRects(origin))
            BlendRect(rect, color);
    }

    private void DrawGlyph(char c, int x, int y, int pixelSize, Color color)
    {
        // 简易点阵字形：用字符码点生成 5x7 位图模式
        var pattern = GetGlyphPattern(c);
        var offsetX = x;
        var offsetY = y + pixelSize;

        for (int row = 0; row < 7; row++)
        {
            for (int col = 0; col < 5; col++)
            {
                if (IsFallbackGlyphPixelSet(pattern, row, col))
                {
                    for (int py = 0; py < pixelSize; py++)
                        for (int px = 0; px < pixelSize; px++)
                            BlendPixel(offsetX + col * pixelSize + px, offsetY + row * pixelSize + py, color);
                }
            }
        }
    }

    internal static bool IsFallbackGlyphPixelSet(char character, int row, int column) =>
        IsFallbackGlyphPixelSet(GetGlyphPattern(character), row, column);

    private static bool IsFallbackGlyphPixelSet(byte[] pattern, int row, int column)
    {
        if ((uint)row >= pattern.Length || column is < 0 or >= 5) return false;
        return (pattern[row] >> column & 1) != 0;
    }

    // 5x7 点阵字形表（ASCII 常用字符）
    private static readonly Dictionary<char, byte[]> GlyphPatterns = new()
    {
        ['A'] = new byte[] { 0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11 },
        ['B'] = new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E },
        ['C'] = new byte[] { 0x0E, 0x11, 0x01, 0x01, 0x01, 0x11, 0x0E },
        ['D'] = new byte[] { 0x1E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x1E },
        ['E'] = new byte[] { 0x1F, 0x01, 0x01, 0x0E, 0x01, 0x01, 0x1F },
        ['F'] = new byte[] { 0x1F, 0x01, 0x01, 0x0E, 0x01, 0x01, 0x01 },
        ['G'] = new byte[] { 0x0E, 0x11, 0x01, 0x0D, 0x11, 0x11, 0x0E },
        ['H'] = new byte[] { 0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11 },
        ['I'] = new byte[] { 0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E },
        ['J'] = new byte[] { 0x07, 0x02, 0x02, 0x02, 0x02, 0x12, 0x0C },
        ['K'] = new byte[] { 0x11, 0x11, 0x09, 0x07, 0x09, 0x11, 0x11 },
        ['L'] = new byte[] { 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x1F },
        ['M'] = new byte[] { 0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11 },
        ['N'] = new byte[] { 0x11, 0x11, 0x19, 0x15, 0x13, 0x11, 0x11 },
        ['O'] = new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E },
        ['P'] = new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x01, 0x01, 0x01 },
        ['Q'] = new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x15, 0x09, 0x16 },
        ['R'] = new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x09, 0x11, 0x11 },
        ['S'] = new byte[] { 0x0E, 0x11, 0x01, 0x0E, 0x10, 0x11, 0x0E },
        ['T'] = new byte[] { 0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04 },
        ['U'] = new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E },
        ['V'] = new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04 },
        ['W'] = new byte[] { 0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11 },
        ['X'] = new byte[] { 0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11 },
        ['Y'] = new byte[] { 0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04 },
        ['Z'] = new byte[] { 0x1F, 0x10, 0x08, 0x04, 0x02, 0x01, 0x1F },
    };

    private static byte[] GetGlyphPattern(char c)
    {
        var uc = char.ToUpperInvariant(c);
        return GlyphPatterns.TryGetValue(uc, out var p) ? p : new byte[] { 0x1F, 0x11, 0x11, 0x11, 0x11, 0x11, 0x1F };
    }
}
