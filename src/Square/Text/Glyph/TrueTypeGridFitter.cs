using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using Square.ThirdParty.TrueType;

namespace Square.Text.Glyph;

internal sealed class TrueTypeGridFitter
{
    private const int MaxPoints = 4096;
    private const int PhantomCount = 4;
    private readonly ReadOnlyMemory<byte> _glyphData;
    private readonly ReadOnlyMemory<byte> _locations;
    private readonly ReadOnlyMemory<byte> _metrics;
    private readonly ReadOnlyMemory<byte> _verticalMetrics;
    private readonly ReadOnlyMemory<byte> _gasp;
    private readonly ReadOnlyMemory<byte> _limits;
    private readonly short[] _controlValues;
    private readonly byte[] _fontProgram;
    private readonly byte[] _sizeProgram;
    private readonly int _metricCount;
    private readonly int _verticalMetricCount;
    private readonly int _glyphCount;
    private readonly int _locationSize;
    private readonly bool _forceIntegerPpem;
    private readonly int _ascender;
    private readonly int _descender;
    private readonly Dictionary<float, TrueTypeInterpreter?> _prepared = [];

    private TrueTypeGridFitter(ReadOnlyMemory<byte> data, int offset, ReadOnlyMemory<byte> limits, int locationSize, bool forceIntegerPpem)
    {
        _limits = limits;
        _glyphCount = ReadUInt16(limits.Span, 4);
        _locationSize = locationSize;
        _forceIntegerPpem = forceIntegerPpem;
        _glyphData = FindTable(data, offset, "glyf"u8);
        _locations = FindTable(data, offset, "loca"u8);
        _metrics = FindTable(data, offset, "hmtx"u8);
        _gasp = FindTable(data, offset, "gasp"u8);
        _fontProgram = FindTable(data, offset, "fpgm"u8).ToArray();
        _sizeProgram = FindTable(data, offset, "prep"u8).ToArray();
        var cvt = FindTable(data, offset, "cvt "u8).Span;
        _controlValues = new short[cvt.Length / 2];
        for (var i = 0; i < _controlValues.Length; i++) _controlValues[i] = ReadInt16(cvt, i * 2);
        var hhea = FindTable(data, offset, "hhea"u8).Span;
        _metricCount = ReadUInt16(hhea, 34);
        var os2 = FindTable(data, offset, "OS/2"u8).Span;
        _ascender = os2.Length >= 72 ? ReadInt16(os2, 68) : ReadInt16(hhea, 4);
        _descender = os2.Length >= 72 ? ReadInt16(os2, 70) : ReadInt16(hhea, 6);
        var vhea = FindTable(data, offset, "vhea"u8).Span;
        _verticalMetrics = FindTable(data, offset, "vmtx"u8);
        var verticalCount = vhea.Length >= 36 ? ReadUInt16(vhea, 34) : 0;
        if (HasMetrics(_verticalMetrics, verticalCount, _glyphCount)) _verticalMetricCount = verticalCount;
    }

    internal static TrueTypeGridFitter? Create(ReadOnlyMemory<byte> data, int offset)
    {
        var limits = FindTable(data, offset, "maxp"u8);
        if (limits.Length < 32 || BinaryPrimitives.ReadUInt32BigEndian(limits.Span) != 0x00010000 ||
            ReadUInt16(limits.Span, 26) == 0 || !FindTable(data, offset, "gvar"u8).IsEmpty) return null;
        var head = FindTable(data, offset, "head"u8).Span;
        var hhea = FindTable(data, offset, "hhea"u8).Span;
        if (head.Length < 54 || hhea.Length < 36) return null;
        var format = ReadInt16(head, 50);
        if (format is not (0 or 1)) return null;
        var cvt = FindTable(data, offset, "cvt "u8);
        if (cvt.Length > 131_072 || FindTable(data, offset, "fpgm"u8).Length > 65_535 ||
            FindTable(data, offset, "prep"u8).Length > 65_535) return null;

        var forceIntegerPpem = (ReadUInt16(head, 16) & 0x0008) != 0;
        var fitter = new TrueTypeGridFitter(data, offset, limits, format == 0 ? 2 : 4, forceIntegerPpem);
        var glyphCount = fitter._glyphCount;
        var metricCount = fitter._metricCount;
        return HasMetrics(fitter._metrics, metricCount, glyphCount) &&
               fitter._locations.Length >= (glyphCount + 1) * fitter._locationSize && !fitter._glyphData.IsEmpty
            ? fitter : null;
    }

