using System.Buffers.Binary;
using Square.Graphics;

namespace Square.Images.Jpeg;

internal static partial class JpegDecoder
{
    private static readonly int[] ZigZag =
    [
        0,  1,  8, 16,  9,  2,  3, 10,
        17, 24, 32, 25, 18, 11,  4,  5,
        12, 19, 26, 33, 40, 48, 41, 34,
        27, 20, 13,  6,  7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36,
        29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46,
        53, 60, 61, 54, 47, 55, 62, 63
    ];

    public static Bitmap Decode(ReadOnlySpan<byte> data, ImageDecoderOptions options, CancellationToken cancellationToken)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) throw new InvalidDataException("Invalid JPEG SOI marker.");
        var state = ParseMarkers(data, options, cancellationToken);
        return DecodePixels(state);
    }

    private static JpegState ParseMarkers(ReadOnlySpan<byte> data, ImageDecoderOptions options, CancellationToken cancellationToken)
    {
        var state = new JpegState(cancellationToken);
        var offset = 2;
        while (offset < data.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (data[offset] != 0xFF) throw new InvalidDataException("JPEG marker prefix is missing.");
            offset++;
            while (offset < data.Length && data[offset] == 0xFF) offset++;
            if (offset >= data.Length) throw new InvalidDataException("JPEG is truncated.");
            var marker = data[offset++];
            if (marker == 0xD9)
            {
                if (!state.HasScan || state.Components.Any(component => component.Approximation[0] < 0))
                    throw new InvalidDataException("JPEG is missing a scan for one or more components.");
                return state;
            }
            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue;
            if (offset + 2 > data.Length) throw new InvalidDataException("JPEG segment is truncated.");
            var length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
            if (length < 2 || offset + length > data.Length) throw new InvalidDataException("JPEG segment length is invalid.");
            var payload = data.Slice(offset + 2, length - 2);
            switch (marker)
            {
                case 0xC0:
                case 0xC2: ParseFrame(payload, state, progressive: marker == 0xC2, options); break;
                case 0xC4: ParseHuffmanTable(payload, state); break;
                case 0xDB: ParseQuantizationTable(payload, state); break;
                case 0xDD:
                    if (payload.Length != 2) throw new InvalidDataException("Invalid DRI segment.");
                    state.RestartInterval = BinaryPrimitives.ReadUInt16BigEndian(payload);
                    break;
                case 0xDA: ParseScan(data, ref offset, length, payload, state, options); continue;
                case 0xE0 when payload.StartsWith("JFIF\0"u8): state.HasJfif = true; break;
                case 0xEE when payload.StartsWith("Adobe"u8):
                    if (payload.Length < 12) throw new InvalidDataException("JPEG Adobe color transform is truncated.");
                    state.AdobeTransform = payload[11];
                    break;
                case 0xFE: break;
                default:
                    if (marker >= 0xE0 && marker <= 0xEF) break;
                    throw new InvalidDataException($"Unsupported JPEG marker 0xFF{marker:X2}.");
            }
            offset += length;
        }
        throw new InvalidDataException("JPEG is missing an EOI marker.");
    }

    private static void ParseFrame(ReadOnlySpan<byte> payload, JpegState state, bool progressive, ImageDecoderOptions options)
    {
        if (state.Components.Length != 0) throw new InvalidDataException("JPEG has more than one frame header.");
        if (payload.Length < 8) throw new InvalidDataException("JPEG frame header is truncated.");
        var precision = payload[0];
        if (precision != 8) throw new InvalidDataException("Only 8-bit JPEG precision is supported.");
        state.Height = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(1, 2));
        state.Width = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(3, 2));
        options.ValidateDimensions(state.Width, state.Height);
        var componentCount = payload[5];
        if (componentCount is not (1 or 3)) throw new InvalidDataException("Only grayscale, RGB and YCbCr JPEG images are supported.");
        if (payload.Length != 6 + componentCount * 3) throw new InvalidDataException("JPEG frame header length is invalid.");
        state.Components = new JpegComponent[componentCount];
        for (var i = 0; i < componentCount; i++)
        {
            var baseIdx = 6 + i * 3;
            var id = payload[baseIdx];
            var sampling = payload[baseIdx + 1];
            var tableId = payload[baseIdx + 2];
            if (tableId > 3 || Array.Exists(state.Components, component => component?.Id == id))
                throw new InvalidDataException("JPEG frame has an invalid component or quantization table selector.");
            state.Components[i] = new JpegComponent
            {
                Id = id,
                HorizontalSampling = (sampling >> 4) & 0x0F,
                VerticalSampling = sampling & 0x0F,
                QuantizationTableId = tableId
            };
            Array.Fill(state.Components[i].Approximation, -1);
            if (state.Components[i].HorizontalSampling is 0 or > 4 || state.Components[i].VerticalSampling is 0 or > 4)
                throw new InvalidDataException("JPEG sampling factor is invalid.");
        }
        state.MaxHorizontal = state.Components.Max(c => c.HorizontalSampling);
        state.MaxVertical = state.Components.Max(c => c.VerticalSampling);
        state.Progressive = progressive;
    }

    private static void ParseHuffmanTable(ReadOnlySpan<byte> payload, JpegState state)
    {
        var index = 0;
        while (index < payload.Length)
        {
            if (index + 17 > payload.Length) throw new InvalidDataException("JPEG Huffman table is truncated.");
            var classAndId = payload[index++];
            var tableClass = (classAndId >> 4) & 0x0F;
            var tableId = classAndId & 0x0F;
            if (tableClass > 1 || tableId > 3) throw new InvalidDataException("JPEG Huffman table selector is invalid.");
            var counts = payload.Slice(index, 16);
            index += 16;
            var total = 0;
            for (var i = 0; i < 16; i++) total += counts[i];
            if (index + total > payload.Length) throw new InvalidDataException("JPEG Huffman table values are truncated.");
            var values = payload.Slice(index, total);
            index += total;
            var table = JpegHuffmanTable.Build(counts, values);
            if (tableClass == 0) state.DcTables[tableId] = table;
            else state.AcTables[tableId] = table;
        }
    }

    private static void ParseQuantizationTable(ReadOnlySpan<byte> payload, JpegState state)
    {
        var index = 0;
        while (index < payload.Length)
        {
            if (index + 1 > payload.Length) throw new InvalidDataException("JPEG quantization table is truncated.");
            var classAndId = payload[index++];
            var precision = (classAndId >> 4) & 0x0F;
            var tableId = classAndId & 0x0F;
            if (tableId > 3) throw new InvalidDataException("JPEG quantization table selector is invalid.");
            if (precision != 0) throw new InvalidDataException("Only 8-bit JPEG quantization tables are supported.");
            if (index + 64 > payload.Length) throw new InvalidDataException("JPEG quantization table is truncated.");
            var values = payload.Slice(index, 64);
            index += 64;
            var table = new int[64];
            for (var i = 0; i < 64; i++) table[ZigZag[i]] = values[i];
            state.QuantizationTables[tableId] = table;
        }
    }

    private readonly record struct ScanBand(int Start, int End, int High, int Low);

    private static void ParseScan(ReadOnlySpan<byte> data, ref int offset, int length, ReadOnlySpan<byte> payload, JpegState state, ImageDecoderOptions options)
    {
        if (state.Components.Length == 0) throw new InvalidDataException("JPEG scan without a frame header.");
        if (payload.Length < 6) throw new InvalidDataException("JPEG scan header is truncated.");
        var componentCount = payload[0];
        if (componentCount == 0 || componentCount > state.Components.Length || payload.Length != 4 + 2 * componentCount)
            throw new InvalidDataException("JPEG scan component count is invalid.");

        var band = new ScanBand(payload[^3], payload[^2], payload[^1] >> 4, payload[^1] & 15);
        if (state.Progressive)
        {
            if (band.Start > band.End || band.End > 63 || (band.Start == 0 ? band.End != 0 : componentCount != 1)
                || band.Low > 13 || (band.High != 0 && band.High != band.Low + 1))
                throw new InvalidDataException("Progressive JPEG scan has invalid spectral selection or approximation.");
        }
        else if (band != new ScanBand(0, 63, 0, 0))
            throw new InvalidDataException("Sequential JPEG scan parameters are invalid.");

        var scans = new JpegScanComponent[componentCount];
        for (var i = 0; i < componentCount; i++)
        {
            var baseIdx = 1 + i * 2;
            var componentId = payload[baseIdx];
            var tableIds = payload[baseIdx + 1];
            var component = Array.Find(state.Components, c => c.Id == componentId) ?? throw new InvalidDataException("JPEG scan references an unknown component.");
            if (Array.Exists(scans, scan => scan?.Component == component))
                throw new InvalidDataException("JPEG scan repeats a component.");
            var dcId = tableIds >> 4;
            var acId = tableIds & 15;
            if (dcId > 3 || acId > 3) throw new InvalidDataException("JPEG scan has an invalid Huffman table selector.");
            var expected = band.High == 0 ? -1 : band.High;
            if (band.Start > 0 && component.Approximation[0] < 0)
                throw new InvalidDataException("Progressive JPEG AC scan precedes its DC scan.");
            for (var coefficient = band.Start; coefficient <= band.End; coefficient++)
            {
                if (component.Approximation[coefficient] != expected)
                    throw new InvalidDataException("JPEG scans transmit coefficients out of order.");
                component.Approximation[coefficient] = band.Low;
            }

            // A component keeps the quantization table in effect when it first appears.
            component.QuantizationTable ??= state.QuantizationTables[component.QuantizationTableId]
                ?? throw new InvalidDataException("JPEG references a missing quantization table.");
            var scan = new JpegScanComponent { Component = component };
            if (band.Start == 0 && band.High == 0)
                scan.DcTable = state.DcTables[dcId] ?? throw new InvalidDataException("JPEG references a missing DC Huffman table.");
            if (band.End > 0)
                scan.AcTable = state.AcTables[acId] ?? throw new InvalidDataException("JPEG references a missing AC Huffman table.");
            scans[i] = scan;
        }
        var entropyStart = offset + length;
        var entropyEnd = FindEntropyEnd(data, entropyStart, state.CancellationToken);
        DecodeScanData(data[entropyStart..entropyEnd], state, scans, band, options);
        state.HasScan = true;
        offset = entropyEnd;
    }

    private static int FindEntropyEnd(ReadOnlySpan<byte> data, int start, CancellationToken cancellationToken)
    {
        var i = start;
        while (i < data.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = data.Slice(i, Math.Min(data.Length - i, 64 * 1024));
            var prefix = chunk.IndexOf((byte)0xFF);
            if (prefix < 0) { i += chunk.Length; continue; }
            var markerStart = i + prefix;
            i = markerStart + 1;
            while (i < data.Length && data[i] == 0xFF)
            {
                if ((i & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
                i++;
            }
            if (i >= data.Length) throw new InvalidDataException("JPEG entropy data is truncated.");
            if (data[i] is not (0 or >= 0xD0 and <= 0xD7)) return markerStart;
            i++;
        }
        throw new InvalidDataException("JPEG entropy data is missing an EOI marker.");
    }

    private static void AllocateBlocks(JpegState state, int mcusX, int mcusY, long byteLimit)
    {
        // The padded component blocks stay live until their samples have been written to the BGRA bitmap.
        long bytes = (long)state.Width * state.Height * 4;
        Span<int> counts = stackalloc int[state.Components.Length];
        for (var i = 0; i < counts.Length; i++)
        {
            var component = state.Components[i];
            component.BlocksX = mcusX * component.HorizontalSampling;
            var count = (long)component.BlocksX * mcusY * component.VerticalSampling * 64;
            bytes += count * sizeof(short);
            if (count > Array.MaxLength || bytes > byteLimit)
                throw new InvalidDataException("JPEG component blocks and bitmap exceed the configured decoded byte limit.");
            counts[i] = (int)count;
        }
        for (var i = 0; i < counts.Length; i++)
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            state.Components[i].Blocks = new short[counts[i]];
        }
    }

    private static void DecodeScanData(ReadOnlySpan<byte> entropy, JpegState state, JpegScanComponent[] scans, ScanBand band, ImageDecoderOptions options)
    {
        var reader = new JpegBitReader(entropy);
        var mcuWidth = state.MaxHorizontal * 8;
        var mcuHeight = state.MaxVertical * 8;
        var mcusX = (state.Width + mcuWidth - 1) / mcuWidth;
        var mcusY = (state.Height + mcuHeight - 1) / mcuHeight;
        if (!state.HasScan) AllocateBlocks(state, mcusX, mcusY, options.MaxDecodedBytes);
        var interleaved = scans.Length > 1;
        if (!interleaved)
        {
            // A non-interleaved MCU is one block and excludes interleaved padding blocks.
            var component = scans[0].Component;
            mcusX = (state.Width * component.HorizontalSampling + mcuWidth - 1) / mcuWidth;
            mcusY = (state.Height * component.VerticalSampling + mcuHeight - 1) / mcuHeight;
        }
        var restartInterval = state.RestartInterval;
        var mcuIndex = 0;
        var eobRun = 0;
        for (var my = 0; my < mcusY; my++)
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            for (var mx = 0; mx < mcusX; mx++)
            {
                if (restartInterval > 0 && mcuIndex > 0 && mcuIndex % restartInterval == 0)
                {
                    if (eobRun != 0) throw new InvalidDataException("JPEG end-of-band run crosses a restart marker.");
                    var expected = 0xFFD0 + ((mcuIndex / restartInterval - 1) & 7);
                    reader.CheckRestart(expected);
                    foreach (var scan in scans) scan.PredictedDc = 0;
                }
                foreach (var scan in scans)
                {
                    var component = scan.Component;
                    var horizontal = interleaved ? component.HorizontalSampling : 1;
                    var vertical = interleaved ? component.VerticalSampling : 1;
                    for (var vy = 0; vy < vertical; vy++)
                    {
                        for (var vx = 0; vx < horizontal; vx++)
                        {
                            var blockX = mx * horizontal + vx;
                            var blockY = my * vertical + vy;
                            var block = component.Blocks.AsSpan((blockY * component.BlocksX + blockX) * 64, 64);
                            DecodeBlock(ref reader, block, scan, band, state.Progressive, ref eobRun);
                        }
                    }
                }
                mcuIndex++;
            }
        }
        if (eobRun != 0) throw new InvalidDataException("JPEG end-of-band run exceeds the scan.");
        reader.CheckEnd();
    }

    private static void DecodeBlock(ref JpegBitReader reader, scoped Span<short> block, JpegScanComponent scan, ScanBand band, bool progressive, ref int eobRun)
    {
        if (band.Start == 0)
        {
            if (band.High == 0)
            {
                var category = reader.DecodeHuffman(scan.DcTable!);
                if (category > 11) throw new InvalidDataException("JPEG DC coefficient category is invalid.");
                scan.PredictedDc += reader.ReceiveSigned(category);
                var dc = (long)scan.PredictedDc << band.Low;
                if (dc is < short.MinValue or > short.MaxValue) throw new InvalidDataException("JPEG DC coefficient is out of range.");
                block[0] = (short)dc;
            }
            else
                block[0] |= (short)(reader.Receive(1) << band.Low);

            if (band.End == 0) return;
            band = band with { Start = 1 };
        }

        if (band.High == 0) DecodeInitialAc(ref reader, block, scan.AcTable!, band, progressive, ref eobRun);
        else RefineAc(ref reader, block, scan.AcTable!, band, ref eobRun);
    }

    private static Bitmap DecodePixels(JpegState state)
    {
        var rgb = state.Components.Length == 3 && UsesRgbChannels(state);
        foreach (var component in state.Components)
        {
            var quantization = component.QuantizationTable!;
            var rowLength = component.BlocksX * 64;
            for (var offset = 0; offset < component.Blocks.Length; offset += rowLength)
            {
                state.CancellationToken.ThrowIfCancellationRequested();
                var row = component.Blocks.AsSpan(offset, rowLength);
                for (var i = 0; i < row.Length; i += 64)
                    InverseDct.Transform(row.Slice(i, 64), quantization);
            }
        }
        state.CancellationToken.ThrowIfCancellationRequested();
        var bitmap = new Bitmap(state.Width, state.Height);
        try
        {
            for (var y = 0; y < state.Height; y++)
            {
                state.CancellationToken.ThrowIfCancellationRequested();
                var row = bitmap.GetRow(y);
                var first = new SampleRow(state, state.Components[0], y);
                if (state.Components.Length == 1)
                {
                    for (var i = 0; i < row.Length; i += 4)
                    {
                        row[i] = row[i + 1] = row[i + 2] = (byte)first.Next();
                        row[i + 3] = 255;
                    }
                    continue;
                }

                var second = new SampleRow(state, state.Components[1], y);
                var third = new SampleRow(state, state.Components[2], y);
                if (rgb)
                {
                    for (var i = 0; i < row.Length; i += 4)
                    {
                        row[i + 2] = (byte)first.Next();
                        row[i + 1] = (byte)second.Next();
                        row[i] = (byte)third.Next();
                        row[i + 3] = 255;
                    }
                    continue;
                }
                for (var i = 0; i < row.Length; i += 4)
                {
                    var luma = first.Next();
                    var cb = second.Next() - 128;
                    var cr = third.Next() - 128;
                    row[i] = ClampToByte((int)MathF.Round(luma + 1.772f * cb));
                    row[i + 1] = ClampToByte((int)MathF.Round(luma - 0.344136f * cb - 0.714136f * cr));
                    row[i + 2] = ClampToByte((int)MathF.Round(luma + 1.402f * cr));
                    row[i + 3] = 255;
                }
            }
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static bool UsesRgbChannels(JpegState state)
    {
        if (state.AdobeTransform is > 1) throw new InvalidDataException("Unsupported Adobe transform for a three-component JPEG.");
        if (state.HasJfif) return false;
        if (state.AdobeTransform is byte transform) return transform == 0;
        return state.Components[0].Id == 'R' && state.Components[1].Id == 'G' && state.Components[2].Id == 'B';
    }

    private ref struct SampleRow
    {
        private readonly ReadOnlySpan<short> _blocks;
        private readonly int _sampling;
        private readonly int _maxSampling;
        private int _sampleX;
        private int _phase;

        public SampleRow(JpegState state, JpegComponent component, int y)
        {
            var sampleY = y * component.VerticalSampling / state.MaxVertical;
            var offset = sampleY / 8 * component.BlocksX * 64 + (sampleY % 8) * 8;
            _blocks = component.Blocks.AsSpan(offset);
            _sampling = component.HorizontalSampling;
            _maxSampling = state.MaxHorizontal;
        }

        public int Next()
        {
            var x = _sampleX;
            // Advance floor(x * sampling / maxSampling) without a division for each output pixel.
            _phase += _sampling;
            if (_phase >= _maxSampling)
            {
                _phase -= _maxSampling;
                _sampleX++;
            }
            return _blocks[(x >> 3) * 64 + (x & 7)];
        }
    }

    private static byte ClampToByte(int value) => value < 0 ? (byte)0 : value > 255 ? (byte)255 : (byte)value;
}
