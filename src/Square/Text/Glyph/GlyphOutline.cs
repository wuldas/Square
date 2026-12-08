using System.Numerics;

namespace Square.Text.Glyph;

internal abstract class GlyphOutlineSink
{
    internal abstract void MoveTo(float x, float y);
    internal abstract void LineTo(float x, float y);
    internal abstract void Close();
    internal abstract void QuadraticTo(float x, float y, float endX, float endY);
    internal abstract void CubicTo(float ax, float ay, float bx, float by, float endX, float endY);
}

internal sealed class GlyphOutline(float scale, float subpixelX, List<GlyphOutline.Edge>? edges = null,
    List<GlyphOutline.Edge>? verticalEdges = null) : GlyphOutlineSink
{
    private const float CurveTolerance = 1f / 32;
    private Vector2 _first;
    private Vector2 _current;
    internal List<Edge> Edges { get; } = edges ?? [];
    internal List<Edge>? VerticalEdges { get; private set; } = verticalEdges;
    internal bool SymmetricSmoothing
    {
        get;
        set
        {
            field = value;
            if (!value) VerticalEdges ??= [];
        }
    } = true;

    internal override void MoveTo(float x, float y) => _first = _current = Map(x, y);
    internal override void LineTo(float x, float y) => Append(Map(x, y));
    internal override void Close() => Append(_first);

    internal override void QuadraticTo(float x, float y, float endX, float endY) =>
        FlattenQuadratic(_current, Map(x, y), Map(endX, endY), 0);

    internal override void CubicTo(float ax, float ay, float bx, float by, float endX, float endY) =>
        FlattenCubic(_current, Map(ax, ay), Map(bx, by), Map(endX, endY), 0);

    private Vector2 Map(float x, float y) => new(x * scale + subpixelX, -y * scale);

    private void FlattenQuadratic(Vector2 start, Vector2 control, Vector2 end, int depth)
    {
        if (depth == 12 || IsFlat(start, control, end, 0.5f))
        {
            Append(end);
            return;
        }
        var first = (start + control) * 0.5f;
        var second = (control + end) * 0.5f;
        var middle = (first + second) * 0.5f;
        FlattenQuadratic(start, first, middle, depth + 1);
        FlattenQuadratic(middle, second, end, depth + 1);
    }

    private void FlattenCubic(Vector2 start, Vector2 first, Vector2 second, Vector2 end, int depth)
    {
        if (depth == 12 || (IsFlat(start, first, end, 1f / 3) && IsFlat(start, second, end, 2f / 3)))
        {
            Append(end);
            return;
        }
        var left = (start + first) * 0.5f;
        var center = (first + second) * 0.5f;
        var right = (second + end) * 0.5f;
        var leftCenter = (left + center) * 0.5f;
        var rightCenter = (center + right) * 0.5f;
        var middle = (leftCenter + rightCenter) * 0.5f;
        FlattenCubic(start, left, leftCenter, middle, depth + 1);
        FlattenCubic(middle, rightCenter, right, end, depth + 1);
    }

    private static bool IsFlat(Vector2 start, Vector2 control, Vector2 end, float fraction) =>
        Vector2.DistanceSquared(control, Vector2.Lerp(start, end, fraction)) <= CurveTolerance * CurveTolerance;

    private void Append(Vector2 end)
    {
        AddEdge(Edges, _current, end);
        if (VerticalEdges != null) AddEdge(VerticalEdges, new(_current.Y, _current.X), new(end.Y, end.X));
        _current = end;
    }

    private static void AddEdge(List<Edge> edges, Vector2 a, Vector2 b)
    {
        if (a.Y < b.Y) edges.Add(new Edge(a, b, 1));
        else if (a.Y > b.Y) edges.Add(new Edge(b, a, -1));
    }

    internal readonly record struct Edge(Vector2 Top, Vector2 Bottom, int Winding)
    {
        internal double XAt(double y) => Top.X == Bottom.X ? Top.X
            : Top.X + ((double)Bottom.X - Top.X) * (y - Top.Y) / ((double)Bottom.Y - Top.Y);
    }
}