    internal bool TryDraw(ushort glyph, float size, int unitsPerEm, GlyphOutline outline)
    {
        if (glyph >= _glyphCount || !GridFitEnabled(size, out var symmetricSmoothing)) return false;
        // OpenType head.flags bit 3 requires integer ppem for both the outline and the hint program's CVT.
        if (_forceIntegerPpem) size = RoundPixel(size);
        if (size <= 0) return false;
        var scale = size / unitsPerEm;
        try
        {
            var interpreter = GetInterpreter(scale, size, symmetricSmoothing);
            if (interpreter == null || !interpreter.GridFittingEnabled) return false;
            var glyphsLeft = 128;
            if (ReadGlyph(glyph, scale, interpreter, 0, ref glyphsLeft) is not { Fitted: true } fitted ||
                fitted.Contours.Length == 0)
                return false;
            var (points, contours, _) = fitted;
            var pointCount = points.Length - PhantomCount;
            var fittedOrigin = points[pointCount].Point.X;
            for (var i = 0; i < pointCount; i++)
            {
                var point = points[i].Point;
                if (!(MathF.Abs(point.X - fittedOrigin) <= 32768 && MathF.Abs(point.Y) <= 32768)) return false;
            }
            WriteContours(points, contours, fittedOrigin, outline);
            outline.SymmetricSmoothing = symmetricSmoothing;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException or ArgumentOutOfRangeException or OverflowException
            || ex.GetType() == typeof(Exception))
        {
            // An invalid or unsupported instruction program leaves the original outline usable.
            return false;
        }
    }

    private GlyphPoints? ReadGlyph(ushort glyph, float scale, TrueTypeInterpreter interpreter, int depth, ref int glyphsLeft)
    {
        if (glyph >= _glyphCount || depth > 16 || --glyphsLeft < 0) return null;
        var locations = _locations.Span;
        var start = ReadLocation(locations, glyph);
        var end = ReadLocation(locations, glyph + 1);
        if (end < start || end > (uint)_glyphData.Length) return null;
        var data = _glyphData.Slice((int)start, (int)(end - start));
        var span = data.Span;
        if (span.IsEmpty)
        {
            var empty = new ControlPoint[PhantomCount];
            SetPhantomPoints(empty, glyph, 0, 0, scale);
            return new(empty, [], false);
        }
        if (span.Length < 10) return null;
        var contourCount = ReadInt16(span, 0);
        return contourCount < 0
            ? ReadCompositeGlyph(glyph, data, scale, interpreter, depth, ref glyphsLeft)
            : ReadSimpleGlyph(glyph, data, contourCount, scale, interpreter);
    }

    private GlyphPoints? ReadSimpleGlyph(ushort glyph, ReadOnlyMemory<byte> data, int contourCount, float scale,
        TrueTypeInterpreter interpreter)
    {
        var span = data.Span;
        if (contourCount > MaxPoints || (contourCount > 0 && contourCount > (span.Length - 12) / 2)) return null;
        var contours = new ushort[contourCount];
        var pointCount = 0;
        for (var i = 0; i < contours.Length; i++)
        {
            var endPoint = ReadUInt16(span, 10 + i * 2);
            if (endPoint < pointCount || endPoint >= MaxPoints) return null;
            contours[i] = endPoint;
            pointCount = endPoint + 1;
        }

        var points = new ControlPoint[pointCount + PhantomCount];
        SetPhantomPoints(points.AsSpan(pointCount), glyph, ReadInt16(span, 2), ReadInt16(span, 8), scale);
        if (pointCount == 0) return new(points, contours, false);
        var offset = 10 + contourCount * 2;
        var instructions = ReadInstructions(data, ref offset);
        if (!ReadPoints(span[offset..], points.AsSpan(0, pointCount), scale)) return null;
        return new(points, contours, Hint(interpreter, points, contours, instructions, isComposite: false));
    }

