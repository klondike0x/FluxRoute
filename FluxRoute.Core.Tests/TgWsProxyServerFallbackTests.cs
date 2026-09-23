using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

public sealed class TgWsProxyServerFallbackTests
{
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
