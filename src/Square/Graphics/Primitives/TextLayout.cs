using System.Globalization;
using System.Text;

namespace Square.Graphics;

/// <summary>CSS <c>white-space</c> 的文本布局子集。</summary>
public enum TextWhiteSpaceMode : byte
{
    Normal,
    Pre,
    Nowrap,
    PreWrap,
    PreLine
}

/// <summary>CSS <c>text-transform</c> 的文本布局子集。</summary>
public enum TextTransformMode : byte
{
    None,
    Capitalize,
    Uppercase,
    Lowercase
}

[Flags]
public enum TextDecorationLine : byte
{
    None = 0,
    Underline = 1,
    Overline = 2,
    LineThrough = 4
}

/// <summary>文本布局，负责测量、换行、偏移定位与命中测试。</summary>
public sealed class TextLayout
{
    /// <summary>默认行高倍数（1.2）。</summary>
    public const float DefaultLineHeight = 1.2f;

    // Windows GDI grid-fits CJK glyphs so their ink fills the whole advance at small sizes,
    // leaving adjacent characters with no gap. Below this size the layout adds a hair of tracking.
    private const float SmallCjkTrackingMaxSize = 12f;
    private const float SmallCjkTrackingPx = 0.5f;
    private static Func<Rune, Font, float?>? _advanceProvider;
    internal static bool UsesStandardAdvanceProvider =>
        _advanceProvider == Square.Text.Glyph.SystemTextMeasurementRegistration.MeasureAdvance;

    /// <summary>文本内容。</summary>
    public string Text { get; set; } = "";
    /// <summary>字体。</summary>
    public Font Font { get; set; } = new();
    /// <summary>最大尺寸，Width 用于换行。</summary>
    public Size MaxSize { get; set; } = new(float.MaxValue, float.MaxValue);
    /// <summary>文本对齐方式。</summary>
    public TextAlignment Alignment { get; set; } = TextAlignment.Left;
    /// <summary>行高倍数（相对字号）。</summary>
    public float LineHeight { get; set; } = DefaultLineHeight;
    internal bool UsesNaturalLineHeight { get; set; }
    /// <summary>段落基方向；Auto 使用第一个强方向字符。</summary>
    public BidiDirection Direction { get; set; } = BidiDirection.Auto;
    /// <summary>CSS <c>unicode-bidi</c> 的基础子集。</summary>
    public BidiTextMode UnicodeBidi { get; set; } = BidiTextMode.Normal;
    /// <summary>CSS <c>white-space</c> 的布局子集。</summary>
    public TextWhiteSpaceMode WhiteSpace { get; set; } = TextWhiteSpaceMode.Normal;
    /// <summary>CSS <c>letter-spacing</c>，单位为逻辑像素。</summary>
    public float LetterSpacing { get; set; }
    /// <summary>CSS <c>word-spacing</c>，单位为逻辑像素。</summary>
    public float WordSpacing { get; set; }
    /// <summary>CSS <c>text-transform</c> 的布局子集。</summary>
    public TextTransformMode TextTransform { get; set; } = TextTransformMode.None;
    /// <summary>CSS <c>text-indent</c>，单位为逻辑像素。</summary>
    public float TextIndent { get; set; }
    /// <summary>CSS 文本模式下是否将显式换行折叠为空格。</summary>
    public bool CollapseNewlines { get; set; }
    /// <summary>CSS <c>text-decoration-line</c> 的可绘制子集。</summary>
    public TextDecorationLine TextDecorationLines { get; set; }
    /// <summary>
    /// 源 DOM Text 节点（Square 扩展）：HTML 混合文本按原位分段绘制时记录其来源，
    /// 供显示树收集文本片段并直接构造文档选区 Range；Square 控件文本为 null。
    /// </summary>
    public Square.UI.Text? SourceNode { get; set; }
    /// <summary><see cref="Text"/> 首字符在源节点 <c>data</c> 中的 UTF-16 偏移。</summary>
    public int SourceOffset { get; set; }
    /// <summary>
    /// <see cref="Text"/> 每个字符对应的源 UTF-16 偏移；null 表示与
    /// <see cref="SourceOffset"/> 逐字符递增的恒等映射（空白折叠/大小写转换展开时非恒等）。
    /// </summary>
    public int[]? SourceCharOffsets { get; set; }
    /// <summary>该段在源 <c>data</c> 中消耗的 UTF-16 单元总数；负值表示恒等于文本长度。</summary>
    public int SourceLength { get; set; } = -1;
    /// <summary>返回当前文本布局使用的 CSS 文本换行选项。</summary>
    public TextWrappingOptions WrappingOptions => CreateWrappingOptions();