    private GlyphPoints? ReadCompositeGlyph(ushort glyph, ReadOnlyMemory<byte> data, float scale,
        TrueTypeInterpreter interpreter, int depth, ref int glyphsLeft)
    {
        // Components are fitted at the same size before transforming and joining their contours.
        // Parent instructions refer to the resulting point order (FreeType ttgload.c, TT_Hint_Glyph).
        var points = new List<ControlPoint>();
        var contours = new List<ushort>();
        Span<ControlPoint> phantoms = stackalloc ControlPoint[PhantomCount];
        var span = data.Span;
        SetPhantomPoints(phantoms, glyph, ReadInt16(span, 2), ReadInt16(span, 8), scale);
        var offset = 10;
        var fitted = false;
        CompositeFlags flags;
        do
        {
            flags = (CompositeFlags)ReadUInt16(span, offset);
            var childGlyph = ReadUInt16(span, offset + 2);
            offset += 4;
            var xyOffset = flags.HasFlag(CompositeFlags.XyArguments);
            var words = flags.HasFlag(CompositeFlags.WordArguments);
            var arg1 = ReadComponentArgument(span, ref offset, words, xyOffset);
            var arg2 = ReadComponentArgument(span, ref offset, words, xyOffset);
            var transform = ReadComponentTransform(span, ref offset, flags);
            if (ReadGlyph(childGlyph, scale, interpreter, depth + 1, ref glyphsLeft) is not { } child) return null;
            var first = points.Count;
            var childCount = child.Points.Length - PhantomCount;
            if (childCount > MaxPoints - first) return null;
            if (flags.HasFlag(CompositeFlags.UseComponentMetrics)) child.Points.AsSpan(childCount).CopyTo(phantoms);
            if (childCount == 0) continue;

            Vector2 translation;
            if (xyOffset)
            {
                translation = new Vector2(arg1 * scale, arg2 * scale);
                if (flags.HasFlag(CompositeFlags.ScaledOffset))
                {
                    translation.X *= MathF.Sqrt(transform.M11 * transform.M11 + transform.M21 * transform.M21);
                    translation.Y *= MathF.Sqrt(transform.M12 * transform.M12 + transform.M22 * transform.M22);
                }
                if (flags.HasFlag(CompositeFlags.RoundOffset))
                {
                    translation = new Vector2(RoundPixel(translation.X), RoundPixel(translation.Y));
                    fitted = true;
                }
            }
            else
            {
                if (arg1 >= first || arg2 >= childCount) return null;
                translation = points[arg1].Point - TransformPoint(child.Points[arg2].Point, transform);
            }

            fitted |= child.Fitted;
            foreach (var endPoint in child.Contours) contours.Add((ushort)(first + endPoint));
            foreach (var point in child.Points.AsSpan(0, childCount))
                points.Add(new ControlPoint(TransformPoint(point.Point, transform) + translation, point.OnCurve));
        }
        while (flags.HasFlag(CompositeFlags.MoreComponents));

        var composite = new ControlPoint[points.Count + PhantomCount];
        points.CopyTo(composite);
        phantoms.CopyTo(composite.AsSpan(points.Count));
        var endPoints = contours.ToArray();
        if (flags.HasFlag(CompositeFlags.Instructions))
            fitted |= Hint(interpreter, composite, endPoints, ReadInstructions(data, ref offset), isComposite: true);
        return new(composite, endPoints, fitted);
    }

    private static int ReadComponentArgument(ReadOnlySpan<byte> data, ref int offset, bool words, bool signed)
    {
        var value = words ? ReadUInt16(data, offset) : data[offset];
        offset += words ? 2 : 1;
        if (!signed) return value;
        return words ? (short)value : (sbyte)value;
    }

    private static Matrix3x2 ReadComponentTransform(ReadOnlySpan<byte> data, ref int offset, CompositeFlags flags)
    {
        var matrix = Matrix3x2.Identity;
        if (flags.HasFlag(CompositeFlags.UniformScale))
            matrix.M11 = matrix.M22 = ReadFactor(data, ref offset);
        else if (flags.HasFlag(CompositeFlags.AxisScale))
        {
            matrix.M11 = ReadFactor(data, ref offset);
            matrix.M22 = ReadFactor(data, ref offset);
        }
        else if (flags.HasFlag(CompositeFlags.Matrix))
            matrix = new Matrix3x2(ReadFactor(data, ref offset), ReadFactor(data, ref offset),
                ReadFactor(data, ref offset), ReadFactor(data, ref offset), 0, 0);
        return matrix;
    }

