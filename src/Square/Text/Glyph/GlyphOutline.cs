using System.Numerics;

namespace Square.Text.Glyph;

internal sealed class GlyphOutline(float scale, float subpixelX, List<GlyphOutline.Edge>? edges = null)
{
    private const float CurveTolerance = 1f / 32;
    private Vector2 _first;
    private Vector2 _current;
    internal List<Edge> Edges { get; } = edges ?? [];
    internal bool SymmetricSmoothing { get; set; } = true;

    internal void MoveTo(float x, float y) => _first = _current = Map(x, y);
    internal void LineTo(float x, float y) => Append(Map(x, y));
    internal void Close() => Append(_first);

    internal void QuadraticTo(float x, float y, float endX, float endY) =>
        FlattenQuadratic(_current, Map(x, y), Map(endX, endY), 0);

    internal void CubicTo(float ax, float ay, float bx, float by, float endX, float endY) =>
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
        if (_current.Y < end.Y) Edges.Add(new Edge(_current, end, 1));
        else if (_current.Y > end.Y) Edges.Add(new Edge(end, _current, -1));
        _current = end;
    }

    internal readonly record struct Edge(Vector2 Top, Vector2 Bottom, int Winding)
    {
        internal double XAt(double y) => Top.X == Bottom.X ? Top.X
            : Top.X + ((double)Bottom.X - Top.X) * (y - Top.Y) / ((double)Bottom.Y - Top.Y);
    }
}
