using System.Runtime.InteropServices;
using Square.Graphics;

namespace Square.Platform.Win32;

internal sealed unsafe class Win32DibSoftwareRenderSurface : ISoftwareRenderSurface
{
    private readonly Action<IReadOnlyList<Rect>?> _present;
    private IntPtr _memoryDc;
    private IntPtr _bitmap;
    private IntPtr _previousBitmap;
    private IntPtr _bits;
    private int _width;
    private int _height;
    private int _stride;
    private bool _disposed;

    public Win32DibSoftwareRenderSurface(int width, int height, Action<IReadOnlyList<Rect>?> present)
    {
        _present = present;
        Resize(width, height);
    }

    internal IntPtr MemoryDc => _memoryDc;
    public int Width => _width;
    public int Height => _height;
    public int Stride => _stride;

    public Span<byte> GetRowSpan(int y)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)y >= (uint)_height) throw new ArgumentOutOfRangeException(nameof(y));
        return new Span<byte>((void*)IntPtr.Add(_bits, y * _stride), _stride);
    }

    public void Resize(int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (_width == width && _height == height) return;

        var bitmapInfo = new Win32Api.BITMAPINFO
        {
            bmiHeader = new Win32Api.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Win32Api.BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = Win32Api.BI_RGB,
                biSizeImage = checked((uint)(width * height * 4))
            }
        };
        var memoryDc = Win32Api.CreateCompatibleDC(IntPtr.Zero);
        if (memoryDc == IntPtr.Zero)
            throw new InvalidOperationException("CreateCompatibleDC failed.");
        var bitmap = Win32Api.CreateDIBSection(
            memoryDc, ref bitmapInfo, Win32Api.DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
        if (bitmap == IntPtr.Zero || bits == IntPtr.Zero)
        {
            Win32Api.DeleteDC(memoryDc);
            throw new InvalidOperationException("CreateDIBSection failed.");
        }
        var previousBitmap = Win32Api.SelectObject(memoryDc, bitmap);
        if (previousBitmap == IntPtr.Zero || previousBitmap == new IntPtr(-1))
        {
            Win32Api.DeleteObject(bitmap);
            Win32Api.DeleteDC(memoryDc);
            throw new InvalidOperationException("SelectObject failed for DIB section.");
        }

        if (_memoryDc != IntPtr.Zero && _width > 0 && _height > 0)
        {
            Win32Api.StretchBlt(
                memoryDc, 0, 0, width, height,
                _memoryDc, 0, 0, _width, _height,
                Win32Api.SRCCOPY);
            Win32Api.GdiFlush(); // Finish the GDI copy before exposing the new shared bits to the CPU.
        }

        ReleaseResources();
        _memoryDc = memoryDc;
        _bitmap = bitmap;
        _previousBitmap = previousBitmap;
        _bits = bits;
        _width = width;
        _height = height;
        _stride = width * 4;
    }

    public void Present(IReadOnlyList<Rect>? dirtyRects) => _present(dirtyRects);

    private void ReleaseResources()
    {
        if (_memoryDc != IntPtr.Zero)
        {
            if (_previousBitmap != IntPtr.Zero)
                Win32Api.SelectObject(_memoryDc, _previousBitmap);
            if (_bitmap != IntPtr.Zero)
                Win32Api.DeleteObject(_bitmap);
            Win32Api.DeleteDC(_memoryDc);
        }
        _memoryDc = IntPtr.Zero;
        _bitmap = IntPtr.Zero;
        _previousBitmap = IntPtr.Zero;
        _bits = IntPtr.Zero;
        _width = 0;
        _height = 0;
        _stride = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseResources();
    }
}
