using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Square.Graphics;

namespace Square.Text.Glyph;

/// <summary>将 OpenType 轮廓转换为各后端共用的灰度掩码。</summary>
internal sealed class ManagedGlyphRasterizer
{
    private readonly Dictionary<GlyphKey, RasterizedGlyph?> _cache = [];
    private readonly FontCollection _fonts = FontCollection.Shared;
    private readonly bool _cacheGlyphs;

    public ManagedGlyphRasterizer(bool cacheGlyphs = true)
    {
        _cacheGlyphs = cacheGlyphs;
    }

    /// <summary>当前是否已加载任何可用字体。</summary>
    public bool IsAvailable => _fonts.HasAnyFont;

    /// <summary>光栅化指定字体的单个字符，返回字形位图与度量；不可用或无字形时返回 null。</summary>
    /// <param name="font">目标字体。</param>
    /// <param name="character">要光栅化的字符。</param>
    public RasterizedGlyph? Rasterize(Font font, char character) =>
        Rune.TryCreate(character, out var rune) ? Rasterize(font, rune) : null;

    public RasterizedGlyph? Rasterize(Font font, Rune rune, bool allowSystemFallback = true)
    {
        if (!IsAvailable || Rune.IsControl(rune)) return null;
        var entry = _fonts.ResolveGlyph(font, rune, allowSystemFallback);
        if (entry == null) return null;

        var effectiveFont = entry.Family == font.Family
            ? font
            : new Font(entry.Family, font.Size, font.Weight, font.Style);
        if (!_cacheGlyphs) return RasterizeRune(entry, effectiveFont.Size, rune);
        var key = new GlyphKey(effectiveFont.Family, effectiveFont.Size, effectiveFont.Weight, effectiveFont.Style,
            rune.Value, _fonts.CustomGeneration);
        if (_cache.TryGetValue(key, out var cached)) return cached;

        var glyph = RasterizeRune(entry, effectiveFont.Size, rune);
        _cache[key] = glyph;
        return glyph;
    }

    public void Clear() => _cache.Clear();

    private static RasterizedGlyph? RasterizeRune(FontEntry entry, float size, Rune rune)
    {
        var info = entry.AcquireFontInfo();
        if (info == null) return null;
        var index = info.GetGlyph(rune.Value);
        return index == 0 ? null : RasterizeGlyph(info, size, index, 0);
    }

    internal static RasterizedGlyph? RasterizeGlyph(FontEntry entry, float size, ushort index, float subpixelX) =>
        RasterizeGlyph(entry, size, index, subpixelX, null);

    internal static RasterizedGlyph? RasterizeMonochrome(FontEntry entry, ushort index, int ppem)
    {
        if (ppem is < 1 or > GlyphScanConverter.MaxDimension || entry.AcquireFontInfo() is not { } face) return null;
        if (OperatingSystem.IsWindows() && entry.IsWindowsInstalled &&
            SystemGlyphRasterizer.RasterizeWin32Monochrome(entry, index, ppem) is { } native &&
            (!face.HasColorGlyphs || native.Coverage.AsSpan().ContainsAnyExcept((byte)0))) return native;

        var verticalEdges = new List<GlyphOutline.Edge>();
        var outline = new GlyphOutline(1, 0, verticalEdges: verticalEdges);
        if (!face.TryDrawGridFittedGlyph(index, ppem, outline, monochrome: true))
        {
            verticalEdges.Clear();
            outline = new GlyphOutline((float)ppem / face.UnitsPerEm, 0, verticalEdges: verticalEdges);
            face.DrawGlyph(index, outline);
        }
        if (outline.Edges.Count == 0 && face.HasColorGlyphs) return null;
        return GlyphScanConverter.RasterizeMonochrome(outline.Edges, verticalEdges, face.GetAdvance(index, ppem));
    }

    internal static RasterizedGlyph? RasterizeGlyph(FontEntry entry, float size, ushort index, float subpixelX,
        List<GlyphOutline.Edge>? scratchEdges) =>
        entry.AcquireFontInfo() is { } info ? RasterizeGlyph(info, size, index, subpixelX, scratchEdges) : null;

