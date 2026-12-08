// Adapted in C# from Blend2D 0.21.2 edgebuilder_p.h, analyticrasterizer_p.h and fillgeneric_p.h.
// Copyright (c) 2017-2025 Petr Kobalicek, Fabian Yzerman. See LICENSE.md (Zlib).
using System.Buffers;
using System.Numerics;
using Square.Graphics;

namespace Square.Text.Glyph;

internal sealed class BlendGlyphRasterizer : GlyphOutlineSink
{
    internal delegate void PaintRow(int x, int y, ReadOnlySpan<byte> mask);

    private const int Scale = 256;
    private const double ToleranceSquared = 0.20 * 0.20;
    private readonly List<Edge> _edges = [];
    private readonly List<(int X0, int X1, int Y)> _pixelSpans = [];
    private readonly GlyphLruCache<(FontEntry Face, ushort Glyph, int Ppem), RasterizedGlyph?> _monoMasks = new(2048, 4 * 1024 * 1024);
    private readonly GlyphLruCache<(OpenTypeFace Face, ushort Glyph, float Size, float Scale), Outline> _outlines = new(2048, 4 * 1024 * 1024);
    private readonly List<Segment> _segments = [];
    private bool _recordingOutline;
    private Rect _clip;
    private int _left, _top, _right, _bottom;
    private Matrix3x2 _transform;
    private Vertex _origin, _first, _current;
    private double _fontScale;
    private bool _hasOutline;

    internal void Begin(Rect physicalClip)
    {
        _clip = physicalClip;
        _edges.Clear();
        _pixelSpans.Clear();
        _left = _top = int.MaxValue;
        _right = _bottom = 0;
    }

    internal bool AddGlyph(OpenTypeFace face, ushort glyph, float size, Point pen, Matrix3x2 transform)
    {
        _transform = transform;
        _fontScale = (double)size / face.UnitsPerEm;
        _origin = new Vertex(pen.X * (double)transform.M11 + pen.Y * (double)transform.M21 + transform.M31,
            pen.X * (double)transform.M12 + pen.Y * (double)transform.M22 + transform.M32);
        if (transform.M12 == 0 && transform.M21 == 0 && transform.M11 == transform.M22 && transform.M11 > 0 &&
            size * transform.M11 <= 128)
            return AddTranslatedGlyph(face, glyph, size, transform.M11);
        _hasOutline = false;
        face.DrawGlyph(glyph, this);
        return _hasOutline;
    }

    // The device-space curves have the same shape at every scroll offset. Keep the flattened
    // segments in double precision; clip and convert to 24.8 only after placing each glyph.
    private bool AddTranslatedGlyph(OpenTypeFace face, ushort glyph, float size, float scale)
    {
        var origin = _origin;
        var key = (face, glyph, size, scale);
        if (!_outlines.TryGet(key, out var outline))
        {
            _origin = default;
            _hasOutline = false;
            _recordingOutline = true;
            try
            {
                face.DrawGlyph(glyph, this);
                outline = new Outline(_segments.ToArray(), _hasOutline);
                _outlines.Add(key, outline, 96 + outline.Segments.Length * 32);
            }
            finally
            {
                _origin = origin;
                _recordingOutline = false;
                _segments.Clear();
                if (_segments.Capacity > 4096) _segments.Capacity = 0;
            }
        }
        foreach (var segment in outline.Segments) AddLine(segment.A + origin, segment.B + origin);
        return outline.HasOutline;
    }

    internal void ClearCache()
    {
        _outlines.Clear();
        _monoMasks.Clear();
    }

