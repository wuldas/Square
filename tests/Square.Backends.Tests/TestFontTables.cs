using System.Buffers.Binary;
using System.Text;

namespace Square.Backends.Tests;

internal static class TestFontTables
{
    internal static byte[] Build(params (string Tag, byte[] Data)[] tables)
    {
        Array.Sort(tables, (a, b) => string.CompareOrdinal(a.Tag, b.Tag));
        var offset = 12 + tables.Length * 16;
        var font = new byte[offset + tables.Sum(table => (table.Data.Length + 3) & ~3)];
        BinaryPrimitives.WriteUInt32BigEndian(font, 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(4), (ushort)tables.Length);
        for (var i = 0; i < tables.Length; i++)
        {
            var (tag, data) = tables[i];
            var record = font.AsSpan(12 + i * 16, 16);
            Encoding.ASCII.GetBytes(tag, record);
            BinaryPrimitives.WriteInt32BigEndian(record[8..], offset);
            BinaryPrimitives.WriteInt32BigEndian(record[12..], data.Length);
            data.CopyTo(font, offset);
            offset += (data.Length + 3) & ~3;
        }
        return font;
    }
}
