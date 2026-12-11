using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Amber.Core.Multiplayer;
using Amber.Core.Multiplayer.Transport;
using Amber.Core.RemoteControl;

namespace Amber.Core.Tests;

/// <summary>
/// 远程控制：线上格式、块比对、坐标换算；以及经真的成员钥匙通道（回环 TCP）跑的完整会话：
/// 同意之前不截屏不发画面、只看时输入被丢弃、收回控制后输入被丢弃、踢人后立刻结束、房主请求成员、AMB- 房间不支持。
/// </summary>
public sealed class RemoteControlTests
{
    // ---- 假的截屏和注入 ----

    private sealed class FakeScreen(int width = 200, int height = 130) : IScreenSource
    {
        public int Captures;
        public volatile byte Shade = 10;
        public ScreenBounds Bounds { get; } = new(-100, 50, width, height);

        public bool TryCapture(ScreenFrame frame)
        {
            Interlocked.Increment(ref Captures);
            var shade = Shade; // One captured frame must have a consistent tile colour.
            frame.Resize(Bounds.Width, Bounds.Height);
            for (var y = 0; y < Bounds.Height; y++)
                for (var x = 0; x < Bounds.Width; x++)
                {
                    var o = (y * Bounds.Width + x) * 4;
                    frame.Pixels[o] = (byte)x;
                    frame.Pixels[o + 1] = (byte)y;
                    // 左上角那块的颜色可以变（测只发变化块）。
                    frame.Pixels[o + 2] = x < 64 && y < 64 ? shade : (byte)7;
                    frame.Pixels[o + 3] = 255;
                }
            return true;
        }

        public (int X, int Y)? CursorPosition() => (Bounds.X + 20, Bounds.Y + 30);
        public void Dispose() { }
    }

    private sealed class FakeInput : IInputSink
    {
        public readonly ConcurrentQueue<string> Calls = new();
        public void Mouse(RemoteMouseAction action, RemoteMouseButton button, int x, int y, int delta) => Calls.Enqueue($"mouse {action} {button} {x},{y} {delta}");
        public void Key(ushort scanCode, bool up, bool extended) => Calls.Enqueue($"key {scanCode} {up} {extended}");
        public void Dispose() { }
    }