    /// <summary>构造默认布局。</summary>
    public TextLayout() { }
    /// <summary>构造指定文本和字体的布局。</summary>
    public TextLayout(string text, Font font) { Text = text; Font = font; }

    /// <summary>注册字符前进宽度提供器（兼容旧 API，已被 <see cref="TextMetrics"/> 取代）。</summary>
    public static void RegisterAdvanceProvider(Func<Rune, Font, float?> provider)
        => _advanceProvider = provider ?? throw new ArgumentNullException(nameof(provider));

    /// <summary>测量文本尺寸。</summary>
    public Size Measure() => TryGetAuthoritativeSnapshot(out var snapshot)
        ? snapshot.Size
        : MeasureCore();

    /// <summary>测量从行首到指定 UTF-16 偏移的水平距离。</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> 越界。</exception>
    public float MeasureOffset(int offset)
    {
        if (offset < 0 || offset > Text.Length) throw new ArgumentOutOfRangeException(nameof(offset));
        if (TryGetAuthoritativeSnapshot(out var snapshot))
            return snapshot.MeasureOffset(offset);
        var line = EnumerateVisualLines().FirstOrDefault();
        if (line.Runes is not { Count: > 0 }) return 0;

        var x = GetLineIndent(0);
        foreach (var rune in line.Runes)
        {
            if (offset <= rune.StartOffset)
                return x + (rune.Direction == BidiDirection.Rtl ? rune.Advance : 0);
            if (offset <= rune.EndOffset)
                return x + (rune.Direction == BidiDirection.Rtl ? 0 : rune.Advance);
            x += rune.Advance;
        }
        return x;
    }

    /// <summary>按水平坐标命中测试，返回最近的 UTF-16 偏移。</summary>
    public int HitTestOffset(float x)
    {
        if (string.IsNullOrEmpty(Text)) return 0;

        if (TryGetAuthoritativeSnapshot(out var snapshot))
            return snapshot.HitTestPoint(new Point(x, 0));

        var line = EnumerateVisualLines().FirstOrDefault();
        if (line.Runes is not { Count: > 0 }) return 0;
        if (x <= GetLineIndent(0)) return GetVisualEdgeOffset(line.Runes[0], leading: true);

        var position = GetLineIndent(0);
        foreach (var rune in line.Runes)
        {
            if (x < position + rune.Advance / 2f)
                return rune.Direction == BidiDirection.Rtl ? rune.EndOffset : rune.StartOffset;
            position += rune.Advance;
        }

        var last = line.Runes[^1];
        return GetVisualEdgeOffset(last, leading: false);
    }

    /// <summary>返回按逻辑换行、每行按视觉顺序排列的字符。</summary>
    public IReadOnlyList<TextVisualLine> GetVisualLines()
    {
        if (TryGetAuthoritativeSnapshot(out var snapshot))
            return CreateVisualLines(snapshot);
        return GetPortableVisualLines();
    }

