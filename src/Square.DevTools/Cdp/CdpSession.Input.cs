using System.Text.Json;
using Square.Graphics;
using Square.Hosting;
using Square.Platform;

namespace Square.DevTools;

internal sealed partial class CdpSession
{
    private bool _suppressKeyChar;

    private static bool Field(JsonElement args, string name, out JsonElement value)
    {
        value = default;
        return args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out value);
    }

    private static string? OptionalString(JsonElement args, string name) => !Field(args, name, out var field) ? null :
        field.ValueKind == JsonValueKind.String ? field.GetString() : throw new CdpRequestException(-32602, $"Expected string '{name}'.");

    private static int OptionalInt(JsonElement args, string name, int fallback, int min = 0, int max = int.MaxValue)
    {
        if (!Field(args, name, out var field)) return fallback;
        if (field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var value) && value >= min && value <= max) return value;
        throw new CdpRequestException(-32602, $"Invalid '{name}'.");
    }

    private async Task DispatchInputAsync(int id, string method, JsonElement args, CancellationToken token)
    {
        if (!_server.AllowChromeInput) throw new CdpRequestException(-32000, "Chrome input is disabled.");
        var bits = OptionalInt(args, "modifiers", 0, 0, 15);
        var modifiers = KeyModifiers.None;
        if ((bits & 1) != 0) modifiers |= KeyModifiers.Alt;
        if ((bits & 2) != 0) modifiers |= KeyModifiers.Control;
        if ((bits & 8) != 0) modifiers |= KeyModifiers.Shift;
        var type = OptionalString(args, "type");
        if (method == "Input.dispatchMouseEvent")
        {
            var point = new Point(ReadFloat(args, "x"), ReadFloat(args, "y"));
            if (type == "mouseWheel")
            {
                var dx = Field(args, "deltaX", out _) ? ReadFloat(args, "deltaX") : 0;
                var dy = Field(args, "deltaY", out _) ? ReadFloat(args, "deltaY") : 0;
                await _window.InjectWheelAsync(new DevToolsWheelInput(point, dx, dy, true, Modifiers: modifiers)).WaitAsync(token);
            }
            else
            {
                var action = type switch
                {
                    "mousePressed" => MouseAction.Down, "mouseReleased" => MouseAction.Up, "mouseMoved" => MouseAction.Move,
                    _ => throw new CdpRequestException(-32602, "Invalid mouse event type.")
                };
                var button = OptionalString(args, "button") switch
                {
                    null or "none" => MouseButton.None, "left" => MouseButton.Left, "middle" => MouseButton.Middle,
                    "right" => MouseButton.Right, _ => throw new CdpRequestException(-32602, "Unsupported mouse button.")
                };
                if (button == MouseButton.None && action != MouseAction.Move) throw new CdpRequestException(-32602, "Expected a mouse button.");
                await _window.InjectPreviewPointerAsync(new(point, action, modifiers, button), _ownerId, token).WaitAsync(token);
            }
        }
        else if (method == "Input.insertText")
        {
            var text = OptionalString(args, "text") ?? throw new CdpRequestException(-32602, "Missing text.");
            await _window.InjectTextAsync(text).WaitAsync(token);
        }
        else
        {
            var text = OptionalString(args, "text");
            var printable = !string.IsNullOrEmpty(text) && !text.Any(char.IsControl) && (bits & 4) == 0 && (bits & 3) != 2;
            switch (type)
            {
                case "char":
                    if (printable && !_suppressKeyChar) await _window.InjectTextAsync(text!).WaitAsync(token);
                    _suppressKeyChar = false;
                    break;
                case "keyUp": case "rawKeyDown": case "keyDown":
                    var code = OptionalInt(args, "windowsVirtualKeyCode", 0);
                    if (code == 0) code = VirtualKey(OptionalString(args, "key"));
                    if (Field(args, "autoRepeat", out var repeat) && repeat.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new CdpRequestException(-32602, "Invalid autoRepeat.");
                    var action = type == "keyUp" ? KeyAction.Up : KeyAction.Down;
                    var accepted = await _window.InjectPreviewKeyAsync(new(code, action, modifiers), repeat.ValueKind == JsonValueKind.True, token).WaitAsync(token);
                    var insert = accepted && printable && type == "keyDown";
                    if (insert) await _window.InjectTextAsync(text!).WaitAsync(token);
                    _suppressKeyChar = action == KeyAction.Down && (!accepted || insert);
                    break;
                default: throw new CdpRequestException(-32602, "Invalid key event type.");
            }
        }
        await SendEmptyResultAsync(id, token);
    }

    private static int VirtualKey(string? key) => key switch
    {
        { Length: 1 } => char.ToUpperInvariant(key[0]), "Backspace" => 8, "Tab" => 9, "Enter" => 13,
        "Escape" => 27, "End" => 35, "Home" => 36, "ArrowLeft" => 37, "ArrowUp" => 38,
        "ArrowRight" => 39, "ArrowDown" => 40, "Delete" => 46, _ => 0
    };
}
