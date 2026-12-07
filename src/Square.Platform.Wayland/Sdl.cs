using System.Runtime.InteropServices;

namespace Square.Platform.Wayland;

// System SDL 2.26+ ABI. SDL_events.h:208-325 defines these views of the same SDL_Event union.
internal static unsafe partial class Sdl
{
    private const string Library = "libSDL2-2.0.so.0";
    internal const uint WindowHidden = 0x8, WindowBorderless = 0x10, WindowResizable = 0x20;
    internal const uint WindowHighDpi = 0x2000, WindowVulkan = 0x10000000;
    internal const int WindowPosUndefined = 0x1fff0000;

    internal enum EventType : uint
    {
        Quit = 0x100, Window = 0x200, KeyDown = 0x300, KeyUp, TextInput = 0x303,
        MouseMotion = 0x400, MouseButtonDown, MouseButtonUp, MouseWheel
    }

    internal enum WindowEvent : byte
    {
        Exposed = 3, SizeChanged = 6, Minimized, Maximized, Restored,
        FocusLost = 13, Close, DisplayChanged = 18
    }

    [StructLayout(LayoutKind.Explicit, Size = 56)]
    internal struct Event
    {
        [FieldOffset(0)] internal EventType Type;
        [FieldOffset(8)] internal uint WindowId;
        [FieldOffset(12)] internal WindowEvent WindowAction;
        [FieldOffset(12)] internal fixed byte Text[32];
        [FieldOffset(20)] internal int KeyCode;
        [FieldOffset(24)] internal ushort KeyModifiers;
        [FieldOffset(16)] internal byte Button;
        [FieldOffset(20)] internal int MouseX;
        [FieldOffset(24)] internal int MouseY;
        [FieldOffset(24)] internal uint WheelDirection;
        [FieldOffset(28)] internal float WheelX;
        [FieldOffset(32)] internal float WheelY;
        [FieldOffset(36)] internal int WheelMouseX;
        [FieldOffset(40)] internal int WheelMouseY;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Point { internal int X, Y; }

    internal enum HitTestResult
    {
        Normal, Draggable, TopLeft, Top, TopRight, Right, BottomRight, Bottom, BottomLeft, Left
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect { internal int X, Y, Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Version { internal byte Major, Minor, Patch; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DisplayMode
    {
        internal uint Format;
        internal int Width, Height, RefreshRate;
        internal nint DriverData;
    }

    // SDL_syswm.h:295 and :348. The native union is always 64 bytes, including on 32-bit Linux.
    [StructLayout(LayoutKind.Sequential, Size = 72)]
    internal struct WindowManagerInfo
    {
        internal Version Version;
        internal int Subsystem;
        internal nint Display, Surface;
    }

    internal static InvalidOperationException Error(string operation) =>
        new($"{operation}: {Marshal.PtrToStringUTF8(SDL_GetError())}");

    [LibraryImport(Library)] private static partial nint SDL_GetError();
    [LibraryImport(Library)] internal static partial void SDL_GetVersion(out Version version);
    [LibraryImport(Library)] internal static partial nint SDL_GetCurrentVideoDriver();
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int SDL_VideoInit(string driver);
    [LibraryImport(Library)] internal static partial void SDL_VideoQuit();
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int SDL_SetHint(string name, string value);
    [LibraryImport(Library)] internal static partial byte SDL_EventState(uint type, int state);
    [LibraryImport(Library)] internal static partial uint SDL_RegisterEvents(int count);
    [LibraryImport(Library)] internal static partial int SDL_PushEvent(ref Event e);
    [LibraryImport(Library)] internal static partial int SDL_PollEvent(out Event e);
    [LibraryImport(Library)] internal static partial int SDL_WaitEventTimeout(out Event e, int timeout);

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint SDL_CreateWindow(string title, int x, int y, int width, int height, uint flags);
    [LibraryImport(Library)] internal static partial void SDL_DestroyWindow(nint window);
    [LibraryImport(Library)] internal static partial uint SDL_GetWindowID(nint window);
    [LibraryImport(Library)] internal static partial void SDL_GetWindowSize(nint window, out int width, out int height);
    [LibraryImport(Library)] internal static partial void SDL_GetWindowSizeInPixels(nint window, out int width, out int height);
    [LibraryImport(Library)] internal static partial int SDL_GetWindowDisplayIndex(nint window);
    [LibraryImport(Library)] internal static partial int SDL_GetCurrentDisplayMode(int displayIndex, out DisplayMode mode);
    [LibraryImport(Library)] internal static partial int SDL_GetWindowWMInfo(nint window, ref WindowManagerInfo info);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void SDL_SetWindowTitle(nint window, string title);
    [LibraryImport(Library)] internal static partial void SDL_ShowWindow(nint window);
    [LibraryImport(Library)] internal static partial void SDL_HideWindow(nint window);
    [LibraryImport(Library)] internal static partial void SDL_MinimizeWindow(nint window);
    [LibraryImport(Library)] internal static partial void SDL_MaximizeWindow(nint window);
    [LibraryImport(Library)] internal static partial void SDL_RestoreWindow(nint window);
    [LibraryImport(Library)] internal static partial int SDL_SetWindowHitTest(nint window,
        delegate* unmanaged[Cdecl]<nint, Point*, nint, HitTestResult> callback, nint data);

    [LibraryImport(Library)] internal static partial nint SDL_GetWindowSurface(nint window);
    [LibraryImport(Library)] internal static partial nint SDL_CreateRGBSurfaceWithFormatFrom(
        byte* pixels, int width, int height, int depth, int pitch, uint format);
    [LibraryImport(Library)] internal static partial int SDL_SetSurfaceBlendMode(nint surface, int mode);
    [LibraryImport(Library)] internal static partial int SDL_UpperBlitScaled(nint source, nint sourceRect, nint dest, nint destRect);
    [LibraryImport(Library)] internal static partial int SDL_UpdateWindowSurface(nint window);
    [LibraryImport(Library)] internal static partial void SDL_FreeSurface(nint surface);

    [LibraryImport(Library)] internal static partial void SDL_StartTextInput();
    [LibraryImport(Library)] internal static partial void SDL_SetTextInputRect(in Rect rect);
    [LibraryImport(Library)] internal static partial nint SDL_CreateSystemCursor(int id);
    [LibraryImport(Library)] internal static partial void SDL_SetCursor(nint cursor);
    [LibraryImport(Library)] internal static partial void SDL_FreeCursor(nint cursor);
    [LibraryImport(Library)] internal static partial nint SDL_GetClipboardText();
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int SDL_SetClipboardText(string text);
    [LibraryImport(Library)] internal static partial void SDL_free(nint memory);
}