    internal bool AddMonochromeGlyph(FontEntry face, ushort glyph, int ppem, Point pen, Matrix3x2 transform, float scale)
    {
        var key = (face, glyph, ppem);
        if (!_monoMasks.TryGet(key, out var mask))
        {
            mask = ManagedGlyphRasterizer.RasterizeMonochrome(face, glyph, ppem);
            _monoMasks.Add(key, mask, 96 + (mask?.Coverage.Length ?? 0));
        }
        if (mask == null) return false;
        var direct = transform.M11 == scale && transform.M22 == scale && transform.M12 == 0 && transform.M21 == 0;
        var origin = new Vertex(pen.X * (double)transform.M11 + pen.Y * (double)transform.M21 + transform.M31,
            pen.X * (double)transform.M12 + pen.Y * (double)transform.M22 + transform.M32);
        var dx = new Vertex(transform.M11 / scale, transform.M12 / scale);
        var dy = new Vertex(transform.M21 / scale, transform.M22 / scale);
        if (direct) origin = new Vertex(Math.Floor(origin.X + 0.5), Math.Floor(origin.Y + 0.5));
        origin += dx * mask.OffsetX + dy * mask.OffsetY;
        var clipLeft = (int)Math.Ceiling(_clip.Left - 0.5);
        var clipRight = (int)Math.Ceiling(_clip.Right - 0.5);
        if (direct && (origin.X >= clipRight || origin.X + mask.Width <= clipLeft)) return true;

        for (var y = 0; y < mask.Height; y++)
        {
            var rowOrigin = origin + dy * y;
            if (direct && (rowOrigin.Y + 0.5 < _clip.Top || rowOrigin.Y + 0.5 >= _clip.Bottom)) continue;
            var row = mask.Coverage.AsSpan(y * mask.Stride, mask.Width);
            for (var x = 0; x < row.Length;)
            {
                if (row[x++] == 0) continue;
                var first = x - 1;
                while (x < row.Length && row[x] != 0) x++;
                if (direct)
                {
                    var left = Math.Max((int)rowOrigin.X + first, clipLeft);
                    var right = Math.Min((int)rowOrigin.X + x, clipRight);
                    if (right <= left) continue;
                    var deviceY = (int)rowOrigin.Y;
                    _pixelSpans.Add((left, right, deviceY));
                    _left = Math.Min(_left, left);
                    _right = Math.Max(_right, right);
                    _top = Math.Min(_top, deviceY);
                    _bottom = Math.Max(_bottom, deviceY + 1);
                }
                else
                {
                    var a = rowOrigin + dx * first;
                    var b = rowOrigin + dx * x;
                    AddLine(a, a + dy);
                    AddLine(a + dy, b + dy);
                    AddLine(b + dy, b);
                    AddLine(b, a);
                }
            }
        }
        return true;
    }

    private Vertex Map(float x, float y) => _origin + new Vertex(
        x * (double)_transform.M11 - y * (double)_transform.M21,
        x * (double)_transform.M12 - y * (double)_transform.M22) * _fontScale;

    internal override void MoveTo(float x, float y)
    {
        _hasOutline = true;
        _first = _current = Map(x, y);
    }
    internal override void Close() => LineTo(_first);
    internal override void LineTo(float x, float y) => LineTo(Map(x, y));

    private void LineTo(Vertex end)
    {
        AddLine(_current, end);
        _current = end;
    }

    internal override void QuadraticTo(float x, float y, float endX, float endY)
    {
        var a = _current;
        var b = Map(x, y);
        var c = _current = Map(endX, endY);
        Span<double> cuts = stackalloc double[3];
        var count = 0;
        AddCut(cuts, ref count, (a.X - b.X) / (a.X - 2 * b.X + c.X));
        AddCut(cuts, ref count, (a.Y - b.Y) / (a.Y - 2 * b.Y + c.Y));
        cuts[..count].Sort();
        cuts[count++] = 1;
        var previous = 0.0;
        foreach (var cut in cuts[..count])
        {
            if (cut == previous) continue;
            var t = (cut - previous) / (1 - previous);
            var ab = Vertex.Lerp(a, b, t);
            var bc = Vertex.Lerp(b, c, t);
            var end = cut == 1 ? c : Vertex.Lerp(ab, bc, t);
            FlattenQuad(a, ab, end, 0);
            (a, b, previous) = (end, bc, cut);
        }
    }

