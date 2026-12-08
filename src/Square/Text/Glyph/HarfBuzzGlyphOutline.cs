using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Square.Text.Glyph;

// HarfBuzzSharp exposes shaping but does not currently bind the outline callbacks.
internal static unsafe partial class HarfBuzzGlyphOutline
{
    private const string Library = "libHarfBuzzSharp";
    private static readonly nint Functions = CreateFunctions();

    internal static void Draw(HarfBuzzSharp.Font font, ushort glyph, GlyphOutlineSink outline)
    {
        var handle = GCHandle.Alloc(outline);
        try { DrawGlyph(font.Handle, glyph, Functions, GCHandle.ToIntPtr(handle)); }
        finally { handle.Free(); GC.KeepAlive(font); }
    }

    private static nint CreateFunctions()
    {
        var functions = CreateDrawFunctions();
        SetMoveTo(functions, &MoveTo, 0, 0);
        SetLineTo(functions, &LineTo, 0, 0);
        SetQuadraticTo(functions, &QuadraticTo, 0, 0);
        SetCubicTo(functions, &CubicTo, 0, 0);
        SetClosePath(functions, &Close, 0, 0);
        MakeImmutable(functions);
        return functions;
    }

    private static GlyphOutlineSink GetOutline(nint data) => (GlyphOutlineSink)GCHandle.FromIntPtr(data).Target!;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void MoveTo(nint functions, nint data, nint state, float x, float y, nint user) => GetOutline(data).MoveTo(x, y);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void LineTo(nint functions, nint data, nint state, float x, float y, nint user) => GetOutline(data).LineTo(x, y);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void QuadraticTo(nint functions, nint data, nint state, float cx, float cy, float x, float y, nint user) =>
        GetOutline(data).QuadraticTo(cx, cy, x, y);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void CubicTo(nint functions, nint data, nint state, float ax, float ay, float bx, float by,
        float x, float y, nint user) => GetOutline(data).CubicTo(ax, ay, bx, by, x, y);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Close(nint functions, nint data, nint state, nint user) => GetOutline(data).Close();

    [LibraryImport(Library, EntryPoint = "hb_font_draw_glyph")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void DrawGlyph(nint font, uint glyph, nint functions, nint data);

    [LibraryImport(Library, EntryPoint = "hb_draw_funcs_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint CreateDrawFunctions();

    [LibraryImport(Library, EntryPoint = "hb_draw_funcs_make_immutable")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void MakeImmutable(nint functions);

    [LibraryImport(Library, EntryPoint = "hb_draw_funcs_set_move_to_func")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void SetMoveTo(nint functions, delegate* unmanaged[Cdecl]<nint, nint, nint, float, float, nint, void> callback,
        nint user, nint destroy);

    [LibraryImport(Library, EntryPoint = "hb_draw_funcs_set_line_to_func")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void SetLineTo(nint functions, delegate* unmanaged[Cdecl]<nint, nint, nint, float, float, nint, void> callback,
        nint user, nint destroy);

    [LibraryImport(Library, EntryPoint = "hb_draw_funcs_set_quadratic_to_func")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void SetQuadraticTo(nint functions, delegate* unmanaged[Cdecl]<nint, nint, nint, float, float, float, float, nint, void> callback,
        nint user, nint destroy);

    [LibraryImport(Library, EntryPoint = "hb_draw_funcs_set_cubic_to_func")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void SetCubicTo(nint functions, delegate* unmanaged[Cdecl]<nint, nint, nint, float, float, float, float, float, float, nint, void> callback,
        nint user, nint destroy);

    [LibraryImport(Library, EntryPoint = "hb_draw_funcs_set_close_path_func")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void SetClosePath(nint functions, delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void> callback,
        nint user, nint destroy);
}
