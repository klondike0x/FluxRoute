using System.Net;
using System.Net.Sockets;
using System.Text;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Issue #104 и ревью 1.7.2: разрешение имён для TG WS Proxy.
/// Системный DNS и DoH опрашиваются параллельно (первый непустой ответ побеждает), DoH не
/// блокирует холодное подключение, а после полного отказа DoH уходит на паузу.
/// </summary>
public sealed class TgProxyDnsResolverTests
{
    [Fact]
    public async Task ResolveIpv4Async_PrefersFastSystemAnswer_WhenDohIsSlow()
    {
        var dohSlow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resolver = new TgWsProxyDnsResolver(
            dohHandler: new StubHandler(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10));
                return JsonResponse("203.0.113.99");
            }),
            systemResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("198.51.100.7") }),
            dohTimeout: TimeSpan.FromSeconds(15));

        var startedAt = DateTimeOffset.UtcNow;
        var ip = await resolver.ResolveIpv4Async("kws2.web.telegram.org", CancellationToken.None);

        Assert.Equal("198.51.100.7", ip);
        Assert.True(DateTimeOffset.UtcNow - startedAt < TimeSpan.FromSeconds(3),
            "Холодное разрешение не должно ждать блокированный DoH.");
        dohSlow.TrySetResult(true);
    }

    [Fact]
    public async Task ResolveIpv4Async_SystemWinnerIsNotCachedAndDohCanReplaceIt()
    {
        var dohStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDoh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var systemCalls = 0;
        using var resolver = new TgWsProxyDnsResolver(
            dohHandler: new StubHandler(async (_, token) =>
            {
                dohStarted.TrySetResult();
                await releaseDoh.Task.WaitAsync(token);
                return JsonResponse("203.0.113.71");
            }),
            systemResolver: async (_, token) =>
            {
                if (Interlocked.Increment(ref systemCalls) == 1)
                    return [IPAddress.Parse("198.51.100.71")];

                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return [];
            });

        Assert.Equal("198.51.100.71", await resolver.ResolveIpv4Async("kws2.web.telegram.org", CancellationToken.None));
        await dohStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        releaseDoh.TrySetResult();

        // Wait for the detached DoH continuation to publish its validated answer in the cache.
        var deadline = DateTime.UtcNow.AddSeconds(3);
        string? answer = null;
        while (DateTime.UtcNow < deadline && answer != "203.0.113.71")
        {
            await Task.Delay(20);
            answer = await resolver.ResolveIpv4Async("kws2.web.telegram.org", CancellationToken.None);
        }

        Assert.Equal("203.0.113.71", answer);
        Assert.Equal(1, systemCalls);
    }

    [Fact]
    public async Task ResolveIpv4Async_SystemWinnerDoesNotCancelDohOrPutItIntoCooldown()
    {
        var dohCalls = 0;
        var firstDohStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDohStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDoh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resolver = new TgWsProxyDnsResolver(
            dohHandler: new StubHandler(async (_, token) =>
            {
                var call = Interlocked.Increment(ref dohCalls);
                if (call == 1)
                    firstDohStarted.TrySetResult();
                else if (call == 2)
                    secondDohStarted.TrySetResult();

                await releaseDoh.Task.WaitAsync(token);

                return JsonResponse("203.0.113.98");
            }),
            systemResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("198.51.100.98") }));

        Assert.Equal("198.51.100.98", await resolver.ResolveIpv4Async("first.example", CancellationToken.None));
        await firstDohStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal("198.51.100.98", await resolver.ResolveIpv4Async("second.example", CancellationToken.None));
        await secondDohStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, dohCalls);

        releaseDoh.TrySetResult();
    }

    [Fact]
    public async Task ResolveIpv4Async_FallsBackToDoh_WhenSystemResolverFails()
    {
        using var resolver = new TgWsProxyDnsResolver(
            dohHandler: new StubHandler(() => Task.FromResult(JsonResponse("203.0.113.10"))),
            systemResolver: (_, _) => throw new SocketException());

        var ip = await resolver.ResolveIpv4Async("kws2.web.telegram.org", CancellationToken.None);

        Assert.Equal("203.0.113.10", ip);
    }

    [Fact]
    public async Task ResolveIpv4Async_UsesJsonDohRequest()
    {
        Uri? captured = null;
        string? acceptHeader = null;
        using var resolver = new TgWsProxyDnsResolver(
            dohHandler: new StubHandler(request =>
            {
                captured = request.RequestUri;
                acceptHeader = request.Headers.Accept.ToString();
                return Task.FromResult(JsonResponse("203.0.113.11"));
            }),
            systemResolver: (_, _) => throw new SocketException());

        var ip = await resolver.ResolveIpv4Async("kws2.web.telegram.org", CancellationToken.None);

        Assert.Equal("203.0.113.11", ip);
        Assert.NotNull(captured);
        // Cloudflare отдаёт JSON только с ct=application/dns-json — иначе первая попытка всегда пустая.
        Assert.Contains("ct=application/dns-json", captured!.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("name=kws2.web.telegram.org", captured.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("type=A", captured.Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("application/dns-json", acceptHeader!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ResolveIpv4Async_DefaultDohEndpointsUseBootstrapIndependentIpAddresses()
    {
        var endpoints = new List<Uri>();
        using var resolver = new TgWsProxyDnsResolver(
            dohHandler: new StubHandler(request =>
            {
                endpoints.Add(request.RequestUri!);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }),
            systemResolver: (_, _) => throw new SocketException());

        Assert.Null(await resolver.ResolveIpv4Async("kws2.web.telegram.org", CancellationToken.None));

        Assert.Collection(endpoints,
            first =>
            {
                Assert.Equal("1.1.1.1", first.Host);
                Assert.Contains("ct=application/dns-json", first.Query, StringComparison.OrdinalIgnoreCase);
            },
            second => Assert.Equal("8.8.8.8", second.Host));
    }

    [Fact]
    public async Task ResolveIpv4Async_CachesAnswer_BetweenCalls()
    {
        var calls = 0;
        using var resolver = new TgWsProxyDnsResolver(
            dohHandler: new StubHandler(() => Task.FromResult(JsonResponse("203.0.113.12"))),
            systemResolver: (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(new[] { IPAddress.Parse("198.51.100.12") });
            });

        var first = await resolver.ResolveIpv4Async("kws2.web.telegram.org", CancellationToken.None);
        var second = await resolver.ResolveIpv4Async("kws2.web.telegram.org", CancellationToken.None);

        Assert.Equal(first, second);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ResolveIpv4Async_ReturnsNull_WhenBothSourcesFail()
    {
        using var resolver = new TgWsProxyDnsResolver(
            dohHandler: new StubHandler(() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))),
            systemResolver: (_, _) => throw new SocketException());

        var ip = await resolver.ResolveIpv4Async("kws2.web.telegram.org", CancellationToken.None);

        Assert.Null(ip);
    }

    [Fact]
    public async Task ResolveIpv4Async_PausesDoh_AfterTotalFailure()
    {
        var dohCalls = 0;
        using var resolver = new TgWsProxyDnsResolver(
            // DoH заблокирован: запросы падают с сетевой ошибкой (как при блокировке провайдером).
            dohHandler: new StubHandler(() =>
            {
                Interlocked.Increment(ref dohCalls);
                throw new HttpRequestException("connection blocked");
            }),
            systemResolver: (_, _) => throw new SocketException(),
            dohEndpoints: ["https://doh-1.test/resolve", "https://doh-2.test/resolve"]);

        // Системный резолвер не отвечает и DoH недоступен — оба эндпоинта проверены один раз.
        Assert.Null(await resolver.ResolveIpv4Async("first.example", CancellationToken.None));
        var callsAfterFirst = dohCalls;
        Assert.Equal(2, callsAfterFirst);

        // Пауза после полного отказа: следующий хост не тратит время на заблокированный DoH.
        Assert.Null(await resolver.ResolveIpv4Async("second.example", CancellationToken.None));
        Assert.Equal(callsAfterFirst, dohCalls);
    }

    [Fact]
    public async Task ResolveIpv4Async_ReturnsLiteralIp_AndRejectsIpv6Literal()
    {
        var dohCalls = 0;
        using var resolver = new TgWsProxyDnsResolver(
            dohHandler: new StubHandler(() =>
            {
                Interlocked.Increment(ref dohCalls);
                return Task.FromResult(JsonResponse("203.0.113.30"));
            }),
            systemResolver: (_, _) => throw new SocketException());

        Assert.Equal("149.154.167.220", await resolver.ResolveIpv4Async("149.154.167.220", CancellationToken.None));
        Assert.Null(await resolver.ResolveIpv4Async("2001:db8::1", CancellationToken.None));
        Assert.Equal(0, dohCalls);
    }

    [Fact]
    public async Task ResolveIpv4Async_RespectsCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        using var resolver = new TgWsProxyDnsResolver(
            dohHandler: new StubHandler(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10));
                return JsonResponse("203.0.113.40");
            }),
            systemResolver: async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return [];
            });

        var task = resolver.ResolveIpv4Async("kws2.web.telegram.org", cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    private static HttpResponseMessage JsonResponse(string ip) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            $$"""{"Status":0,"Answer":[{"name":"kws2.web.telegram.org","type":1,"TTL":60,"data":"{{ip}}"}]}""",
            Encoding.UTF8,
            "application/dns-json")
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHandler(Func<Task<HttpResponseMessage>> handler)
            : this((_, _) => handler())
        {
        }

        public StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
            : this((request, _) => handler(request))
        {
        }

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            _handler(request, ct);
    }
}
