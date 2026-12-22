using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

public sealed class TgWsProxyServerFallbackTests
{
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
        var frames = new Queue<byte[]?>([new byte[16], null]);
        Assert.True(await RunWebSocketBridgeAsync(local, _ => Task.FromResult(frames.Dequeue())));
        Assert.Equal(16L, local.Length);
    }

    private static async Task<bool> RunWebSocketBridgeAsync(Stream local,
        Func<CancellationToken, Task<byte[]?>> receive)
    {
        byte[] handshake = TgWsProxyProtocol.CreateRelayHandshake(
            TgWsProxyProtocol.IntermediateTag, wireDataCenter: 2);
        using var crypto = TgWsProxyProtocol.CreateCrypto(
            RandomNumberGenerator.GetBytes(TgWsProxyProtocol.KeyMaterialSize),
            RandomNumberGenerator.GetBytes(16), handshake);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        bool relayed = await TgWsProxyServer.BridgeWebSocketAsync(local, receive,
            (_, _) => Task.CompletedTask, crypto, handshake, TgWsProxyProtocol.IntermediateTransport,
            new TgWsProxyOptions(), timeout.Token);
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