    private static RasterizedGlyph? RasterizeGlyph(OpenTypeFace face, float size, ushort index, float subpixelX,
        List<GlyphOutline.Edge>? scratchEdges = null)
    {
        if (!(size > 0 && size <= 4096) || !float.IsFinite(subpixelX) || index >= face.GlyphCount) return null;
        var advance = face.GetMaskAdvance(index, size);
        var fitted = new GlyphOutline(1, subpixelX, scratchEdges);
        if (face.TryDrawGridFittedGlyph(index, size, fitted) &&
            GlyphScanConverter.Rasterize(fitted, advance) is { } mask &&
            mask.Coverage.AsSpan().ContainsAnyExcept((byte)0))
            return mask;
        fitted.Edges.Clear();
        var outline = new GlyphOutline(size / face.UnitsPerEm, subpixelX, fitted.Edges);
        face.DrawUnhintedMaskOutline(index, outline);
        if (outline.Edges.Count == 0 && face.HasColorGlyphs)
        {
            if (face.BitmapStrikeCacheKey is { } bitmapKey)
                return HarfBuzzGlyphBitmap.Rasterize(face, bitmapKey, index, size, subpixelX, advance);
            // A visible glyph without usable artwork must allow the caller's platform fallback.
            // A space still has a successful empty mask and its normal advance.
            if (!face.GetBounds(index, size).IsEmpty) return null;
        }
        return GlyphScanConverter.Rasterize(outline.Edges, advance);
    }

    private readonly record struct GlyphKey(
        string Family,
        float Size,
        FontWeight Weight,
        FontStyle Style,
        int CodePoint,
        int CustomGeneration);
}

/// <summary>已加载或延迟加载的 OpenType 字体面。</summary>
internal sealed class FontEntry
{
    private readonly string? _path;
    private readonly int _offset;
    private readonly int _collectionIndex;
    private byte[]? _data;
    private readonly object _infoGate = new();
    private volatile bool _fontInfoInitialized;
    private OpenTypeFace? _info;

    /// <summary>字体族名称。</summary>
    public string Family { get; }

    /// <summary>已加载字节（内存中）；路径字体在首次使用时再读入。</summary>
    public FontEntry(
        string family,
        byte[] data,
        int offset = 0,
        FontWeight weight = FontWeight.Normal,
        FontStyle style = FontStyle.Normal)
    {
        Family = family;
        Weight = weight;
        Style = style;
        _data = data;
        _offset = offset;
    }

    /// <summary>延迟从文件加载，避免启动时把整个系统字体目录读进内存。</summary>
    public FontEntry(
        string family,
        string path,
        int offset = 0,
        FontWeight weight = FontWeight.Normal,
        FontStyle style = FontStyle.Normal,
        int collectionIndex = 0)
    {
        Family = family;
        Weight = weight;
        Style = style;
        _path = path;
        _offset = offset;
        _collectionIndex = collectionIndex;
    }

    /// <summary>该字体面的 CSS 字重。</summary>
    public FontWeight Weight { get; }

    /// <summary>该字体面的 CSS 样式。</summary>
    public FontStyle Style { get; }

    internal bool IsWindowsInstalled { get; init; }

    /// <summary>字体在 TTC 中的偏移。</summary>
    public int Offset => _offset;

    /// <summary>获取字体文件字节。</summary>
    public byte[]? GetData()
    {
        lock (_infoGate) return EnsureData();
    }

    internal int GetFaceIndex(ReadOnlySpan<byte> data)
    {
        if (_offset == 0) return _collectionIndex;
        if (data.Length >= 12 && data[..4].SequenceEqual("ttcf"u8))
        {
            var count = Math.Min(BinaryPrimitives.ReadUInt32BigEndian(data[8..]), (uint)(data.Length - 12) / 4);
            for (var index = 0; index < count; index++)
                if (OpenTypeFace.GetFaceOffset(data, index) == _offset) return index;
        }
        return -1;
    }

    /// <summary>按 CSS em 尺寸读取字体垂直度量。</summary>
    public bool TryGetFontMetrics(float size, out FontMetrics metrics)
    {
        var info = AcquireFontInfo();
        if (info == null)
        {
            metrics = default;
            return false;
        }

        metrics = info.GetMetrics(size);
        return true;
    }

    /// <summary>获取字体面，首次调用时加载字体数据。</summary>
    /// <returns>字体信息；加载失败返回 null。</returns>
    public OpenTypeFace? AcquireFontInfo()
    {
        if (_fontInfoInitialized) return _info;
        lock (_infoGate)
        {
            if (_fontInfoInitialized) return _info;
            if (_data == null && _path != null && OperatingSystem.IsWindows() && MappedFontFile.TryOpen(_path) is { } mapped)
            {
                try { _info = OpenTypeFace.Load(mapped.Memory, GetFaceIndex(mapped.GetSpan())); }
                finally { if (_info == null) ((IDisposable)mapped).Dispose(); }
            }
            else if (EnsureData() is { } data) _info = OpenTypeFace.Load(data, GetFaceIndex(data));
            _fontInfoInitialized = true;
            return _info;
        }
    }

