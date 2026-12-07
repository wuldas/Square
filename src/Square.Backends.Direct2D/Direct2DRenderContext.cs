using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using DirectN;
using DirectN.Extensions;
using DirectN.Extensions.Com;
using Square.Graphics;
using Square.Text.Glyph;
using Square.Text;
using Bitmap = Square.Graphics.Bitmap;
using Color = Square.Graphics.Color;
using Image = Square.Graphics.Image;
using Path = Square.Graphics.PathGeometry;

namespace Square.Backends.Direct2D;

[SupportedOSPlatform("windows6.1")]
internal sealed unsafe class Direct2DRenderContext :
    IRenderContext,
    IDpiResizableRenderContext,
    ISolidLeafOpacityRenderer,
    IPresentedFrameSource
{
    internal const long MaxGlyphCacheBytes = 8 * 1024 * 1024;
    internal const int MaxGlyphCacheEntries = 4096;
    internal const long MaxImageCacheBytes = 64 * 1024 * 1024;
    internal const int MaxImageCacheEntries = 256;
    internal const int MaxPathCacheEntries = 16384;
    internal const int MaxPathCacheCommands = 64 * 1024;
    internal const int MaxGradientCacheEntries = 256;
    internal const int MaxGradientCacheStops = 4096;
    internal const int MaxPooledLayers = 16;
    private const int BitmapUploadBufferBytes = 256 * 1024;
    /// <summary>物理像素对齐判定容差：仅接受不会产生可见部分覆盖边缘的矩形。</summary>
    private const float LeafAlignmentEpsilon = 0.01f;

    private readonly IComObject<ID2D1Factory> _factory;
    private readonly IntPtr _windowHandle;
    private readonly bool _vsync;
    private readonly Action? _requestRender;
    private readonly SystemGlyphRasterizer _glyphRasterizer = new(cacheGlyphs: false);
    private readonly Direct2DTextPreparationCache _textPreparationCache = new();
    private readonly Dictionary<Bitmap, CachedBitmap> _imageCache = [];
    private readonly LinkedList<Bitmap> _imageLru = [];
    private readonly Dictionary<GlyphCacheKey, CachedGlyph> _glyphCache = [];
    private readonly LinkedList<GlyphCacheKey> _glyphLru = [];
    private readonly Dictionary<Path, CachedPath> _pathCache = [];
    private readonly LinkedList<Path> _pathLru = [];
    private readonly Dictionary<Brush, CachedGradient> _gradientCache = [];
    private readonly LinkedList<Brush> _gradientLru = [];
    private readonly Stack<IComObject<ID2D1Layer>> _layerPool = [];
    private int _pathCacheCommands;
    private int _gradientCacheStops;
    private int _pathGeometryCreationCount;
    private int _gradientBrushCreationCount;
    private int _layerCreationCount;
    private readonly Stack<Matrix3x2> _transformStack = [];
    private readonly Stack<NativeState> _nativeStateStack = [];
    private IComObject<ID2D1HwndRenderTarget>? _target;
    private IComObject<ID2D1SolidColorBrush>? _solidBrush;
    // Borrowed typed RCWs; only the IComObject owners release native references.
    private ID2D1HwndRenderTarget? _targetNative;
    private ID2D1SolidColorBrush? _solidBrushNative;
    private BrushColor? _solidBrushColor;
    private bool _needsFullRedraw;
    private bool _frameFullyCleared;
    private byte[]? _bitmapUploadBuffer;
    private long _imageCacheBytes;
    private long _glyphCacheBytes;
    private int _imageBitmapCreationCount;
    private Matrix3x2 _currentTransform = Matrix3x2.Identity;
    private bool _transformPending;
    private Size _canvasSize;
    private float _dpiScale;
    private bool _drawing;
    private bool _disposed;

    public Direct2DRenderContext(RenderContextCreateInfo info, Win32RenderTarget target)
    {
        _canvasSize = info.CanvasSize;
        _dpiScale = NormalizeDpiScale(info.DpiScale);
        _windowHandle = target.WindowHandle;
        _vsync = info.VSync;
        _requestRender = info.RequestRender;
        try
        {
            _factory = D2D1Functions.D2D1CreateFactory(D2D1_FACTORY_TYPE.D2D1_FACTORY_TYPE_SINGLE_THREADED, null);
            CreateTarget();
        }
        catch (Exception exception) when (exception is not Direct2DException)
        {
            _factory?.Dispose();
            throw new Direct2DException("Failed to create the Direct2D HWND render target.", exception);
        }
    }

    public Size CanvasSize => _canvasSize;
    public float DpiScale => _dpiScale;
    public bool SupportsPartialRendering => true;
    public bool NeedsFullRedraw => _needsFullRedraw;
    internal int ImageCacheCount => _imageCache.Count;
    internal long ImageCacheBytes => _imageCacheBytes;
    internal int GlyphCacheCount => _glyphCache.Count;
    internal long GlyphCacheBytes => _glyphCacheBytes;
    internal int ImageBitmapCreationCount => _imageBitmapCreationCount;
    internal int BitmapUploadBufferLength => _bitmapUploadBuffer?.Length ?? 0;
    internal int PathCacheCount => _pathCache.Count;
    internal int PathCacheCommands => _pathCacheCommands;
    internal int GradientCacheCount => _gradientCache.Count;
    internal int GradientCacheStops => _gradientCacheStops;
    internal int LayerPoolCount => _layerPool.Count;
    internal int PathGeometryCreationCount => _pathGeometryCreationCount;
    internal int GradientBrushCreationCount => _gradientBrushCreationCount;
    internal int LayerCreationCount => _layerCreationCount;
    internal int TextPreparationCacheCount => _textPreparationCache.Count;
    internal long TextPreparationBuildCount => _textPreparationCache.BuildCount;
    internal long TextPreparationHitCount => _textPreparationCache.HitCount;

    public void PushTransform(Matrix3x2 matrix)
    {
        BeginDrawing();
        _transformStack.Push(_currentTransform);
        _currentTransform = matrix * _currentTransform;
        _transformPending = true;
    }

    public void PopTransform()
    {
        BeginDrawing();
        _currentTransform = _transformStack.Count > 0 ? _transformStack.Pop() : Matrix3x2.Identity;
        _transformPending = true;
    }

    public void PushClip(Rect rect)
    {
        EnsureDrawing();
        _targetNative!.PushAxisAlignedClip(ToRect(rect), D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_ALIASED);
        _nativeStateStack.Push(new NativeState(NativeStateKind.RectangleClip));
    }

    public void PushClip(Geometry geometry)
    {
        if (geometry is RectGeometry rect)
        {
            PushClip(rect.Rect);
            return;
        }
        EnsureDrawing();
        var mask = CreateGeometry(geometry);
        IComObject<ID2D1Layer>? layer = null;
        try
        {
            var contentBounds = mask.Bounds;
            layer = RentLayer(GetLayerSize(contentBounds));
            var parameters = new D2D1_LAYER_PARAMETERS
            {
                contentBounds = ToRect(contentBounds),
                geometricMask = ComObject.ToComInstanceOfTypeNoAddRef<ID2D1Geometry>(mask.Object),
                maskAntialiasMode = D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_PER_PRIMITIVE,
                maskTransform = IdentityMatrix,
                opacity = 1f,
                opacityBrush = IntPtr.Zero,
                layerOptions = D2D1_LAYER_OPTIONS.D2D1_LAYER_OPTIONS_NONE
            };
            _targetNative!.PushLayer(in parameters, layer.Object);
            _nativeStateStack.Push(new NativeState(NativeStateKind.GeometryClip, layer, mask, this));
        }
        catch
        {
            if (layer != null) ReturnLayer(layer);
            mask.Dispose();
            throw;
        }
    }

    public void PopClip()
    {
        EnsureDrawing();
        if (_nativeStateStack.Count == 0) return;
        var state = _nativeStateStack.Peek();
        if (state.Kind == NativeStateKind.OpacityLayer)
            throw new InvalidOperationException("PopClip cannot pop an active opacity layer.");
        _nativeStateStack.Pop();
        if (state.Kind == NativeStateKind.GeometryClip)
            _targetNative!.PopLayer();
        else
            _targetNative!.PopAxisAlignedClip();
        state.Dispose();
    }

    public void FillRect(Rect rect, Brush brush)
    {
        EnsureDrawing();
        if (brush is SolidColorBrush solid)
        {
            _targetNative!.FillRectangle(ToRect(rect), GetSharedSolidBrush(solid.Color));
            return;
        }
        using var nativeBrush = CreateBrush(brush);
        _targetNative!.FillRectangle(ToRect(rect), nativeBrush.Object);
    }

    /// <summary>
    /// 以纯色加透明度直接填充一个屏幕空间轴对齐、物理像素对齐的叶子矩形。
    /// 仅在无环境裁剪/图层、当前实际变换不产生部分覆盖边缘时接管，
    /// 否则返回 false 由调用方回退到 PushLayer 路径。
    /// </summary>
    public bool TryFillSolidLeafOpacity(Rect rect, Color color, float opacity)
    {
        if (_disposed || !_drawing || _target == null) return false;
        if (_nativeStateStack.Count != 0) return false;
        if (!IsLeafFillPixelAligned(rect)) return false;
        ApplyPendingTransform();
        var normalized = NormalizeOpacity(opacity);
        var brush = GetSharedSolidBrush(new BrushColor(
            color.R / 255f,
            color.G / 255f,
            color.B / 255f,
            color.A / 255f * normalized));
        _targetNative!.FillRectangle(ToRect(rect), brush);
        return true;
    }

    private bool IsLeafFillPixelAligned(Rect rect)
    {
        var transform = _currentTransform;
        if (!float.IsFinite(transform.M11) || !float.IsFinite(transform.M22) ||
            !float.IsFinite(transform.M31) || !float.IsFinite(transform.M32))
            return false;
        if (transform.M12 != 0f || transform.M21 != 0f ||
            transform.M11 == 0f || transform.M22 == 0f)
            return false;
        return IsPhysicalPixelAligned(rect.Left * transform.M11 + transform.M31) &&
               IsPhysicalPixelAligned(rect.Right * transform.M11 + transform.M31) &&
               IsPhysicalPixelAligned(rect.Top * transform.M22 + transform.M32) &&
               IsPhysicalPixelAligned(rect.Bottom * transform.M22 + transform.M32);
    }

    private bool IsPhysicalPixelAligned(float dip)
    {
        if (!float.IsFinite(dip)) return false;
        var physical = dip * _dpiScale;
        return MathF.Abs(physical - MathF.Round(physical)) <= LeafAlignmentEpsilon;
    }

    public void DrawRect(Rect rect, Pen pen)
    {
        EnsureDrawing();
        using var nativeBrush = CreateBrush(pen.Brush);
        using var stroke = CreateStrokeStyle(pen.StrokeStyle);
        _targetNative!.DrawRectangle(ToRect(rect), nativeBrush.Object, Math.Max(0, pen.Width), stroke?.Object!);
    }

    public void FillPath(Path path, Brush brush)
    {
        EnsureDrawing();
        using var geometry = CreatePath(path);
        using var nativeBrush = CreateBrush(brush);
        _targetNative!.FillGeometry(geometry.Object, nativeBrush.Object, null!);
    }

    public void DrawPath(Path path, Pen pen)
    {
        EnsureDrawing();
        using var geometry = CreatePath(path);
        using var nativeBrush = CreateBrush(pen.Brush);
        using var stroke = CreateStrokeStyle(pen.StrokeStyle);
        _targetNative!.DrawGeometry(
            geometry.Object, nativeBrush.Object, Math.Max(0, pen.Width), stroke?.Object!);
    }

    public void FillGeometry(Geometry geometry, Brush brush)
    {
        EnsureDrawing();
        using var nativeBrush = CreateBrush(brush);
        switch (geometry)
        {
            case RectGeometry rect:
                _targetNative!.FillRectangle(ToRect(rect.Rect), nativeBrush.Object);
                return;
            case RoundedRectGeometry rounded when rounded.IsUniform:
                _targetNative!.FillRoundedRectangle(ToRoundedRect(rounded), nativeBrush.Object);
                return;
            case EllipseGeometry ellipse:
                _targetNative!.FillEllipse(ToEllipse(ellipse), nativeBrush.Object);
                return;
            case RoundedRectGeometry rounded:
                using (var path = CreateUncachedPath(rounded.ToPath()))
                    _targetNative!.FillGeometry(path.Object, nativeBrush.Object, null!);
                return;
            case Path path:
                using (var nativePath = CreatePath(path))
                    _targetNative!.FillGeometry(nativePath.Object, nativeBrush.Object, null!);
                return;
            default:
                throw new NotSupportedException(
                    $"Direct2D rendering does not support geometry type '{geometry.GetType().Name}'.");
        }
    }

    public void DrawGeometry(Geometry geometry, Pen pen)
    {
        EnsureDrawing();
        using var nativeBrush = CreateBrush(pen.Brush);
        using var stroke = CreateStrokeStyle(pen.StrokeStyle);
        var width = Math.Max(0, pen.Width);
        switch (geometry)
        {
            case RectGeometry rect:
                _targetNative!.DrawRectangle(ToRect(rect.Rect), nativeBrush.Object, width, stroke?.Object!);
                return;
            case RoundedRectGeometry rounded when rounded.IsUniform:
                _targetNative!.DrawRoundedRectangle(
                    ToRoundedRect(rounded), nativeBrush.Object, width, stroke?.Object!);
                return;
            case EllipseGeometry ellipse:
                _targetNative!.DrawEllipse(ToEllipse(ellipse), nativeBrush.Object, width, stroke?.Object!);
                return;
            case RoundedRectGeometry rounded:
                using (var path = CreateUncachedPath(rounded.ToPath()))
                    _targetNative!.DrawGeometry(path.Object, nativeBrush.Object, width, stroke?.Object!);
                return;
            case Path path:
                using (var nativePath = CreatePath(path))
                    _targetNative!.DrawGeometry(nativePath.Object, nativeBrush.Object, width, stroke?.Object!);
                return;
            default:
                throw new NotSupportedException(
                    $"Direct2D rendering does not support geometry type '{geometry.GetType().Name}'.");
        }
    }

    public void DrawText(TextLayout text, Point origin, Brush brush)
    {
        EnsureDrawing();
        if (string.IsNullOrEmpty(text.Text)) return;
        using var nativeBrush = CreateBrush(brush);
        var paragraph = OpenTypeTextLayoutProvider.GetParagraph(text);
        if (paragraph == null &&
            TextLayoutProviderContext.Current is Direct2DLayoutProvider or DirectWriteTextLayoutProvider &&
            DirectWriteTextLayoutProvider.Shared.TryDraw(text, _targetNative!, origin, nativeBrush.Object))
        {
            foreach (var rect in text.GetDecorationRects(origin))
                _targetNative!.FillRectangle(ToRect(rect), nativeBrush.Object);
            return;
        }
        var antialiasMode = _targetNative!.GetAntialiasMode();
        _targetNative!.SetAntialiasMode(D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_ALIASED);
        try
        {
            if (paragraph != null)
            {
                var y = paragraph.SnapOriginY(origin.Y, _dpiScale);
                var pixelAligned = _currentTransform.M11 == 1f && _currentTransform.M22 == 1f &&
                    _currentTransform.M12 == 0f && _currentTransform.M21 == 0f;
                var gammaBucket = GlyphMaskGamma.GetBucket(brush);
                var nextColor = 0;
                for (var i = 0; i < paragraph.Glyphs.Count; i++)
                {
                    var positioned = paragraph.Glyphs[i];
                    if (nextColor < paragraph.ColorClusters.Count && paragraph.ColorClusters[nextColor].FirstGlyph == i)
                    {
                        var cluster = paragraph.ColorClusters[nextColor++];
                        var face = positioned.Face;
                        var colorText = new TextLayout(text.Text[cluster.Start..cluster.End],
                            new Font(face.Family, text.Font.Size, face.Weight, face.Style))
                        {
                            WhiteSpace = TextWhiteSpaceMode.Nowrap, Direction = cluster.Direction,
                            TextTransform = text.TextTransform, LineHeight = text.LineHeight
                        };
                        var baseline = new Point(origin.X + cluster.BaselineOrigin.X, y + cluster.BaselineOrigin.Y);
                        if (DirectWriteTextLayoutProvider.Shared.TryDraw(colorText, _targetNative!, baseline,
                            nativeBrush.Object, atBaseline: true))
                        {
                            i += cluster.GlyphCount - 1;
                            continue;
                        }
                    }
                    var pen = new Point(origin.X + positioned.Origin.X, y + positioned.Origin.Y);
                    var subpixelX = 0f;
                    if (pixelAligned)
                    {
                        var translation = _currentTransform.Translation;
                        var pixel = OpenTypeTextLayoutProvider.GetMaskPosition(
                            new Point((pen.X + translation.X) * _dpiScale, (pen.Y + translation.Y) * _dpiScale), out subpixelX);
                        pen = new Point(pixel.X / _dpiScale - translation.X, pixel.Y / _dpiScale - translation.Y);
                    }
                    var glyph = GetOrCreateGlyph(text.Font, default, positioned.Face, positioned.Index, gammaBucket, subpixelX);
                    DrawGlyph(glyph, nativeBrush.Object, pen.X, pen.Y, snap: false);
                }
            }
            else
            {
                DrawPortableText(text, origin, nativeBrush.Object);
            }
        }
        finally
        {
            _targetNative!.SetAntialiasMode(antialiasMode);
        }

        foreach (var rect in text.GetDecorationRects(origin))
            _targetNative!.FillRectangle(ToRect(rect), nativeBrush.Object);
    }

    public void DrawImage(Image image, Rect dest, Rect? source = null)
    {
        EnsureDrawing();
        if (image is not Bitmap bitmap || bitmap.IsDisposed || dest.IsEmpty) return;
        var cached = GetOrCreateBitmap(bitmap);
        try
        {
            _target!.DrawBitmap(
                cached.Bitmap,
                1f,
                D2D1_BITMAP_INTERPOLATION_MODE.D2D1_BITMAP_INTERPOLATION_MODE_LINEAR,
                ToRect(dest),
                ToRect(source ?? new Rect(0, 0, bitmap.Width, bitmap.Height)));
        }
        finally
        {
            if (cached.IsTransient) cached.Dispose();
        }
    }

    public void PushLayer(Rect bounds, float opacity)
    {
        EnsureDrawing();
        var layer = RentLayer(GetLayerSize(bounds));
        var parameters = new D2D1_LAYER_PARAMETERS
        {
            contentBounds = ToRect(bounds),
            geometricMask = IntPtr.Zero,
            maskAntialiasMode = D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_PER_PRIMITIVE,
            maskTransform = IdentityMatrix,
            opacity = NormalizeOpacity(opacity),
            opacityBrush = IntPtr.Zero,
            layerOptions = D2D1_LAYER_OPTIONS.D2D1_LAYER_OPTIONS_NONE
        };
        try
        {
            _targetNative!.PushLayer(in parameters, layer.Object);
            _nativeStateStack.Push(new NativeState(NativeStateKind.OpacityLayer, layer, owner: this));
        }
        catch
        {
            ReturnLayer(layer);
            throw;
        }
    }

    public void PopLayer()
    {
        EnsureDrawing();
        if (_nativeStateStack.Count == 0) return;
        var state = _nativeStateStack.Peek();
        if (state.Kind != NativeStateKind.OpacityLayer)
            throw new InvalidOperationException("PopLayer cannot pop an active clip.");
        _nativeStateStack.Pop();
        _targetNative!.PopLayer();
        state.Dispose();
    }

    public void Clear(Color color)
    {
        EnsureDrawing();
        if (_nativeStateStack.Count > 0)
            throw new InvalidOperationException(
                "Full-frame Clear must be called before pushing Direct2D clips or layers.");
        _targetNative!.Clear(ToColor(color));
        _frameFullyCleared = true;
    }

    public void Clear(Color color, Rect rect)
    {
        EnsureDrawing();
        using var brush = CreateSolidBrush(color);
        _targetNative!.FillRectangle(ToRect(rect), brush.Object);
    }

    public void Flush()
    {
        ThrowIfDisposed();
        if (!_drawing || _target == null) return;
        if (_nativeStateStack.Any(static state =>
                state.Kind is NativeStateKind.GeometryClip or NativeStateKind.OpacityLayer))
            return;
        var result = _targetNative!.Flush(IntPtr.Zero, IntPtr.Zero);
        HandleDrawResult(result, "Failed to flush Direct2D drawing commands.");
    }

    public void Present() => Present(null);

    Bitmap? IPresentedFrameSource.TryCapturePresentedFrame()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(8) || _drawing || _needsFullRedraw ||
            _targetNative is not ID2D1DeviceContext device) return null;
        var size = _targetNative.GetPixelSize();
        var properties = new D2D1_BITMAP_PROPERTIES1
        {
            pixelFormat = _targetNative.GetPixelFormat(), dpiX = 96, dpiY = 96,
            bitmapOptions = D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_CPU_READ | D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_CANNOT_DRAW
        };
        if (device.CreateBitmap(size, IntPtr.Zero, 0, properties, out var staging).IsError) return null;
        using var stagingOwner = new ComObject<ID2D1Bitmap1>(staging);
        if (staging.CopyFromRenderTarget(IntPtr.Zero, _targetNative, IntPtr.Zero).IsError ||
            staging.Map(D2D1_MAP_OPTIONS.D2D1_MAP_OPTIONS_READ, out var mapped).IsError) return null;
        try
        {
            var image = new Bitmap(checked((int)size.width), checked((int)size.height));
            for (var y = 0; y < image.Height; y++)
            {
                var row = image.GetRow(y);
                new ReadOnlySpan<byte>((byte*)mapped.bits + y * mapped.pitch, row.Length).CopyTo(row);
                for (var i = 3; i < row.Length; i += 4) row[i] = 255; // HWND render target ignores alpha.
            }
            return image;
        }
        finally { staging.Unmap(); }
    }

    public void Present(IReadOnlyList<Rect>? dirtyRects)
    {
        ThrowIfDisposed();
        if (dirtyRects is { Count: 0 }) return;
        if (!_drawing || _target == null) return;
        var result = _targetNative!.EndDraw(IntPtr.Zero, IntPtr.Zero);
        _drawing = false;
        HandleDrawResult(result, "Failed to present the Direct2D frame.");
        if (_target != null)
        {
            PruneDisposedImages();
            if (dirtyRects == null && _frameFullyCleared)
                _needsFullRedraw = false;
        }
    }

    public void Resize(Size canvasSize)
        => Resize(canvasSize, _dpiScale);

    public void Resize(Size canvasSize, float dpiScale)
    {
        ThrowIfDisposed();
        FinishPendingDraw();
        var dpiChanged = _dpiScale != NormalizeDpiScale(dpiScale);
        _canvasSize = canvasSize;
        _dpiScale = NormalizeDpiScale(dpiScale);
        ResetStacks();
        _textPreparationCache.Clear();
        ClearLayerPool();
        _solidBrushColor = null;
        _needsFullRedraw = true;
        _frameFullyCleared = false;
        if (dpiChanged)
        {
            _glyphRasterizer.Clear();
            ClearGlyphCache();
        }
        if (_target == null)
        {
            CreateTarget();
            return;
        }

        _targetNative!.SetDpi(96f * _dpiScale);
        var result = _targetNative!.Resize(GetPhysicalSize());
        HandleDrawResult(result, "Failed to resize the Direct2D HWND render target.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_drawing && _target != null)
        {
            _targetNative!.EndDraw(IntPtr.Zero, IntPtr.Zero);
            _drawing = false;
        }
        ReleaseDeviceResources();
        _factory.Dispose();
        _glyphRasterizer.Clear();
        _bitmapUploadBuffer = null;
    }

    private void EnsureDrawing()
    {
        BeginDrawing();
        ApplyPendingTransform();
    }

    private void DrawPortableText(TextLayout text, Point origin, ID2D1Brush brush)
    {
        var prepared = _textPreparationCache.Get(text);
        var visualLines = prepared == null ? text.GetPortableVisualLines() : null;
        var lineCount = prepared?.Lines.Count ?? visualLines!.Count;
        var lineHeight = prepared?.LineHeight ?? TextMetrics.GetLineHeight(text.Font, text.LineHeight);
        var baselineOffset = prepared?.BaselineOffset ?? TextMetrics.GetBaselineOffset(text.Font, lineHeight);
        for (var lineIndex = 0; lineIndex < lineCount; lineIndex++)
        {
            var width = prepared?.Lines[lineIndex].Width ?? visualLines![lineIndex].Width;
            var x = text.GetLineOriginX(origin.X, lineIndex, width);
            var baseline = origin.Y + lineIndex * lineHeight + baselineOffset;
            foreach (var visualRune in prepared?.GetVisualRunes(lineIndex) ?? visualLines![lineIndex].Runes)
            {
                DrawGlyph(GetOrCreateGlyph(text.Font, visualRune.Glyph), brush, x, baseline);
                x += visualRune.Advance;
            }
        }
    }

    private void DrawGlyph(CachedGlyph? glyph, ID2D1Brush brush, float x, float baseline, bool snap = true)
    {
        try
        {
            if (glyph is not { Width: > 0, Height: > 0 }) return;
            var left = (snap ? SnapTextCoordinate(x, _currentTransform.M31) : x) + glyph.OffsetX;
            var top = (snap ? SnapTextCoordinate(baseline, _currentTransform.M32) : baseline) + glyph.OffsetY;
            var destination = new D2D_RECT_F(left, top, left + glyph.Width, top + glyph.Height);
            var source = new D2D_RECT_F(0, 0, glyph.Width, glyph.Height);
            _targetNative!.FillOpacityMask(glyph.Bitmap!.Object, brush,
                snap ? D2D1_OPACITY_MASK_CONTENT.D2D1_OPACITY_MASK_CONTENT_TEXT_NATURAL
                    : D2D1_OPACITY_MASK_CONTENT.D2D1_OPACITY_MASK_CONTENT_GRAPHICS,
                (IntPtr)(&destination), (IntPtr)(&source));
        }
        finally
        {
            if (glyph?.IsTransient == true) glyph.Dispose();
        }
    }

    private void ApplyPendingTransform()
    {
        // A chain of transformed containers may draw only at the leaf. Clips and layers
        // also consume the current matrix when pushed, so use the same synchronization there.
        if (!_transformPending) return;
        _targetNative!.SetTransform(ToMatrix(_currentTransform));
        _transformPending = false;
    }

    private void BeginDrawing()
    {
        ThrowIfDisposed();
        if (_target == null) CreateTarget();
        if (_drawing) return;
        PruneDisposedImages();
        _targetNative!.BeginDraw();
        _transformPending = true;
        _drawing = true;
        _frameFullyCleared = false;
    }

    private void CreateTarget()
    {
        var targetProperties = new D2D1_RENDER_TARGET_PROPERTIES
        {
            type = Environment.GetEnvironmentVariable("SQUARE_DIRECT2D_REQUIRE_HARDWARE") == "1"
                ? D2D1_RENDER_TARGET_TYPE.D2D1_RENDER_TARGET_TYPE_HARDWARE
                : D2D1_RENDER_TARGET_TYPE.D2D1_RENDER_TARGET_TYPE_DEFAULT,
            pixelFormat = new D2D1_PIXEL_FORMAT
            {
                format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_IGNORE
            },
            dpiX = 96f * _dpiScale,
            dpiY = 96f * _dpiScale,
            usage = D2D1_RENDER_TARGET_USAGE.D2D1_RENDER_TARGET_USAGE_NONE,
            minLevel = D2D1_FEATURE_LEVEL.D2D1_FEATURE_LEVEL_DEFAULT
        };
        var windowProperties = new D2D1_HWND_RENDER_TARGET_PROPERTIES
        {
            hwnd = new HWND(_windowHandle),
            pixelSize = GetPhysicalSize(),
            presentOptions = D2D1_PRESENT_OPTIONS.D2D1_PRESENT_OPTIONS_RETAIN_CONTENTS |
                             (_vsync
                                 ? D2D1_PRESENT_OPTIONS.D2D1_PRESENT_OPTIONS_NONE
                                 : D2D1_PRESENT_OPTIONS.D2D1_PRESENT_OPTIONS_IMMEDIATELY)
        };
        _target = _factory.CreateHwndRenderTarget(windowProperties, targetProperties);
        _targetNative = _target.Object;
        _targetNative!.SetAntialiasMode(D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
        _needsFullRedraw = true;
        _frameFullyCleared = false;
    }

    private NativeBrush CreateBrush(Brush brush)
    {
        switch (brush)
        {
            case SolidColorBrush solid:
                return CreateSolidBrush(solid.Color);
            case LinearGradientBrush linear:
                return GetGradientBrush(linear, linear.Stops,
                    new GradientState(false, linear.Start, linear.End, 0, linear.SpreadMethod));
            case RadialGradientBrush radial:
                return GetGradientBrush(radial, radial.Stops,
                    new GradientState(true, radial.Center, default, radial.Radius, radial.SpreadMethod));
            default:
                throw new NotSupportedException(
                    $"Direct2D rendering does not support brush type '{brush.GetType().Name}'.");
        }
    }

    private NativeBrush GetGradientBrush(Brush brush, GradientStop[] stops, GradientState state)
    {
        if (stops.Length == 0) return CreateSolidBrush(Color.Transparent);
        if (_gradientCache.TryGetValue(brush, out var cached))
        {
            if (cached.State == state && cached.Matches(stops))
            {
                _gradientLru.Remove(cached.Node);
                _gradientLru.AddFirst(cached.Node);
                return new NativeBrush(null, cached.Brush.Object);
            }
            RemoveCachedGradient(cached);
        }

        using var nativeStops = CreateGradientStops(stops, state.Spread);
        NativeBrush nativeBrush;
        if (state.Radial)
        {
            var properties = new D2D1_RADIAL_GRADIENT_BRUSH_PROPERTIES
            {
                center = ToPoint(state.Start),
                gradientOriginOffset = new D2D_POINT_2F(0, 0),
                radiusX = Math.Max(0.001f, state.Radius),
                radiusY = Math.Max(0.001f, state.Radius)
            };
            var native = _target!.CreateRadialGradientBrush(properties, nativeStops, null);
            nativeBrush = new NativeBrush(native, native.Object);
        }
        else
        {
            var properties = new D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES
            {
                startPoint = ToPoint(state.Start),
                endPoint = ToPoint(state.End)
            };
            var native = _target!.CreateLinearGradientBrush(properties, nativeStops, null);
            nativeBrush = new NativeBrush(native, native.Object);
        }
        _gradientBrushCreationCount++;
        if (stops.Length > MaxGradientCacheStops) return nativeBrush;
        var snapshot = new GradientStopState[stops.Length];
        for (var i = 0; i < stops.Length; i++)
            snapshot[i] = new GradientStopState(stops[i].Offset, stops[i].Color);
        var node = _gradientLru.AddFirst(brush);
        cached = new CachedGradient(state, snapshot, nativeBrush, node);
        _gradientCache.Add(brush, cached);
        _gradientCacheStops += snapshot.Length;
        while (_gradientCache.Count > MaxGradientCacheEntries || _gradientCacheStops > MaxGradientCacheStops)
            RemoveCachedGradient(_gradientCache[_gradientLru.Last!.Value]);
        return new NativeBrush(null, nativeBrush.Object);
    }

    private void RemoveCachedGradient(CachedGradient cached)
    {
        _gradientCache.Remove(cached.Node.Value);
        _gradientLru.Remove(cached.Node);
        _gradientCacheStops -= cached.Stops.Length;
        cached.Brush.Dispose();
    }

    private NativeBrush CreateSolidBrush(Color color)
        => new(null, GetSharedSolidBrush(color));

    private ID2D1SolidColorBrush GetSharedSolidBrush(Color color)
        => GetSharedSolidBrush(ToBrushColor(color));

    private ID2D1SolidColorBrush GetSharedSolidBrush(in BrushColor color)
    {
        if (_solidBrush == null)
        {
            _solidBrush = _target!.CreateSolidColorBrush(ToNativeColor(color), null);
            _solidBrushNative = _solidBrush.Object;
            _solidBrushColor = color;
            return _solidBrushNative!;
        }
        if (_solidBrushColor != color)
        {
            var nativeColor = ToNativeColor(color);
            _solidBrushNative!.SetColor(in nativeColor);
            _solidBrushColor = color;
        }
        return _solidBrushNative!;
    }

    private IComObject<ID2D1GradientStopCollection> CreateGradientStops(
        IReadOnlyList<GradientStop> stops,
        GradientSpreadMethod spreadMethod)
    {
        var nativeStops = stops
            .OrderBy(stop => stop.Offset)
            .Select(stop => new D2D1_GRADIENT_STOP
            {
                position = Math.Clamp(stop.Offset, 0f, 1f),
                color = ToColor(stop.Color)
            });
        return _target!.CreateGradientStopCollection(
            nativeStops,
            D2D1_GAMMA.D2D1_GAMMA_2_2,
            spreadMethod switch
            {
                GradientSpreadMethod.Reflect => D2D1_EXTEND_MODE.D2D1_EXTEND_MODE_MIRROR,
                GradientSpreadMethod.Repeat => D2D1_EXTEND_MODE.D2D1_EXTEND_MODE_WRAP,
                _ => D2D1_EXTEND_MODE.D2D1_EXTEND_MODE_CLAMP
            });
    }

    private IComObject<ID2D1StrokeStyle>? CreateStrokeStyle(StrokeStyle? style)
    {
        if (style == null) return null;
        var dashes = style.DashArray is { Length: > 0 } values &&
                     values.All(value => value > 0 && float.IsFinite(value))
            ? values
            : [];
        var properties = new D2D1_STROKE_STYLE_PROPERTIES
        {
            startCap = ToCap(style.Cap),
            endCap = ToCap(style.Cap),
            dashCap = ToCap(style.Cap),
            lineJoin = style.Join switch
            {
                LineJoin.Round => D2D1_LINE_JOIN.D2D1_LINE_JOIN_ROUND,
                LineJoin.Bevel => D2D1_LINE_JOIN.D2D1_LINE_JOIN_BEVEL,
                _ => D2D1_LINE_JOIN.D2D1_LINE_JOIN_MITER
            },
            miterLimit = Math.Max(1, style.MiterLimit),
            dashStyle = dashes.Length > 0
                ? D2D1_DASH_STYLE.D2D1_DASH_STYLE_CUSTOM
                : D2D1_DASH_STYLE.D2D1_DASH_STYLE_SOLID,
            dashOffset = style.DashOffset
        };
        return _factory.CreateStrokeStyle(properties, dashes.Length == 0 ? null : dashes);
    }

    private IComObject<ID2D1Layer> RentLayer(Size size)
    {
        // ID2D1Layer automatically grows as needed; only inactive layers are reusable.
        // https://learn.microsoft.com/windows/win32/api/d2d1/nf-d2d1-id2d1rendertarget-createlayer(constd2d1_size_f_id2d1layer)
        return _layerPool.TryPop(out var layer) ? layer : CreateLayer(size);
    }

    private void ReturnLayer(IComObject<ID2D1Layer> layer)
    {
        if (!_disposed && _target != null && _layerPool.Count < MaxPooledLayers)
            _layerPool.Push(layer);
        else
            layer.Dispose();
    }

    private void ClearLayerPool()
    {
        while (_layerPool.TryPop(out var layer)) layer.Dispose();
    }

    private IComObject<ID2D1Layer> CreateLayer(Size size)
    {
        var desiredSize = new D2D_SIZE_F(Math.Max(1, size.Width), Math.Max(1, size.Height));
        var result = _targetNative!.CreateLayer((IntPtr)(&desiredSize), out var layer);
        result.ThrowOnError();
        _layerCreationCount++;
        return new ComObject<ID2D1Layer>(layer);
    }

    private NativeGeometry CreateGeometry(Geometry geometry)
    {
        return geometry switch
        {
            RectGeometry rect => CreateRectangleGeometry(rect.Rect),
            RoundedRectGeometry rounded when rounded.IsUniform => CreateRoundedRectangleGeometry(rounded),
            RoundedRectGeometry rounded => CreateUncachedPath(rounded.ToPath()),
            EllipseGeometry ellipse => CreateEllipseGeometry(ellipse),
            Path path => CreatePath(path),
            _ => throw new NotSupportedException(
                $"Direct2D rendering does not support geometry type '{geometry.GetType().Name}'.")
        };
    }

    private NativeGeometry CreateRectangleGeometry(Rect rect)
    {
        var native = _factory.CreateRectangleGeometry(ToRect(rect));
        return new NativeGeometry(native, native.Object);
    }

    private NativeGeometry CreateRoundedRectangleGeometry(RoundedRectGeometry rounded)
    {
        var native = _factory.CreateRoundedRectangleGeometry(ToRoundedRect(rounded));
        return new NativeGeometry(native, native.Object);
    }

    private NativeGeometry CreateEllipseGeometry(EllipseGeometry ellipse)
    {
        var native = _factory.CreateEllipseGeometry(ToEllipse(ellipse));
        return new NativeGeometry(native, native.Object);
    }

    private NativeGeometry CreatePath(Path path)
    {
        var count = path.Commands.Count;
        if (_pathCache.TryGetValue(path, out var cached))
        {
            if (cached.Matches(path.Commands))
            {
                _pathLru.Remove(cached.Node);
                _pathLru.AddFirst(cached.Node);
                return cached.Geometry.Retain();
            }
            RemoveCachedPath(cached);
        }

        var geometry = CreateUncachedPath(path);
        if (count > MaxPathCacheCommands) return geometry;
        var node = _pathLru.AddFirst(path);
        cached = new CachedPath(geometry, path.Commands.ToArray(), node);
        _pathCache.Add(path, cached);
        _pathCacheCommands += count;
        while (_pathCache.Count > MaxPathCacheEntries || _pathCacheCommands > MaxPathCacheCommands)
            RemoveCachedPath(_pathCache[_pathLru.Last!.Value]);
        return geometry.Retain();
    }

    private void RemoveCachedPath(CachedPath cached)
    {
        _pathCache.Remove(cached.Node.Value);
        _pathLru.Remove(cached.Node);
        _pathCacheCommands -= cached.CommandCount;
        cached.Geometry.Dispose();
    }

    private NativeGeometry CreateUncachedPath(Path path)
    {
        var geometry = _factory.CreatePathGeometry();
        _pathGeometryCreationCount++;
        try
        {
            using var sink = geometry.Open<ID2D1GeometrySink>();
            sink.Object.SetFillMode(D2D1_FILL_MODE.D2D1_FILL_MODE_WINDING);
            var figureOpen = false;
            var current = new Point();
            foreach (var command in path.Commands)
            {
                switch (command)
                {
                    case MoveToCmd move:
                        if (figureOpen)
                            sink.Object.EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_OPEN);
                        sink.Object.BeginFigure(ToPoint(move.Point), D2D1_FIGURE_BEGIN.D2D1_FIGURE_BEGIN_FILLED);
                        current = move.Point;
                        figureOpen = true;
                        break;
                    case LineToCmd line:
                        if (!figureOpen)
                        {
                            sink.Object.BeginFigure(ToPoint(line.Point), D2D1_FIGURE_BEGIN.D2D1_FIGURE_BEGIN_FILLED);
                            figureOpen = true;
                        }
                        else
                        {
                            sink.Object.AddLine(ToPoint(line.Point));
                        }
                        current = line.Point;
                        break;
                    case ArcToCmd arc:
                        AddArc(sink.Object, arc, ref figureOpen, ref current);
                        break;
                    case CloseCmd when figureOpen:
                        sink.Object.EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_CLOSED);
                        figureOpen = false;
                        break;
                }
            }
            if (figureOpen)
                sink.Object.EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_OPEN);
            sink.Object.Close().ThrowOnError();
            return new NativeGeometry(geometry, geometry.Object);
        }
        catch
        {
            geometry.Dispose();
            throw;
        }
    }

    private static void AddArc(ID2D1GeometrySink sink, ArcToCmd arc, ref bool figureOpen, ref Point current)
    {
        var radiusX = Math.Max(0, arc.Oval.Width / 2f);
        var radiusY = Math.Max(0, arc.Oval.Height / 2f);
        var center = new Point(arc.Oval.X + radiusX, arc.Oval.Y + radiusY);
        var start = PointOnEllipse(center, radiusX, radiusY, arc.StartAngle);
        if (!figureOpen)
        {
            sink.BeginFigure(ToPoint(start), D2D1_FIGURE_BEGIN.D2D1_FIGURE_BEGIN_FILLED);
            figureOpen = true;
        }
        else if (!AreClose(current, start))
        {
            sink.AddLine(ToPoint(start));
        }

        if (radiusX <= 0 || radiusY <= 0 || !float.IsFinite(arc.SweepAngle) || arc.SweepAngle == 0)
        {
            current = start;
            return;
        }

        var remaining = arc.SweepAngle;
        var angle = arc.StartAngle;
        while (MathF.Abs(remaining) > 0.001f)
        {
            var sweep = Math.Clamp(remaining, -180f, 180f);
            angle += sweep;
            var end = PointOnEllipse(center, radiusX, radiusY, angle);
            sink.AddArc(
                ToPoint(end),
                new D2D_SIZE_F(radiusX, radiusY),
                0,
                sweep > 0
                    ? D2D1_SWEEP_DIRECTION.D2D1_SWEEP_DIRECTION_CLOCKWISE
                    : D2D1_SWEEP_DIRECTION.D2D1_SWEEP_DIRECTION_COUNTER_CLOCKWISE,
                D2D1_ARC_SIZE.D2D1_ARC_SIZE_SMALL);
            current = end;
            remaining -= sweep;
        }
    }

    private CachedBitmap GetOrCreateBitmap(Bitmap bitmap)
    {
        if (_imageCache.TryGetValue(bitmap, out var cached))
        {
            TouchImage(cached);
            if (cached.Version != bitmap.ContentVersion)
            {
                UploadBitmap(bitmap, cached.Bitmap.Object);
                cached.Version = bitmap.ContentVersion;
            }
            return cached;
        }

        var properties = new D2D1_BITMAP_PROPERTIES
        {
            pixelFormat = new D2D1_PIXEL_FORMAT
            {
                format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED
            },
            dpiX = 96,
            dpiY = 96
        };
        var native = _target!.CreateBitmap(new D2D_SIZE_U(bitmap.Width, bitmap.Height), properties);
        _imageBitmapCreationCount++;
        try
        {
            UploadBitmap(bitmap, native.Object);
        }
        catch
        {
            native.Dispose();
            throw;
        }
        var bytes = checked((long)bitmap.Stride * bitmap.Height);
        if (bytes > MaxImageCacheBytes)
            return new CachedBitmap(bitmap.ContentVersion, native, bytes, null, isTransient: true);
        var node = _imageLru.AddFirst(bitmap);
        cached = new CachedBitmap(bitmap.ContentVersion, native, bytes, node, isTransient: false);
        _imageCache.Add(bitmap, cached);
        _imageCacheBytes += bytes;
        TrimImages(cached);
        return cached;
    }

    private CachedGlyph? GetOrCreateGlyph(Font font, Rune character, FontEntry? face = null, ushort glyphIndex = 0,
        byte? gammaBucket = null, float subpixelX = 0)
    {
        var physicalSize = (face == null ? font.Size : Math.Max(1, font.Size)) * _dpiScale;
        var key = new GlyphCacheKey(
            font.Family,
            physicalSize,
            font.Weight,
            font.Style,
            character,
            font.UseLiteralFamily, string.Join('\0', font.FallbackFamilies), Square.Text.FontManager.Instance.DefaultFallbackFamilies,
            FontCollection.Shared.CustomGeneration, face == null ? FontCollection.FallbackLocale : null, face, glyphIndex, gammaBucket, subpixelX);
        if (_glyphCache.TryGetValue(key, out var cached))
        {
            TouchGlyph(cached);
            return cached;
        }
        var rasterized = face == null ? _glyphRasterizer.Rasterize(font.WithSize(physicalSize), character)
            : OpenTypeTextLayoutProvider.Shared.Rasterize(face, glyphIndex, physicalSize, subpixelX, gammaBucket);
        if (rasterized == null) return null;
        if (rasterized.Width == 0 || rasterized.Height == 0)
        {
            var node = _glyphLru.AddFirst(key);
            cached = new CachedGlyph(null, 0, 0,
                rasterized.OffsetX / _dpiScale, rasterized.OffsetY / _dpiScale, 0, node, isTransient: false);
            _glyphCache[key] = cached;
            TrimGlyphs(cached);
            return cached;
        }

        fixed (byte* coverage = rasterized.Coverage)
        {
            var bytes = checked((long)rasterized.Stride * rasterized.Height);
            var properties = new D2D1_BITMAP_PROPERTIES
            {
                pixelFormat = new D2D1_PIXEL_FORMAT
                {
                    format = DXGI_FORMAT.DXGI_FORMAT_A8_UNORM,
                    alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED
                },
                dpiX = 96f * _dpiScale,
                dpiY = 96f * _dpiScale
            };
            var bitmap = _target!.CreateBitmap(
                new D2D_SIZE_U(rasterized.Width, rasterized.Height),
                (IntPtr)coverage,
                (uint)rasterized.Stride,
                properties);
            cached = new CachedGlyph(
                bitmap,
                rasterized.Width / _dpiScale,
                rasterized.Height / _dpiScale,
                rasterized.OffsetX / _dpiScale,
                rasterized.OffsetY / _dpiScale,
                bytes,
                bytes > MaxGlyphCacheBytes ? null : _glyphLru.AddFirst(key),
                isTransient: bytes > MaxGlyphCacheBytes);
            if (cached.IsTransient) return cached;
            _glyphCache[key] = cached;
            _glyphCacheBytes += cached.Bytes;
            TrimGlyphs(cached);
            return cached;
        }
    }

    private void UploadBitmap(Bitmap bitmap, ID2D1Bitmap target)
    {
        var chunkWidth = Math.Max(1, Math.Min(bitmap.Width, BitmapUploadBufferBytes / 4));
        for (var left = 0; left < bitmap.Width; left += chunkWidth)
        {
            var width = Math.Min(chunkWidth, bitmap.Width - left);
            var chunkStride = checked(width * 4);
            var rowsPerChunk = Math.Max(1, BitmapUploadBufferBytes / chunkStride);
            var bufferLength = checked(chunkStride * Math.Min(rowsPerChunk, bitmap.Height));
            if (_bitmapUploadBuffer == null || _bitmapUploadBuffer.Length < bufferLength)
                _bitmapUploadBuffer = new byte[bufferLength];

            for (var top = 0; top < bitmap.Height; top += rowsPerChunk)
            {
                var rowCount = Math.Min(rowsPerChunk, bitmap.Height - top);
                for (var row = 0; row < rowCount; row++)
                {
                    var source = bitmap.Pixels.AsSpan((top + row) * bitmap.Stride + left * 4, chunkStride);
                    var destination = _bitmapUploadBuffer.AsSpan(row * chunkStride, chunkStride);
                    Premultiply(source, destination);
                }
                fixed (byte* pixels = _bitmapUploadBuffer)
                {
                    var rect = new D2D_RECT_U((uint)left, (uint)top, (uint)(left + width), (uint)(top + rowCount));
                    target.CopyFromMemory((IntPtr)(&rect), (IntPtr)pixels, (uint)chunkStride).ThrowOnError();
                }
            }
        }
    }

    private static void Premultiply(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        for (var index = 0; index + 3 < source.Length; index += 4)
        {
            var alpha = source[index + 3];
            destination[index] = (byte)(source[index] * alpha / 255);
            destination[index + 1] = (byte)(source[index + 1] * alpha / 255);
            destination[index + 2] = (byte)(source[index + 2] * alpha / 255);
            destination[index + 3] = alpha;
        }
    }

    private void FinishPendingDraw()
    {
        if (!_drawing || _target == null) return;
        var result = _targetNative!.EndDraw(IntPtr.Zero, IntPtr.Zero);
        _drawing = false;
        HandleDrawResult(result, "Failed to finish Direct2D drawing before resize.");
    }

    private void HandleDrawResult(HRESULT result, string message)
    {
        if (result.IsSuccess) return;
        // D2DERR_RECREATE_TARGET; avoid DirectN.Constants' unrelated static allocations.
        if (result.UValue == 0x8899000Cu)
        {
            _needsFullRedraw = true;
            _frameFullyCleared = false;
            ReleaseDeviceResources();
            if (_requestRender == null)
                throw new Direct2DException(
                    "Direct2D target recreation requires RenderContextCreateInfo.RequestRender to replay the frame.");
            _requestRender();
            return;
        }
        try
        {
            result.ThrowOnError();
        }
        catch (Exception exception)
        {
            throw new Direct2DException(message, exception);
        }
    }

    private void ReleaseDeviceResources()
    {
        ResetStacks();
        _textPreparationCache.Clear();
        foreach (var path in _pathCache.Values) path.Geometry.Dispose();
        _pathCache.Clear();
        _pathLru.Clear();
        _pathCacheCommands = 0;
        foreach (var gradient in _gradientCache.Values) gradient.Brush.Dispose();
        _gradientCache.Clear();
        _gradientLru.Clear();
        _gradientCacheStops = 0;
        ClearLayerPool();
        foreach (var bitmap in _imageCache.Values)
            bitmap.Dispose();
        _imageCache.Clear();
        _imageLru.Clear();
        _imageCacheBytes = 0;
        ClearGlyphCache();
        _solidBrushNative = null;
        _solidBrush?.Dispose();
        _solidBrush = null;
        _solidBrushColor = null;
        _needsFullRedraw = true;
        _frameFullyCleared = false;
        _targetNative = null;
        _target?.Dispose();
        _target = null;
        _drawing = false;
    }

    private void ClearGlyphCache()
    {
        foreach (var glyph in _glyphCache.Values)
            glyph.Dispose();
        _glyphCache.Clear();
        _glyphLru.Clear();
        _glyphCacheBytes = 0;
    }

    private void ResetStacks()
    {
        _transformStack.Clear();
        foreach (var state in _nativeStateStack)
            state.Dispose();
        _nativeStateStack.Clear();
        _currentTransform = Matrix3x2.Identity;
    }

    private void PruneDisposedImages()
    {
        List<Bitmap>? disposed = null;
        foreach (var pair in _imageCache)
        {
            if (!pair.Key.IsDisposed) continue;
            disposed ??= [];
            disposed.Add(pair.Key);
            pair.Value.Dispose();
        }
        if (disposed == null) return;
        foreach (var bitmap in disposed)
        {
            if (!_imageCache.Remove(bitmap, out var cached)) continue;
            _imageLru.Remove(cached.Node!);
            _imageCacheBytes -= cached.Bytes;
        }
    }

    private void TouchImage(CachedBitmap cached)
    {
        _imageLru.Remove(cached.Node!);
        _imageLru.AddFirst(cached.Node!);
    }

    private void TrimImages(CachedBitmap protectedEntry)
    {
        while ((_imageCache.Count > MaxImageCacheEntries || _imageCacheBytes > MaxImageCacheBytes) &&
               _imageLru.Last is { } last)
        {
            if (ReferenceEquals(_imageCache[last.Value], protectedEntry) && _imageCache.Count == 1) break;
            var key = last.Value;
            _imageLru.RemoveLast();
            if (!_imageCache.Remove(key, out var victim)) continue;
            _imageCacheBytes -= victim.Bytes;
            victim.Dispose();
        }
    }

    private void TouchGlyph(CachedGlyph cached)
    {
        _glyphLru.Remove(cached.Node!);
        _glyphLru.AddFirst(cached.Node!);
    }

    private void TrimGlyphs(CachedGlyph protectedEntry)
    {
        while ((_glyphCache.Count > MaxGlyphCacheEntries || _glyphCacheBytes > MaxGlyphCacheBytes) &&
               _glyphLru.Last is { } last)
        {
            if (ReferenceEquals(_glyphCache[last.Value], protectedEntry) && _glyphCache.Count == 1) break;
            var key = last.Value;
            _glyphLru.RemoveLast();
            if (!_glyphCache.Remove(key, out var victim)) continue;
            _glyphCacheBytes -= victim.Bytes;
            victim.Dispose();
        }
    }

    private D2D_SIZE_U GetPhysicalSize()
        => new(
            Math.Max(1, (int)MathF.Ceiling(_canvasSize.Width * _dpiScale)),
            Math.Max(1, (int)MathF.Ceiling(_canvasSize.Height * _dpiScale)));

    private float SnapTextCoordinate(float value, float translation)
    {
        if (_currentTransform.M11 != 1f || _currentTransform.M22 != 1f ||
            _currentTransform.M12 != 0f || _currentTransform.M21 != 0f)
            return value;
        return MathF.Round((value + translation) * _dpiScale) / _dpiScale - translation;
    }

    private static D2D1_CAP_STYLE ToCap(LineCap cap)
        => cap switch
        {
            LineCap.Round => D2D1_CAP_STYLE.D2D1_CAP_STYLE_ROUND,
            LineCap.Square => D2D1_CAP_STYLE.D2D1_CAP_STYLE_SQUARE,
            _ => D2D1_CAP_STYLE.D2D1_CAP_STYLE_FLAT
        };

    private static D2D_RECT_F ToRect(Rect rect)
        => new(rect.Left, rect.Top, rect.Right, rect.Bottom);

    private static D2D_POINT_2F ToPoint(Point point)
        => new(point.X, point.Y);

    private static D2D1_ELLIPSE ToEllipse(EllipseGeometry ellipse)
        => new(ToPoint(ellipse.Center), Math.Max(0, ellipse.RadiusX), Math.Max(0, ellipse.RadiusY));

    private static D2D1_ROUNDED_RECT ToRoundedRect(RoundedRectGeometry rounded)
        => new()
        {
            rect = ToRect(rounded.Rect),
            radiusX = Math.Max(0, rounded.RadiusX),
            radiusY = Math.Max(0, rounded.RadiusY)
        };

    private static D3DCOLORVALUE ToColor(Color color)
        => new()
        {
            r = color.R / 255f,
            g = color.G / 255f,
            b = color.B / 255f,
            a = color.A / 255f
        };

    private static BrushColor ToBrushColor(Color color)
        => new(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f);

    private static D3DCOLORVALUE ToNativeColor(in BrushColor color)
        => new() { r = color.R, g = color.G, b = color.B, a = color.A };

    private static D2D_MATRIX_3X2_F ToMatrix(Matrix3x2 matrix)
        => new(matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.M31, matrix.M32);

    private static Point PointOnEllipse(Point center, float radiusX, float radiusY, float angle)
    {
        var radians = angle * MathF.PI / 180f;
        return new Point(center.X + MathF.Cos(radians) * radiusX, center.Y + MathF.Sin(radians) * radiusY);
    }

    private static bool AreClose(Point left, Point right)
        => MathF.Abs(left.X - right.X) < 0.001f && MathF.Abs(left.Y - right.Y) < 0.001f;

    private static float NormalizeDpiScale(float dpiScale)
        => float.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1f;

    private static float NormalizeOpacity(float opacity)
        => float.IsNaN(opacity) ? 1f : Math.Clamp(opacity, 0f, 1f);

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_disposed, this);

    private static readonly D2D_MATRIX_3X2_F IdentityMatrix = ToMatrix(Matrix3x2.Identity);
    private static Rect GetGeometryBounds(ID2D1Geometry geometry)
    {
        geometry.GetBounds(IntPtr.Zero, out var bounds).ThrowOnError();
        return new Rect(bounds.left, bounds.top, Math.Max(0, bounds.right - bounds.left),
            Math.Max(0, bounds.bottom - bounds.top));
    }

    private Size GetLayerSize(Rect bounds)
    {
        var transformed = TransformBounds(bounds, _currentTransform);
        var visible = Rect.Intersect(transformed, new Rect(Point.Zero, _canvasSize));
        return visible.IsEmpty ? new Size(1, 1) : visible.Size;
    }

    private static Rect TransformBounds(Rect rect, Matrix3x2 transform)
    {
        var topLeft = Vector2.Transform(new Vector2(rect.Left, rect.Top), transform);
        var topRight = Vector2.Transform(new Vector2(rect.Right, rect.Top), transform);
        var bottomRight = Vector2.Transform(new Vector2(rect.Right, rect.Bottom), transform);
        var bottomLeft = Vector2.Transform(new Vector2(rect.Left, rect.Bottom), transform);
        var left = Math.Min(Math.Min(topLeft.X, topRight.X), Math.Min(bottomRight.X, bottomLeft.X));
        var top = Math.Min(Math.Min(topLeft.Y, topRight.Y), Math.Min(bottomRight.Y, bottomLeft.Y));
        var right = Math.Max(Math.Max(topLeft.X, topRight.X), Math.Max(bottomRight.X, bottomLeft.X));
        var bottom = Math.Max(Math.Max(topLeft.Y, topRight.Y), Math.Max(bottomRight.Y, bottomLeft.Y));
        return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private enum NativeStateKind
    {
        RectangleClip,
        GeometryClip,
        OpacityLayer
    }

    private readonly struct NativeState(
        NativeStateKind kind,
        IComObject<ID2D1Layer>? layer = null,
        NativeGeometry? geometry = null,
        Direct2DRenderContext? owner = null) : IDisposable
    {
        public NativeStateKind Kind { get; } = kind;

        public void Dispose()
        {
            geometry?.Dispose();
            if (layer != null)
            {
                if (owner != null) owner.ReturnLayer(layer);
                else layer.Dispose();
            }
        }
    }

    private readonly record struct GlyphCacheKey(
        string Family,
        float Size,
        FontWeight Weight,
        FontStyle Style,
        Rune Character,
        bool UseLiteralFamily,
        string FallbackFamilies,
        IReadOnlyList<string> DefaultFallbackFamilies,
        int FontGeneration,
        string? FallbackLocale,
        FontEntry? Face,
        ushort Index,
        byte? GammaBucket,
        float SubpixelX);

    /// <summary>纯色画刷的完整浮点颜色；叶子透明度保留原始浮点alpha。</summary>
    private readonly record struct BrushColor(float R, float G, float B, float A);

    private sealed class CachedBitmap(
        long version,
        IComObject<ID2D1Bitmap> bitmap,
        long bytes,
        LinkedListNode<Bitmap>? node,
        bool isTransient) : IDisposable
    {
        public long Version { get; set; } = version;
        public IComObject<ID2D1Bitmap> Bitmap { get; } = bitmap;
        public long Bytes { get; } = bytes;
        public LinkedListNode<Bitmap>? Node { get; } = node;
        public bool IsTransient { get; } = isTransient;
        public void Dispose() => Bitmap.Dispose();
    }

    private sealed class CachedGlyph(
        IComObject<ID2D1Bitmap>? bitmap,
        float width,
        float height,
        float offsetX,
        float offsetY,
        long bytes,
        LinkedListNode<GlyphCacheKey>? node,
        bool isTransient) : IDisposable
    {
        public IComObject<ID2D1Bitmap>? Bitmap { get; } = bitmap;
        public float Width { get; } = width;
        public float Height { get; } = height;
        public float OffsetX { get; } = offsetX;
        public float OffsetY { get; } = offsetY;
        public long Bytes { get; } = bytes;
        public LinkedListNode<GlyphCacheKey>? Node { get; } = node;
        public bool IsTransient { get; } = isTransient;
        public void Dispose() => Bitmap?.Dispose();
    }

    private sealed record CachedPath(
        NativeGeometry Geometry,
        PathCommand[] Commands,
        LinkedListNode<Path> Node)
    {
        public int CommandCount => Commands.Length;
        public bool Matches(IReadOnlyList<PathCommand> commands)
        {
            if (Commands.Length != commands.Count) return false;
            for (var i = 0; i < Commands.Length; i++)
                if (!Equals(Commands[i], commands[i])) return false;
            return true;
        }
    }

    private readonly record struct GradientState(
        bool Radial, Point Start, Point End, float Radius, GradientSpreadMethod Spread);

    private readonly record struct GradientStopState(float Offset, Color Color);

    private sealed class CachedGradient(
        GradientState state,
        GradientStopState[] stops,
        NativeBrush brush,
        LinkedListNode<Brush> node)
    {
        public GradientState State { get; } = state;
        public GradientStopState[] Stops { get; } = stops;
        public NativeBrush Brush { get; } = brush;
        public LinkedListNode<Brush> Node { get; } = node;

        public bool Matches(GradientStop[] values)
        {
            if (Stops.Length != values.Length) return false;
            for (var i = 0; i < values.Length; i++)
                if (Stops[i] != new GradientStopState(values[i].Offset, values[i].Color)) return false;
            return true;
        }
    }

    private readonly struct NativeBrush(IComObject? owner, ID2D1Brush value) : IDisposable
    {
        public ID2D1Brush Object { get; } = value;
        public void Dispose() => owner?.Dispose();
    }

    private sealed class NativeGeometry(IComObject owner, ID2D1Geometry value) : IDisposable
    {
        // Single render thread. The cache and every outstanding clip own separate leases.
        private int _references = 1;
        private Rect? _bounds;
        public ID2D1Geometry Object { get; } = value;
        public Rect Bounds
        {
            get
            {
                if (_bounds is { } bounds) return bounds;
                var result = GetGeometryBounds(Object);
                _bounds = result;
                return result;
            }
        }
        public NativeGeometry Retain()
        {
            _references++;
            return this;
        }
        public void Dispose()
        {
            if (--_references == 0) owner.Dispose();
        }
    }
}
