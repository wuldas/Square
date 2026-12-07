using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using HarfBuzzSharp;
using Microsoft.Win32;
using Square.Graphics;

namespace Square.Text.Glyph;

[SupportedOSPlatform("windows")]
internal static class WindowsFontFiles
{
    private const string FontsKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts";
    private static readonly Lazy<Dictionary<string, (string Path, int Index)>> Files = new(ReadFonts);
    private static readonly FontWeight[] Weights = Enum.GetValues<FontWeight>();
    private static readonly string[] SimplifiedChinese = ["Microsoft YaHei UI", "Microsoft JhengHei UI", "SimSun", "PMingLiU"];
    private static readonly string[] TraditionalChinese = ["Microsoft JhengHei UI", "Microsoft YaHei UI", "PMingLiU", "SimSun"];
    private static readonly string[] SimplifiedExtensions = ["SimSun-ExtB", "SimSun-ExtG", "MingLiU-ExtB", .. SimplifiedChinese];
    private static readonly string[] TraditionalExtensions = ["MingLiU-ExtB", "SimSun-ExtB", "SimSun-ExtG", .. TraditionalChinese];
    private static readonly string[] Japanese = ["Yu Gothic UI", "Meiryo"];
    private static readonly string[] Korean = ["Malgun Gothic", "Gulim"];

    internal static ReadOnlySpan<string> ScriptFallbacks(Rune rune)
    {
        if (rune.IsAscii) return [];
        var script = UnicodeFunctions.Default.GetScript(rune.Value);
        if (script.Equals(Script.Hiragana) || script.Equals(Script.Katakana) ||
            rune.Value is >= 0x3040 and <= 0x30ff or >= 0xff66 and <= 0xff9f) return Japanese;
        if (script.Equals(Script.Hangul)) return Korean;
        if (!script.Equals(Script.Han)) return [];

        // Supplementary Han has its own system faces. The culture's script parent also covers regions such as zh-HK.
        for (var culture = CultureInfo.CurrentUICulture; culture.Name.Length > 0; culture = culture.Parent)
        {
            switch (culture.Name)
            {
                case "ja": return Japanese;
                case "ko": return Korean;
                case "zh-Hant": return rune.IsBmp ? TraditionalChinese : TraditionalExtensions;
            }
        }
        return rune.IsBmp ? SimplifiedChinese : SimplifiedExtensions;
    }

    internal static FontEntry? Resolve(string family, FontWeight weight, FontStyle style)
    {
        var slant = style == FontStyle.Normal ? FontStyle.Normal : FontStyle.Italic;
        return MatchSlant(slant) ?? MatchSlant(slant == FontStyle.Normal ? FontStyle.Italic : FontStyle.Normal);

        FontEntry? MatchSlant(FontStyle candidateStyle)
        {
            var suffix = candidateStyle == FontStyle.Normal ? "" : " Italic";
            foreach (var candidate in Weights.OrderBy(w => WeightRank((int)w, (int)weight)))
            {
                var name = candidate == FontWeight.Normal ? family : family + " " + candidate;
                if (Files.Value.TryGetValue(name + suffix, out var file))
                    return new FontEntry(family, file.Path, weight: candidate, style: candidateStyle, collectionIndex: file.Index);
            }
            return null;
        }
    }

    // CSS Fonts weight matching prefers 500 for missing 400 and 400 for missing 500.
    private static int WeightRank(int candidate, int requested)
    {
        if (requested < 400) return candidate <= requested ? requested - candidate : 1000 + candidate;
        if (requested > 500) return candidate >= requested ? candidate - requested : 2000 - candidate;
        if (candidate >= requested && candidate <= 500) return candidate - requested;
        return candidate < requested ? 1000 - candidate : 1000 + candidate;
    }

    private static Dictionary<string, (string Path, int Index)> ReadFonts()
    {
        var files = new Dictionary<string, (string, int)>(StringComparer.OrdinalIgnoreCase);
        var root = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        AddFonts(Registry.LocalMachine, root);
        AddFonts(Registry.CurrentUser, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "Windows", "Fonts"));
        return files;

        void AddFonts(RegistryKey hive, string directory)
        {
            using var key = hive.OpenSubKey(FontsKey);
            if (key == null) return;
            foreach (var name in key.GetValueNames())
            {
                if (key.GetValue(name) is not string file) continue;
                var extension = Path.GetExtension(file);
                if (!extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
                    !extension.Equals(".otf", StringComparison.OrdinalIgnoreCase) &&
                    !extension.Equals(".ttc", StringComparison.OrdinalIgnoreCase)) continue;
                var type = name.LastIndexOf(" (", StringComparison.Ordinal);
                var faces = (type < 0 ? name : name[..type]).Split(" & ", StringSplitOptions.TrimEntries);
                var path = Path.Combine(directory, file);
                for (var i = 0; i < faces.Length; i++)
                    files[faces[i]] = (path, i);
            }
        }
    }
}
