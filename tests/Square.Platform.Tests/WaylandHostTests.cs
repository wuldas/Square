#if PLATFORM_WAYLAND
using System.Runtime.InteropServices;
using Square.Backends;
using Square.Graphics;
using Square.Platform.Wayland;
using Xunit;

namespace Square.Platform.Tests;

public class WaylandHostTests
{
    [Theory]
    [InlineData('v', 86)]
    [InlineData('4', 52)]
    [InlineData(127, 46)]
    [InlineData(0x40000050, 37)] // Left
    [InlineData(0x40000045, 123)] // F12
    [InlineData(0x400000E4, 17)] // Right Ctrl
    [InlineData(0x00e9, 0)] // delivered through SDL_TEXTINPUT
    public void ConvertsLayoutKeyToSquareVirtualKey(int key, int expected) =>
        Assert.Equal(expected, WaylandHost.ToVirtualKey(key));

    [Fact]
    public void MapsBothSidesOfKeyboardModifiers()
    {
        Assert.Equal(KeyModifiers.Control | KeyModifiers.Shift, WaylandHost.ToModifiers(0x0081));
        Assert.Equal(KeyModifiers.Alt | KeyModifiers.Shift, WaylandHost.ToModifiers(0x0202));
    }

    [Theory]
    [InlineData(0u, 30, -120)]
    [InlineData(1u, -30, 120)]
    public void MapsPreciseWheelAtLogicalPointerPosition(uint direction, int deltaX, int deltaY)
    {
        var wheel = WaylandHost.ToWheelInput(new Sdl.Event
        {
            WheelMouseX = 20, WheelMouseY = 35, WheelX = 0.25f, WheelY = 1, WheelDirection = direction
        });
        Assert.Equal(new Point(20, 35), wheel.Position);
        Assert.Equal(deltaX, wheel.DeltaX);
        Assert.Equal(deltaY, wheel.DeltaY);
        Assert.True(wheel.IsPrecise);
    }

    [WaylandSessionFact]
    public void RoutesWindowInputFromTheNativeQueue()
    {
        using var host = (WaylandHost)new WaylandPlatformFactory().CreateHost(new PlatformHostCreateInfo
        {
            Title = "Square Wayland input", Width = 160, Height = 120
        });
        host.Show();
        var keys = new List<(int, KeyAction, KeyModifiers)>();
        var clicks = new List<(Point, MouseButton)>();
        var text = new List<string>();
        host.KeyEvent += (key, action) => keys.Add((key, action, host.Modifiers));
        host.TextInput += text.Add;
        host.MouseEvent += (point, action, button) =>
        {
            if (action == MouseAction.Down) clicks.Add((point, button));
        };

        var keyEvent = new Sdl.Event { Type = Sdl.EventType.KeyDown, WindowId = host.WindowId, KeyCode = 'v', KeyModifiers = 0x40 };
        Push(keyEvent);
        keyEvent.Type = Sdl.EventType.KeyUp;
        Push(keyEvent);
        var commit = new Sdl.Event { Type = Sdl.EventType.TextInput, WindowId = host.WindowId };
        // SDL_TextInputEvent.text follows the three uint32 header fields.
        "输入🙂\0"u8.CopyTo(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref commit, 1))[12..]);
        Push(commit);
        Push(new Sdl.Event { Type = Sdl.EventType.MouseButtonDown, WindowId = host.WindowId, Button = 3, MouseX = 21, MouseY = 31 });
        Push(new Sdl.Event { Type = Sdl.EventType.Window, WindowId = host.WindowId, WindowAction = Sdl.WindowEvent.Close });
        host.PumpEvents();

        Assert.Contains((86, KeyAction.Down, KeyModifiers.Control), keys);
        Assert.Contains((86, KeyAction.Up, KeyModifiers.Control), keys);
        Assert.Contains("输入🙂", text);
        Assert.Contains((new Point(21, 31), MouseButton.Right), clicks);

        static void Push(Sdl.Event e) => Assert.Equal(1, Sdl.SDL_PushEvent(ref e));
    }

    [WaylandSessionFact]
    public void SoftwareWindowPresentsWakesAndCanCancelClose()
    {
        BackendRegistration.RegisterDefaults();
        using var host = new WaylandPlatformFactory().CreateHost(new PlatformHostCreateInfo
        {
            Title = "Square Wayland test", Width = 160, Height = 120
        });
        host.Show();
        using var context = host.CreateRenderContext();
        Assert.Same(context, host.CreateRenderContext());
        context.Clear(Color.Red);
        context.Present();
        Assert.Equal(host.ClientSize, context.CanvasSize);
        Assert.Equal(host.DpiScale, context.DpiScale);

        var closes = 0;
        ((IPlatformCloseRequestSource)host).Closing += (_, e) => e.Cancel = ++closes == 1;
        host.Close();
        Assert.True(host.IsRunning);

        // Only the background wake should advance the frame before this watchdog expires.
        using var waiting = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(10);
        host.FrameDelayQuery = () => { waiting.Set(); return timeout; };
        var thread = new Thread(() => { waiting.Wait(); host.Wake(); });
        thread.Start();
        host.Tick += host.Close;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        host.PumpEvents();
        thread.Join();
        Assert.True(clock.Elapsed < timeout);
        Assert.Equal(2, closes);
        Assert.False(host.IsRunning);
    }

    private sealed class WaylandSessionFactAttribute : FactAttribute
    {
        public WaylandSessionFactAttribute()
        {
            if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) &&
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_SOCKET")))
                Skip = "Requires a running Wayland compositor.";
        }
    }
}
#endif