    private void FlattenQuad(Vertex a, Vertex b, Vertex c, int depth)
    {
        var chord = c - a;
        var cross = Vertex.Cross(chord, b - a);
        if (depth >= 16 || cross * cross <= ToleranceSquared * chord.LengthSquared || Outside(a, c))
        {
            AddLine(a, c);
            return;
        }
        var ab = (a + b) * 0.5;
        var bc = (b + c) * 0.5;
        var mid = (ab + bc) * 0.5;
        FlattenQuad(a, ab, mid, depth + 1);
        FlattenQuad(mid, bc, c, depth + 1);
    }

    internal override void CubicTo(float ax, float ay, float bx, float by, float endX, float endY)
    {
        var a = _current;
        var b = Map(ax, ay);
        var c = Map(bx, by);
        var d = _current = Map(endX, endY);
        var linear = (b - a) * 3;
        var quadratic = (a - b * 2 + c) * 3;
        var cubic = d - a - linear - quadratic;
        var q0 = Vertex.Cross(quadratic, cubic);
        var q1 = Vertex.Cross(linear, cubic);
        Span<double> cuts = stackalloc double[8];
        var count = 0;
        AddCut(cuts, ref count, -0.5 * q1 / q0);
        AddRoots(cuts, ref count, 6 * q0, 6 * q1, 2 * Vertex.Cross(linear, quadratic));
        AddRoots(cuts, ref count, 3 * cubic.X, 2 * quadratic.X, linear.X);
        AddRoots(cuts, ref count, 3 * cubic.Y, 2 * quadratic.Y, linear.Y);
        cuts[..count].Sort();
        cuts[count++] = 1;
        var previous = 0.0;
        var start = a;
        foreach (var t in cuts[..count])
        {
            if (t == previous) continue;
            var end = t == 1 ? d : ((cubic * t + quadratic) * t + linear) * t + a;
            var dt = (t - previous) / 3;
            var control1 = start + ((cubic * (3 * previous) + quadratic * 2) * previous + linear) * dt;
            var control2 = end - ((cubic * (3 * t) + quadratic * 2) * t + linear) * dt;
            FlattenCubic(start, control1, control2, end, 0);
            (start, previous) = (end, t);
        }
    }

    private void FlattenCubic(Vertex a, Vertex b, Vertex c, Vertex d, int depth)
    {
        var chord = d - a;
        var deviation = Math.Max(Math.Abs(Vertex.Cross(chord, b - a)), Math.Abs(Vertex.Cross(chord, c - a)));
        if (depth >= 16 || deviation * deviation <= ToleranceSquared * chord.LengthSquared || Outside(a, d))
        {
            AddLine(a, d);
            return;
        }
        var ab = (a + b) * 0.5;
        var bc = (b + c) * 0.5;
        var cd = (c + d) * 0.5;
        var abc = (ab + bc) * 0.5;
        var bcd = (bc + cd) * 0.5;
        var mid = (abc + bcd) * 0.5;
        FlattenCubic(a, ab, abc, mid, depth + 1);
        FlattenCubic(mid, bcd, cd, d, depth + 1);
    }

    private bool Outside(Vertex a, Vertex b) => !_recordingOutline &&
        (Math.Max(a.Y, b.Y) <= _clip.Top || Math.Min(a.Y, b.Y) >= _clip.Bottom ||
         Math.Max(a.X, b.X) <= _clip.Left || Math.Min(a.X, b.X) >= _clip.Right);

    private static void AddCut(Span<double> cuts, ref int count, double t)
    {
        if (t > 0 && t < 1) cuts[count++] = t;
    }

    private static void AddRoots(Span<double> cuts, ref int count, double a, double b, double c)
    {
        if (a == 0) { AddCut(cuts, ref count, -c / b); return; }
        var root = Math.Sqrt(b * b - 4 * a * c);
        var q = -0.5 * (b + Math.CopySign(root, b));
        AddCut(cuts, ref count, q / a);
        AddCut(cuts, ref count, c / q);
    }