    internal IReadOnlyList<TextVisualLine> GetPortableVisualLines()
    {
        if (Text.Length == 0) return [];
        var options = CreateWrappingOptions();
        var tokens = TextWrapping.CreateTokens(Text, options, (_, rune) => MeasureRuneAdvance(rune, Font));
        var lines = TextWrapping.WrapTokens(Text, tokens, MaxSize.Width, options);
        var result = new List<TextVisualLine>(lines.Count);
        var next = 0;
        var paragraphEnd = -1;
        var direction = Direction;
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            while (next < tokens.Count && tokens[next].Start < line.StartOffset) next++;
            var first = next;
            while (next < tokens.Count && tokens[next].Start < line.EndOffset) next++;
            if (Direction == BidiDirection.Auto && line.StartOffset > paragraphEnd)
                direction = GetParagraphDirection(line, out paragraphEnd);
            var runes = GetVisualRunes(tokens, first, next, direction);
            result.Add(new TextVisualLine(line, runes, GetLineIndent(index)));
        }
        return result;
    }

    /// <summary>枚举按逻辑换行、每行按视觉顺序排列的字符。</summary>
    public IEnumerable<TextVisualLine> EnumerateVisualLines() => GetVisualLines();

    /// <summary>枚举指定逻辑行中的视觉字符，字符偏移仍指向原始 UTF-16 文本。</summary>
    public IEnumerable<TextVisualRune> EnumerateVisualRunes(TextLineRange line)
    {
        if (TryGetAuthoritativeSnapshot(out var snapshot))
        {
            foreach (var shaped in snapshot.Lines)
                if (shaped.StartOffset == line.StartOffset && shaped.EndOffset == line.EndOffset)
                    return CreateVisualRunes(shaped);
        }
        return GetVisualRunes(line);
    }

    /// <summary>按二维相对坐标命中 UTF-16 偏移。</summary>
    public int HitTestPoint(Point point)
    {
        if (string.IsNullOrEmpty(Text)) return 0;
        return TryGetAuthoritativeSnapshot(out var snapshot)
            ? snapshot.HitTestPoint(point)
            : HitTestOffset(point.X);
    }

    /// <summary>返回 UTF-16 偏移对应的 caret 位置。</summary>
    public Point GetCaretPoint(int utf16Offset, bool trailing = false)
    {
        if (utf16Offset < 0 || utf16Offset > Text.Length)
            throw new ArgumentOutOfRangeException(nameof(utf16Offset));
        if (TryGetAuthoritativeSnapshot(out var snapshot))
            return snapshot.GetCaretPoint(utf16Offset, trailing);
        return new Point(MeasureOffset(utf16Offset), 0);
    }

    /// <summary>返回 UTF-16 范围的选择矩形。</summary>
    public IReadOnlyList<Rect> GetSelectionRects(int start, int length)
    {
        if (start < 0 || length < 0 || start > Text.Length - length)
            throw new ArgumentOutOfRangeException(nameof(start));
        if (length == 0) return [];
        if (TryGetAuthoritativeSnapshot(out var snapshot))
            return snapshot.GetSelectionRects(start, length);

        var end = start + length;
        var lineHeight = TextMetrics.GetLineHeight(Font, LineHeight);
        var result = new List<Rect>();
        var lines = GetVisualLines();
        for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            var line = lines[lineIndex];
            var x = GetLineOriginX(0, lineIndex, line.Width);
            foreach (var rune in line.Runes)
            {
                if (rune.EndOffset > start && rune.StartOffset < end)
                    result.Add(new Rect(x, lineIndex * lineHeight, rune.Advance, lineHeight));
                x += rune.Advance;
            }
        }
        return result;
    }

    /// <summary>尝试获取当前后端的权威布局快照。</summary>
    public bool TryGetAuthoritativeSnapshot(out ITextLayoutSnapshot snapshot)
    {
        var provider = TextLayoutProviderContext.Current;
        if (provider != null && provider.TryCreateLayout(this, out var resolved) && resolved != null)
        {
            snapshot = resolved;
            return true;
        }
        snapshot = null!;
        return false;
    }

    private Size MeasureCore()
    {
        if (string.IsNullOrEmpty(Text))
            return Size.Zero;

        var lineHeight = TextMetrics.GetLineHeight(Font, LineHeight);
        var maxWidth = MaxSize.Width;
        var options = CreateWrappingOptions();
        var tokens = TextWrapping.CreateTokens(Text, options, (_, rune) => MeasureRuneAdvance(rune, Font));
        var lines = TextWrapping.WrapTokens(Text, tokens, maxWidth, options);
        var widestLine = lines.Count == 0
            ? 0
            : lines.Select((line, index) => line.Width + GetLineIndent(index)).Max();
        var constrainWidth = float.IsFinite(maxWidth) && maxWidth > 0;
        var wrapped = lines.Count > tokens.Count(token => token.ForceBreak) + 1;
        return new Size(constrainWidth && wrapped ? maxWidth : widestLine, lines.Count * lineHeight);
    }

    private IReadOnlyList<TextVisualLine> CreateVisualLines(ITextLayoutSnapshot snapshot)
    {
        var result = new List<TextVisualLine>(snapshot.Lines.Count);
        foreach (var line in snapshot.Lines)
        {
            result.Add(new TextVisualLine(
                new TextLineRange(line.StartOffset, line.EndOffset, line.Width),
                CreateVisualRunes(line),
                GetLineIndent(result.Count)));
        }
        return result;
    }

    private IReadOnlyList<TextVisualRune> CreateVisualRunes(TextLayoutLine line)
    {
        var runes = new List<TextVisualRune>(line.Clusters.Count);
        foreach (var cluster in line.Clusters)
        {
            if (cluster.StartOffset < 0 || cluster.EndOffset <= cluster.StartOffset || cluster.EndOffset > Text.Length)
                continue;
            runes.Add(new TextVisualRune(cluster.Rune, cluster.StartOffset, cluster.EndOffset,
                cluster.Bounds.Width, cluster.Direction));
        }
        return runes;
    }

    private IReadOnlyList<TextVisualRune> GetVisualRunes(TextLineRange line)
    {
        if (line.StartOffset < 0 || line.EndOffset < line.StartOffset || line.EndOffset > Text.Length)
            throw new ArgumentOutOfRangeException(nameof(line));
        if (line.StartOffset == line.EndOffset) return [];

        var tokens = TextWrapping.CreateTokens(Text, CreateWrappingOptions(), (_, rune) => MeasureRuneAdvance(rune, Font));
        var first = 0;
        while (first < tokens.Count && tokens[first].Start < line.StartOffset) first++;
        var end = first;
        while (end < tokens.Count && tokens[end].End <= line.EndOffset) end++;
        return GetVisualRunes(tokens, first, end, GetParagraphDirection(line, out _));
    }

    private IReadOnlyList<TextVisualRune> GetVisualRunes(IReadOnlyList<TextWrapToken> tokens, int first, int end,
        BidiDirection direction)
    {
        if (first == end) return [];
        var text = new StringBuilder(end - first);
        var offsets = new int[end - first];
        for (var i = first; i < end; i++)
        {
            offsets[i - first] = text.Length;
            text.Append(tokens[i].Rune.ToString());
        }
        var bidi = BidiText.Layout(text.ToString(), new BidiTextOptions(direction, UnicodeBidi));
        var visual = new List<TextVisualRune>(end - first);
        var runIndex = 0;
        foreach (var localIndex in bidi.VisualToLogical)
        {
            var token = tokens[first + localIndex];
            var run = bidi.VisualRuns[runIndex];
            if (offsets[localIndex] < run.Start || offsets[localIndex] >= run.End) run = bidi.VisualRuns[++runIndex];
            visual.Add(new TextVisualRune(token.Rune, token.Start, token.End, token.Advance, run.Direction));
        }
        return visual;
    }

    /// <summary>返回指定行的首行缩进。</summary>
    public float GetLineIndent(int lineIndex) => lineIndex == 0 ? TextIndent : 0;

    /// <summary>返回指定行相对于文本原点的起始 X 坐标。</summary>
    public float GetLineOriginX(float originX, int lineIndex, float lineWidth) =>
        originX + GetLineIndent(lineIndex) + GetTextAlignmentOffset(lineWidth + GetLineIndent(lineIndex));

    /// <summary>返回当前文本各行的 CSS 装饰矩形。</summary>
    public IReadOnlyList<Rect> GetDecorationRects(Point origin)
    {
        if (TextDecorationLines == TextDecorationLine.None || string.IsNullOrEmpty(Text)) return [];

        var lineHeight = TextMetrics.GetLineHeight(Font, LineHeight);
        var baseline = TextMetrics.GetBaselineOffset(Font, lineHeight);
        var thickness = Math.Max(1f, Font.Size / 16f);
        var result = new List<Rect>();
        var lines = GetVisualLines();
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var x = GetLineOriginX(origin.X, index, line.Width);
            var width = Math.Max(0, line.Width);
            var top = origin.Y + index * lineHeight;
            if ((TextDecorationLines & TextDecorationLine.Underline) != 0)
                result.Add(new Rect(x, top + lineHeight - thickness, width, thickness));
            if ((TextDecorationLines & TextDecorationLine.Overline) != 0)
                result.Add(new Rect(x, top, width, thickness));
            if ((TextDecorationLines & TextDecorationLine.LineThrough) != 0)
                result.Add(new Rect(x, top + baseline - Font.Size * 0.3f - thickness / 2f, width, thickness));
        }
        return result;
    }

    private TextWrappingOptions CreateWrappingOptions() => new(
        WhiteSpace,
        LetterSpacing,
        WordSpacing,
        TextTransform,
        TextIndent,
        CollapseNewlines,
        TextDecorationLines);

    private float GetTextAlignmentOffset(float lineWidth) =>
        !float.IsFinite(MaxSize.Width) || MaxSize.Width == float.MaxValue || MaxSize.Width <= lineWidth
            ? 0
            : Alignment switch
            {
                TextAlignment.Center => (MaxSize.Width - lineWidth) / 2f,
                TextAlignment.Right => MaxSize.Width - lineWidth,
                _ => 0
            };

    private BidiDirection GetParagraphDirection(TextLineRange line, out int paragraphEnd)
    {
        paragraphEnd = Text.Length;
        if (Direction != BidiDirection.Auto) return Direction;
        var start = 0;
        if (!CollapseNewlines || WhiteSpace is not (TextWhiteSpaceMode.Normal or TextWhiteSpaceMode.Nowrap))
        {
            start = Text.AsSpan(0, line.StartOffset).LastIndexOfAny('\r', '\n') + 1;
            var newline = Text.AsSpan(line.EndOffset).IndexOfAny('\r', '\n');
            if (newline >= 0) paragraphEnd = line.EndOffset + newline;
        }
        foreach (var rune in Text.AsSpan(start, paragraphEnd - start).EnumerateRunes())
        {
            var kind = BidiText.Classify(rune);
            if (kind == BidiCharacterClass.Rtl) return BidiDirection.Rtl;
            if (kind == BidiCharacterClass.Ltr) break;
        }
        return BidiDirection.Ltr;
    }

    private static int GetVisualEdgeOffset(TextVisualRune rune, bool leading)
    {
        if (rune.Direction == BidiDirection.Rtl)
            return leading ? rune.EndOffset : rune.StartOffset;
        return leading ? rune.StartOffset : rune.EndOffset;
    }

    /// <summary>按字号估算字符前进宽度（回退，不依赖字体度量）。</summary>
    public static float MeasureRuneAdvance(Rune rune, float fontSize)
    {
        var category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
            return 0;

        return IsFullWidth(rune.Value) ? fontSize : fontSize * 0.5f;
    }

    /// <summary>测量字符前进宽度，优先使用注册的度量提供器。</summary>
    public static float MeasureRuneAdvance(Rune rune, Font font)
    {
        if (TextMetrics.IsZeroAdvanceCategory(rune)) return 0;
        var provided = TextMetrics.GetGlyphMetrics(font, rune).AdvanceX;
        if (provided >= 0 && float.IsFinite(provided)) return provided + SmallCjkTracking(rune, font);
        var measured = _advanceProvider?.Invoke(rune, font);
        if (measured is >= 0 and float value && float.IsFinite(value))
            return value + SmallCjkTracking(rune, font);
        return MeasureRuneAdvanceFallback(rune, font) + SmallCjkTracking(rune, font);
    }

    /// <summary>小字号下 GDI 会把 CJK 墨迹填满整个字宽，补一点字距以免相邻字粘连。</summary>
    internal static float SmallCjkTracking(Rune rune, Font font)
        => font.Size <= SmallCjkTrackingMaxSize && IsCjkRune(rune.Value) ? SmallCjkTrackingPx : 0;

    internal static bool IsCjkRune(int value)
        => value is >= 0x3000 and <= 0x30ff or
            >= 0x3400 and <= 0x4dbf or
            >= 0x4e00 and <= 0x9fff or
            >= 0xf900 and <= 0xfaff or
            >= 0xff01 and <= 0xff60;

    internal static float MeasureRuneAdvanceFallback(Rune rune, Font font)
    {
        var measured = _advanceProvider?.Invoke(rune, font);
        if (measured is >= 0 and float value && float.IsFinite(value)) return value;
        var advance = MeasureRuneAdvance(rune, font.Size);
        return font.Weight >= FontWeight.Bold ? advance * 1.08f : advance;
    }

    private static bool IsFullWidth(int value)
    {
        return value is >= 0x1100 and <= 0x115f or
            0x231a or 0x231b or 0x2329 or 0x232a or
            >= 0x2e80 and <= 0xa4cf or
            >= 0xac00 and <= 0xd7a3 or
            >= 0xf900 and <= 0xfaff or
            >= 0xfe10 and <= 0xfe19 or
            >= 0xfe30 and <= 0xfe6f or
            >= 0xff01 and <= 0xff60 or
            >= 0xffe0 and <= 0xffe6 or
            >= 0x1f300 and <= 0x1faff or
            >= 0x20000 and <= 0x3fffd;
    }

}