    private static float ReadFactor(ReadOnlySpan<byte> data, ref int offset)
    {
        var factor = ReadInt16(data, offset) / 16384f;
        offset += 2;
        return factor;
    }

    private static Vector2 TransformPoint(Vector2 point, Matrix3x2 transform) => new(
        point.X * transform.M11 + point.Y * transform.M21,
        point.X * transform.M12 + point.Y * transform.M22);

    private void SetPhantomPoints(Span<ControlPoint> phantoms, ushort glyph, int xMin, int yMax, float scale)
    {
        var (advance, bearing) = ReadMetrics(_metrics.Span, _metricCount, glyph);
        var originX = xMin - bearing;
        var originY = _ascender;
        var height = _ascender - _descender;
        if (_verticalMetricCount > 0)
        {
            var (verticalAdvance, topBearing) = ReadMetrics(_verticalMetrics.Span, _verticalMetricCount, glyph);
            originY = yMax + topBearing;
            height = verticalAdvance;
        }
        phantoms[0] = new ControlPoint(new Vector2(RoundPixel(originX * scale), 0), false);
        phantoms[1] = new ControlPoint(new Vector2(RoundPixel((originX + advance) * scale), 0), false);
        phantoms[2] = new ControlPoint(new Vector2(0, RoundPixel(originY * scale)), false);
        phantoms[3] = new ControlPoint(new Vector2(0, RoundPixel((originY - height) * scale)), false);
    }

    private static float RoundPixel(float value) => MathF.Floor(value + 0.5f);

    private static bool HasMetrics(ReadOnlyMemory<byte> table, int count, int glyphCount) =>
        count > 0 && count <= glyphCount && table.Length >= 4 * count + 2 * (glyphCount - count);

    private static (int Advance, int Bearing) ReadMetrics(ReadOnlySpan<byte> metrics, int count, ushort glyph) =>
        (ReadUInt16(metrics, Math.Min(glyph, count - 1) * 4),
         ReadInt16(metrics, glyph < count ? glyph * 4 + 2 : count * 4 + (glyph - count) * 2));

    private static ReadOnlyMemory<byte> ReadInstructions(ReadOnlyMemory<byte> data, ref int offset)
    {
        var count = ReadUInt16(data.Span, offset);
        var instructions = data.Slice(offset + 2, count);
        offset += 2 + count;
        return instructions;
    }

    private static bool Hint(TrueTypeInterpreter interpreter, ControlPoint[] points, ushort[] contours,
        ReadOnlyMemory<byte> instructions, bool isComposite)
    {
        if (instructions.IsEmpty) return false;
        ControlPoint[] original;
        lock (interpreter)
            if (!interpreter.HintGlyph(points, contours, instructions, isComposite, out original)) return false;

        if (!CollapsedOutlineEdges(original, points, contours)) return true;
        // A zero-width stroke has no area for the grayscale rasterizer. Restore the component as well,
        // since a composite glyph may still use these points for attachment or its own hint program.
        original.CopyTo(points, 0);
        return false;
    }