    private byte[]? EnsureData()
    {
        if (_data != null) return _data;
        if (_info != null) return _data = _info.CopyFontData();
        if (string.IsNullOrEmpty(_path)) return null;
        try
        {
            _data = File.ReadAllBytes(_path);
            return _data;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// 系统与已注册自定义字体集合。进程内共享 <see cref="Shared"/>，供光栅与 FontFace 加载使用。
/// </summary>
internal sealed class FontCollection
{
    private static readonly Lazy<FontCollection> SharedLazy = new(() => new FontCollection());

    /// <summary>进程内共享字体集合（系统字体 + FontFace 注册）。</summary>
    public static FontCollection Shared => SharedLazy.Value;

    private readonly object _gate = new();
    private readonly Dictionary<string, FontEntry> _byFamily = new(NormalizedComparer.Instance);
    private readonly Dictionary<string, List<FontEntry>> _customFaces = new(NormalizedComparer.Instance);
    private readonly Dictionary<(string Family, FontWeight Weight, FontStyle Style), FontEntry?> _shapingFaces = [];
    private readonly HashSet<string> _customFamilies = new(NormalizedComparer.Instance);
    private readonly List<FontEntry> _fallbacks = [];
    private string? _cjkFamily;
    private string? _japaneseFamily;
    private string? _koreanFamily;
    private int _customGeneration;

    /// <summary>是否已加载任何字体。</summary>
    public bool HasAnyFont { get; private set; }
    internal int CustomGeneration => Volatile.Read(ref _customGeneration);
    internal static string? FallbackLocale => OperatingSystem.IsWindows() && CultureInfo.CurrentUICulture.Name is { Length: > 0 } locale ? locale : null;

    private FontCollection()
    {
        try
        {
            LoadSystemFonts();
        }
        catch
        {
        }
        ConfigureScriptFallbacks();
    }

    /// <summary>
    /// 注册已加载的字体数据（FontFace.Load 成功后调用）。
    /// 同名族覆盖为自定义面，并优先于系统回退。
    /// </summary>
    internal void Register(FontEntry entry)
    {
        lock (_gate)
        {
            var norm = Normalize(entry.Family);
            if (!_customFaces.TryGetValue(norm, out var faces))
            {
                faces = [];
                _customFaces[norm] = faces;
            }
            faces.RemoveAll(face => face.Weight == entry.Weight && face.Style == entry.Style);
            faces.Add(entry);
            _customFamilies.Add(norm);
            // Custom faces are selected only by family name. They must not become
            // fallbacks for normal text, especially for private-use icon fonts.
            _fallbacks.RemoveAll(e => Normalize(e.Family) == norm);
            HasAnyFont = true;
            Interlocked.Increment(ref _customGeneration);
        }
    }

    internal IReadOnlyList<CustomFontFaceData> GetCustomFaces(string family)
    {
        lock (_gate)
        {
            return _customFaces.TryGetValue(Normalize(family), out var faces)
                ? faces.Select(face => new CustomFontFaceData(
                    face.Family,
                    face.GetData() ?? [],
                    face.Offset,
                    face.Weight,
                    face.Style)).ToArray()
                : [];
        }
    }

    /// <summary>是否已有该族（系统或已注册）。</summary>
    public bool ContainsFamily(string family)
    {
        lock (_gate)
        {
            var normalized = Normalize(family);
            return _customFaces.ContainsKey(normalized) || _byFamily.ContainsKey(normalized);
        }
    }

    /// <summary>判断指定字体族是否为已注册的自定义字体族。</summary>
    /// <param name="family">字体族名称。</param>
    /// <returns>是自定义族返回 true。</returns>
    public bool IsCustomFamily(string family)
    {
        lock (_gate)
            return _customFamilies.Contains(Normalize(family));
    }

    /// <summary>按请求字体族与字符解析最合适的字体条目。</summary>
    /// <param name="requestedFamily">请求的字体族名称。</param>
    /// <param name="character">用于脚本回退判断的字符。</param>
    /// <returns>匹配的字体条目；无可用字体返回 null。</returns>
    public FontEntry? Resolve(
        string requestedFamily,
        char character,
        FontWeight weight = FontWeight.Normal,
        FontStyle style = FontStyle.Normal)
    {
        lock (_gate)
        {
            if (_byFamily.Count == 0 && _customFaces.Count == 0) return null;

            var normRequested = Normalize(requestedFamily);
            if (_customFaces.TryGetValue(normRequested, out var customFaces))
                return MatchFace(customFaces, weight, style);

            if (Rune.TryCreate(character, out var rune) && ResolveScriptFace(rune, weight, style) is { } scriptEntry)
                return scriptEntry;

            if (!string.IsNullOrEmpty(requestedFamily) && _byFamily.TryGetValue(normRequested, out var entry))
                return entry;

            foreach (var fb in _fallbacks)
            {
                if (Normalize(fb.Family) != normRequested) return fb;
            }
            return _fallbacks.Count > 0 ? _fallbacks[0] : null;
        }
    }

    internal FontEntry? ResolveGlyph(Font font, Rune rune, bool allowSystemFallback)
    {
        lock (_gate)
        {
            if (_customFaces.TryGetValue(font.Family, out var customFaces))
            {
                var custom = MatchFace(customFaces, font.Weight, font.Style);
                return Covers(custom, rune) ? custom : null;
            }

            var primary = ResolveFace(font.Family, font.Weight, font.Style) ?? _byFamily.GetValueOrDefault(font.Family);
            if (primary != null && Covers(primary, rune))
                return primary;
            if (!allowSystemFallback) return null;

            if (ResolveScriptFace(rune, font.Weight, font.Style) is { } script) return script;
            return _fallbacks.FirstOrDefault(entry => entry != primary && Covers(entry, rune));
        }
    }

    private static bool Covers(FontEntry entry, Rune rune) => entry.AcquireFontInfo() is { } info && info.GetGlyph(rune.Value) != 0;

    private FontEntry? ResolveScriptFace(Rune rune, FontWeight weight, FontStyle style)
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var family in WindowsFontFiles.ScriptFallbacks(rune))
                if (ResolveFace(family, weight, style) is { } face && Covers(face, rune)) return face;
            return null;
        }
        return rune.IsBmp && ResolveScriptFamily((char)rune.Value) is { } script &&
            _byFamily.TryGetValue(script, out var entry) && Covers(entry, rune) ? entry : null;
    }

