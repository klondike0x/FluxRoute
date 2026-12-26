using System.IO;
using System.Text.Json;

namespace FluxRoute.Updater.Services;

/// <summary>Зафиксированная версия движка и её SHA-256.</summary>
/// <param name="Version">Версия движка Flowseal.</param>
/// <param name="Sha256">SHA-256 архива релиза (нижний регистр, без разделителей).</param>
public sealed record EnginePin(string Version, string Sha256);

internal sealed record PackagedFlowsealRelease(EnginePin Pin, string Source)
{
    internal static PackagedFlowsealRelease Current { get; } = Load();

    private static PackagedFlowsealRelease Load()
    {
        using var stream = typeof(PackagedFlowsealRelease).Assembly
            .GetManifestResourceStream("FluxRoute.FlowsealPin.json")
            ?? throw new InvalidOperationException("В сборке отсутствует пин Flowseal.");
        using var manifest = JsonDocument.Parse(stream);
        var root = manifest.RootElement;
        var version = root.GetProperty("version").GetString();
        var hash = root.GetProperty("sha256").GetString();
        var source = root.GetProperty("source").GetString();
        if (string.IsNullOrWhiteSpace(version) || !EngineUpdateIntegrityPolicy.IsSha256(hash)
            || string.IsNullOrWhiteSpace(source))
        {
            throw new InvalidOperationException("В сборке указан некорректный пин Flowseal.");
        }

        return new PackagedFlowsealRelease(new EnginePin(version, hash!), source);
    }
}

/// <summary>Результат проверки целостности скачанного движка.</summary>
/// <param name="Accepted">Можно ли применять обновление.</param>
/// <param name="ShouldRecordPin">Нужно ли зафиксировать хеш после успешной установки (TOFU).</param>
/// <param name="Source">Источник доверия: пин сборки, ранее сохранённый пин или первая загрузка.</param>
/// <param name="Reason">Причина отказа или пояснение — для журнала.</param>
public sealed record EngineIntegrityResult(
    bool Accepted,
    bool ShouldRecordPin,
    string Source,
    string? Reason);

/// <summary>
/// Проверка целостности обновления движка Flowseal во время работы приложения
/// (ревью 2, блокер 3).
///
/// Upstream не публикует подписей, поэтому используется комбинированная модель:
/// * версия, попавшая в релизный пакет, зафиксирована по SHA-256 при сборке
///   (встроенный пин сборки или <c>engine/flowseal-pin.txt</c> для ранее поставленной версии) —
///   при совпадении версии хеш обязан совпасть, иначе обновление отклоняется;
/// * любая другая версия считается недоверенной и отклоняется; режим «доверие при первой загрузке»
///   (TOFU) включается только явной настройкой пользователя и в этом режиме фиксирует хеш первой
///   успешной загрузки, после чего подмена той же версии отклоняется.
///
/// Это не заменяет подпись релиза, поэтому механизм явно описан в документации: скачанный хеш
/// показывается в журнале, а для максимальной строгости администратор может зафиксировать версию
/// вручную (см. docs/updates.md).
/// </summary>
public static class EngineUpdateIntegrityPolicy
{
    /// <summary>
    /// Принимает решение о применении скачанного архива движка.
    /// </summary>
    /// <param name="targetVersion">Версия скачанного обновления.</param>
    /// <param name="actualSha256">Фактический SHA-256 скачанного архива.</param>
    /// <param name="bundledPin">Пин из сборки (если версия совпадает с поставляемой).</param>
    /// <param name="knownPinSha256">Ранее сохранённый хеш для этой версии (TOFU), если есть.</param>
    /// <param name="allowUnlistedVersion">
    /// Явное согласие пользователя принимать версии, которых нет в доверенном списке (TOFU).
    /// По умолчанию false: незнакомая версия отклоняется (ревью 3).
    /// </param>
    public static EngineIntegrityResult Decide(
        string? targetVersion,
        string? actualSha256,
        EnginePin? bundledPin,
        string? knownPinSha256,
        bool allowUnlistedVersion = false)
    {
        var version = NormalizeVersion(targetVersion);
        var actual = Normalize(actualSha256);

        if (version.Length == 0)
            return new EngineIntegrityResult(false, false, "нет версии", "Не удалось определить версию скачанного движка.");

        if (!IsSha256(actual))
            return new EngineIntegrityResult(false, false, "некорректный хеш", "Скачанный архив движка имеет некорректный SHA-256 — обновление не применено.");

        if (bundledPin is not null && VersionsMatch(bundledPin.Version, version))
        {
            if (!VersionsMatch(bundledPin.Sha256, actual))
            {
                return new EngineIntegrityResult(
                    false,
                    false,
                    "пин сборки",
                    $"Хеш архива движка {version} не совпал с зафиксированным при сборке: ожидался {bundledPin.Sha256}, получен {actual}. Обновление не применено.");
            }

            return new EngineIntegrityResult(true, false, "пин сборки", null);
        }

        var known = Normalize(knownPinSha256);
        if (IsSha256(known))
        {
            if (!string.Equals(known, actual, StringComparison.OrdinalIgnoreCase))
            {
                return new EngineIntegrityResult(
                    false,
                    false,
                    "ранее сохранённый пин",
                    $"Хеш архива движка {version} отличается от ранее сохранённого: ожидался {known}, получен {actual}. Обновление не применено.");
            }

            return new EngineIntegrityResult(true, false, "ранее сохранённый пин", null);
        }

        if (!allowUnlistedVersion)
        {
            // ═══ Ревью 3: без пина версия считается недоверенной. TOFU доступен только явным
            // согласием пользователя — иначе первый же подменённый архив стал бы эталоном. ═══
            return new EngineIntegrityResult(
                false,
                false,
                "нет в доверенном списке",
                $"Версия движка {version} отсутствует в доверенном списке (SHA-256 {actual}). "
                + "Обновите FluxRoute или включите «Разрешать непроверенные версии движка» в настройках, "
                + "если готовы принять хеш этой загрузки как эталон (TOFU).");
        }

        return new EngineIntegrityResult(
            true,
            true,
            "первая загрузка версии (TOFU разрешён явно)",
            $"Для версии {version} пин отсутствует: хеш {actual} будет сохранён после успешной установки.");
    }

