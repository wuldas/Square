using System.Buffers;
using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Square.Text.Glyph;

/// <summary>A read-only view of an installed Windows font. The file can be replaced while this face is in use.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class MappedFontFile : MemoryManager<byte>
{
    private readonly FileStream _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly SafeMemoryMappedViewHandle _handle;
    private readonly int _length;

    private MappedFontFile(FileStream file, MemoryMappedViewAccessor view, int length)
    {
        _file = file;
        _view = view;
        _handle = view.SafeMemoryMappedViewHandle;
        _length = length;
    }

    internal static MappedFontFile? TryOpen(string path)
    {
        FileStream? file = null;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var length = file.Length;
            if (length < 12 || length > Array.MaxLength) return null;
            using var map = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read,
                HandleInheritability.None, leaveOpen: true);
            var view = map.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
            var result = new MappedFontFile(file, view, (int)length);
            file = null; // The view and its read lock share a lifetime.
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
        finally { file?.Dispose(); }
    }

    public override Span<byte> GetSpan()
    {
        ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
        // All views start at file offset zero. This internal memory is exposed only as ReadOnlyMemory.
        return new Span<byte>((void*)_handle.DangerousGetHandle(), _length);
    }

    public override MemoryHandle Pin(int elementIndex = 0)
    {
        if ((uint)elementIndex > (uint)_length) throw new ArgumentOutOfRangeException(nameof(elementIndex));
        byte* pointer = null;
        _handle.AcquirePointer(ref pointer);
        return new MemoryHandle(pointer + elementIndex, pinnable: this);
    }

    public override void Unpin() => _handle.ReleasePointer();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _view.Dispose();
            _file.Dispose();
        }
    }
}
