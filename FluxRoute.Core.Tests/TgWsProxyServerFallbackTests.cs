using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

public sealed class TgWsProxyServerFallbackTests
{
    [Fact]
    public void PlainWs_DefaultWhenMissing_PreservesExplicitTls()
    {
        var defaults = System.Text.Json.JsonSerializer.Deserialize<FluxRoute.Core.Services.TgProxySettings>("{}");
        Assert.True(defaults!.CfUsePlainWebSocket);
        defaults.CfUsePlainWebSocket = false;
        string saved = System.Text.Json.JsonSerializer.Serialize(defaults);
        Assert.False(System.Text.Json.JsonSerializer.Deserialize<FluxRoute.Core.Services.TgProxySettings>(saved)!.CfUsePlainWebSocket);
    }

    [Fact]
    public async Task PlainWs_DefaultOnlyForFrontsAndSeparateCooldownKeys()
    {
        await using var server = new TgWsProxyServer();
        var info = new TgWsProxyProtocol.HandshakeInfo(2, false, false, 2,
            TgWsProxyProtocol.IntermediateTag, TgWsProxyProtocol.IntermediateTransport, new byte[48]);
        var original = server.OrderWebSocketCandidates(info, new TgWsProxyOptions { CfUsePlainWebSocket = false });
        Assert.All(original, c => Assert.Equal(443, c.Port));
        var routes = server.OrderWebSocketCandidates(info, new TgWsProxyOptions
        {
            CloudflareWorkerDomains = ["worker.example"]
        });
        Assert.Contains(routes, c => c.Host == "worker.example" && c.PlainWs);
        Assert.All(routes, c => Assert.Equal(c.IsFront ? 80 : 443, c.Port));
        Assert.Empty(routes.Where(c => c.IsFront).Select(c => c.RouteKey).Intersect(original.Select(c => c.RouteKey)));
    }

    [Fact]
    public async Task PlainWs_LoopbackUpgradeAndBinaryResponse()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connect = TgWsSocket.ConnectAsync("127.0.0.1", "worker.example", "worker.example", "/apiws",
            8192, true, TimeSpan.FromSeconds(5), ct, ((IPEndPoint)listener.LocalEndpoint).Port, useTls: false);
        using var peer = await listener.AcceptTcpClientAsync(ct);
        using var reader = new StreamReader(peer.GetStream());
        Assert.Equal("GET /apiws HTTP/1.1", await reader.ReadLineAsync(ct));
        Assert.Equal("Host: worker.example", await reader.ReadLineAsync(ct));
        string? key = null;
        while (await reader.ReadLineAsync(ct) is { Length: > 0 } line)
            if (line.StartsWith("Sec-WebSocket-Key:")) key = line.Split(':')[1].Trim();
        Assert.NotNull(key);
        var ascii = System.Text.Encoding.ASCII;
        string accept = Convert.ToBase64String(SHA1.HashData(ascii.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await peer.GetStream().WriteAsync(ascii.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n" +
            $"Connection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), ct);
        await using var socket = await connect;
        await peer.GetStream().WriteAsync(new byte[] { 0x82, 1, 42 }, ct);
        Assert.Equal(new byte[] { 42 }, await socket.ReceiveDataAsync(ct));
    }

    private sealed class Probe : IAsyncDisposable
    {
        public bool Disposed { get; private set; }
        public ValueTask DisposeAsync() { Disposed = true; return default; }
    }

    [Fact]
    public async Task SelectSocket_SlowRoutesCancelledWithoutPenalty_LateSocketDisposed()
    {
        var routes = Enumerable.Range(0, 10).Select(i => new TgWsProxyServer.WebSocketCandidate(
            "", "", i.ToString(), false, false)).ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var late = new Probe();
        var ready = new Probe();
        int attempts = 0, failures = 0;
        var result = await TgWsProxyServer.SelectSocketAsync<Probe>(routes, async (route, ct) =>
        {
            Interlocked.Increment(ref attempts);
            if (route.RouteKey == "3") return ready;
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) when (route.RouteKey == "0") { return late; }
            throw new IOException();
        }, (_, _) => Interlocked.Increment(ref failures), timeout.Token);
        Assert.Same(ready, result?.Socket);
        Assert.False(ready.Disposed);
        Assert.True(late.Disposed);
        Assert.Equal(4, attempts);
        Assert.Equal(0, failures);
    }

    [Fact]
    public async Task SelectSocket_AllFailed_ReturnsFallbackAndDeduplicates()
    {
        var route = new TgWsProxyServer.WebSocketCandidate("", "", "a", false, false);
        int failures = 0;
        var result = await TgWsProxyServer.SelectSocketAsync<Probe>([route, route],
            (_, _) => throw new IOException(), (_, _) => Interlocked.Increment(ref failures), CancellationToken.None);
        Assert.Null(result);
        Assert.Equal(1, failures);
    }

    [Fact]
    public async Task BridgeWebSocketAsync_UpstreamClosesBeforeFirstClientByte_FailsRoute()
    {
        using var local = new WaitingClientStream();
        var failure = await Assert.ThrowsAnyAsync<IOException>(() =>
            RunWebSocketBridgeAsync(local, _ => Task.FromResult<byte[]?>(null)));
        Assert.Contains("до первого ответа", failure.Message);
    }

    [Fact]
    public async Task BridgeWebSocketAsync_EmptyFrameThenClose_DoesNotConfirmRoute()
    {
        using var local = new WaitingClientStream();
        var frames = new Queue<byte[]?>([Array.Empty<byte>(), null]);
        await Assert.ThrowsAnyAsync<IOException>(() =>
            RunWebSocketBridgeAsync(local, _ => Task.FromResult(frames.Dequeue())));
    }

    [Fact]
    public async Task BridgeWebSocketAsync_ClientClosesBeforeReply_DoesNotPromoteOrPenalizeRoute()
    {
        using var local = new MemoryStream(new byte[] { 1 });
        bool relayed = await RunWebSocketBridgeAsync(local, async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        });
        Assert.False(relayed);
    }