public readonly record struct TextLineRange(int StartOffset, int EndOffset, float Width);

/// <summary>一条逻辑换行对应的视觉字符序列。</summary>
public readonly record struct TextVisualLine(TextLineRange LogicalRange, IReadOnlyList<TextVisualRune> Runes, float Indent = 0)
{
    public float Width => LogicalRange.Width;
}

/// <summary>视觉位置上的字符，同时保留原始逻辑 UTF-16 偏移。</summary>
public readonly record struct TextVisualRune(
    Rune Rune,
    int StartOffset,
    int EndOffset,
    float Advance,
    BidiDirection Direction)
{
    /// <summary>Glyph rune after the supported basic ASCII RTL mirroring step.</summary>
    public Rune Glyph => BidiText.MirrorForVisual(Rune, Direction);
}

public static class TextWrapping
{
    // Match DirectWrite's layout precision so accumulated advances do not wrap a fitting line.
    private const float LayoutWidthEpsilon = 1f / 64f;

    public static IReadOnlyList<TextLineRange> Wrap(
        string text,
        float maxWidth,
        Func<int, Rune, float> measureAdvance,
        TextWrappingOptions options)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(measureAdvance);
        if (text.Length == 0) return [];

        return WrapTokens(text, CreateTokens(text, options, measureAdvance), maxWidth, options);
    }

    internal static IReadOnlyList<TextLineRange> WrapTokens(string text, IReadOnlyList<TextWrapToken> tokens,
        float maxWidth, TextWrappingOptions options)
    {
        if (!Ascii.IsValid(text))
            tokens = GroupGraphemes(text, tokens);
        return WrapClusters(tokens, maxWidth, options);
    }

    // Keep the measured advances of all code points, but only break between text elements.
    // Backends with a shaper supply the actual glyph clusters to WrapClusters instead.
    private static IReadOnlyList<TextWrapToken> GroupGraphemes(string text, IReadOnlyList<TextWrapToken> tokens)
    {
        var result = new List<TextWrapToken>(tokens.Count);
        var graphemeEnd = 0;
        foreach (var token in tokens)
        {
            if (token.Start < graphemeEnd && !token.ForceBreak && !result[^1].ForceBreak)
            {
                var first = result[^1];
                result[^1] = first with { End = token.End, Advance = first.Advance + token.Advance };
                continue;
            }
            graphemeEnd = Math.Max(token.End, token.Start + StringInfo.GetNextTextElementLength(text.AsSpan(token.Start)));
            result.Add(token);
        }
        return result;
    }

    internal static IReadOnlyList<TextLineRange> WrapClusters(IReadOnlyList<TextWrapToken> tokens,
        float maxWidth, TextWrappingOptions options)
    {
        var constrainWidth = float.IsFinite(maxWidth) && maxWidth > 0;
        var lines = new List<TextLineRange>();
        var paragraph = new List<TextWrapToken>();
        var paragraphStart = 0;
        foreach (var token in tokens)
        {
            if (token.ForceBreak)
            {
                if (paragraph.Count == 0)
                    lines.Add(new TextLineRange(paragraphStart, paragraphStart, 0));
                else
                    WrapParagraph(paragraph, maxWidth, constrainWidth, lines, options);
                paragraph.Clear();
                paragraphStart = token.End;
            }
            else
            {
                paragraph.Add(token);
            }
        }
        if (paragraph.Count == 0)
            lines.Add(new TextLineRange(paragraphStart, paragraphStart, 0));
        else
            WrapParagraph(paragraph, maxWidth, constrainWidth, lines, options);
        return lines;
    }

    public static IReadOnlyList<TextLineRange> Wrap(
        string text,
        float maxWidth,
        Func<int, Rune, float> measureAdvance)
        => Wrap(text, maxWidth, measureAdvance, default);

    internal static IReadOnlyList<TextWrapToken> CreateTokens(
        string text,
        TextWrappingOptions options,
        Func<int, Rune, float> measureAdvance)
    {
        var tokens = new List<TextWrapToken>();
        var collapseWhitespace = options.WhiteSpace is TextWhiteSpaceMode.Normal or TextWhiteSpaceMode.Nowrap or TextWhiteSpaceMode.PreLine;
        var pendingWhitespaceStart = -1;
        var pendingWhitespaceEnd = -1;
        var atWordStart = true;

        void FlushWhitespace()
        {
            if (pendingWhitespaceStart < 0) return;
            AddToken(pendingWhitespaceStart, pendingWhitespaceEnd, new Rune(' '), isWhitespace: true);
            pendingWhitespaceStart = pendingWhitespaceEnd = -1;
        }

        void AddToken(int start, int end, Rune sourceRune, bool isWhitespace = false)
        {
            var transformed = TransformRune(sourceRune, options.TextTransform, ref atWordStart);
            foreach (var rune in transformed.EnumerateRunes())
            {
                var advance = measureAdvance(start, rune);
                if (rune.Value != '\n') advance += options.LetterSpacing;
                if (Rune.IsWhiteSpace(rune)) advance += options.WordSpacing;
                tokens.Add(new TextWrapToken(start, end, rune, Math.Max(0, advance), isWhitespace, false));
            }
        }

        var collapseNewlines = options.CollapseNewlines && options.WhiteSpace is TextWhiteSpaceMode.Normal or TextWhiteSpaceMode.Nowrap;
        for (var offset = 0; offset < text.Length;)
        {
            var start = offset;
            Rune.DecodeFromUtf16(text.AsSpan(offset), out var sourceRune, out var consumed);
            offset += consumed;
            if (sourceRune.Value == '\r')
            {
                if (offset < text.Length && text[offset] == '\n') offset++;
                sourceRune = new Rune('\n');
            }
            var isNewline = sourceRune.Value == '\n';
            var isWhitespace = IsCollapsibleWhitespace(sourceRune.Value) && !isNewline;

            if (isNewline && !collapseNewlines)
            {
                FlushWhitespace();
                tokens.Add(new TextWrapToken(start, offset, sourceRune, 0, true, true));
                atWordStart = true;
                continue;
            }

            if ((isNewline || isWhitespace) && collapseWhitespace)
            {
                pendingWhitespaceStart = pendingWhitespaceStart < 0 ? start : pendingWhitespaceStart;
                pendingWhitespaceEnd = offset;
                atWordStart = true;
                continue;
            }

            if (isWhitespace)
            {
                FlushWhitespace();
                AddToken(start, offset, sourceRune, isWhitespace: true);
                continue;
            }

            FlushWhitespace();
            AddToken(start, offset, sourceRune, isWhitespace: false);
        }
        FlushWhitespace();
        return tokens;
    }

    private static void WrapParagraph(
        List<TextWrapToken> tokens,
        float maxWidth,
        bool constrainWidth,
        List<TextLineRange> lines,
        TextWrappingOptions options)
    {
        if (tokens.Count == 0) return;

        var trimSpaces = options.CollapseNewlines &&
            options.WhiteSpace is TextWhiteSpaceMode.Normal or TextWhiteSpaceMode.Nowrap or TextWhiteSpaceMode.PreLine;
        var allowWrap = options.WhiteSpace is not (TextWhiteSpaceMode.Pre or TextWhiteSpaceMode.Nowrap);
        var lineStart = 0;
        while (lineStart < tokens.Count)
        {
            if (trimSpaces)
            {
                while (lineStart < tokens.Count && tokens[lineStart].IsWhitespace)
                    lineStart++;
                if (lineStart >= tokens.Count)
                {
                    lines.Add(new TextLineRange(tokens[0].Start, tokens[0].Start, 0));
                    break;
                }
            }

            var availableWidth = lines.Count == 0 ? maxWidth - Math.Max(0, options.TextIndent) : maxWidth;
            var width = 0f;
            var lastBreak = -1;
            var widthAtBreak = 0f;
            var wrapped = false;
            for (var index = lineStart; index < tokens.Count; index++)
            {
                if (index > lineStart &&
                    (tokens[index - 1].IsWhitespace || CanBreakBetween(tokens[index - 1].Rune, tokens[index].Rune)))
                {
                    lastBreak = index;
                    widthAtBreak = width;
                }

                var advance = tokens[index].Advance;
                if (allowWrap && constrainWidth && index > lineStart && !(trimSpaces && tokens[index].IsWhitespace) &&
                    width + advance > availableWidth + LayoutWidthEpsilon)
                {
                    var lineEnd = lastBreak > lineStart ? lastBreak : index;
                    var lineWidth = lastBreak > lineStart ? widthAtBreak : width;
                    AddLine(lineStart, lineEnd, lineWidth);
                    lineStart = lineEnd;
                    wrapped = true;
                    break;
                }
                width += advance;
            }

            if (wrapped) continue;
            AddLine(lineStart, tokens.Count, width);
            break;
        }

        void AddLine(int start, int end, float width)
        {
            while (trimSpaces && end > start && tokens[end - 1].IsWhitespace)
                width -= tokens[--end].Advance;
            lines.Add(new TextLineRange(tokens[start].Start, tokens[end - 1].End, Math.Max(0, width)));
        }
    }

    // CSS 可折叠空白不包含全角空格、NBSP 或其他 Unicode 排版空格。
    internal static bool IsCollapsibleWhitespace(int value) => value is ' ' or '\t' or '\n' or '\r' or '\f';

    private static bool CanBreakBetween(Rune previous, Rune current)
    {
        if (IsNonBreaking(previous.Value) || IsNonBreaking(current.Value)) return false;
        if (previous.Value == 0x200b) return true;
        if (Rune.IsWhiteSpace(previous)) return true;
        if (previous.Value is '-' or '/' or '\\') return true;
        if (!IsCjk(previous) && !IsCjk(current)) return false;
        return !IsOpeningPunctuation(previous.Value) && !IsClosingPunctuation(current.Value);
    }

    private static bool IsNonBreaking(int value) => value is 0x00a0 or 0x2007 or 0x202f or 0x2060 or 0xfeff;

    private static bool IsCjk(Rune rune) => rune.Value is
        >= 0x2e80 and <= 0x9fff or
        >= 0xac00 and <= 0xd7af or
        >= 0xf900 and <= 0xfaff or
        >= 0xff01 and <= 0xff60 or
        >= 0x20000 and <= 0x3fffd;

    private static bool IsOpeningPunctuation(int value) => value is
        '(' or '[' or '{' or 0x2018 or 0x201c or 0x3008 or 0x300a or 0x300c or 0x300e or 0x3010 or 0x3014 or 0xff08 or 0xff3b;

    private static bool IsClosingPunctuation(int value) => value is
        ')' or ']' or '}' or ',' or '.' or '!' or '?' or ':' or ';' or
        0x2019 or 0x201d or 0x3001 or 0x3002 or 0x3009 or 0x300b or 0x300d or 0x300f or 0x3011 or 0x3015 or 0xff09 or 0xff0c or 0xff0e or 0xff01 or 0xff1f;

    internal static string TransformRune(Rune rune, TextTransformMode mode, ref bool atWordStart)
    {
        var text = rune.ToString();
        if (Rune.IsWhiteSpace(rune))
        {
            atWordStart = true;
            return text;
        }

        var transformed = mode switch
        {
            TextTransformMode.Uppercase => text.ToUpperInvariant(),
            TextTransformMode.Lowercase => text.ToLowerInvariant(),
            TextTransformMode.Capitalize when atWordStart => text.ToUpperInvariant(),
            _ => text
        };
        if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or
            UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter)
            atWordStart = false;
        return transformed;
    }
}

public readonly record struct TextWrappingOptions(
    TextWhiteSpaceMode WhiteSpace = TextWhiteSpaceMode.Normal,
    float LetterSpacing = 0,
    float WordSpacing = 0,
    TextTransformMode TextTransform = TextTransformMode.None,
    float TextIndent = 0,
    bool CollapseNewlines = false,
    TextDecorationLine TextDecorationLines = TextDecorationLine.None);

internal readonly record struct TextWrapToken(
    int Start,
    int End,
    Rune Rune,
    float Advance,
    bool IsWhitespace,
    bool ForceBreak);
