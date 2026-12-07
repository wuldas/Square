using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Square.Hosting;
using Xunit;

namespace Square.DevTools.Tests;

public sealed class CdpTransportTests
{
    [Fact]
    public async Task FirstFrameAfterIdleIsTheCdpReplyThatChromeExpects()
    {
        await using var server = DevToolsServer.Start(new AppWindow("idle transport"), new() { AllowChromeInspect = true });
        using var http = new HttpClient();
        using var upgrade = new HttpRequestMessage(HttpMethod.Get, $"{server.BaseAddress}/devtools/page/{server.TargetId}");
        upgrade.Headers.Connection.Add("Upgrade");
        upgrade.Headers.Upgrade.ParseAdd("websocket");
        upgrade.Headers.Add("Sec-WebSocket-Version", "13");
        upgrade.Headers.Add("Sec-WebSocket-Key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
        using var response = await http.SendAsync(upgrade, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.SwitchingProtocols, response.StatusCode);
        using var stream = await response.Content.ReadAsStreamAsync();
        using var client = WebSocket.CreateFromStream(stream, isServer: false, subProtocol: null, keepAliveInterval: TimeSpan.Zero);

        await Task.Delay(WebSocket.DefaultKeepAliveInterval + TimeSpan.FromSeconds(2));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.SendAsync("""{"id":1,"method":"Page.enable"}"""u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, deadline.Token);
        // Read the wire header directly. ClientWebSocket.ReceiveAsync would silently consume a Pong.
        var header = new byte[2];
        await stream.ReadExactlyAsync(header, deadline.Token);
        Assert.Equal(0x81, header[0]); // Final text frame.
        Assert.InRange(header[1], (byte)1, (byte)125); // A small, unmasked server reply.
        var payload = new byte[header[1]];
        await stream.ReadExactlyAsync(payload, deadline.Token);
        using var reply = JsonDocument.Parse(payload);
        Assert.Equal(1, reply.RootElement.GetProperty("id").GetInt32());
        Assert.True(reply.RootElement.TryGetProperty("result", out _));
    }

    [Fact]
    public async Task InvalidJsonAndInvalidEnvelopeDoNotEndConnection()
    {
        await using var server = DevToolsServer.Start(new AppWindow("transport"), new() { AllowChromeInspect = true });
        using var connection = new CdpConnection();
        await connection.ConnectAsync(server);
        await connection.SendAsync("{broken");
        using var malformed = await connection.ReceiveResponseAsync(0);
        Assert.Equal(-32700, malformed.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("Invalid JSON.", malformed.RootElement.GetProperty("error").GetProperty("message").GetString());
        await connection.SendAsync("{\"id\":\"not-a-number\",\"method\":7}");
        using var envelope = await connection.ReceiveResponseAsync(0);
        Assert.Equal(-32600, envelope.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        using var valid = await connection.RequestAsync("Page.enable");
        Assert.True(valid.RootElement.TryGetProperty("result", out _));
    }

    [Fact]
    public async Task FragmentedUtf8UnknownCommandAndPeerCloseRemainValid()
    {
        await using var server = DevToolsServer.Start(new AppWindow("transport"), new() { AllowChromeInspect = true });
        using var connection = new CdpConnection();
        await connection.ConnectAsync(server, "devtools://devtools");
        var bytes = Encoding.UTF8.GetBytes("{\"id\":41,\"method\":\"missing.方法\"}");
        var split = Array.IndexOf(bytes, (byte)0xe6) + 1;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await connection.Socket.SendAsync(bytes.AsMemory(0, split), WebSocketMessageType.Text, false, deadline.Token);
        await connection.Socket.SendAsync(bytes.AsMemory(split), WebSocketMessageType.Text, true, deadline.Token);
        using var unknown = await connection.ReceiveResponseAsync(41);
        Assert.Equal(-32601, unknown.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains("方法", unknown.RootElement.GetProperty("error").GetProperty("message").GetString());
        using var valid = await connection.RequestAsync("Page.enable");
        Assert.True(valid.RootElement.TryGetProperty("result", out _));
        await connection.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", deadline.Token);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, connection.Socket.CloseStatus);
    }

    [Fact]
    public async Task BinaryMessagesCloseWithInvalidMessageType()
    {
        await using var server = DevToolsServer.Start(new AppWindow("transport"), new() { AllowChromeInspect = true });
        using var connection = new CdpConnection();
        await connection.ConnectAsync(server);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await connection.Socket.SendAsync(new byte[] { 1 }, WebSocketMessageType.Binary, true, deadline.Token);
        var result = await connection.Socket.ReceiveAsync(new byte[256], deadline.Token);
        Assert.Equal(WebSocketMessageType.Close, result.MessageType);
        Assert.Equal(WebSocketCloseStatus.InvalidMessageType, result.CloseStatus);
    }

    [Fact]
    public async Task ShutdownWithOpenConnectionFinishesWithoutPeerClose()
    {
        var window = new AppWindow("transport");
        await using var server = DevToolsServer.Start(window, new() { AllowChromeInspect = true });
        using var connection = new CdpConnection();
        await connection.ConnectAsync(server);
        using var valid = await connection.RequestAsync("Page.enable");
        await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await using var restarted = DevToolsServer.Start(new AppWindow("restarted"),
            new() { Port = server.Port, AllowChromeInspect = true });
        using var client = new HttpClient
        {
            BaseAddress = new Uri(restarted.BaseAddress),
            Timeout = TimeSpan.FromSeconds(5)
        };
        using var discovery = JsonDocument.Parse(await client.GetStringAsync("/json/list"));
        Assert.Equal(restarted.TargetId, discovery.RootElement[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task WebOriginsAreRejectedAndRepeatedNativeConnectionsClose()
    {
        await using var server = DevToolsServer.Start(new AppWindow("transport"), new() { AllowChromeInspect = true });
        using (var forbidden = new CdpConnection())
        {
            var error = await Assert.ThrowsAsync<WebSocketException>(() => forbidden.ConnectAsync(server, "https://example.com"));
            Assert.Contains("403", error.Message);
        }
        for (var i = 0; i < 8; i++)
        {
            using var connection = new CdpConnection();
            await connection.ConnectAsync(server);
            using var response = await connection.RequestAsync("Page.enable");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await connection.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", deadline.Token);
            Assert.Equal(WebSocketCloseStatus.NormalClosure, connection.Socket.CloseStatus);
        }
    }
}