    [Fact]
    public async Task BridgeWebSocketAsync_ReplyThenClose_ConfirmsRoute()
    {
        using var local = new WaitingClientStream();
        var frames = new Queue<byte[]?>([[], new byte[8], new byte[8], null]);
        var replies = new List<long>();
        Assert.True(await RunWebSocketBridgeAsync(local, _ => Task.FromResult(frames.Dequeue()), () => replies.Add(local.Length)));
        Assert.Equal(8L, Assert.Single(replies));
        Assert.Equal(16L, local.Length);
    }

    private static async Task<bool> RunWebSocketBridgeAsync(Stream local,
        Func<CancellationToken, Task<byte[]?>> receive, Action? firstResponse = null)
    {
        byte[] handshake = TgWsProxyProtocol.CreateRelayHandshake(
            TgWsProxyProtocol.IntermediateTag, wireDataCenter: 2);
        using var crypto = TgWsProxyProtocol.CreateCrypto(
            RandomNumberGenerator.GetBytes(TgWsProxyProtocol.KeyMaterialSize),
            RandomNumberGenerator.GetBytes(16), handshake);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        bool relayed = await TgWsProxyServer.BridgeWebSocketAsync(local, receive,
            (_, _) => Task.CompletedTask, crypto, handshake, TgWsProxyProtocol.IntermediateTransport,
            new TgWsProxyOptions(), timeout.Token, firstResponse);
        timeout.Token.ThrowIfCancellationRequested();
        return relayed;
    }

    private sealed class WaitingClientStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    [Fact]
    public async Task BridgeTcpAsync_FailsWhenUpstreamAcceptsButNeverRelaysTelegramResponse()
    {
        using var localListener = new TcpListener(IPAddress.Loopback, 0);
        localListener.Start();
        int localPort = ((IPEndPoint)localListener.LocalEndpoint).Port;
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, localPort);
        using var local = await localListener.AcceptTcpClientAsync();

        using var upstreamListener = new TcpListener(IPAddress.Loopback, 0);
        upstreamListener.Start();
        int upstreamPort = ((IPEndPoint)upstreamListener.LocalEndpoint).Port;
        Task<TcpClient> acceptUpstream = upstreamListener.AcceptTcpClientAsync();
        using var upstream = new TcpClient();
        await upstream.ConnectAsync(IPAddress.Loopback, upstreamPort);
        using var upstreamPeer = await acceptUpstream;

        byte[] secret = RandomNumberGenerator.GetBytes(16);
        byte[] keyMaterial = RandomNumberGenerator.GetBytes(TgWsProxyProtocol.KeyMaterialSize);
        byte[] relayHandshake = TgWsProxyProtocol.CreateRelayHandshake(
            TgWsProxyProtocol.IntermediateTag, wireDataCenter: 2);
        using var crypto = TgWsProxyProtocol.CreateCrypto(keyMaterial, secret, relayHandshake);
        Task<bool> bridge = TgWsProxyServer.BridgeTcpAsync(
            local.GetStream(), upstream, relayHandshake, crypto,
            new TgWsProxyOptions(), CancellationToken.None,
            firstResponseTimeout: TimeSpan.FromMilliseconds(50));

        byte[] receivedHandshake = new byte[TgWsProxyProtocol.HandshakeSize];
        await upstreamPeer.GetStream().ReadExactlyAsync(receivedHandshake);
        await client.GetStream().WriteAsync(RandomNumberGenerator.GetBytes(16));
        byte[] receivedPayload = new byte[16];
        await upstreamPeer.GetStream().ReadExactlyAsync(receivedPayload);

        IOException failure = await Assert.ThrowsAnyAsync<IOException>(
            async () => await bridge.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Contains("не ответил", failure.Message, StringComparison.OrdinalIgnoreCase);
    }
}
