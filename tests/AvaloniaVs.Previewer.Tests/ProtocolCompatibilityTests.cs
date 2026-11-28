using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using AvaloniaVs.Previewer.Protocol;
using Xunit;
using Ref = Avalonia.Remote.Protocol;

namespace AvaloniaVs.Previewer.Tests;

/// <summary>
/// Talks to Avalonia's own transport implementation (the one the designer host uses) over a real socket,
/// to prove our BSON framing is wire-compatible in both directions.
/// </summary>
public class ProtocolCompatibilityTests
{
    private sealed class Pair : IAsyncDisposable
    {
        public TcpClient Client;
        public Ref.IAvaloniaRemoteTransportConnection Remote;
        public MessageStream Ours;
        public readonly BlockingCollection<object> RemoteReceived = new();

        public async ValueTask DisposeAsync()
        {
            Client?.Dispose();
            (Remote as IDisposable)?.Dispose();
            await Task.CompletedTask;
        }
    }

    private static async Task<Pair> ConnectAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accept = listener.AcceptTcpClientAsync();
        var pair = new Pair();
        pair.Remote = await new Ref.BsonTcpTransport().Connect(IPAddress.Loopback, port);
        pair.Remote.OnMessage += (_, m) => pair.RemoteReceived.Add(m);
        pair.Remote.Start();
        pair.Client = await accept;
        listener.Stop();
        pair.Ours = new MessageStream(pair.Client.GetStream());
        return pair;
    }

    private static T Receive<T>(Pair pair)
    {
        Assert.True(pair.RemoteReceived.TryTake(out var m, TimeSpan.FromSeconds(10)), "nothing received");
        return Assert.IsType<T>(m);
    }

    [Fact]
    public async Task OutgoingMessages_AreUnderstoodByAvaloniaTransport()
    {
        await using var pair = await ConnectAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await pair.Ours.WriteAsync(new UpdateXamlMessage
        {
            Xaml = "<Window>日本語</Window>", AssemblyPath = @"C:\a b\x.dll", XamlFileProjectPath = "/Views/X.axaml",
        }, cts.Token);
        var xaml = Receive<Ref.Designer.UpdateXamlMessage>(pair);
        Assert.Equal("<Window>日本語</Window>", xaml.Xaml);
        Assert.Equal(@"C:\a b\x.dll", xaml.AssemblyPath);
        Assert.Equal("/Views/X.axaml", xaml.XamlFileProjectPath);

        await pair.Ours.WriteAsync(new ClientSupportedPixelFormatsMessage { Formats = new[] { PixelFormat.Bgra8888, PixelFormat.Rgba8888 } }, cts.Token);
        var formats = Receive<Ref.Viewport.ClientSupportedPixelFormatsMessage>(pair);
        Assert.Equal(new[] { Ref.Viewport.PixelFormat.Bgra8888, Ref.Viewport.PixelFormat.Rgba8888 }, formats.Formats);

        await pair.Ours.WriteAsync(new ClientRenderInfoMessage { DpiX = 144, DpiY = 120 }, cts.Token);
        var dpi = Receive<Ref.Viewport.ClientRenderInfoMessage>(pair);
        Assert.Equal(144, dpi.DpiX);
        Assert.Equal(120, dpi.DpiY);

        await pair.Ours.WriteAsync(new FrameReceivedMessage { SequenceId = 1234567890123 }, cts.Token);
        Assert.Equal(1234567890123, Receive<Ref.Viewport.FrameReceivedMessage>(pair).SequenceId);

        await pair.Ours.WriteAsync(new PointerPressedEventMessage
        {
            Modifiers = new[] { InputModifiers.Control, InputModifiers.LeftMouseButton }, X = 1.5, Y = 2.5, Button = MouseButton.Left,
        }, cts.Token);
        var pressed = Receive<Ref.Input.PointerPressedEventMessage>(pair);
        Assert.Equal(1.5, pressed.X);
        Assert.Equal(2.5, pressed.Y);
        Assert.Equal(Ref.Input.MouseButton.Left, pressed.Button);
        Assert.Equal(new[] { Ref.Input.InputModifiers.Control, Ref.Input.InputModifiers.LeftMouseButton }, pressed.Modifiers);

        await pair.Ours.WriteAsync(new ScrollEventMessage { X = 3, Y = 4, DeltaY = -1 }, cts.Token);
        var scroll = Receive<Ref.Input.ScrollEventMessage>(pair);
        Assert.Equal(-1, scroll.DeltaY);
        Assert.Empty(scroll.Modifiers);
    }

    [Fact]
    public async Task IncomingMessages_FromAvaloniaTransport_AreDecoded()
    {
        await using var pair = await ConnectAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await pair.Remote.Send(new Ref.Designer.StartDesignerSessionMessage { SessionId = "abc" });
        var (_, started) = await pair.Ours.ReadAsync(cts.Token);
        Assert.Equal("abc", Assert.IsType<StartDesignerSessionMessage>(started).SessionId);

        var pixels = Enumerable.Range(0, 2 * 3 * 4).Select(i => (byte)i).ToArray();
        await pair.Remote.Send(new Ref.Viewport.FrameMessage
        {
            SequenceId = 42, Format = Ref.Viewport.PixelFormat.Bgra8888, Data = pixels, Width = 2, Height = 3, Stride = 8, DpiX = 96, DpiY = 96,
        });
        var (_, frameMsg) = await pair.Ours.ReadAsync(cts.Token);
        var frame = Assert.IsType<FrameMessage>(frameMsg);
        Assert.Equal(42, frame.SequenceId);
        Assert.Equal(PixelFormat.Bgra8888, frame.Format);
        Assert.Equal(pixels, frame.Data);
        Assert.Equal((2, 3, 8), (frame.Width, frame.Height, frame.Stride));
        Assert.Equal(96, frame.DpiX);

        await pair.Remote.Send(new Ref.Designer.UpdateXamlResultMessage
        {
            Error = "boom", Handle = "h",
            Exception = new Ref.Designer.ExceptionDetails { ExceptionType = "XamlParseException", Message = "bad", LineNumber = 3, LinePosition = 7 },
        });
        var (_, resultMsg) = await pair.Ours.ReadAsync(cts.Token);
        var result = Assert.IsType<UpdateXamlResultMessage>(resultMsg);
        Assert.Equal("boom", result.Error);
        Assert.Equal("XamlParseException", result.Exception!.ExceptionType);
        Assert.Equal(3, result.Exception.LineNumber);
        Assert.Equal(7, result.Exception.LinePosition);

        await pair.Remote.Send(new Ref.Designer.UpdateXamlResultMessage());
        var (_, okMsg) = await pair.Ours.ReadAsync(cts.Token);
        var ok = Assert.IsType<UpdateXamlResultMessage>(okMsg);
        Assert.Null(ok.Error);
        Assert.Null(ok.Exception);

        // Unknown message types are skipped rather than breaking the stream.
        await pair.Remote.Send(new Ref.Viewport.MeasureViewportMessage { Width = 1, Height = 2 });
        await pair.Remote.Send(new Ref.Viewport.RequestViewportResizeMessage { Width = 640, Height = 480 });
        var (_, unknown) = await pair.Ours.ReadAsync(cts.Token);
        Assert.Null(unknown);
        var (_, resize) = await pair.Ours.ReadAsync(cts.Token);
        Assert.Equal(640, Assert.IsType<RequestViewportResizeMessage>(resize).Width);
    }
}
