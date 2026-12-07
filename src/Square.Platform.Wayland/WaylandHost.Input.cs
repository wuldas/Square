using System.Runtime.InteropServices;
using System.Text;
using Square.Graphics;

namespace Square.Platform.Wayland;

internal sealed unsafe partial class WaylandHost
{
    private nint _nativeCursor;
    private CursorKind _cursor;
    public CursorKind Cursor
    {
        get => _cursor;
        set
        {
            if (_cursor == value) return;
            var cursor = Sdl.SDL_CreateSystemCursor(value switch
            {
                CursorKind.Text => 1, CursorKind.Hand => 11,
                CursorKind.ResizeHorizontal => 7, CursorKind.ResizeVertical => 8, _ => 0
            });
            if (cursor == 0) return;
            Sdl.SDL_SetCursor(cursor);
            if (_nativeCursor != 0) Sdl.SDL_FreeCursor(_nativeCursor);
            _nativeCursor = cursor;
            _cursor = value;
        }
    }

    public KeyModifiers Modifiers { get; private set; }
    public event Action<Point, MouseAction, MouseButton>? MouseEvent;
    public event Action<WheelInput>? WheelEvent;
    public event Action<int, KeyAction>? KeyEvent;
    public event Action<string>? TextInput;

    private void Dispatch(Sdl.Event e)
    {
        if (e.Type == Sdl.EventType.Quit)
        {
            Close();
            return;
        }
        if (e.WindowId != WindowId) return;
        switch (e.Type)
        {
            case Sdl.EventType.Window:
                HandleWindowEvent(e.WindowAction);
                break;
            case Sdl.EventType.MouseMotion:
                MouseEvent?.Invoke(new Point(e.MouseX, e.MouseY), MouseAction.Move, MouseButton.None);
                break;
            case Sdl.EventType.MouseButtonDown:
            case Sdl.EventType.MouseButtonUp:
                var button = e.Button switch { 1 => MouseButton.Left, 2 => MouseButton.Middle, 3 => MouseButton.Right, _ => MouseButton.None };
                if (button != MouseButton.None)
                    MouseEvent?.Invoke(new Point(e.MouseX, e.MouseY), e.Type == Sdl.EventType.MouseButtonDown ? MouseAction.Down : MouseAction.Up, button);
                break;
            case Sdl.EventType.MouseWheel:
                WheelEvent?.Invoke(ToWheelInput(e));
                break;
            case Sdl.EventType.KeyDown:
            case Sdl.EventType.KeyUp:
                Modifiers = ToModifiers(e.KeyModifiers);
                var key = ToVirtualKey(e.KeyCode);
                if (key != 0) KeyEvent?.Invoke(key, e.Type == Sdl.EventType.KeyDown ? KeyAction.Down : KeyAction.Up);
                break;
            case Sdl.EventType.TextInput:
                var bytes = new ReadOnlySpan<byte>(e.Text, 32);
                var terminator = bytes.IndexOf((byte)0);
                var text = Encoding.UTF8.GetString(terminator >= 0 ? bytes[..terminator] : bytes);
                if (text.Length > 0) TextInput?.Invoke(text);
                break;
        }
    }

    internal static KeyModifiers ToModifiers(ushort modifiers)
    {
        var result = KeyModifiers.None;
        if ((modifiers & 0x0003) != 0) result |= KeyModifiers.Shift;
        if ((modifiers & 0x00c0) != 0) result |= KeyModifiers.Control;
        if ((modifiers & 0x0300) != 0) result |= KeyModifiers.Alt;
        return result;
    }

    internal static int ToVirtualKey(int key)
    {
        // SDL uses the layout's character for printable keys and a tagged USB scancode for special keys.
        const int scancodeMask = 1 << 30;
        if ((key & scancodeMask) == 0)
            return key switch
            {
                >= 'a' and <= 'z' => key - 'a' + 'A',
                >= '0' and <= '9' or 8 or 9 or 13 or 27 or 32 => key,
                127 => 46, _ => 0
            };
        var scancode = key & ~scancodeMask;
        return scancode switch
        {
            >= 58 and <= 69 => 112 + scancode - 58, // F1..F12
            73 => 45, 74 => 36, 75 => 33, 77 => 35, 78 => 34, // Insert, Home, PgUp, End, PgDn
            79 => 39, 80 => 37, 81 => 40, 82 => 38, // Right, Left, Down, Up
            88 => 13, // keypad Enter
            224 or 228 => 17, 225 or 229 => 16, 226 or 230 => 18, // Ctrl, Shift, Alt
            _ => 0
        };
    }

    internal static WheelInput ToWheelInput(Sdl.Event e)
    {
        var unit = e.WheelDirection == 1 ? -120f : 120f;
        var precise = e.WheelX != MathF.Truncate(e.WheelX) || e.WheelY != MathF.Truncate(e.WheelY);
        return new WheelInput(new Point(e.WheelMouseX, e.WheelMouseY), e.WheelX * unit, -e.WheelY * unit, precise);
    }

    public void SetTextInputRect(Rect rect) => Sdl.SDL_SetTextInputRect(new Sdl.Rect
    {
        X = (int)MathF.Floor(rect.X), Y = (int)MathF.Floor(rect.Y),
        Width = Math.Max(1, (int)MathF.Ceiling(rect.Width)), Height = Math.Max(1, (int)MathF.Ceiling(rect.Height))
    });

    public string GetClipboardText()
    {
        var text = Sdl.SDL_GetClipboardText();
        try { return Marshal.PtrToStringUTF8(text) ?? string.Empty; }
        finally { Sdl.SDL_free(text); }
    }

    public void SetClipboardText(string text)
    {
        if (Sdl.SDL_SetClipboardText(text) < 0) throw Sdl.Error("SDL_SetClipboardText");
    }
}
