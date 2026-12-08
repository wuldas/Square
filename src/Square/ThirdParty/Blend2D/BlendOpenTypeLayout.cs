// C# adaptation of Blend2D 0.21.2 core/font.cpp and opentype/{otlayout,otmetrics,otkern}.cpp.
// Copyright (c) 2017-2025 Petr Kobalicek, Fabian Yzerman. See LICENSE.md (Zlib).
using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using HarfBuzzSharp;
using ShapedGlyphInfo = HarfBuzzSharp.GlyphInfo;

namespace Square.Text.Glyph;

internal sealed class BlendOpenTypeLayout
{
    private const uint Liga = 0x6C696761, Kern = 0x6B65726E;
    private readonly Lookup[]? _substitutions, _positions;
    private readonly ReadOnlyMemory<byte> _kern;

    internal BlendOpenTypeLayout(ReadOnlyMemory<byte> bytes, int faceOffset)
    {
        try
        {
            _substitutions = BuildPlan(TrueTypeGridFitter.FindTable(bytes, faceOffset, "GSUB"u8), substitution: true, out _);
            _positions = BuildPlan(TrueTypeGridFitter.FindTable(bytes, faceOffset, "GPOS"u8), substitution: false, out var hasKern);
            if (!hasKern) _kern = TrueTypeGridFitter.FindTable(bytes, faceOffset, "kern"u8);
        }
        catch (ArgumentOutOfRangeException) { _positions = null; }
    }

    private static Lookup[] BuildPlan(ReadOnlyMemory<byte> table, bool substitution, out bool hasKern)
    {
        hasKern = false;
        if (table.IsEmpty) return [];
        var data = table.Span;
        var scriptList = U16(data, 4);
        var featureList = U16(data, 6);
        var lookupList = U16(data, 8);
        var featureCount = U16(data, featureList);
        for (var i = 0; i < featureCount; i++)
            hasKern |= TagAt(data, featureList + 2 + 6 * i) == Kern;
        var script = 0;
        var scriptCount = U16(data, scriptList);
        for (var i = 0; i < scriptCount; i++)
        {
            var record = scriptList + 2 + 6 * i;
            var tag = TagAt(data, record);
            if (tag != 0x6C61746E && tag != 0x44464C54) continue; // latn, DFLT
            script = scriptList + U16(data, record + 4);
            if (tag == 0x6C61746E) break;
        }
        if (script == 0 || U16(data, script) == 0) return [];
        var language = script + U16(data, script);
        var lookupCount = U16(data, lookupList);
        // A shared lookup still runs with letter spacing when any feature other than liga selects it.
        var selected = new byte[lookupCount];
        var languageFeatures = U16(data, language + 4);
        for (var i = -1; i < languageFeatures; i++)
        {
            var feature = U16(data, i < 0 ? language + 2 : language + 6 + i * 2);
            if (feature >= featureCount) continue;
            var record = featureList + 2 + feature * 6;
            var tag = TagAt(data, record);
            if (tag is not (0x63616C74 or 0x636C6967 or 0x63707370 or Kern or Liga or 0x6F706264 or 0x7276726E)) continue;
            var list = featureList + U16(data, record + 4);
            var count = U16(data, list + 2);
            for (var j = 0; j < count; j++)
            {
                var index = U16(data, list + 4 + j * 2);
                if (index < lookupCount) selected[index] |= (byte)(tag == Liga ? 1 : 2);
            }
        }
        var result = new List<Lookup>();
        for (var i = 0; i < selected.Length; i++)
        {
            if (selected[i] == 0) continue;
            var lookup = lookupList + U16(data, lookupList + 2 + 2 * i);
            var type = U16(data, lookup);
            // validate_lookup in 0.21.2 rejects the first extension subtype (otlayout.cpp:3306).
            if (type == (substitution ? 7 : 9)) continue;
            var count = U16(data, lookup + 4);
            var first = result.Count;
            for (var j = 0; j < count; j++)
            {
                var sub = lookup + U16(data, lookup + 6 + j * 2);
                // validate_chained_context_format3 rejects a rule with no nested lookup records.
                // validate_lookup then omits the whole lookup, including the other subtables.
                if (type == (substitution ? 6 : 8) && U16(data, sub) == 3 && !HasChainedRecords(data[sub..]))
                {
                    result.RemoveRange(first, result.Count - first);
                    break;
                }
                result.Add(new Lookup(type, selected[i] == 1, table[sub..]));
            }
        }
        return result.ToArray();
    }

