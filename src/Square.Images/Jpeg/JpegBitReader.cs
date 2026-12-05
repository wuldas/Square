namespace Square.Images.Jpeg;

internal ref struct JpegBitReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private int _offset;
    private ulong _bits;
    private int _count;
    private int _markerValue;

    private void Fill()
    {
        while (_count <= 24 && _markerValue == 0)
        {
            if (_offset >= _data.Length) return;
            var value = _data[_offset++];
            if (value != 0xFF)
            {
                _bits = (_bits << 8) | value;
                _count += 8;
                continue;
            }
            var next = ReadMarkerSuffix();
            if (next == 0)
            {
                _bits = (_bits << 8) | 0xFF;
                _count += 8;
            }
            else
            {
                _markerValue = 0xFF00 | next;
                break;
            }
        }
    }

    public int Receive(int length)
    {
        if (_count < length) Fill();
        if (_count < length) throw new InvalidDataException("JPEG entropy data is truncated.");
        _count -= length;
        return (int)((_bits >> _count) & ((1UL << length) - 1UL));
    }

    public int DecodeHuffman(JpegHuffmanTable.Table table)
    {
        var code = 0;
        for (var length = 1; length <= 16; length++)
        {
            if (_count == 0) Fill();
            if (_count == 0) throw new InvalidDataException("JPEG entropy data is truncated.");
            var bit = (int)((_bits >> (_count - 1)) & 1UL);
            _count--;
            code = (code << 1) | bit;
            if (code >= table.MinCode[length] && code <= table.MaxCode[length])
            {
                var index = table.ValueOffset[length] + (code - table.MinCode[length]);
                return table.Values[index];
            }
        }
        throw new InvalidDataException("JPEG Huffman code is invalid.");
    }

    public int ReceiveSigned(int length)
    {
        if (length == 0) return 0;
        var extended = Receive(length);
        if (extended < (1 << (length - 1))) extended -= (1 << length) - 1;
        return extended;
    }

    public void CheckRestart(int expected)
    {
        if (_count >= 8) throw new InvalidDataException("JPEG has extra entropy data before a restart marker.");
        var marker = _markerValue;
        if (marker == 0)
        {
            if (_offset >= _data.Length || _data[_offset++] != 0xFF)
                throw new InvalidDataException("JPEG restart marker is missing.");
            marker = 0xFF00 | ReadMarkerSuffix();
        }
        if (marker != expected) throw new InvalidDataException("JPEG restart markers are out of sequence.");
        _bits = 0;
        _count = 0;
        _markerValue = 0;
    }

    public void CheckEnd()
    {
        if (_offset != _data.Length || _count >= 8 || _markerValue != 0)
            throw new InvalidDataException("JPEG has extra entropy data after a scan.");
    }

    private byte ReadMarkerSuffix()
    {
        while (_offset < _data.Length && _data[_offset] == 0xFF) _offset++;
        if (_offset >= _data.Length) throw new InvalidDataException("JPEG entropy data is truncated after 0xFF.");
        return _data[_offset++];
    }
}
