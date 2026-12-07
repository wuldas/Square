using System.Runtime.Intrinsics;

namespace Square.Images.Jpeg;

internal static class InverseDct
{
    private static readonly float Scale0 = 1f / (2f * MathF.Sqrt(2f));
    private static readonly float[] Basis = BuildBasis();

    private static float[] BuildBasis()
    {
        var weights = new float[64];
        for (var u = 0; u < 8; u++)
            for (var x = 0; x < 8; x++)
                weights[u * 8 + x] = (u == 0 ? Scale0 : 0.5f) * MathF.Cos((2 * x + 1) * u * MathF.PI / 16f);
        return weights;
    }

    public static void Transform(Span<short> block, ReadOnlySpan<int> quantization)
    {
        var dc = block[0] * quantization[0];
        if (!block[1..].ContainsAnyExcept((short)0))
        {
            var sample = (int)MathF.Round(Scale0 * (Scale0 * dc) + 128f);
            block.Fill((short)Math.Clamp(sample, 0, 255));
            return;
        }
        if (!Vector128.IsHardwareAccelerated)
        {
            TransformScalar(block, quantization);
            return;
        }

        // One vector holds a whole row. Both passes accumulate in frequency order, preserving rounding.
        Span<Vector256<float>> rows = stackalloc Vector256<float>[8];
        for (var v = 0; v < 8; v++)
        {
            var offset = v * 8;
            var sum = Vector256.Create(Scale0 * (block[offset] * quantization[offset]));
            for (var u = 1; u < 8; u++)
            {
                var coefficient = block[offset + u];
                if (coefficient == 0) continue;
                var value = coefficient * quantization[offset + u];
                sum += Vector256.Create<float>(Basis.AsSpan(u * 8, 8)) * value;
            }
            rows[v] = sum;
        }
        for (var y = 0; y < 8; y++)
        {
            var sum = rows[0] * Scale0;
            for (var v = 1; v < 8; v++) sum += rows[v] * Basis[v * 8 + y];
            var rounded = Vector256.ConvertToInt32(Vector256.Round(sum + Vector256.Create(128f)));
            var samples = Vector256.Clamp(rounded, Vector256<int>.Zero, Vector256.Create(255));
            Vector128.Narrow(samples.GetLower(), samples.GetUpper()).CopyTo(block.Slice(y * 8, 8));
        }
    }

    private static void TransformScalar(Span<short> block, ReadOnlySpan<int> quantization)
    {
        Span<float> rows = stackalloc float[64];
        for (var v = 0; v < 8; v++)
        {
            var offset = v * 8;
            var row = rows.Slice(offset, 8);
            row.Fill(Scale0 * (block[offset] * quantization[offset]));
            for (var u = 1; u < 8; u++)
            {
                if (block[offset + u] == 0) continue;
                var value = block[offset + u] * quantization[offset + u];
                var weights = Basis.AsSpan(u * 8, 8);
                for (var x = 0; x < 8; x++) row[x] += weights[x] * value;
            }
        }

        Span<float> sums = stackalloc float[8];
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++) sums[x] = rows[x] * Scale0;
            for (var v = 1; v < 8; v++)
            {
                var row = rows.Slice(v * 8, 8);
                var weight = Basis[v * 8 + y];
                for (var x = 0; x < 8; x++) sums[x] += row[x] * weight;
            }
            for (var x = 0; x < 8; x++)
                block[y * 8 + x] = (short)Math.Clamp((int)MathF.Round(sums[x] + 128f), 0, 255);
        }
    }
}