    private sealed class FixedPolicy(RemoteConsent consent) : IRemoteConsentPolicy
    {
        public int Asked;
        public RemoteConsentRequest? Last;
        public Task<RemoteConsent> DecideAsync(RemoteConsentRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref Asked);
            Last = request;
            return Task.FromResult(consent);
        }
    }

    private static (RoomCode Host, MemberTable Table, RoomCode Guest, MemberEntry Entry) Rooms(TransportMode mode = TransportMode.High)
    {
        var host = X25519KeyPair.Generate();
        var guest = X25519KeyPair.Generate();
        var credentials = RoomCredentials.Create(host.PublicKey.ToArray(), 25565, mode == TransportMode.General ? TunnelSettings.Default : new TunnelSettings(mode, false));
        var table = new MemberTable();
        var hostRoom = credentials.ToHostRoom(table, "Host");
        var entry = table.Issue(guest.PublicKey, "Alice");
        var sent = RoomCredentials.FromJson((credentials with { Member = entry.Key }).ToJson());
        return (hostRoom, table, sent.ToRoom(), entry);
    }

    private static async Task WaitUntil(Func<bool> condition, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Delay(20);
        }
    }

    // ---- 线上格式 ----

    [Fact]
    public async Task Frames_RoundTrip()
    {
        var ms = new MemoryStream();
        var tiles = new RemoteTileBatch(7, 300, 200, [new RemoteTile(0, 0, 64, 64, [1, 2, 3]), new RemoteTile(256, 192, 44, 8, [])]);
        foreach (var f in new[]
        {
            RemoteWire.Hello(), RemoteWire.Accept(new RemoteAccept(true, 1920, 1080, 2)), RemoteWire.Deny(RemoteDenyReason.Busy), RemoteWire.Tiles(tiles),
            RemoteWire.Cursor(-5, 9, true), RemoteWire.Mouse(new RemoteMouse(RemoteMouseAction.Wheel, RemoteMouseButton.None, 10, 20, -120)),
            RemoteWire.Key(new RemoteKey(0x1D, true, true)), RemoteWire.Ping(123456789), RemoteWire.FrameAck(42), RemoteWire.Stop(RemoteStopReason.StoppedByUser),
        }) ms.Write(f);
        ms.Position = 0;
        async Task<RemoteFrame> Next() => (await RemoteWire.ReadAsync(ms, default))!.Value;

        var hello = await Next();
        Assert.Equal(new byte[] { RemoteWire.Version }, hello.Payload);
        Assert.Equal(new RemoteAccept(true, 1920, 1080, 2), RemoteWire.ParseAccept((await Next()).Payload));
        Assert.Equal(RemoteDenyReason.Busy, RemoteWire.ParseDeny((await Next()).Payload));
        var back = RemoteWire.ParseTiles((await Next()).Payload);
        Assert.Equal(7u, back.Sequence);
        Assert.Equal((300, 200), (back.FrameWidth, back.FrameHeight));
        Assert.Equal([1, 2, 3], back.Tiles[0].Data);
        Assert.Equal((256, 192, 44, 8), (back.Tiles[1].X, back.Tiles[1].Y, back.Tiles[1].Width, back.Tiles[1].Height));
        Assert.Equal((-5, 9, true), RemoteWire.ParseCursor((await Next()).Payload));
        Assert.Equal(new RemoteMouse(RemoteMouseAction.Wheel, RemoteMouseButton.None, 10, 20, -120), RemoteWire.ParseMouse((await Next()).Payload));
        Assert.Equal(new RemoteKey(0x1D, true, true), RemoteWire.ParseKey((await Next()).Payload));
        Assert.Equal(123456789, RemoteWire.ParseStamp((await Next()).Payload));
        Assert.Equal(42u, RemoteWire.ParseFrameAck((await Next()).Payload));
        Assert.Equal(RemoteFrameType.Stop, (await Next()).Type);
        Assert.Null(await RemoteWire.ReadAsync(ms, default));
    }

    [Fact]
    public void Tiles_OutsideFrameOrTooLarge_AreRejected()
    {
        byte[] Payload(RemoteTileBatch b) => RemoteWire.Tiles(b)[5..];
        Assert.Throws<InvalidDataException>(() => RemoteWire.ParseTiles(Payload(new(1, 100, 100, [new RemoteTile(64, 64, 64, 64, [])]))));
        Assert.Throws<InvalidDataException>(() => RemoteWire.ParseTiles(Payload(new(1, 200, 200, [new RemoteTile(0, 0, 65, 10, [])]))));
        Assert.Throws<InvalidDataException>(() => RemoteWire.ParseAccept([1, 0x20, 0, 0, 10, 1]));
        Assert.Throws<InvalidDataException>(() => RemoteWire.ParseKey([0, 0, 0]));
    }

    [Fact]
    public async Task Frame_WithHugeLength_IsRejected()
    {
        var ms = new MemoryStream([0x7F, 0xFF, 0xFF, 0xFF, 4]);
        await Assert.ThrowsAsync<InvalidDataException>(() => RemoteWire.ReadAsync(ms, default));
    }

    [Fact]
    public void HelloPayload_RoleAndSession()
    {
        var sid = RemoteWire.NewSessionId();
        Assert.True(RemoteWire.TryParseHelloPayload(RemoteWire.HelloPayload(RemoteRole.Controlled, sid), out var role, out var back));
        Assert.Equal(RemoteRole.Controlled, role);
        Assert.Equal(sid, back);
        Assert.True(RemoteWire.TryParseHelloPayload(RemoteWire.HelloPayload(RemoteRole.Controller, []), out role, out _));
        Assert.Equal(RemoteRole.Controller, role);
        // 被控方必须带会话号；控制方不能带。
        var bad = RemoteWire.HelloPayload(RemoteRole.Controlled, sid);
        bad[1] = (byte)RemoteRole.Controller;
        Assert.False(RemoteWire.TryParseHelloPayload(bad, out _, out _));
        Assert.False(RemoteWire.TryParseHelloPayload([9, 1], out _, out _));
    }

    // ---- 块比对和坐标 ----

    [Fact]
    public void Differ_SendsAllFirst_ThenOnlyChangedTiles()
    {
        var screen = new FakeScreen();
        var frame = new ScreenFrame();
        var differ = new TileDiffer();
        screen.TryCapture(frame);
        // 200×130 → 4×3 块（边上的不满 64）。
        var first = differ.Diff(frame);
        Assert.Equal(12, first.Count);
        Assert.Contains((192, 128, 8, 2), first);
        screen.TryCapture(frame);
        Assert.Empty(differ.Diff(frame));
        screen.Shade = 99;
        screen.TryCapture(frame);
        Assert.Equal([(0, 0, 64, 64)], differ.Diff(frame));
    }

    [Fact]
    public void Geometry_MapsBetweenFrameDesktopAndView()
    {
        var bounds = new ScreenBounds(-1920, 0, 3840, 1080);
        // 画面是缩小一半的。
        Assert.Equal((-1920 + 1, 1), RemoteGeometry.FrameToDesktop(bounds, 1920, 540, 0, 0));
        Assert.Equal((1919, 1079), RemoteGeometry.FrameToDesktop(bounds, 1920, 540, 5000, 5000));
        Assert.Equal((960, 270), RemoteGeometry.DesktopToFrame(bounds, 1920, 540, 0, 540));
        // 1000×500 的窗口显示 400×400 的画面：左右各 250 的黑边。
        Assert.Null(RemoteGeometry.ViewToFrame(1000, 500, 400, 400, 100, 250));
        Assert.Equal((0, 0), RemoteGeometry.ViewToFrame(1000, 500, 400, 400, 250, 0));
        Assert.Equal((200, 200), RemoteGeometry.ViewToFrame(1000, 500, 400, 400, 500, 250));
        Assert.Equal((0, 0), RemoteGeometry.ToAbsolute(bounds, -1920, 0));
        Assert.Equal((65535, 65535), RemoteGeometry.ToAbsolute(bounds, 1919, 1079));
        Assert.Equal(1, RemoteGeometry.ScaleFor(1920, 1080));
        Assert.Equal(2, RemoteGeometry.ScaleFor(3840, 2160));
        Assert.Equal(3, RemoteGeometry.ScaleFor(7680, 1080));
    }

    [Fact]
    public void Downscale_AveragesBlocks()
    {
        var src = new ScreenFrame(4, 2);
        for (var i = 0; i < 8; i++) src.Pixels[i * 4] = (byte)(i * 10);
        var dst = new ScreenFrame();
        RemoteGeometry.Downscale(src, dst, 2);
        Assert.Equal((2, 1), (dst.Width, dst.Height));
        Assert.Equal((0 + 10 + 40 + 50) / 4, dst.Pixels[0]);
    }

    [Fact]
    public void RawCodec_RoundTripsAndRejectsGarbage()
    {
        var codec = new RawTileCodec();
        var tile = Enumerable.Range(0, 10 * 3 * 4).Select(i => (byte)i).ToArray();
        var data = codec.Encode(tile, 10, 3, 40, 70);
        var back = new byte[tile.Length];
        Assert.True(codec.Decode(data, back, 10, 3, 40));
        Assert.Equal(tile, back);
        Assert.False(codec.Decode([1, 2, 3], back, 10, 3, 40));
    }

    [Fact]
    public async Task AskEveryTime_TimesOutAsDenied()
    {
        var policy = new AskEveryTimePolicy((_, ct) => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => new RemoteConsent(true, false)), TimeSpan.FromMilliseconds(100));
        var result = await policy.DecideAsync(new RemoteConsentRequest("x", "y"), default);
        Assert.False(result.Accepted);
    }

    [Fact]
    public async Task RefuseWhile_DeclinesWithoutAskingAndFollowsTheSwitch()
    {
        var refuse = true;
        var asked = 0;
        var policy = new RefuseWhilePolicy(() => refuse, new AskEveryTimePolicy((_, _) =>
        {
            asked++;
            return Task.FromResult(new RemoteConsent(true, false));
        }));
        Assert.False((await policy.DecideAsync(new RemoteConsentRequest("x", "y"), default)).Accepted);
        Assert.Equal(0, asked);
        refuse = false;
        Assert.True((await policy.DecideAsync(new RemoteConsentRequest("x", "y"), default)).Accepted);
        Assert.Equal(1, asked);
    }

    // ---- 完整会话（成员钥匙通道，回环 TCP） ----

    private static RemoteHostOptions HostOptions(IRemoteConsentPolicy policy, FakeScreen screen, FakeInput input) =>
        new(policy, () => screen, () => input, new RawTileCodec());

    private static async Task<RemoteViewer> ConnectAsControllerAsync(RemoteHub hub, RoomCode guest) =>
        new(await RemoteConnector.OpenAsync("127.0.0.1", hub.ListenPort, guest, RemoteRole.Controller, null), new RawTileCodec(), "Host", "");

    [Theory]
    [InlineData(TransportMode.General)]
    [InlineData(TransportMode.High)]
    public async Task MemberControlsHost_SeesScreenAndMovesMouse(TransportMode mode)
    {
        var (hostRoom, _, guest, entry) = Rooms(mode);
        var screen = new FakeScreen();
        var input = new FakeInput();
        var policy = new FixedPolicy(new RemoteConsent(true, false));
        await using var hub = new RemoteHub(hostRoom, HostOptions(policy, screen, input), 0);
        RemoteSharer? sharer = null;
        hub.SharingStarted += (s, _) => sharer = s;

        await using var viewer = await ConnectAsControllerAsync(hub, guest);
        var accept = await viewer.StartAsync();
        Assert.NotNull(accept);
        Assert.True(accept.Value.Control);
        // 同意弹窗里的名字和指纹来自成员表（不是对方自己报的）。
        Assert.Equal(("Alice", entry.Fingerprint), (policy.Last!.Name, policy.Last.Fingerprint));
        await WaitUntil(() => viewer.BatchesReceived > 0);
        lock (viewer.FrameLock)
        {
            Assert.Equal((200, 130), (viewer.Frame.Width, viewer.Frame.Height));
            var o = (100 * 200 + 150) * 4;
            Assert.Equal(new byte[] { 150, 100, 7, 255 }, viewer.Frame.Pixels[o..(o + 4)]);
        }
        await WaitUntil(() => viewer.Cursor == (20, 30, true));

        // 只有变化的块再发。
        await WaitUntil(() => sharer!.TilesSent > 0);
        var before = sharer!.TilesSent;
        screen.Shade = 200;
        await WaitUntil(() => sharer.TilesSent > before);
        await WaitUntil(() => { lock (viewer.FrameLock) return viewer.Frame.Pixels[2] == 200; });
        var captures = Volatile.Read(ref screen.Captures);
        await WaitUntil(() => Volatile.Read(ref screen.Captures) >= captures + 2);
        Assert.Equal(before + 1, sharer.TilesSent);

        Assert.True(await viewer.SendMouseAsync(new RemoteMouse(RemoteMouseAction.Move, RemoteMouseButton.None, 10, 20, 0)));
        await WaitUntil(() => input.Calls.Count > 0);
        // 画面像素 (10,20) → 桌面坐标（左上角 -100,50）。
        Assert.Equal("mouse Move None -90,70 0", input.Calls.First());
        Assert.True(await viewer.SendKeyAsync(new RemoteKey(0x1E, false, false)));
        await WaitUntil(() => input.Calls.Count > 1);

        // 结束时松开按住的键（A 还按着）。
        await viewer.StopAsync();
        await WaitUntil(() => sharer.HasEnded);
        await WaitUntil(() => input.Calls.Contains("key 30 True False"));
    }

    [Fact]
    public async Task Declined_NoScreenIsCaptured()
    {
        var (hostRoom, _, guest, _) = Rooms();
        var screen = new FakeScreen();
        var input = new FakeInput();
        await using var hub = new RemoteHub(hostRoom, HostOptions(new FixedPolicy(RemoteConsent.Denied), screen, input), 0);
        await using var viewer = await ConnectAsControllerAsync(hub, guest);
        Assert.Null(await viewer.StartAsync());
        Assert.Equal(RemoteDenyReason.Declined, viewer.DenyReason);
        Assert.Equal(0, screen.Captures);
        Assert.Equal(0, viewer.BatchesReceived);
    }

    [Fact]
    public async Task ViewOnly_InputIsDropped()
    {
        var (hostRoom, _, guest, _) = Rooms();
        var screen = new FakeScreen();
        var input = new FakeInput();
        await using var hub = new RemoteHub(hostRoom, HostOptions(new FixedPolicy(new RemoteConsent(true, true)), screen, input), 0);
        RemoteSharer? sharer = null;
        hub.SharingStarted += (s, _) => sharer = s;
        await using var viewer = await ConnectAsControllerAsync(hub, guest);
        var accept = await viewer.StartAsync();
        Assert.False(accept!.Value.Control);
        Assert.False(viewer.ControlGranted);
        // 控制方自己不发。
        Assert.False(await viewer.SendMouseAsync(new RemoteMouse(RemoteMouseAction.Down, RemoteMouseButton.Left, 1, 1, 0)));
        // 硬塞过去也被被控方丢掉。
        await viewer.SendRawForTest(RemoteWire.Mouse(new RemoteMouse(RemoteMouseAction.Down, RemoteMouseButton.Left, 1, 1, 0)));
        await viewer.SendRawForTest(RemoteWire.Key(new RemoteKey(0x1E, false, false)));
        await WaitUntil(() => sharer?.InputsDropped == 2);
        Assert.Empty(input.Calls);
        // 只看的会话不能改成允许控制。
        await sharer!.SetControlAsync(true);
        Assert.False(sharer.ControlAllowed);
    }

    [Fact]
    public async Task RevokedControl_InputIsDropped_ScreenContinues()
    {
        var (hostRoom, _, guest, _) = Rooms();
        var screen = new FakeScreen();
        var input = new FakeInput();
        await using var hub = new RemoteHub(hostRoom, HostOptions(new FixedPolicy(new RemoteConsent(true, false)), screen, input), 0);
        RemoteSharer? sharer = null;
        hub.SharingStarted += (s, _) => sharer = s;
        await using var viewer = await ConnectAsControllerAsync(hub, guest);
        Assert.NotNull(await viewer.StartAsync());
        Assert.True(await viewer.SendMouseAsync(new RemoteMouse(RemoteMouseAction.Down, RemoteMouseButton.Left, 5, 5, 0)));
        await WaitUntil(() => sharer?.InputsInjected == 1);

        await sharer!.SetControlAsync(false);
        await WaitUntil(() => !viewer.ControlGranted);
        // 收回时松开了按住的左键。
        Assert.Contains(input.Calls, c => c.StartsWith("mouse Up Left", StringComparison.Ordinal));
        var calls = input.Calls.Count;
        Assert.False(await viewer.SendMouseAsync(new RemoteMouse(RemoteMouseAction.Move, RemoteMouseButton.None, 9, 9, 0)));
        await viewer.SendRawForTest(RemoteWire.Mouse(new RemoteMouse(RemoteMouseAction.Move, RemoteMouseButton.None, 9, 9, 0)));
        await WaitUntil(() => sharer.InputsDropped == 1);
        Assert.Equal(calls, input.Calls.Count);
        // 画面照常。
        var batches = viewer.BatchesReceived;
        screen.Shade = 123;
        await WaitUntil(() => viewer.BatchesReceived > batches);
        Assert.False(viewer.HasEnded);
    }

    [Fact]
    public async Task Kicked_SessionEndsImmediately()
    {
        var (hostRoom, table, guest, entry) = Rooms();
        var screen = new FakeScreen();
        await using var hub = new RemoteHub(hostRoom, HostOptions(new FixedPolicy(new RemoteConsent(true, false)), screen, new FakeInput()), 0);
        RemoteSharer? sharer = null;
        hub.SharingStarted += (s, _) => sharer = s;
        await using var viewer = await ConnectAsControllerAsync(hub, guest);
        Assert.NotNull(await viewer.StartAsync());
        await WaitUntil(() => sharer is not null);
        table.Kick(entry, null);
        await WaitUntil(() => sharer!.HasEnded && viewer.HasEnded, 5);
        // 会话标记结束后，房主服务在 RunAsync 的 finally 里才清掉 Sharing：等它清掉，不能马上断言。
        await WaitUntil(() => hub.Sharing is null, 5);
        // 被踢之后连都连不上。
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            var again = await ConnectAsControllerAsync(hub, guest);
            if (await again.StartAsync() is null) throw new IOException("closed");
        });
    }

    [Fact]
    public async Task HostRequestsMember_MemberConnectsBackAsControlled()
    {
        var (hostRoom, _, guest, entry) = Rooms();
        var memberScreen = new FakeScreen(150, 90);
        var memberInput = new FakeInput();
        await using var hub = new RemoteHub(hostRoom, HostOptions(new FixedPolicy(RemoteConsent.Denied), new FakeScreen(), new FakeInput()), 0);
        RemoteSharer? memberSharer = null;
        var result = await hub.RequestAsync(entry, sid =>
        {
            // 成员那边：收到请求、同意后连回房主（这里直接连）。
            _ = Task.Run(async () =>
            {
                var stream = await RemoteConnector.OpenAsync("127.0.0.1", hub.ListenPort, guest, RemoteRole.Controlled, sid);
                memberSharer = new RemoteSharer(stream, memberScreen, memberInput, new RawTileCodec(), allowControl: true, "Host", "");
                await memberSharer.RunAsync();
            });
            return true;
        });
        Assert.Equal(RemoteRequestFailure.None, result.Failure);
        await using var viewer = result.Viewer!;
        Assert.True(viewer.ControlGranted);
        await WaitUntil(() => viewer.BatchesReceived > 0);
        Assert.Equal((150, 90), (viewer.Frame.Width, viewer.Frame.Height));
        Assert.True(await viewer.SendMouseAsync(new RemoteMouse(RemoteMouseAction.Move, RemoteMouseButton.None, 0, 0, 0)));
        await WaitUntil(() => !memberInput.Calls.IsEmpty);

        // 成员按停止（热键）：房主的查看窗口马上知道是对方结束的，成员这边马上不再注入。
        var ended = new TaskCompletionSource<RemoteEnd>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.Ended += e => ended.TrySetResult(e);
        await memberSharer!.StopAsync(RemoteStopReason.StoppedByUser);
        Assert.True(memberSharer.HasEnded);
        Assert.False(memberSharer.ControlAllowed);
        Assert.Equal(RemoteEnd.Peer, await ended.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    /// <summary>流：先给出 prefix，之后一直不来数据也不断开（模拟对方进程没了、中继没把断开传过来）。</summary>
    private sealed class SilentAfterStream(byte[] prefix) : Stream
    {
        private readonly MemoryStream _prefix = new(prefix);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = _prefix.Read(buffer.Span);
            if (n > 0) return n;
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => ValueTask.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Viewer_EndsWhenTheSharerKeepsChangingTheFrameSize()
    {
        // Empty batches that only claim a new size each time: a few are a resolution switch, a stream of them is not.
        var frames = new List<byte>();
        frames.AddRange(RemoteWire.Accept(new RemoteAccept(true, 64, 64, new RawTileCodec().Id)));
        for (var i = 0; i < 20; i++)
            frames.AddRange(RemoteWire.Tiles(new RemoteTileBatch((uint)i, i % 2 == 0 ? 64 : 63, 64, [])));
        await using var viewer = new RemoteViewer(new SilentAfterStream([.. frames]), new RawTileCodec(), "Host", "") { PeerSilenceTimeout = TimeSpan.FromSeconds(30) };
        var ended = new TaskCompletionSource<RemoteEnd>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.Ended += e => ended.TrySetResult(e);
        Assert.NotNull(await viewer.StartAsync());
        Assert.Equal(RemoteEnd.ProtocolError, await ended.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        // The first batch keeps the accepted 64×64; the next MaxResizeBurst each change it; the one after that is refused.
        Assert.Equal(RemoteViewer.MaxResizeBurst + 1, viewer.BatchesReceived);
    }

    [Fact]
    public async Task Viewer_AcceptsAResolutionSwitch()
    {
        var frames = new List<byte>();
        frames.AddRange(RemoteWire.Accept(new RemoteAccept(true, 64, 64, new RawTileCodec().Id)));
        foreach (var (w, h) in new[] { (64, 64), (64, 64), (128, 72), (128, 72), (96, 54) })
            frames.AddRange(RemoteWire.Tiles(new RemoteTileBatch(0, w, h, [])));
        await using var viewer = new RemoteViewer(new SilentAfterStream([.. frames]), new RawTileCodec(), "Host", "") { PeerSilenceTimeout = TimeSpan.FromSeconds(30) };
        Assert.NotNull(await viewer.StartAsync());
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (viewer.BatchesReceived < 5 && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Equal(5, viewer.BatchesReceived);
        Assert.False(viewer.HasEnded);
        lock (viewer.FrameLock) Assert.Equal((96, 54), (viewer.Frame.Width, viewer.Frame.Height));
    }

    [Fact]
    public async Task SilentPeer_EndsWithinWatchdogTimeout()
    {
        var accept = RemoteWire.Accept(new RemoteAccept(true, 64, 64, new RawTileCodec().Id));
        var viewer = new RemoteViewer(new SilentAfterStream(accept), new RawTileCodec(), "Host", "") { PeerSilenceTimeout = TimeSpan.FromMilliseconds(600) };
        var ended = new TaskCompletionSource<RemoteEnd>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewer.Ended += e => ended.TrySetResult(e);
        Assert.NotNull(await viewer.StartAsync());
        Assert.False(viewer.HasEnded);
        Assert.Equal(RemoteEnd.Disconnected, await ended.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(viewer.ControlGranted && !viewer.HasEnded);
    }

    [Fact]
    public async Task ActivePeer_IsNotCutByWatchdog()
    {
        var (hostRoom, _, guest, _) = Rooms();
        await using var hub = new RemoteHub(hostRoom, HostOptions(new FixedPolicy(new RemoteConsent(true, true)), new FakeScreen(), new FakeInput()), 0);
        var stream = await RemoteConnector.OpenAsync("127.0.0.1", hub.ListenPort, guest, RemoteRole.Controller, null);
        await using var viewer = new RemoteViewer(stream, new RawTileCodec(), "Host", "") { PeerSilenceTimeout = TimeSpan.FromMilliseconds(2500) };
        Assert.NotNull(await viewer.StartAsync());
        // 画面不变时只有每秒的心跳，也不能被当成没了。
        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.False(viewer.HasEnded);
    }

    [Fact]
    public async Task HostRequest_DeclinedOrWrongSession()
    {
        var (hostRoom, _, guest, entry) = Rooms();
        await using var hub = new RemoteHub(hostRoom, HostOptions(new FixedPolicy(RemoteConsent.Denied), new FakeScreen(), new FakeInput()), 0);
        var declined = await hub.RequestAsync(entry, sid =>
        {
            _ = Task.Run(() => hub.Decline(entry, sid));
            return true;
        });
        Assert.Equal(RemoteRequestFailure.Declined, declined.Failure);
        Assert.Equal(RemoteRequestFailure.Offline, (await hub.RequestAsync(entry, _ => false)).Failure);

        // 编造的会话号：房主不认，连接被关。
        var forged = await RemoteConnector.OpenAsync("127.0.0.1", hub.ListenPort, guest, RemoteRole.Controlled, Convert.ToHexStringLower(RemoteWire.NewSessionId()));
        var sharer = new RemoteSharer(forged, new FakeScreen(), null, new RawTileCodec(), false, "Host", "");
        await sharer.RunAsync();
        Assert.True(sharer.HasEnded);
        Assert.Equal(0, sharer.TilesSent);
    }

    [Fact]
    public async Task OldRoomCode_IsNotSupported()
    {
        var room = RoomCode.Create(25565);
        Assert.False(room.FromInvite);
        Assert.Throws<InvalidOperationException>(() => new RemoteHub(room, HostOptions(RemoteConsentFor(true), new FakeScreen(), new FakeInput()), 0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => RemoteConnector.OpenAsync("127.0.0.1", 1, room, RemoteRole.Controller, null));
    }

    private static FixedPolicy RemoteConsentFor(bool accept) => new(new RemoteConsent(accept, false));

    [Fact]
    public async Task ChatChannel_CarriesRemoteRequestAndDecline()
    {
        var (hostRoom, _, guest, entry) = Rooms();
        await using var chatHub = new ChatHub(hostRoom, 0);
        await using var client = new ChatClient(guest, "Alice");
        var requested = new TaskCompletionSource<string>();
        client.RemoteRequested += sid => requested.TrySetResult(sid);
        var declined = new TaskCompletionSource<(MemberEntry, string)>();
        chatHub.RemoteDeclined += (who, sid) => declined.TrySetResult((who, sid));
        await client.ConnectAsync("127.0.0.1", chatHub.Port);
        await WaitUntil(() => chatHub.MemberCount == 1);
        // 房主加入后报自己的名字（同意窗写“Host 想要……”，不是“房主”）。
        await WaitUntil(() => client.HostName == "Host", 5);

        var sid = Convert.ToHexStringLower(RemoteWire.NewSessionId());
        Assert.True(chatHub.SendRemoteRequest(entry, sid));
        Assert.Equal(sid, await requested.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await client.DeclineRemoteAsync(sid);
        var (who, back) = await declined.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(entry, who);
        Assert.Equal(sid, back);
    }

    // ---- Session clean-up and stop handling (direct sharer <-> viewer over loopback TCP) ----

    private static async Task<(Stream Sharer, Stream Viewer)> LoopbackPairAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var client = new TcpClient();
            var connect = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var server = await listener.AcceptTcpClientAsync();
            await connect;
            return (server.GetStream(), client.GetStream());
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// Wraps a stream and records every frame that goes out. With SplitAt set, the next write longer than that sends its first SplitAt bytes and then waits for Release
    /// before the rest, like a record layer that writes a large frame record by record.
    /// </summary>
    private sealed class GatedWriteStream(Stream inner) : Stream
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile int SplitAt;
        private int _blockedWrites;
        private long _bytesAfterStop;
        public int BlockedWrites => Volatile.Read(ref _blockedWrites);
        /// <summary>Bytes that reached the inner stream after StopRequested was set.</summary>
        public long BytesAfterStop => Interlocked.Read(ref _bytesAfterStop);
        public volatile bool Disposed;
        public void Release() => _gate.TrySetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        /// <summary>Set by a test at the moment it requests stop.</summary>
        public volatile bool StopRequested;
        /// <summary>Type of every frame that went out whole, and whether stop had been requested by then.</summary>
        public readonly ConcurrentQueue<(RemoteFrameType Type, bool AfterStop)> Written = new();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            var split = SplitAt;
            if (split > 0 && buffer.Length > split)
            {
                SplitAt = 0;
                await WriteInnerAsync(buffer[..split], ct);
                Interlocked.Increment(ref _blockedWrites);
                await _gate.Task.WaitAsync(ct);
                await WriteInnerAsync(buffer[split..], ct);
            }
            else await WriteInnerAsync(buffer, ct);
            // Each send writes one whole frame: 4-byte length, then the type.
            if (buffer.Length >= 5) Written.Enqueue(((RemoteFrameType)buffer.Span[4], StopRequested));
        }
        private async ValueTask WriteInnerAsync(ReadOnlyMemory<byte> part, CancellationToken ct)
        {
            if (StopRequested) Interlocked.Add(ref _bytesAfterStop, part.Length);
            await inner.WriteAsync(part, ct);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task Stop_DropsInputWhileStopFrameIsStillQueued()
    {
        var (sharerSide, viewerSide) = await LoopbackPairAsync();
        var gated = new GatedWriteStream(sharerSide);
        var input = new FakeInput();
        var sharer = new RemoteSharer(gated, new FakeScreen(), input, new RawTileCodec(), allowControl: true, "Viewer", "");
        var run = Task.Run(sharer.RunAsync);
        await using var viewer = new RemoteViewer(viewerSide, new RawTileCodec(), "Sharer", "");
        Assert.NotNull(await viewer.StartAsync());
        await WaitUntil(() => viewer.BatchesReceived > 0);
        Assert.True(await viewer.SendKeyAsync(new RemoteKey(0x1E, false, false)));
        await WaitUntil(() => sharer.InputsInjected == 1);

        // Something else holds the sharer's write lock (as a slow write would), so Stop cannot go out yet.
        await sharer.WriteLockForTest.WaitAsync();
        var held = true;
        try
        {
            var stop = sharer.StopAsync(RemoteStopReason.StoppedByUser);
            Assert.False(sharer.ControlAllowed);
            // The key held before the stop was released.
            Assert.Contains("key 30 True False", input.Calls);

            await viewer.SendRawForTest(RemoteWire.Key(new RemoteKey(0x1F, false, false)));
            await WaitUntil(() => sharer.InputsDropped > 0 || sharer.InputsInjected > 1, 5);
            Assert.Equal(1, sharer.InputsInjected);
            Assert.Equal(1, sharer.InputsDropped);

            sharer.WriteLockForTest.Release();
            held = false;
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(sharer.HasEnded);
        }
        finally
        {
            if (held) sharer.WriteLockForTest.Release();
            sharer.Abort(RemoteEnd.Local);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_QueuedScreenFramesAreDroppedOnceTheyGetTheWriteLock(bool allowControl)
    {
        var gated = new GatedWriteStream(new MemoryStream());
        // View-only sessions have no input sink at all.
        var sharer = new RemoteSharer(gated, new FakeScreen(), allowControl ? new FakeInput() : null, new RawTileCodec(), allowControl, "Viewer", "");
        var ended = new ConcurrentQueue<RemoteEnd>();
        sharer.Ended += ended.Enqueue;
        var tile = new RawTileCodec().Encode(new byte[16 * 16 * 4], 16, 16, 16 * 4, 0);

        // A slow write holds the lock. A tile batch and a cursor update pass their first check and queue behind it.
        await sharer.WriteLockForTest.WaitAsync();
        var held = true;
        try
        {
            var tiles = sharer.SendRawForTest(RemoteWire.Tiles(new RemoteTileBatch(1, 64, 64, [new RemoteTile(0, 0, 16, 16, tile)])));
            var cursor = sharer.SendRawForTest(RemoteWire.Cursor(3, 4, true));
            await WaitUntil(() => sharer.WritesWaitingForLock == 2);

            gated.StopRequested = true;
            var stop = sharer.StopAsync(RemoteStopReason.StoppedByUser);
            await WaitUntil(() => sharer.WritesWaitingForLock == 3);
            Assert.False(tiles.IsCompleted);
            Assert.False(cursor.IsCompleted);

            // The lock comes free: the queued frames get it first, then Stop.
            sharer.WriteLockForTest.Release();
            held = false;
            Assert.False(await tiles.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(await cursor.WaitAsync(TimeSpan.FromSeconds(5)));
            await stop.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal([RemoteFrameType.Stop], gated.Written.Where(w => w.AfterStop).Select(w => w.Type));
            Assert.Equal([RemoteEnd.Local], ended);
        }
        finally
        {
            if (held) sharer.WriteLockForTest.Release();
            sharer.Abort(RemoteEnd.Local);
        }
    }

    [Fact]
    public async Task Stop_CutsOffAFrameThatIsBeingWrittenAndClosesWithoutStop()
    {
        var gated = new GatedWriteStream(new MemoryStream());
        var sharer = new RemoteSharer(gated, new FakeScreen(), null, new RawTileCodec(), false, "Viewer", "");
        var ended = new ConcurrentQueue<RemoteEnd>();
        sharer.Ended += ended.Enqueue;
        // Noise does not compress, so the batch is several kilobytes long.
        var pixels = new byte[32 * 32 * 4];
        new Random(7).NextBytes(pixels);
        var tile = new RawTileCodec().Encode(pixels, 32, 32, 32 * 4, 0);
        Task<bool>? tiles = null;
        try
        {
            // A large batch is half written when the peer stops reading.
            gated.SplitAt = 100;
            tiles = sharer.SendRawForTest(RemoteWire.Tiles(new RemoteTileBatch(1, 64, 64, [new RemoteTile(0, 0, 32, 32, tile)])));
            await WaitUntil(() => gated.BlockedWrites > 0);

            gated.StopRequested = true;
            var stop = sharer.StopAsync(RemoteStopReason.StoppedByUser);
            // The peer reads again: whatever was still waiting to be written may now go out.
            gated.Release();
            await stop.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(await tiles.WaitAsync(TimeSpan.FromSeconds(5)));
            // Nothing more went out: not the rest of the batch, and no Stop glued onto half a frame.
            Assert.Equal(0, gated.BytesAfterStop);
            Assert.Empty(gated.Written);
            // The connection was closed instead, and the session ended as stopped here.
            Assert.True(gated.Disposed);
            Assert.Equal([RemoteEnd.Local], ended);
        }
        finally
        {
            gated.Release();
            sharer.Abort(RemoteEnd.Local);
            if (tiles is not null) await Task.WhenAny(tiles, Task.Delay(TimeSpan.FromSeconds(5)));
        }
    }

    /// <summary>A desktop that changes on every capture; while Hold is set a capture waits inside TryCapture until Resume.</summary>
    private sealed class HeldScreen : IScreenSource
    {
        private readonly ManualResetEventSlim _resume = new(false);
        private byte _shade;
        public volatile bool Hold;
        public volatile bool Holding;
        public ScreenBounds Bounds { get; } = new(0, 0, 160, 96);
        public void Resume() => _resume.Set();

        public bool TryCapture(ScreenFrame frame)
        {
            if (Hold)
            {
                Holding = true;
                _resume.Wait(TimeSpan.FromSeconds(30));
            }
            frame.Resize(Bounds.Width, Bounds.Height);
            Array.Fill(frame.Pixels, ++_shade);
            return true;
        }

        public (int X, int Y)? CursorPosition() => (10, 10);
        public void Dispose() { }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_CaptureFinishingAfterStopIsNeverSent(bool allowControl)
    {
        var (sharerSide, peerSide) = await LoopbackPairAsync();
        await using var peerStream = peerSide;
        var gated = new GatedWriteStream(sharerSide);
        var screen = new HeldScreen();
        // View-only sessions have no input sink at all.
        var sharer = new RemoteSharer(gated, screen, allowControl ? new FakeInput() : null, new RawTileCodec(), allowControl, "Viewer", "");
        var ended = new ConcurrentQueue<RemoteEnd>();
        sharer.Ended += ended.Enqueue;
        var run = Task.Run(sharer.RunAsync);

        // A modified peer: acks frames and answers heartbeats, but ignores Stop and keeps reading.
        var received = new ConcurrentQueue<RemoteFrameType>();
        var peerWrite = new SemaphoreSlim(1, 1);
        async Task PeerSendAsync(byte[] frame)
        {
            await peerWrite.WaitAsync();
            try { await peerSide.WriteAsync(frame); }
            finally { peerWrite.Release(); }
        }
        Task? peer = null;
        var held = false;
        try
        {
            await PeerSendAsync(RemoteWire.Hello());
            peer = Task.Run(async () =>
            {
                try
                {
                    while (await RemoteWire.ReadAsync(peerSide, CancellationToken.None) is { } f)
                    {
                        received.Enqueue(f.Type);
                        if (f.Type == RemoteFrameType.Tiles) await PeerSendAsync(RemoteWire.FrameAck(RemoteWire.ParseTiles(f.Payload).Sequence));
                        else if (f.Type == RemoteFrameType.Ping) await PeerSendAsync(RemoteWire.Pong(f.Payload));
                    }
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException or InvalidDataException) { }
            });
            await WaitUntil(() => received.Contains(RemoteFrameType.Tiles));

            // The next capture is in progress (held) when stop is requested.
            screen.Hold = true;
            await WaitUntil(() => screen.Holding);
            // Something holds the write lock (as a slow write would), so Stop has to wait.
            await sharer.WriteLockForTest.WaitAsync();
            held = true;

            gated.StopRequested = true;
            var stop = sharer.StopAsync(RemoteStopReason.StoppedByUser);
            Assert.False(stop.IsCompleted);

            // Ordinary traffic from the peer while stopping: a heartbeat and input are not protocol errors.
            await PeerSendAsync(RemoteWire.Ping(1));
            await PeerSendAsync(RemoteWire.Key(new RemoteKey(0x1E, false, false)));
            await WaitUntil(() => sharer.InputsDropped > 0);
            Assert.Equal(0, sharer.InputsInjected);

            // The capture finishes after stop was requested and is thrown away before it reaches the send queue.
            screen.Resume();
            await WaitUntil(() => sharer.CapturesDiscarded > 0);

            sharer.WriteLockForTest.Release();
            held = false;
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            await peer.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal([RemoteEnd.Local], ended);
            Assert.Equal(1, sharer.CapturesDiscarded);
            Assert.Equal([RemoteFrameType.Stop], gated.Written.Where(w => w.AfterStop).Select(w => w.Type));
            // What the peer saw: Stop arrived, and no screen data after it.
            var seen = received.ToList();
            var stopAt = seen.IndexOf(RemoteFrameType.Stop);
            Assert.True(stopAt >= 0);
            Assert.DoesNotContain(seen.Skip(stopAt + 1), t => t is RemoteFrameType.Tiles or RemoteFrameType.Cursor);
        }
        finally
        {
            screen.Resume();
            if (held) sharer.WriteLockForTest.Release();
            gated.Release();
            sharer.Abort(RemoteEnd.Local);
            await peerStream.DisposeAsync();
            await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5)));
            if (peer is not null) await Task.WhenAny(peer, Task.Delay(TimeSpan.FromSeconds(5)));
        }
    }

    [Theory]
    [InlineData(RemoteFrameType.Tiles)]
    [InlineData(RemoteFrameType.Ping)]
    public async Task Stop_ViewerFramesArrivingWhileStoppingDoNotEndItAsProtocolError(RemoteFrameType incoming)
    {
        var (viewerSide, peerSide) = await LoopbackPairAsync();
        await using var peerStream = peerSide;
        var gated = new GatedWriteStream(viewerSide);
        var viewer = new RemoteViewer(gated, new RawTileCodec(), "Sharer", "");
        var ended = new ConcurrentQueue<RemoteEnd>();
        viewer.Ended += ended.Enqueue;
        var codec = new RawTileCodec();
        var received = new ConcurrentQueue<RemoteFrameType>();
        Task? peer = null;
        Task? stop = null;
        var held = false;
        try
        {
            // A sharer written by hand: accept, then send whatever the test asks for.
            var starting = viewer.StartAsync();
            Assert.Equal(RemoteFrameType.Hello, (await RemoteWire.ReadAsync(peerSide, CancellationToken.None))?.Type);
            await peerSide.WriteAsync(RemoteWire.Accept(new RemoteAccept(false, 64, 64, codec.Id)));
            Assert.NotNull(await starting.WaitAsync(TimeSpan.FromSeconds(10)));
            peer = Task.Run(async () =>
            {
                try
                {
                    // Read what the viewer sends; close like a normal sharer once Stop arrives.
                    while (await RemoteWire.ReadAsync(peerSide, CancellationToken.None) is { } f)
                    {
                        received.Enqueue(f.Type);
                        if (f.Type == RemoteFrameType.Stop) return;
                    }
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException or InvalidDataException) { }
            });

            // The viewer's writes are blocked: something holds its write lock, as a slow write would.
            await viewer.WriteLockForTest.WaitAsync();
            held = true;
            gated.StopRequested = true;
            stop = viewer.StopAsync();
            Assert.False(stop.IsCompleted);
            await WaitUntil(() => viewer.WritesWaitingForLock >= 1);

            // Ordinary traffic keeps arriving while Stop waits. Its reply is dropped because the viewer is stopping.
            var tile = codec.Encode(new byte[16 * 16 * 4], 16, 16, 16 * 4, 0);
            await peerSide.WriteAsync(incoming == RemoteFrameType.Tiles
                ? RemoteWire.Tiles(new RemoteTileBatch(1, 64, 64, [new RemoteTile(0, 0, 16, 16, tile)]))
                : RemoteWire.Ping(2));
            // A marker after it shows the frame was handled and the read loop kept going.
            await peerSide.WriteAsync(RemoteWire.Cursor(5, 6, true));
            await WaitUntil(() => viewer.Cursor == (5, 6, true) || viewer.HasEnded);
            Assert.False(viewer.HasEnded);

            // Writes unblock: Stop goes out and the session ends as stopped here.
            viewer.WriteLockForTest.Release();
            held = false;
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
            await peer.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal([RemoteEnd.Local], ended);
            Assert.Equal([RemoteFrameType.Stop], gated.Written.Where(w => w.AfterStop).Select(w => w.Type));
            Assert.Contains(RemoteFrameType.Stop, received);
        }
        finally
        {
            if (held) viewer.WriteLockForTest.Release();
            viewer.Abort(RemoteEnd.Local);
            await peerStream.DisposeAsync();
            if (stop is not null) await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(5)));
            if (peer is not null) await Task.WhenAny(peer, Task.Delay(TimeSpan.FromSeconds(5)));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference EndedViewerTiedTo(CancellationToken token)
    {
        var viewer = new RemoteViewer(new MemoryStream(), new RawTileCodec(), "Host", "");
        viewer.EndWith(token);
        viewer.Abort(RemoteEnd.Local);
        return new WeakReference(viewer);
    }

    [Fact]
    public void EndWith_DoesNotKeepFinishedSessionAlive()
    {
        using var room = new CancellationTokenSource();
        var weak = EndedViewerTiedTo(room.Token);
        for (var i = 0; i < 3 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive);
        // The room ending later must still be harmless.
        room.Cancel();
    }

    [Fact]
    public void EndWith_StillEndsSessionWhenTokenFires()
    {
        using var room = new CancellationTokenSource();
        var viewer = new RemoteViewer(new MemoryStream(), new RawTileCodec(), "Host", "");
        var ended = new List<RemoteEnd>();
        viewer.Ended += ended.Add;
        viewer.EndWith(room.Token);
        room.Cancel();
        Assert.True(viewer.HasEnded);
        Assert.Equal([RemoteEnd.Disconnected], ended);
    }

    /// <summary>A desktop whose size can change during the session (a monitor is added or the resolution changes).</summary>
    private sealed class ResizingScreen : IScreenSource
    {
        private readonly Lock _gate = new();
        private (int W, int H) _size = (1920, 1080);
        private byte _shade;

        public void SetSize(int width, int height)
        {
            lock (_gate) _size = (width, height);
        }

        public ScreenBounds Bounds
        {
            get { lock (_gate) return new ScreenBounds(0, 0, _size.W, _size.H); }
        }

        public bool TryCapture(ScreenFrame frame)
        {
            var b = Bounds;
            frame.Resize(b.Width, b.Height);
            frame.Pixels[0] = ++_shade;
            return true;
        }

        public (int X, int Y)? CursorPosition() => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task DesktopGrowingPastDownscaleThreshold_KeepsStreaming()
    {
        var (sharerSide, viewerSide) = await LoopbackPairAsync();
        var screen = new ResizingScreen();
        var sharer = new RemoteSharer(sharerSide, screen, new FakeInput(), new RawTileCodec(), allowControl: false, "Viewer", "");
        var run = Task.Run(sharer.RunAsync);
        await using var viewer = new RemoteViewer(viewerSide, new RawTileCodec(), "Sharer", "");
        var accept = await viewer.StartAsync();
        Assert.Equal((1920, 1080), (accept!.Value.Width, accept.Value.Height));
        await WaitUntil(() => viewer.BatchesReceived > 0);

        screen.SetSize(5120, 2880);
        (int, int) Size() { lock (viewer.FrameLock) return (viewer.Frame.Width, viewer.Frame.Height); }
        await WaitUntil(() => Size() == (2560, 1440) || run.IsCompleted, 15);
        Assert.False(run.IsFaulted, run.Exception?.ToString());
        Assert.Equal((2560, 1440), Size());
        Assert.False(sharer.HasEnded);

        await sharer.StopAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