    private void AddLine(Vertex a, Vertex b)
    {
        if (_recordingOutline)
        {
            if (a.Y != b.Y) _segments.Add(new Segment(a, b));
            return;
        }
        var sign = a.Y <= b.Y ? 1 : -1;
        if (sign < 0) (a, b) = (b, a);
        if (!(b.Y > a.Y) || a.Y >= _clip.Bottom || b.Y <= _clip.Top) return;
        var start = a.Y < _clip.Top ? new Vertex(a.X + (b.X - a.X) * ((_clip.Top - a.Y) / (b.Y - a.Y)), _clip.Top) : a;
        var end = b.Y > _clip.Bottom ? new Vertex(a.X + (b.X - a.X) * ((_clip.Bottom - a.Y) / (b.Y - a.Y)), _clip.Bottom) : b;
        // Project out-of-clip sections onto the vertical borders to preserve the winding inside.
        var last = start;
        if (start.X != end.X)
        {
            var forward = start.X < end.X;
            SplitAtBorder(forward ? _clip.Left : _clip.Right);
            SplitAtBorder(forward ? _clip.Right : _clip.Left);
        }
        AppendEdge(last, end, sign);

        void SplitAtBorder(double x)
        {
            if (!(x > Math.Min(start.X, end.X) && x < Math.Max(start.X, end.X))) return;
            var p = new Vertex(x, start.Y + (end.Y - start.Y) * ((x - start.X) / (end.X - start.X)));
            AppendEdge(last, p, sign);
            last = p;
        }
    }

    private void AppendEdge(Vertex a, Vertex b, int sign)
    {
        var y0 = (int)(a.Y * Scale);
        var y1 = (int)(b.Y * Scale);
        if (y1 <= y0) return;
        var x0 = (int)(Math.Clamp(a.X, _clip.Left, _clip.Right) * Scale);
        var x1 = (int)(Math.Clamp(b.X, _clip.Left, _clip.Right) * Scale);
        _edges.Add(new Edge(x0, y0, x1, y1, sign));
        _left = Math.Min(_left, Math.Min(x0, x1) >> 8);
        _right = Math.Max(_right, (Math.Max(x0, x1) + 255) >> 8);
        _top = Math.Min(_top, y0 >> 8);
        _bottom = Math.Max(_bottom, (y1 + 255) >> 8);
    }