    private static bool HasChainedRecords(ReadOnlySpan<byte> table)
    {
        var at = 2;
        for (var list = 0; list < 3; list++) at += 2 + U16(table, at) * 2;
        return U16(table, at) != 0;
    }

    internal bool TryShape(OpenTypeFace face, ReadOnlySpan<char> text, int start, bool spaced,
        out ShapedGlyphInfo[] glyphs, out GlyphPosition[] positions)
    {
        glyphs = []; positions = [];
        if (_substitutions == null || _positions == null) return false;
        glyphs = new ShapedGlyphInfo[text.Length];
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            glyphs[count++] = new ShapedGlyphInfo { Codepoint = face.GetGlyph(rune.Value), Cluster = (uint)start };
            start += rune.Utf16SequenceLength;
        }
        try
        {
            foreach (var lookup in _substitutions)
            {
                if (lookup.LigaOnly && spaced) continue;
                if (!Substitute(lookup, glyphs, ref count)) return false;
            }
            if (count != glyphs.Length) Array.Resize(ref glyphs, count);
            positions = new GlyphPosition[count];
            for (var i = 0; i < count; i++)
                positions[i].XAdvance = (int)face.GetAdvance((ushort)glyphs[i].Codepoint, face.UnitsPerEm);
            foreach (var lookup in _positions)
            {
                if (lookup.LigaOnly && spaced) continue;
                if (!Position(lookup, glyphs, positions)) return false;
            }
            return _kern.IsEmpty || ApplyKern(_kern.Span, glyphs, positions);
        }
        catch (ArgumentOutOfRangeException) { return false; }
        catch (OverflowException) { return false; }
    }

    private static bool Substitute(Lookup lookup, ShapedGlyphInfo[] glyphs, ref int count)
    {
        var data = lookup.Table.Span;
        var format = U16(data, 0);
        if (!(lookup.Type == 1 && format is 1 or 2 || lookup.Type == 4 && format == 1)) return false;
        var coverage = U16(data, 2);
        for (var i = 0; i < count; i++)
        {
            var index = Coverage(data, coverage, glyphs[i].Codepoint);
            if (index < 0) continue;
            if (lookup.Type == 1)
            {
                if (format == 1) glyphs[i].Codepoint = (ushort)(glyphs[i].Codepoint + U16(data, 4));
                else if (index < U16(data, 4)) glyphs[i].Codepoint = U16(data, 6 + index * 2);
                continue;
            }
            if (index >= U16(data, 4)) continue;
            var set = U16(data, 6 + 2 * index);
            var choices = U16(data, set);
            for (var j = 0; j < choices; j++)
            {
                var lig = set + U16(data, set + 2 + j * 2);
                var components = U16(data, lig + 2);
                if (components < 2 || components > count - i) continue;
                var k = 1;
                while (k < components && glyphs[i + k].Codepoint == U16(data, lig + 2 + 2 * k)) k++;
                if (k != components) continue;
                glyphs[i].Codepoint = U16(data, lig);
                Array.Copy(glyphs, i + components, glyphs, i + 1, count - i - components);
                count -= components - 1;
                break;
            }
        }
        return true;
    }

    private static bool Position(Lookup lookup, ShapedGlyphInfo[] glyphs, GlyphPosition[] positions)
    {
        var data = lookup.Table.Span;
        var format = U16(data, 0);
        if (lookup.Type is not (1 or 2) || format is not (1 or 2)) return false;
        var coverage = U16(data, 2);
        var firstFormat = U16(data, 4);
        var secondFormat = lookup.Type == 2 ? U16(data, 6) : 0;
        var recordSize = 2 * (BitOperations.PopCount(firstFormat) + BitOperations.PopCount((uint)secondFormat));
        var count = lookup.Type == 1 ? glyphs.Length : glyphs.Length - 1;
        for (var i = 0; i < count; i++)
        {
            var index = Coverage(data, coverage, glyphs[i].Codepoint);
            if (index < 0) continue;
            int at;
            if (lookup.Type == 1)
            {
                if (format == 2 && index >= U16(data, 6)) continue;
                at = format == 1 ? 6 : 8 + index * recordSize;
            }
            else if (format == 1)
            {
                if (index >= U16(data, 8)) continue;
                var set = U16(data, 10 + index * 2);
                var record = FindRecord(data, set + 2, U16(data, set), recordSize + 2, glyphs[i + 1].Codepoint);
                if (record < 0) continue;
                at = record + 2;
            }
            else
            {
                var left = GlyphClass(data, U16(data, 8), glyphs[i].Codepoint);
                var right = GlyphClass(data, U16(data, 10), glyphs[i + 1].Codepoint);
                var rightCount = U16(data, 14);
                if (left >= U16(data, 12) || right >= rightCount) continue;
                at = checked(16 + (left * rightCount + right) * recordSize);
            }
            at = Adjust(data, at, firstFormat, ref positions[i]);
            if (secondFormat != 0) Adjust(data, at, secondFormat, ref positions[i + 1]);
        }
        return true;
    }

    private static int Adjust(ReadOnlySpan<byte> data, int at, int format, ref GlyphPosition pos)
    {
        if ((format & 1) != 0) { pos.XOffset += (short)U16(data, at); at += 2; }
        if ((format & 2) != 0) { pos.YOffset += (short)U16(data, at); at += 2; }
        if ((format & 4) != 0) { pos.XAdvance += (short)U16(data, at); at += 2; }
        if ((format & 8) != 0) { pos.YAdvance += (short)U16(data, at); at += 2; }
        return at + BitOperations.PopCount((uint)format & 0xf0) * 2;
    }

    private static int GlyphClass(ReadOnlySpan<byte> data, int at, uint glyph)
    {
        if (U16(data, at) == 2)
        {
            var range = FindRange(data, at + 4, U16(data, at + 2), glyph);
            return range < 0 ? 0 : U16(data, range + 4);
        }
        var index = (int)glyph - U16(data, at + 2);
        return (uint)index < U16(data, at + 4) ? U16(data, at + 6 + index * 2) : 0;
    }

    private static int Coverage(ReadOnlySpan<byte> data, int at, uint glyph)
    {
        var count = U16(data, at + 2);
        if (U16(data, at) == 1)
        {
            var start = at + 4;
            var record = FindRecord(data, start, count, 2, glyph);
            return record < 0 ? -1 : (record - start) / 2;
        }
        var range = FindRange(data, at + 4, count, glyph);
        return range < 0 ? -1 : U16(data, range + 4) + (int)glyph - U16(data, range);
    }

    private static int FindRecord(ReadOnlySpan<byte> data, int start, int count, int stride, uint glyph)
    {
        var low = 0;
        var high = count - 1;
        while (low <= high)
        {
            var mid = (low + high) / 2;
            var record = start + stride * mid;
            var key = U16(data, record);
            if (key == glyph) return record;
            if (key < glyph) low = mid + 1; else high = mid - 1;
        }
        return -1;
    }

    private static int FindRange(ReadOnlySpan<byte> data, int start, int count, uint glyph)
    {
        var low = 0;
        var high = count - 1;
        while (low <= high)
        {
            var mid = (low + high) / 2;
            var record = start + 6 * mid;
            if (glyph < U16(data, record)) high = mid - 1;
            else if (glyph > U16(data, record + 2)) low = mid + 1;
            else return record;
        }
        return -1;
    }

    private static bool ApplyKern(ReadOnlySpan<byte> kern, ShapedGlyphInfo[] glyphs, GlyphPosition[] positions)
    {
        if (U16(kern, 0) != 0) return false;
        var groups = U16(kern, 2);
        var group = 4;
        for (var g = 0; g < groups; g++)
        {
            var length = U16(kern, group + 2);
            var flags = U16(kern, group + 4);
            var table = kern.Slice(group, length);
            group += length;
            if ((flags & 1) == 0) continue;
            if (flags != 1) return false;
            var count = U16(table, 6);
            for (var i = 1; i < glyphs.Length; i++)
            {
                var pair = (glyphs[i - 1].Codepoint << 16) | glyphs[i].Codepoint;
                int low = 0, high = count - 1;
                while (low <= high)
                {
                    var mid = (low + high) / 2;
                    var at = 14 + mid * 6;
                    var key = TagAt(table, at);
                    if (key < pair) low = mid + 1;
                    else if (key > pair) high = mid - 1;
                    else { positions[i - 1].XAdvance += (short)U16(table, at + 4); break; }
                }
            }
        }
        return true;
    }

    private static ushort U16(ReadOnlySpan<byte> table, int at) => BinaryPrimitives.ReadUInt16BigEndian(table.Slice(at, 2));
    private static uint TagAt(ReadOnlySpan<byte> table, int at) => BinaryPrimitives.ReadUInt32BigEndian(table.Slice(at, 4));
    private sealed record Lookup(ushort Type, bool LigaOnly, ReadOnlyMemory<byte> Table);
}
