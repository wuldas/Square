namespace Square.Images.Jpeg;

internal sealed class JpegScanComponent
{
    public JpegComponent Component = null!;
    public JpegHuffmanTable.Table? DcTable;
    public JpegHuffmanTable.Table? AcTable;
    public int PredictedDc;
}

internal sealed class JpegState(CancellationToken cancellationToken)
{
    public CancellationToken CancellationToken { get; } = cancellationToken;
    public bool HasJfif;
    public byte? AdobeTransform;
    public bool Progressive;
    public bool HasScan;
    public JpegComponent[] Components = [];
    public JpegHuffmanTable.Table?[] DcTables = new JpegHuffmanTable.Table?[4];
    public JpegHuffmanTable.Table?[] AcTables = new JpegHuffmanTable.Table?[4];
    public int[]?[] QuantizationTables = new int[4][];
    public int RestartInterval;
    public int Width;
    public int Height;
    public int MaxHorizontal;
    public int MaxVertical;
}
