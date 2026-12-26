using System.IO;
using System.Text.Json;

namespace FluxRoute.Services;

/// <summary>
/// Состояние маршрутов TG WS Proxy между запусками приложения (issue #104):
/// последний удачный маршрут для каждого DC и паузы для неудачных.
///
/// Без этого после перезагрузки ПК прокси снова начинал с «нуля»: первый клиент Telegram
/// последовательно перебирал все маршруты с таймаутами 8 с на подключение и 10 с на ожидание
/// ответа, из-за чего подключение занимало десятки секунд.
/// </summary>
/// <param name="PreferredRoutes">Последний удачный маршрут: ключ «dc|media|main» → RouteKey.</param>
/// <param name="CooldownUntilUtcTicks">
/// До какого момента маршрут считается неудачным (UTC-тики). Абсолютное время, а не
/// <c>Environment.TickCount64</c>: после перезагрузки счётчик тиков начинается заново.
/// </param>
internal sealed record TgProxyRouteState(
    IReadOnlyDictionary<string, string> PreferredRoutes,
    IReadOnlyDictionary<string, long> CooldownUntilUtcTicks)
{
    public static readonly TgProxyRouteState Empty = new(
        new Dictionary<string, string>(StringComparer.Ordinal),
        new Dictionary<string, long>(StringComparer.Ordinal));
}

/// <summary>Читает и сохраняет состояние маршрутов TG WS Proxy в небольшом JSON-файле.</summary>
internal sealed class TgProxyRouteStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly string _path;

    public TgProxyRouteStateStore(string? path = null)
    {
        _path = string.IsNullOrWhiteSpace(path)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FluxRoute",
                "tg-proxy-routes.json")
            : path;
    }

    public string FilePath => _path;

    /// <summary>Читает состояние; при любой ошибке возвращает пустое (состояние маршрутов не критично).</summary>
    public TgProxyRouteState Load()
    {
        try
        {
            if (!File.Exists(_path))
                return TgProxyRouteState.Empty;

            var state = JsonSerializer.Deserialize<TgProxyRouteState>(
                File.ReadAllText(_path), JsonOptions);
            if (state is null)
                return TgProxyRouteState.Empty;

            var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
            var cooldowns = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var (key, until) in state.CooldownUntilUtcTicks)
            {
                if (until > nowTicks)
                    cooldowns[key] = until;
            }

            return new TgProxyRouteState(
                new Dictionary<string, string>(state.PreferredRoutes, StringComparer.Ordinal),
                cooldowns);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return TgProxyRouteState.Empty;
        }
    }

    /// <summary>Сохраняет состояние атомарно; ошибки записи не влияют на работу прокси.</summary>
    public void Save(TgProxyRouteState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var temporaryPath = _path + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(temporaryPath, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Состояние маршрутов — оптимизация, а не условие работы прокси.
        }
    }
}
