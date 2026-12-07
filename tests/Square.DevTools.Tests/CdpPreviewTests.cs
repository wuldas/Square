using System.Buffers.Binary;
using Square.Controls;
using Xunit;

namespace Square.DevTools.Tests;

public sealed class CdpPreviewTests
{
    [Fact]
    public async Task IdleFirstFrameResizesAndWaitsForTheCurrentAcknowledgement()
    {
        using var host = new InspectionTestHost(w => w.Load(new Button("Preview")), render: true);
        await using var server = DevToolsServer.Start(host.Window, new() { AllowChromeInspect = true });
        using var client = new CdpConnection();
        await client.ConnectAsync(server);
        using var start = await client.RequestAsync("Page.startScreencast", new { format = "png", maxWidth = 80 });
        using var visible = await client.ReceiveEventAsync("Page.screencastVisibilityChanged");
        Assert.True(visible.RootElement.GetProperty("params").GetProperty("visible").GetBoolean());
        using var first = await client.ReceiveEventAsync("Page.screencastFrame");
        var frame = first.RootElement.GetProperty("params");
        var data = frame.GetProperty("data").GetBytesFromBase64();
        Assert.Equal(80, BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16)));
        Assert.Equal(60, BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20)));
        Assert.Equal(320, frame.GetProperty("metadata").GetProperty("deviceWidth").GetInt32());
        var oldId = frame.GetProperty("sessionId").GetInt32();
        using var restart = await client.RequestAsync("Page.startScreencast", new { format = "jpeg", maxHeight = 60 });
        using var jpeg = await client.ReceiveEventAsync("Page.screencastFrame");
        var next = jpeg.RootElement.GetProperty("params");
        Assert.Equal(new byte[] { 0xff, 0xd8 }, next.GetProperty("data").GetBytesFromBase64()[..2]);
        var currentId = next.GetProperty("sessionId").GetInt32();
        Assert.NotEqual(oldId, currentId);
        await host.InvokeAsync(host.Window.NotifyFramePresented);
        using var stale = await client.RequestAsync("Page.screencastFrameAck", new { sessionId = oldId });
        using var ack = await client.RequestAsync("Page.screencastFrameAck", new { sessionId = currentId });
        Assert.False(client.HasBufferedEvent("Page.screencastFrame"));
        using var update = await client.ReceiveEventAsync("Page.screencastFrame");
        using var stop = await client.RequestAsync("Page.stopScreencast");
        Assert.True(stop.RootElement.TryGetProperty("result", out _));
    }

    [Fact]
    public async Task PreviewInputIsOptInAndAFirstHitPublishesOnlyMissingAncestors()
    {
        var button = new Button("Hit");
        using var host = new InspectionTestHost(w => w.Load(button), render: true);
        await using var server = DevToolsServer.Start(host.Window, new() { AllowChromeInspect = true, AllowInputInjection = true });
        using var client = new CdpConnection();
        await client.ConnectAsync(server);
        using var denied = await client.RequestAsync("Input.insertText", new { text = "blocked" });
        Assert.Equal(-32000, denied.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        using var doc = await client.RequestAsync("DOM.getDocument", new { depth = 1 });
        var point = new { x = button.Geometry.X + 5, y = button.Geometry.Y + 5 };
        using var hit = await client.RequestAsync("DOM.getNodeForLocation", point);
        var id = hit.RootElement.GetProperty("result").GetProperty("nodeId").GetInt32();
        Assert.True(id > 0);
        var parents = client.TakeBufferedEvents("DOM.setChildNodes");
        Assert.NotEmpty(parents);
        foreach (var parent in parents) parent.Dispose();
        using var again = await client.RequestAsync("DOM.getNodeForLocation", point);
        Assert.Equal(id, again.RootElement.GetProperty("result").GetProperty("nodeId").GetInt32());
        Assert.False(client.HasBufferedEvent("DOM.setChildNodes"));
    }
}
