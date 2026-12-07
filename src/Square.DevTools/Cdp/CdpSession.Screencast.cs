using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Square.Graphics;
using Square.Graphics.Codecs;
using Square.Hosting;
using Square.Platform;
using StbImageWriteSharp;

namespace Square.DevTools;

internal sealed partial class CdpSession
{
    private Screencast? _screencast;
    private int _lastCastId;

    private async Task StartScreencastAsync(int id, JsonElement args, CancellationToken token)
    {
        var format = OptionalString(args, "format") ?? "png";
        if (format is not ("png" or "jpeg")) throw new CdpRequestException(-32602, "Expected png or jpeg.");
        var cast = new Screencast(this, format, OptionalInt(args, "quality", 80, 0, 100),
            OptionalInt(args, "maxWidth", 0), OptionalInt(args, "maxHeight", 0), OptionalInt(args, "everyNthFrame", 1, 1));
        await StopScreencastAsync();
        _screencast = cast;
        await SendEmptyResultAsync(id, token);
        cast.Start();
    }

    private async Task StopScreencastAsync()
    {
        if (_screencast is not { } cast) return;
        _screencast = null;
        await cast.StopAsync();
    }

    private sealed class Screencast(CdpSession session, string format, int quality, int maxWidth, int maxHeight, int every)
    {
        private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true, AllowSynchronousContinuations = false
        });
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(session._sessionShutdown.Token);
        private Task _worker = Task.CompletedTask;
        private int _awaitingAck;
        private readonly long _hoverOwner = Interlocked.Increment(ref _nextOwnerId);
        private volatile int _hoverCandidate;
        private int _lastAcknowledgedFrame;
        private int _queriedAtFrame;
        private int _framesWithoutQuery;
        private int _highlightedNode;
        private AppWindow Window => session._window;
        private void Wake() => _wake.Writer.TryWrite(true);
        private void StateChanged(AppWindowState state) => Wake();

        public void Start()
        {
            Window.FramePresented += Wake;
            Window.StateChanged += StateChanged;
            _worker = Task.Run(RunAsync);
            Wake(); // An idle window already has a presented frame.
        }

        // Chrome's screencast highlighter queries the hovered node's box after each
        // decoded frame. A single geometry read (e.g. the Styles pane) is not a hover.
        // All hover transitions and acknowledgements run under the session state gate.
        public async Task ObserveBoxAsync(int debugId, CancellationToken token)
        {
            if (_hoverCandidate == debugId && _queriedAtFrame != _lastAcknowledgedFrame && _highlightedNode != debugId)
            {
                if (await Window.SetInspectorHighlightAsync(debugId, DefaultHighlightOptions, _hoverOwner, token).WaitAsync(token))
                    _highlightedNode = debugId;
            }
            _hoverCandidate = debugId;
            _queriedAtFrame = _lastAcknowledgedFrame;
            _framesWithoutQuery = 0;
            Wake();
        }

        public void ResetHover()
        {
            _hoverCandidate = 0;
            if (_highlightedNode == 0) return;
            _highlightedNode = 0;
            Window.ReleaseInspectorSession(_hoverOwner);
        }

        public void Ack(int frame)
        {
            if (Interlocked.CompareExchange(ref _awaitingAck, 0, frame) != frame) return;
            _lastAcknowledgedFrame = frame;
            // Chrome acknowledges on receipt, before decoding and querying the box.
            // Allow one intervening decode before treating silence as a mouse leave.
            if (_hoverCandidate != 0 && ++_framesWithoutQuery >= 3) ResetHover();
            Wake();
        }

        public async Task StopAsync()
        {
            ResetHover();
            Window.FramePresented -= Wake;
            Window.StateChanged -= StateChanged;
            _stop.Cancel();
            try { await _worker; }
            finally { _stop.Dispose(); }
        }

        private async Task RunAsync()
        {
            var token = _stop.Token;
            long lastFrame = -1, lastSent = 0;
            Size lastSize = default;
            ArraySegment<byte> encodedFrame = default;
            bool? lastVisible = null;
            try
            {
                await foreach (var _ in _wake.Reader.ReadAllAsync(token))
                {
                    token.ThrowIfCancellationRequested();
                    var visible = !Window.IsClosed && Window.State != AppWindowState.Minimized;
                    if (lastVisible != visible)
                    {
                        await SendAsync("Page.screencastVisibilityChanged", w => w.WriteBoolean("visible", visible), token);
                        lastVisible = visible;
                        lastFrame = -1;
                    }
                    if (!visible || Volatile.Read(ref _awaitingAck) != 0 || Window.PresentedFrameNumber == 0) continue;
                    bool HasNewFrame() => lastFrame < 0 || Window.ClientSize != lastSize || Window.PresentedFrameNumber - lastFrame >= every;
                    if (!HasNewFrame() && _hoverCandidate == 0) continue;

                    var delay = TimeSpan.FromSeconds(1d / 15) - Stopwatch.GetElapsedTime(lastSent);
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, token);
                    if (HasNewFrame())
                    {
                        var frame = await Window.CapturePresentedFrameAsync(token, _hoverOwner).WaitAsync(token);
                        if (frame == null) continue;
                        using var image = frame.Image;
                        using var encoded = EncodeFrame(image, format, quality, maxWidth, maxHeight);
                        encodedFrame = new(encoded.GetBuffer(), 0, (int)encoded.Length);
                        lastFrame = frame.Number;
                        lastSize = frame.Viewport;
                    }
                    else if (_hoverCandidate == 0) continue;

                    // On a stationary scene, replay the encoded frame only while checking
                    // hover. This lets Chrome report a held hover without redrawing the app.
                    var frameId = session._lastCastId = session._lastCastId == int.MaxValue ? 1 : session._lastCastId + 1;
                    Volatile.Write(ref _awaitingAck, frameId);
                    await SendAsync("Page.screencastFrame", writer =>
                    {
                        writer.WriteBase64String("data", encodedFrame.AsSpan());
                        writer.WriteStartObject("metadata");
                        writer.WriteNumber("offsetTop", 0);
                        writer.WriteNumber("pageScaleFactor", 1);
                        writer.WriteNumber("deviceWidth", lastSize.Width);
                        writer.WriteNumber("deviceHeight", lastSize.Height);
                        writer.WriteNumber("scrollOffsetX", 0);
                        writer.WriteNumber("scrollOffsetY", 0);
                        writer.WriteEndObject();
                        writer.WriteNumber("sessionId", frameId);
                    }, token);
                    lastSent = Stopwatch.GetTimestamp();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception) { session.CancelSession(); }
        }

        private async Task SendAsync(string method, Action<Utf8JsonWriter> write, CancellationToken token)
        {
            await session._stateGate.WaitAsync(token);
            try { await session.SendEventAsync(method, write, token); }
            finally { session._stateGate.Release(); }
        }
    }

    private static MemoryStream EncodeFrame(Bitmap source, string format, int quality, int maxWidth, int maxHeight)
    {
        var scale = Math.Min(1d, Math.Min(maxWidth > 0 ? (double)maxWidth / source.Width : 1d,
            maxHeight > 0 ? (double)maxHeight / source.Height : 1d));
        using var scaled = scale < 1 ? ScaleFrame(source, Math.Max(1, (int)Math.Round(source.Width * scale)),
            Math.Max(1, (int)Math.Round(source.Height * scale))) : null;
        var image = scaled ?? source;
        var output = new MemoryStream();
        if (format == "png") BitmapPngEncoder.Save(image, output);
        else
        {
            var pixels = image.Pixels;
            for (var i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
            new ImageWriter().WriteJpg(pixels, image.Width, image.Height, ColorComponents.RedGreenBlueAlpha, output, Math.Max(1, quality));
        }
        return output;
    }

    private static Bitmap ScaleFrame(Bitmap source, int width, int height)
    {
        var result = new Bitmap(width, height);
        for (var y = 0; y < height; y++)
        {
            var sy = (y + 0.5) * source.Height / height - 0.5;
            var y0 = (int)sy;
            var upper = source.GetRow(y0);
            var lower = source.GetRow(Math.Min(y0 + 1, source.Height - 1));
            var row = result.GetRow(y);
            for (var x = 0; x < width; x++)
            {
                var sx = (x + 0.5) * source.Width / width - 0.5;
                var x0 = (int)sx;
                var left = x0 * 4;
                var right = Math.Min(x0 + 1, source.Width - 1) * 4;
                for (var c = 0; c < 4; c++)
                {
                    var top = double.Lerp(upper[left + c], upper[right + c], sx - x0);
                    var bottom = double.Lerp(lower[left + c], lower[right + c], sx - x0);
                    row[x * 4 + c] = (byte)Math.Round(double.Lerp(top, bottom, sy - y0));
                }
            }
        }
        return result;
    }
}
