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
