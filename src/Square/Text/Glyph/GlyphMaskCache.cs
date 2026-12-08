namespace Square.Text.Glyph;

internal sealed class GlyphMaskCache
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private readonly Lock _gate = new();
    private readonly GlyphLruCache<Key, RasterizedGlyph?> _masks = new(4096, MaxBytes);
    private readonly List<GlyphOutline.Edge> _scratchEdges = [];

    internal RasterizedGlyph? Get(FontEntry face, ushort index, float size, float subpixelX, byte? gammaBucket)
    {
        lock (_gate) return GetOrCreate(new Key(face, index, size, subpixelX, gammaBucket));
    }

    internal void Clear()
    {
        lock (_gate) _masks.Clear();
    }

    private RasterizedGlyph? GetOrCreate(Key key)
    {
        if (_masks.TryGet(key, out var cached)) return cached;

        RasterizedGlyph? glyph;
        if (key.GammaBucket is { } bucket)
        {
            glyph = GetOrCreate(key with { GammaBucket = null });
            if (glyph is { Coverage.Length: > 0 })
            {
                if (glyph.Coverage.Length > MaxBytes)
                {
                    // Oversized raw masks are transient and exclusively owned by this call.
                    GlyphMaskGamma.Apply(glyph.Coverage, bucket);
                    return glyph;
                }
                glyph = GlyphMaskGamma.CreateCorrected(glyph, bucket);
            }
        }
        else
        {
            try { glyph = ManagedGlyphRasterizer.RasterizeGlyph(key.Face, key.Size, key.Index, key.SubpixelX, _scratchEdges); }
            finally
            {
                _scratchEdges.Clear();
                if (_scratchEdges.Capacity > 2048) _scratchEdges.Capacity = 0;
            }
        }

        _masks.Add(key, glyph, glyph?.Coverage.Length ?? 0);
        return glyph;
    }

    private readonly record struct Key(FontEntry Face, ushort Index, float Size, float SubpixelX, byte? GammaBucket);
}