    internal FontEntry? ResolveFace(string family, FontWeight weight, FontStyle style)
    {
        lock (_gate)
        {
            var key = Normalize(family);
            if (_customFaces.TryGetValue(key, out var faces)) return MatchFace(faces, weight, style);
            var faceKey = (key, weight, style);
            if (_shapingFaces.TryGetValue(faceKey, out var cached)) return cached;

            var face = OperatingSystem.IsWindows() ? WindowsFontFiles.Resolve(family, weight, style) : null;
            face ??= _byFamily.TryGetValue(key, out var system) && system.Weight == weight && system.Style == style
                ? system : null;
            if (_shapingFaces.Count >= 128) _shapingFaces.Clear();
            return _shapingFaces[faceKey] = face;
        }
    }

    /// <summary>查找通过 FontFace 注册的字体面。</summary>
    public FontEntry? ResolveCustomFace(string family, FontWeight weight, FontStyle style)
    {
        lock (_gate)
            return _customFaces.TryGetValue(Normalize(family), out var faces)
                ? MatchFace(faces, weight, style)
                : null;
    }

    private static FontEntry MatchFace(IReadOnlyList<FontEntry> faces, FontWeight weight, FontStyle style)
        => faces
            .OrderBy(face => face.Style == style ? 0 : 1)
            .ThenBy(face => Math.Abs((int)face.Weight - (int)weight))
            .First();

    private string? ResolveScriptFamily(char character)
    {
        if (character is >= '\u3040' and <= '\u30ff' or >= '\uff66' and <= '\uff9f')
            return _japaneseFamily;
        if (character is >= '\u3400' and <= '\u4dbf' or >= '\u4e00' and <= '\u9fff')
            return _cjkFamily;
        if (character is >= '\uac00' and <= '\ud7af')
            return _koreanFamily;
        return null;
    }