    /// <summary>Сравнивает версии без учёта регистра и ведущего «v».</summary>
    public static bool VersionsMatch(string? left, string? right) =>
        string.Equals(NormalizeVersion(left), NormalizeVersion(right), StringComparison.OrdinalIgnoreCase);

    /// <summary>Нормализует версию: без пробелов и ведущего «v».</summary>
    public static string NormalizeVersion(string? version) =>
        (version ?? string.Empty).Trim().TrimStart('v', 'V').Trim();

    /// <summary>Нормализует хеш (нижний регистр, без пробелов и дефисов).</summary>
    public static string Normalize(string? hash) =>
        (hash ?? string.Empty).Replace("-", string.Empty, StringComparison.Ordinal).Trim().ToLowerInvariant();

    /// <summary>Проверяет, что значение похоже на SHA-256.</summary>
    public static bool IsSha256(string? value)
    {
        var normalized = Normalize(value);
        if (normalized.Length != 64)
            return false;

        foreach (var character in normalized)
        {
            var isHex = character is >= '0' and <= '9' or >= 'a' and <= 'f';
            if (!isHex)
                return false;
        }

        return true;
    }
}

/// <summary>
/// Читает пин движка, записанный сборкой релиза рядом с движком (<c>engine/flowseal-pin.txt</c>).
/// </summary>
public static class EnginePinFile
{
    /// <summary>Имя файла фиксации внутри каталога движка.</summary>
    public const string FileName = "flowseal-pin.txt";

    /// <summary>Читает пин; при отсутствии или повреждении файла возвращает null.</summary>
    public static EnginePin? TryRead(string? engineDirectory)
    {
        if (string.IsNullOrWhiteSpace(engineDirectory))
            return null;

        try
        {
            var path = Path.Combine(engineDirectory, FileName);
            if (!File.Exists(path))
                return null;

            string? version = null;
            string? hash = null;
            foreach (var rawLine in File.ReadAllLines(path))
            {
                var line = rawLine.Trim();
                var separatorIndex = line.IndexOf('=');
                if (separatorIndex <= 0)
                    continue;

                var key = line[..separatorIndex].Trim();
                var value = line[(separatorIndex + 1)..].Trim();
                if (key.Equals("version", StringComparison.OrdinalIgnoreCase))
                    version = value;
                else if (key.Equals("sha256", StringComparison.OrdinalIgnoreCase))
                    hash = value;
            }

            if (string.IsNullOrWhiteSpace(version) || !EngineUpdateIntegrityPolicy.IsSha256(hash))
                return null;

            return new EnginePin(version!, EngineUpdateIntegrityPolicy.Normalize(hash));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }
}

/// <summary>
/// Хранилище сохранённых пин-хешей движка (TOFU): «версия → SHA-256 первой успешной загрузки».
/// </summary>
public sealed class EnginePinStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _sync = new();

    public EnginePinStore(string? path = null)
    {
        _path = string.IsNullOrWhiteSpace(path)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FluxRoute",
                "engine-pins.json")
            : path;
    }

    /// <summary>Путь к файлу хранилища.</summary>
    public string FilePath => _path;

    /// <summary>Читает сохранённый хеш версии (или null).</summary>
    public string? GetPin(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;

        lock (_sync)
        {
            var pins = LoadCore();
            return pins.TryGetValue(NormalizeVersion(version!), out var hash) ? hash : null;
        }
    }

    /// <summary>Сохраняет хеш версии (перезапись того же значения идемпотентна).</summary>
    public void SavePin(string version, string sha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);

        lock (_sync)
        {
            var pins = LoadCore();
            pins[NormalizeVersion(version)] = EngineUpdateIntegrityPolicy.Normalize(sha256);
            SaveCore(pins);
        }
    }

    private Dictionary<string, string> LoadCore()
    {
        try
        {
            if (!File.Exists(_path))
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var pins = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_path)) ?? [];
            var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (version, hash) in pins)
            {
                if (!string.IsNullOrWhiteSpace(version) && EngineUpdateIntegrityPolicy.IsSha256(hash))
                    normalized[NormalizeVersion(version)] = EngineUpdateIntegrityPolicy.Normalize(hash);
            }

            return normalized;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveCore(Dictionary<string, string> pins)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        // Атомарная запись: сначала временный файл, затем замена.
        var temporaryPath = _path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(pins, JsonOptions));
        File.Move(temporaryPath, _path, overwrite: true);
    }

    private static string NormalizeVersion(string version) =>
        EngineUpdateIntegrityPolicy.NormalizeVersion(version);
}
