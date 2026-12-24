using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Issue #104: состояние маршрутов TG WS Proxy должно переживать перезапуск приложения и ПК —
/// иначе после включения компьютера первое подключение Telegram снова перебирало все маршруты
/// с таймаутами 8 с на подключение и 10 с на ожидание ответа.
/// </summary>
public sealed class TgProxyRouteStateStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "FluxRouteTests", Guid.NewGuid().ToString("N"));

    private string StatePath => Path.Combine(_directory, "tg-proxy-routes.json");

    [Fact]
    public void Load_ReturnsEmpty_WhenFileDoesNotExist()
    {
        var store = new TgProxyRouteStateStore(StatePath);

        var state = store.Load();

        Assert.Empty(state.PreferredRoutes);
        Assert.Empty(state.CooldownUntilUtcTicks);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsPreferredRoutesAndFutureCooldowns()
    {
        var store = new TgProxyRouteStateStore(StatePath);
        var futureTicks = DateTimeOffset.UtcNow.AddMinutes(2).UtcTicks;
        store.Save(new TgProxyRouteState(
            new Dictionary<string, string> { ["2|main"] = "direct:kws2.web.telegram.org" },
            new Dictionary<string, long> { ["2|main|front:example.co.uk"] = futureTicks }));

        var state = store.Load();

        Assert.Equal("direct:kws2.web.telegram.org", state.PreferredRoutes["2|main"]);
        Assert.Equal(futureTicks, state.CooldownUntilUtcTicks["2|main|front:example.co.uk"]);
    }

    [Fact]
    public void Load_DropsExpiredCooldowns()
    {
        var store = new TgProxyRouteStateStore(StatePath);
        store.Save(new TgProxyRouteState(
            new Dictionary<string, string>(),
            new Dictionary<string, long>
            {
                ["stale"] = DateTimeOffset.UtcNow.AddMinutes(-5).UtcTicks,
                ["fresh"] = DateTimeOffset.UtcNow.AddMinutes(5).UtcTicks
            }));

        var state = store.Load();

        Assert.False(state.CooldownUntilUtcTicks.ContainsKey("stale"));
        Assert.True(state.CooldownUntilUtcTicks.ContainsKey("fresh"));
    }

    [Fact]
    public void Load_ReturnsEmpty_WhenFileIsCorrupted()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(StatePath, "{ это не json");
        var store = new TgProxyRouteStateStore(StatePath);

        var state = store.Load();

        Assert.Empty(state.PreferredRoutes);
        Assert.Empty(state.CooldownUntilUtcTicks);
    }

    [Fact]
    public void Save_DoesNotThrow_WhenDirectoryCannotBeCreated()
    {
        // Реальный сбой: на пути к файлу лежит обычный файл, поэтому каталог создать нельзя.
        Directory.CreateDirectory(_directory);
        var blockingFile = Path.Combine(_directory, "blocking");
        File.WriteAllText(blockingFile, "не каталог");
        var store = new TgProxyRouteStateStore(Path.Combine(blockingFile, "routes.json"));

        var exception = Record.Exception(() => store.Save(TgProxyRouteState.Empty));

        Assert.Null(exception);
        Assert.False(File.Exists(store.FilePath));
        // Состояние маршрутов — оптимизация: прокси продолжает работать без него.
        Assert.Empty(store.Load().PreferredRoutes);
    }

    [Fact]
    public void Save_WritesAtomically_WithoutTemporaryLeftovers()
    {
        var store = new TgProxyRouteStateStore(StatePath);

        store.Save(new TgProxyRouteState(
            new Dictionary<string, string> { ["2|main"] = "direct:kws2.web.telegram.org" },
            new Dictionary<string, long>()));

        Assert.True(File.Exists(StatePath));
        Assert.False(File.Exists(StatePath + ".tmp"));
    }

    [Fact]
    public async Task AllWebSocketRoutesCooling_SkipsRetryAndAllowsTcpFallback()
    {
        var stateStore = new TgProxyRouteStateStore(StatePath);
        stateStore.Save(new TgProxyRouteState(
            new Dictionary<string, string>(),
            new Dictionary<string, long>
            {
                [TgWsProxyServer.BuildRouteStateKey(2, isMedia: false, "direct:kws2.web.telegram.org")] =
                    DateTimeOffset.UtcNow.AddMinutes(1).UtcTicks,
                [TgWsProxyServer.BuildRouteStateKey(2, isMedia: false, "direct:kws2-1.web.telegram.org")] =
                    DateTimeOffset.UtcNow.AddMinutes(1).UtcTicks
            }));

        await using var server = new TgWsProxyServer(routeStateStore: stateStore);
        server.RestoreRouteState();
        var info = new TgWsProxyProtocol.HandshakeInfo(
            DataCenter: 2,
            IsMedia: false,
            IsTest: false,
            WireDataCenter: 2,
            ProtocolTag: TgWsProxyProtocol.IntermediateTag,
            TransportWord: TgWsProxyProtocol.IntermediateTransport,
            ClientKeyMaterial: new byte[TgWsProxyProtocol.KeyMaterialSize]);

        var routes = server.OrderWebSocketCandidates(info, new TgWsProxyOptions
        {
            CloudflareEnabled = false
        });

        Assert.Empty(routes);
    }

    [Fact]
    public async Task AllRoutesCooling_OnlyOneEarlyProbeWhileTcpAlsoPaused()
    {
        var store = new TgProxyRouteStateStore(StatePath);
        await using var server = new TgWsProxyServer(routeStateStore: store);
        var info = new TgWsProxyProtocol.HandshakeInfo(2, false, false, 2,
            TgWsProxyProtocol.IntermediateTag, TgWsProxyProtocol.IntermediateTransport,
            new byte[TgWsProxyProtocol.KeyMaterialSize]);
        var options = new TgWsProxyOptions { CloudflareEnabled = false };
        var ws = server.OrderWebSocketCandidates(info, options);
        var cooldowns = ws.Select(c => c.RouteKey).Concat(server.OrderTcpFallbackCandidates(info, options).Select(c => c.RouteKey))
            .ToDictionary(k => TgWsProxyServer.BuildRouteStateKey(2, false, k), _ => DateTimeOffset.UtcNow.AddMinutes(2).UtcTicks);
        cooldowns[TgWsProxyServer.BuildRouteStateKey(2, false, ws[1].RouteKey)] = DateTimeOffset.UtcNow.AddMinutes(1).UtcTicks;
        store.Save(new TgProxyRouteState(new Dictionary<string, string>(), cooldowns));
        server.RestoreRouteState();
        Assert.Equal(ws[1], Assert.Single(server.OrderWebSocketCandidates(info, options)));
        Assert.Empty(server.OrderWebSocketCandidates(info, options));
        Assert.Empty(server.OrderTcpFallbackCandidates(info, options));
    }

    [Fact]
    public void ResolveDataCenterTargets_PreservesCustomPrimaryAndAddsKnownDefaultFallback()
    {
        var targets = TgWsProxyServer.ResolveDataCenterTargets(2, isTest: false, new TgWsProxyOptions
        {
            DataCenterTargets = new Dictionary<int, string> { [2] = "149.154.167.220" }
        });

        Assert.Equal(new[] { "149.154.167.220", "149.154.167.51" }, targets);
    }

    [Fact]
    public void ResolveDataCenterTargets_DoesNotDuplicateConfiguredDefault()
    {
        var targets = TgWsProxyServer.ResolveDataCenterTargets(2, isTest: false, new TgWsProxyOptions
        {
            DataCenterTargets = new Dictionary<int, string> { [2] = "149.154.167.51" }
        });

        Assert.Equal(new[] { "149.154.167.51" }, targets);
    }

    [Fact]
    public async Task OrderTcpFallbackCandidates_SkipsCoolingCustomTargetAndUsesDefaultDc()
    {
        string[] ports = ["443", "80", "5222"];
        var stateStore = new TgProxyRouteStateStore(StatePath);
        stateStore.Save(new TgProxyRouteState(
            new Dictionary<string, string>(),
            ports.ToDictionary(
                port => TgWsProxyServer.BuildRouteStateKey(2, false, $"tcp:149.154.167.220:{port}"),
                _ => DateTimeOffset.UtcNow.AddMinutes(1).UtcTicks,
                StringComparer.Ordinal)));

        await using var server = new TgWsProxyServer(routeStateStore: stateStore);
        server.RestoreRouteState();
        var info = new TgWsProxyProtocol.HandshakeInfo(
            DataCenter: 2,
            IsMedia: false,
            IsTest: false,
            WireDataCenter: 2,
            ProtocolTag: TgWsProxyProtocol.IntermediateTag,
            TransportWord: TgWsProxyProtocol.IntermediateTransport,
            ClientKeyMaterial: new byte[TgWsProxyProtocol.KeyMaterialSize]);

        var candidates = server.OrderTcpFallbackCandidates(info, new TgWsProxyOptions
        {
            DataCenterTargets = new Dictionary<int, string> { [2] = "149.154.167.220" }
        });

        Assert.Equal(new[]
        {
            new TgWsProxyServer.TcpFallbackCandidate("149.154.167.51", 443, "tcp:149.154.167.51:443"),
            new TgWsProxyServer.TcpFallbackCandidate("149.154.167.51", 80, "tcp:149.154.167.51:80"),
            new TgWsProxyServer.TcpFallbackCandidate("149.154.167.51", 5222, "tcp:149.154.167.51:5222")
        }, candidates);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
        catch
        {
            // Временный каталог может быть занят — тесты на этом не строятся.
        }
    }
}
