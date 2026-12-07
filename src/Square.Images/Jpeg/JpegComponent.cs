namespace Square.Images.Jpeg;

internal sealed class JpegComponent
{
    public int Id;
    public int HorizontalSampling;
    public int VerticalSampling;
    public int QuantizationTableId;
    public short[] Blocks = [];
    public int[]? QuantizationTable;
    public readonly int[] Approximation = new int[64];
    public int BlocksX;
}
