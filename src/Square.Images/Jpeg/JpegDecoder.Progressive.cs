namespace Square.Images.Jpeg;

internal static partial class JpegDecoder
{
    // ITU-T T.81, Annex G. Positions in a spectral band are in zigzag order.
    private static void DecodeInitialAc(ref JpegBitReader reader, scoped Span<short> block, JpegHuffmanTable.Table table,
        ScanBand band, bool progressive, ref int eobRun)
    {
        if (eobRun > 0)
        {
            eobRun--;
            return;
        }

        var position = band.Start;
        while (position <= band.End)
        {
            var symbol = reader.DecodeHuffman(table);
            var run = symbol >> 4;
            var category = symbol & 15;
            if (category == 0)
            {
                if (run < 15)
                {
                    if (progressive) eobRun = (1 << run) + reader.Receive(run) - 1;
                    else if (run != 0) throw new InvalidDataException("Sequential JPEG has an invalid end-of-block symbol.");
                    return;
                }
                position += 16;
                if (position > band.End + 1) throw new InvalidDataException("JPEG AC coefficient run is out of range.");
                continue;
            }

            position += run;
            if (position > band.End || category > 10) throw new InvalidDataException("JPEG AC coefficient run or category is invalid.");
            var value = reader.ReceiveSigned(category) << band.Low;
            if (value is < short.MinValue or > short.MaxValue) throw new InvalidDataException("JPEG AC coefficient is out of range.");
            block[ZigZag[position++]] = (short)value;
        }
    }

    private static void RefineAc(ref JpegBitReader reader, scoped Span<short> block, JpegHuffmanTable.Table table, ScanBand band, ref int eobRun)
    {
        var bit = 1 << band.Low;
        var position = band.Start;
        while (eobRun == 0 && position <= band.End)
        {
            var symbol = reader.DecodeHuffman(table);
            var run = symbol >> 4;
            var category = symbol & 15;
            if (category == 0 && run < 15)
            {
                eobRun = (1 << run) + reader.Receive(run);
                break;
            }
            if (category > 1) throw new InvalidDataException("Progressive JPEG AC refinement has an invalid coefficient category.");

            // A new coefficient follows the zero run. A ZRL consumes 16 zeros without inserting a value.
            var value = category == 0 ? 0 : reader.ReceiveSigned(1) * bit;
            var zeros = run + 1;
            while (position <= band.End && zeros > 0)
            {
                ref var coefficient = ref block[ZigZag[position++]];
                if (coefficient != 0) RefineCoefficient(ref reader, ref coefficient, bit);
                else if (--zeros == 0) coefficient = (short)value;
            }
            if (zeros != 0) throw new InvalidDataException("Progressive JPEG AC refinement exceeds the spectral band.");
        }

        if (eobRun == 0) return;
        // During an EOB run, only coefficients that were already nonzero carry a correction bit.
        for (; position <= band.End; position++)
        {
            ref var coefficient = ref block[ZigZag[position]];
            if (coefficient != 0) RefineCoefficient(ref reader, ref coefficient, bit);
        }
        eobRun--;
    }

    private static void RefineCoefficient(ref JpegBitReader reader, ref short coefficient, int bit)
    {
        if (reader.Receive(1) == 0) return;
        var refined = coefficient > 0 ? coefficient + bit : coefficient - bit;
        if (refined is < short.MinValue or > short.MaxValue) throw new InvalidDataException("JPEG AC coefficient is out of range.");
        coefficient = (short)refined;
    }
}