    internal void Fill(PaintRow paint, bool aliased)
    {
        if (_right <= _left) return;
        var width = _right - _left;
        // The sentinel accepts the edge on the right border and its carry cell.
        var stride = width + 2;
        var bandHeight = Math.Min(32, _bottom - _top);
        var cells = ArrayPool<int>.Shared.Rent(checked(stride * bandHeight));
        var mask = ArrayPool<byte>.Shared.Rent(width);
        try
        {
            for (var top = _top; top < _bottom; top += bandHeight)
            {
                var end = Math.Min(top + bandHeight, _bottom);
                Array.Clear(cells, 0, (end - top) * stride);
                // Union monochrome glyphs before applying the brush, also for overlapping marks.
                foreach (var span in _pixelSpans)
                {
                    if (span.Y < top || span.Y >= end) continue;
                    var offset = (span.Y - top) * stride - _left;
                    cells[offset + span.X0] += 2 * Scale * Scale;
                    cells[offset + span.X1] -= 2 * Scale * Scale;
                }
                foreach (var e in _edges)
                {
                    var first = Math.Max(e.Y0 >> 8, top);
                    var last = Math.Min((e.Y1 - 1) >> 8, end - 1);
                    for (var y = first; y <= last; y++)
                    {
                        var row = cells.AsSpan((y - top) * stride, stride);
                        if (aliased) AddPixelCenterCrossing(e, y, row, _left);
                        else AddRow(e, y, row, _left);
                    }
                }
                for (var y = top; y < end; y++)
                {
                    var area = 0;
                    var offset = (y - top) * stride;
                    for (var x = 0; x < width; x++)
                    {
                        area += cells[offset + x];
                        mask[x] = (byte)((Math.Min(Scale, Math.Abs(area >> 9)) * 255) >> 8);
                    }
                    paint(_left, y, mask.AsSpan(0, width));
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(mask);
            ArrayPool<int>.Shared.Return(cells);
        }
    }

    private static void AddPixelCenterCrossing(Edge edge, int row, Span<int> cells, int left)
    {
        var centerY = row * Scale + Scale / 2;
        if (centerY < edge.Y0 || centerY >= edge.Y1) return;
        var x = edge.X0 + (double)(centerY - edge.Y0) * (edge.X1 - edge.X0) / (edge.Y1 - edge.Y0);
        // From the first pixel center on or to the right, this edge contributes one full winding.
        var first = (int)Math.Ceiling(x / Scale - 0.5);
        cells[first - left] += edge.Sign * (2 * Scale * Scale);
    }

    private static void AddRow(Edge edge, int row, Span<int> cells, int left)
    {
        var y0 = Math.Max(row << 8, edge.Y0);
        var y1 = Math.Min((row + 1) << 8, edge.Y1);
        if (edge.X0 == edge.X1)
        {
            Merge(cells, edge.X0 >> 8, left, edge.X0, edge.X0, (y1 - y0) * edge.Sign);
            return;
        }
        var dx = Math.Abs(edge.X1 - edge.X0);
        var dy = edge.Y1 - edge.Y0;
        var direction = edge.X1 < edge.X0 ? -1 : 1;
        var x0 = edge.X0 + direction * Interpolate(y0 - edge.Y0, dx, dy);
        var x1 = edge.X0 + direction * Interpolate(y1 - edge.Y0, dx, dy);
        var column = x0 >> 8;
        if (x0 > x1 && (x0 & 255) == 0) column--;
        var boundary = direction == 1 ? (column + 1) << 8 : column << 8;
        while (direction == 1 ? boundary < x1 : boundary > x1)
        {
            var y = Math.Clamp(edge.Y0 + Interpolate(Math.Abs(boundary - edge.X0), dy, dx), y0, y1);
            Merge(cells, column, left, x0, boundary, (y - y0) * edge.Sign);
            (x0, y0) = (boundary, y);
            column += direction;
            boundary += direction * Scale;
        }
        Merge(cells, column, left, x0, x1, (y1 - y0) * edge.Sign);
    }

    private static int Interpolate(int offset, int extent, int length)
    {
        if (offset == 0) return 0;
        if (offset == length) return extent;
        // AnalyticRasterizer::prepare_ref seeds its DDA error with (length >> 1) - 1.
        // A remainder equal to floor(length / 2) therefore steps even for an odd divisor.
        return (int)(((long)offset * extent + (length + 1L) / 2) / length);
    }

    private static void Merge(Span<int> cells, int column, int left, int x0, int x1, int cover)
    {
        var area = cover * ((x0 - (column << 8)) + (x1 - (column << 8)));
        cells[column - left] += (cover << 9) - area;
        cells[column - left + 1] += area;
    }

    private readonly record struct Edge(int X0, int Y0, int X1, int Y1, int Sign);
    private readonly record struct Segment(Vertex A, Vertex B);
    private sealed record Outline(Segment[] Segments, bool HasOutline);
    private readonly record struct Vertex(double X, double Y)
    {
        internal double LengthSquared => X * X + Y * Y;
        internal static Vertex Lerp(Vertex a, Vertex b, double t) => a + (b - a) * t;
        internal static double Cross(Vertex a, Vertex b) => a.X * b.Y - a.Y * b.X;
        public static Vertex operator +(Vertex a, Vertex b) => new(a.X + b.X, a.Y + b.Y);
        public static Vertex operator -(Vertex a, Vertex b) => new(a.X - b.X, a.Y - b.Y);
        public static Vertex operator *(Vertex a, double scale) => new(a.X * scale, a.Y * scale);
    }
}