    private void ConfigureScriptFallbacks()
    {
        if (_byFamily.Count == 0) return;

        string Pick(params string[] candidates)
        {
            foreach (var c in candidates)
            {
                var n = Normalize(c);
                if (_byFamily.ContainsKey(n)) return c;
            }
            return _fallbacks.Count > 0 ? _fallbacks[0].Family : _byFamily.First().Key;
        }

        _cjkFamily = Pick("PingFang SC", "Hiragino Sans",
                          "NotoSansCJK", "NotoSansCJKsc", "NotoSansCJKtc", "NotoSansCJKjp",
                          "SourceHanSansSC", "SourceHanSansCN", "WenQuanYiZenHei",
                          "DroidSansFallback", "Microsoft YaHei UI", "MicrosoftYaHeiUI", "Yu Gothic UI", "YuGothicUI");
        _japaneseFamily = Pick("Hiragino Sans", "PingFang SC", "NotoSansCJKjp",
                               "Yu Gothic UI", "YuGothicUI", "Yu Gothic", "YuGothic", _cjkFamily);
        _koreanFamily = Pick("NotoSansCJKkr", "Malgun Gothic", "MalgunGothic", _cjkFamily);
    }

    private void LoadSystemFonts()
    {
        // 仅索引「优先族」字体路径，按需读字节，避免 Windows Fonts 全量进内存（可达数百 MB）。
        var preferred = GetPreferredFamilies();
        var roots = GetPlatformFontRoots();
        var remaining = new HashSet<string>(preferred, StringComparer.OrdinalIgnoreCase);

        void AddPreferred(FontEntry face)
        {
            _byFamily[face.Family] = face;
            _fallbacks.Add(face);
            remaining.Remove(face.Family);
            HasAnyFont = true;
        }

        if (OperatingSystem.IsWindows())
        {
            // Registered family names also identify the face within a TTC (e.g. Microsoft YaHei UI in msyh.ttc).
            foreach (var family in preferred)
            {
                if (WindowsFontFiles.Resolve(family, FontWeight.Normal, FontStyle.Normal) is not { } face) continue;
                _shapingFaces[(Normalize(family), FontWeight.Normal, FontStyle.Normal)] = face;
                AddPreferred(face);
            }
        }

        foreach (var root in roots)
        {
            if (remaining.Count == 0) break;
            if (!Directory.Exists(root)) continue;

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*.*", new EnumerationOptions
                {
                    RecurseSubdirectories = !OperatingSystem.IsWindows(),
                    IgnoreInaccessible = true,
                    ReturnSpecialDirectories = false
                });
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                if (!file.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase)
                    && !file.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase)
                    && !file.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
                    continue;

                var nameKey = Path.GetFileNameWithoutExtension(file);
                var family = GuessFamilyFromName(nameKey);
                if (family == null) continue;

                var normalizedFamily = Normalize(family);
                var matchedPreferred = remaining.FirstOrDefault(pref =>
                    normalizedFamily == Normalize(pref) || normalizedFamily == Normalize(pref) + "r");
                matchedPreferred ??= remaining.FirstOrDefault(pref =>
                    !pref.Equals("Arial", StringComparison.OrdinalIgnoreCase) &&
                    (family.Contains(pref, StringComparison.OrdinalIgnoreCase) ||
                     pref.Contains(family, StringComparison.OrdinalIgnoreCase)));
                if (matchedPreferred == null) continue;

                var normFamily = Normalize(matchedPreferred);
                if (_byFamily.ContainsKey(normFamily))
                {
                    remaining.Remove(matchedPreferred);
                    continue;
                }