    private static bool CollapsedOutlineEdges(ControlPoint[] original, ControlPoint[] fitted, ushort[] contours)
    {
        var capacity = fitted.Length - PhantomCount;
        FlatEdge[]? rented = null;
        Span<FlatEdge> edges = capacity <= 96 ? stackalloc FlatEdge[capacity] :
            (rented = ArrayPool<FlatEdge>.Shared.Rent(capacity));
        try
        {
            var count = 0;
            var start = 0;
            foreach (int end in contours)
            {
                for (var i = start; i <= end; i++)
                {
                    var previous = i == start ? end : i - 1;
                    if (!original[previous].OnCurve || !original[i].OnCurve || !fitted[previous].OnCurve || !fitted[i].OnCurve) continue;
                    var a = original[previous].Point;
                    var b = original[i].Point;
                    var p = fitted[previous].Point;
                    var q = fitted[i].Point;
                    if (a.Y == b.Y && a.X != b.X && p.Y == q.Y && p.X != q.X)
                        edges[count++] = new FlatEdge(false, p.Y, a.Y, p.X, q.X);
                    else if (a.X == b.X && a.Y != b.Y && p.X == q.X && p.Y != q.Y)
                        edges[count++] = new FlatEdge(true, p.X, a.X, p.Y, q.Y);
                }
                start = end + 1;
            }
            if (count < 2) return false;
            var flat = edges[..count];
            flat.Sort(static (a, b) =>
            {
                var axis = a.Vertical.CompareTo(b.Vertical);
                if (axis != 0) return axis;
                var level = a.Level.CompareTo(b.Level);
                return level != 0 ? level : a.Start.CompareTo(b.Start);
            });
            EdgeReach forward = default, backward = default;
            for (var i = 0; i < flat.Length; i++)
            {
                var edge = flat[i];
                if (i > 0 && (edge.Vertical != flat[i - 1].Vertical || edge.Level != flat[i - 1].Level))
                    forward = backward = default;
                if (edge.From < edge.To)
                {
                    if (backward.Overlaps(edge)) return true;
                    forward.Add(edge);
                }
                else
                {
                    if (forward.Overlaps(edge)) return true;
                    backward.Add(edge);
                }
            }
            return false;
        }
        finally { if (rented != null) ArrayPool<FlatEdge>.Shared.Return(rented); }
    }

    private readonly record struct FlatEdge(bool Vertical, float Level, float OriginalLevel, float From, float To)
    {
        public float Start => Math.Min(From, To);
        public float End => Math.Max(From, To);
    }

    // Sweep each fitted coordinate in interval order. Two furthest ends from distinct original
    // coordinates suffice to detect overlap even in outlines with thousands of collinear edges.
    private struct EdgeReach
    {
        private FlatEdge? _furthest, _other;

        public readonly bool Overlaps(FlatEdge edge) =>
            (_furthest?.OriginalLevel == edge.OriginalLevel ? _other : _furthest) is { } prior && prior.End > edge.Start;

        public void Add(FlatEdge edge)
        {
            if (_furthest == null || edge.End > _furthest.Value.End)
            {
                if (_furthest?.OriginalLevel != edge.OriginalLevel) _other = _furthest;
                _furthest = edge;
            }
            else if (_furthest.Value.OriginalLevel != edge.OriginalLevel && (_other == null || edge.End > _other.Value.End))
                _other = edge;
        }
    }

    private TrueTypeInterpreter? GetInterpreter(float scale, float size, bool symmetricSmoothing)
    {
        lock (_prepared)
        {
            if (!_prepared.TryGetValue(size, out var interpreter))
            {
                if (_prepared.Count == 4) _prepared.Clear();
                // Retain failures at this size to avoid running the same broken font or size program again.
                _prepared.Add(size, null);
                var limits = _limits.Span;
                interpreter = new TrueTypeInterpreter(ReadUInt16(limits, 24), ReadUInt16(limits, 18),
                    ReadUInt16(limits, 20), ReadUInt16(limits, 22), ReadUInt16(limits, 16), symmetricSmoothing);
                interpreter.InitializeFunctionDefs(_fontProgram);
                interpreter.SetControlValueTable(_controlValues, scale, size, _sizeProgram);
                _prepared[size] = interpreter;
            }
            return interpreter;
        }
    }

    private bool GridFitEnabled(float size, out bool symmetricSmoothing)
    {
        var ppem = RoundPixel(size);
        // Without a v1 gasp preference, Natural uses symmetric smoothing above 20 ppem.
        symmetricSmoothing = ppem > 20;
        var gasp = _gasp.Span;
        if (gasp.Length >= 4 && ReadUInt16(gasp, 0) <= 1)
        {
            var ranges = ReadUInt16(gasp, 2);
            if (ranges <= (gasp.Length - 4) / 4)
            {
                for (var i = 0; i < ranges; i++)
                {
                    var range = 4 + i * 4;
                    if (ppem > ReadUInt16(gasp, range)) continue;
                    var behavior = ReadUInt16(gasp, range + 2);
                    if (ReadUInt16(gasp, 0) == 1) symmetricSmoothing = (behavior & 0x0008) != 0;
                    return (behavior & 0x0005) != 0;
                }
            }
        }
        return true;
    }

