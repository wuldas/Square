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
    private static readonly Lazy<Dictionary<string, InstalledFace>> Files = new(ReadFonts);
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
                if (Files.Value.TryGetValue(name + suffix, out var face))
                    return face.GetEntry(family, candidate, candidateStyle);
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

    // Share lazy font data between the fallback list and the shaping cache without rooting every font ever used.
    private sealed class InstalledFace(string path, int index)
    {
        private WeakReference<FontEntry>? _entry;

        internal FontEntry GetEntry(string family, FontWeight weight, FontStyle style)
        {
            lock (this)
            {
                if (_entry != null && _entry.TryGetTarget(out var entry) &&
                    entry.Weight == weight && entry.Style == style &&
                    entry.Family.Equals(family, StringComparison.OrdinalIgnoreCase))
                    return entry;
                entry = new FontEntry(family, path, weight: weight, style: style, collectionIndex: index) { IsWindowsInstalled = true };
                _entry = new WeakReference<FontEntry>(entry);
                return entry;
            }
        }
    }

    private static Dictionary<string, InstalledFace> ReadFonts()
    {
        var files = new Dictionary<string, InstalledFace>(StringComparer.OrdinalIgnoreCase);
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
                    files[faces[i]] = new InstalledFace(path, i);
            }
        }
    }
}