                // 延迟加载：只记路径，首次绘制该族时再读文件
                AddPreferred(new FontEntry(matchedPreferred, file, offset: 0));
                if (remaining.Count == 0) break;
            }
        }

        RegisterAliases();
    }

    private static string[] GetPreferredFamilies()
    {
        if (OperatingSystem.IsWindows())
        {
            return
            [
                "Segoe UI",
                "Segoe UI Variable",
                "Segoe UI Symbol",
                "Microsoft YaHei UI",
                "Yu Gothic UI",
                "Malgun Gothic",
                "Cascadia Mono",
                "Cascadia Code",
                "Consolas",
                "Times New Roman",
                "Arial",
                "Segoe UI Emoji"
            ];
        }

        if (OperatingSystem.IsAndroid())
        {
            return
            [
                "Roboto",
                "Roboto Medium",
                "Roboto Bold",
                "Noto Sans",
                "NotoSans",
                "Noto Sans CJK SC",
                "NotoSansCJK",
                "Noto Serif",
                "DroidSerif",
                "RobotoMono",
                "NotoSansMono",
                "DroidSansMono",
                "Noto Color Emoji"
            ];
        }
        if (OperatingSystem.IsLinux())
        {
            return
            [
                "Ubuntu",
                "Noto Sans",
                "NotoSans",
                "DejaVu Sans",
                "DejaVuSans",
                "Noto Sans CJK SC",
                "NotoSansCJK",
                "Noto Sans Mono",
                "DejaVu Sans Mono",
                "Noto Sans Symbols 2"
            ];
        }

        if (OperatingSystem.IsMacOS())
        {
            return
            [
                "Helvetica",
                "Helvetica Neue",
                "PingFang SC",
                "Hiragino Sans",
                "Menlo",
                "Times New Roman",
                "Arial"
            ];
        }

        return ["sans-serif"];
    }

    private void RegisterAliases()
    {
        void Alias(string alias, string target)
        {
            var normTarget = Normalize(target);
            if (_byFamily.TryGetValue(normTarget, out var entry))
            {
                var normAlias = Normalize(alias);
                if (!_byFamily.ContainsKey(normAlias))
                    _byFamily[normAlias] = entry;
            }
        }

        string FirstAvailable(params string[] candidates)
        {
            foreach (var c in candidates)
            {
                if (_byFamily.ContainsKey(Normalize(c))) return c;
            }
            return _fallbacks.Count > 0 ? _fallbacks[0].Family : candidates[0];
        }

        if (_byFamily.Count == 0) return;

        if (OperatingSystem.IsWindows())
        {
            Alias("sans-serif", "Segoe UI");
            Alias("serif", "Times New Roman");
            Alias("monospace", "Consolas");
            Alias("Arial", "Segoe UI");
        }
        else
        {
            // Prefer platform UI fonts with metrics close to the native system font.
            var sans = OperatingSystem.IsAndroid()
                ? FirstAvailable("Roboto", "NotoSans", "Noto Sans", "DejaVuSans")
                : FirstAvailable("Ubuntu", "UbuntuSans", "NotoSans", "DejaVuSans");
            var serif = OperatingSystem.IsAndroid()
                ? FirstAvailable("NotoSerif", "DroidSerif")
                : FirstAvailable("NotoSerif", "DejaVuSerif");
            var mono = OperatingSystem.IsAndroid()
                ? FirstAvailable("DroidSansMono", "NotoSansMono", "RobotoMono")
                : FirstAvailable("UbuntuMono", "UbuntuSansMono", "NotoSansMono", "DejaVuSansMono");
            Alias("Segoe UI", sans);
            Alias("sans-serif", sans);
            Alias("system-ui", sans);
            Alias("ui-sans-serif", sans);
            Alias("Arial", sans);
            Alias("serif", serif);
            Alias("ui-serif", serif);
            Alias("Times New Roman", serif);
            Alias("monospace", mono);
            Alias("ui-monospace", mono);
            Alias("Consolas", mono);
        }
    }

    private static string Normalize(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            if (!char.IsWhiteSpace(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    private sealed class NormalizedComparer : IEqualityComparer<string>
    {
        public static readonly NormalizedComparer Instance = new();
        public bool Equals(string? x, string? y) => Normalize(x ?? "") == Normalize(y ?? "");
        public int GetHashCode(string obj) => Normalize(obj ?? "").GetHashCode();
    }

    private static string? GuessFamilyFromName(string fileName)
    {
        var name = fileName.Replace('-', ' ').Replace('_', ' ');
        var cleaned = string.Join(' ', name.Split(' ')
            .Where(t => !t.Equals("Regular", StringComparison.OrdinalIgnoreCase)
                     && !t.Equals("Book", StringComparison.OrdinalIgnoreCase)
                     && !t.Equals("Normal", StringComparison.OrdinalIgnoreCase)));
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private static IEnumerable<string> GetPlatformFontRoots()
    {
        if (OperatingSystem.IsWindows())
        {
            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return [Path.Combine(winDir, "Fonts")];
        }

        if (OperatingSystem.IsAndroid())
        {
            return
            [
                "/system/fonts",
                "/product/fonts",
                "/system_ext/fonts",
                "/vendor/fonts"
            ];
        }
        if (OperatingSystem.IsLinux())
        {
            return
            [
                "/usr/share/fonts",
                "/usr/local/share/fonts",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".fonts"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "fonts")
            ];
        }

        if (OperatingSystem.IsMacOS())
        {
            return
            [
                "/System/Library/Fonts",
                "/Library/Fonts",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Fonts")
            ];
        }

        return [];
    }
}

internal sealed record CustomFontFaceData(
    string Family,
    byte[] Data,
    int Offset,
    FontWeight Weight,
    FontStyle Style);