    private static bool ReadPoints(ReadOnlySpan<byte> data, Span<ControlPoint> points, float scale)
    {
        Span<byte> flags = stackalloc byte[points.Length];
        var read = 0;
        for (var i = 0; i < flags.Length;)
        {
            var flag = data[read++];
            var count = (flag & 8) != 0 ? data[read++] + 1 : 1;
            if (count > flags.Length - i) return false;
            flags.Slice(i, count).Fill(flag);
            i += count;
        }

        var x = 0;
        for (var i = 0; i < points.Length; i++)
        {
            x += ReadDelta(data, ref read, flags[i], 2, 16);
            points[i] = new ControlPoint(new Vector2(x * scale, 0), (flags[i] & 1) != 0);
        }
        var y = 0;
        for (var i = 0; i < points.Length; i++)
        {
            y += ReadDelta(data, ref read, flags[i], 4, 32);
            points[i].Point.Y = y * scale;
        }
        return true;
    }

    private static int ReadDelta(ReadOnlySpan<byte> data, ref int read, byte flag, int shortMask, int sameMask)
    {
        if ((flag & shortMask) != 0) return (flag & sameMask) != 0 ? data[read++] : -data[read++];
        if ((flag & sameMask) != 0) return 0;
        var delta = ReadInt16(data, read);
        read += 2;
        return delta;
    }

    private static void WriteContours(ControlPoint[] points, ushort[] contours, float originX, GlyphOutline outline)
    {
        var first = 0;
        foreach (int last in contours)
        {
            var start = points[first].OnCurve ? points[first].Point : points[last].OnCurve ? points[last].Point
                : (points[first].Point + points[last].Point) * 0.5f;
            outline.MoveTo(start.X - originX, start.Y);
            var index = points[first].OnCurve ? first + 1 : first;
            while (index <= last)
            {
                var point = points[index++];
                if (point.OnCurve)
                {
                    outline.LineTo(point.Point.X - originX, point.Point.Y);
                    continue;
                }
                var end = start;
                if (index <= last)
                {
                    var next = points[index];
                    if (next.OnCurve) { end = next.Point; index++; }
                    else end = (point.Point + next.Point) * 0.5f;
                }
                outline.QuadraticTo(point.Point.X - originX, point.Point.Y, end.X - originX, end.Y);
            }
            outline.Close();
            first = last + 1;
        }
    }

    private uint ReadLocation(ReadOnlySpan<byte> locations, int index) => _locationSize == 2
        ? 2u * ReadUInt16(locations, index * 2) : BinaryPrimitives.ReadUInt32BigEndian(locations[(index * 4)..]);

    private static ReadOnlyMemory<byte> FindTable(ReadOnlyMemory<byte> data, int offset, ReadOnlySpan<byte> tag)
    {
        if (offset < 0 || offset > data.Length - 12) return default;
        var directory = data.Span[offset..];
        var count = ReadUInt16(directory, 4);
        if (count > (directory.Length - 12) / 16) return default;
        for (var i = 0; i < count; i++)
        {
            var record = directory.Slice(12 + i * 16, 16);
            if (!record[..4].SequenceEqual(tag)) continue;
            var start = BinaryPrimitives.ReadUInt32BigEndian(record[8..]);
            var length = BinaryPrimitives.ReadUInt32BigEndian(record[12..]);
            if (start <= (uint)data.Length && length <= (uint)data.Length - start)
                return data.Slice((int)start, (int)length);
            break;
        }
        return default;
    }

    private static short ReadInt16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt16BigEndian(data[offset..]);
    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);

    private readonly record struct GlyphPoints(ControlPoint[] Points, ushort[] Contours, bool Fitted);

    [Flags]
    private enum CompositeFlags
    {
        WordArguments = 0x0001,
        XyArguments = 0x0002,
        RoundOffset = 0x0004,
        UniformScale = 0x0008,
        MoreComponents = 0x0020,
        AxisScale = 0x0040,
        Matrix = 0x0080,
        Instructions = 0x0100,
        UseComponentMetrics = 0x0200,
        ScaledOffset = 0x0800
    }
}
