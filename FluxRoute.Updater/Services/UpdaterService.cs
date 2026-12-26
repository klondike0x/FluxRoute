using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FluxRoute.Core.Helpers;
using FluxRoute.Core.Services;
using Microsoft.Extensions.Logging;

namespace FluxRoute.Updater.Services;

public sealed class UpdateInfo
{
    public string Version { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
    public string ReleaseNotes { get; init; } = "";
}

public interface IUpdaterService
{
    string GetLocalVersion(string engineDir);
    Task<(UpdateInfo? update, string? error)> CheckForUpdateAsync(string engineDir, CancellationToken ct = default);
    Task<(UpdateInfo? update, string? error)> GetLatestReleaseAsync(CancellationToken ct = default);
    Task<bool> InstallUpdateAsync(string engineDir, UpdateInfo update, Action<string> onProgress, CancellationToken ct = default);
}

public sealed partial class UpdaterService : IUpdaterService
{
    // ═══ v1.6.0 (#60): Основной источник + fallback-зеркала ═══
    // Первичный URL версии движка (Flowseal, может быть недоступен)
    private const string RemoteVersionUrl =
        "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/main/.service/version.txt";

    // Шаблон ссылки на ZIP-архив релиза
    private const string ZipUrlTemplate =
        "https://github.com/Flowseal/zapret-discord-youtube/releases/download/{0}/zapret-discord-youtube-{0}.zip";

    // Fallback-зеркала для version.txt (включая первичный URL)
    private static readonly string[] FallbackVersionUrls =
    {
        RemoteVersionUrl,
        MirrorUrls.EngineVersionMirrorSf, // ═══ v1.6.0: SourceForge-зеркало ═══
    };

    private const string VersionFile    = "version.txt";
    private const string StagingDirName = ".staging";
    private const string BackupDirName  = ".rollback";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<UpdaterService> _logger;
    private readonly Func<IReadOnlyList<string>>? _getVersionMirrors;

    /// <summary>
    /// Проверка состояния драйвера WinDivert перед заменой файлов движка (ревью 1.7.2, issue #100).
    /// </summary>
    private readonly IWinDivertStateInspector _winDivertInspector;

    /// <summary>
    /// Сохранённые хеши версий движка (TOFU) — защита от подмены уже установленной версии
    /// (ревью 2, блокер 3).
    /// </summary>
    private readonly EnginePinStore _enginePinStore = new();

    /// <summary>Явное согласие пользователя принимать версии движка вне доверенного списка (TOFU).</summary>
    private Func<bool>? _getAllowUnlistedEngineVersions;

    /// <summary>Задаёт поставщика настройки «разрешать непроверенные версии движка».</summary>
    public void SetAllowUnlistedEngineVersionsProvider(Func<bool>? provider) =>
        _getAllowUnlistedEngineVersions = provider;

    public UpdaterService(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
        _logger = null!; // Для обратной совместимости (designer / тесты без DI)
        _winDivertInspector = new WinDivertStateInspector(new ProcessRunner());
    }

    /// <summary>
    /// Конструктор с поддержкой fallback-зеркал.
    /// getVersionMirrors — делегат, возвращающий дополнительные URL зеркал из AppSettings.
    /// </summary>
    public UpdaterService(
        IHttpClientFactory httpClientFactory,
        ILogger<UpdaterService> logger,
        Func<IReadOnlyList<string>>? getVersionMirrors = null,
        IWinDivertStateInspector? winDivertStateInspector = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _getVersionMirrors = getVersionMirrors;
        _winDivertInspector = winDivertStateInspector ?? new WinDivertStateInspector(new ProcessRunner());
    }

    /// <summary>
    /// Fallback-конструктор для WPF designer и юнит-тестов.
    /// Создаёт минимальную фабрику напрямую.
    /// </summary>
    public UpdaterService() : this(new DefaultHttpClientFactory()) { }

    [GeneratedRegex(@"^set\s+""?LOCAL_VERSION=([^""]+)""?", RegexOptions.IgnoreCase)]
    private static partial Regex LocalVersionRegex();

    [GeneratedRegex(@"^(?:[2-9]|[1-9][0-9]+)\.")]
    private static partial Regex Zapret2ReleaseRegex();

    /// <summary>Нормализует версию: убирает префикс 'v', пробелы, приводит к lower</summary>
    private static string NormalizeVersion(string version)
        => version.Trim().TrimStart('v', 'V').Trim().ToLowerInvariant();

    public static bool IsNewerEngineVersion(string installed, string candidate)
    {
        var local = NormalizeVersion(installed);
        var remote = NormalizeVersion(candidate);
        if (Version.TryParse(local, out var localVersion) && Version.TryParse(remote, out var remoteVersion))
            return remoteVersion > localVersion;

        return !Zapret2ReleaseRegex().IsMatch(local) && !string.Equals(local, remote, StringComparison.Ordinal);
    }

    /// <summary>
    /// Читает текущую версию — сначала version.txt (записывается нашим апдейтером),
    /// затем LOCAL_VERSION из service.bat как fallback (для первого запуска без обновлений)
    /// </summary>
    public string GetLocalVersion(string engineDir)
    {
        // Приоритет: version.txt — мы сами его пишем после успешного обновления
        var versionPath = Path.Combine(engineDir, VersionFile);
        if (File.Exists(versionPath))
        {
            try
            {
                var ver = NormalizeVersion(File.ReadAllText(versionPath));
                if (ver.Length > 0 && ver != "unknown")
                    return ver;
            }
            catch { /* fallback ниже */ }
        }

        // Fallback: LOCAL_VERSION из service.bat (до первого обновления через FluxRoute)
        var serviceBat = Path.Combine(engineDir, "service.bat");
        if (File.Exists(serviceBat))
        {
            try
            {
                foreach (var line in File.ReadLines(serviceBat))
                {
                    var match = LocalVersionRegex().Match(line);
                    if (match.Success)
                        return NormalizeVersion(match.Groups[1].Value);
                }
            }
            catch { /* fallback ниже */ }
        }

        return "unknown";
    }

    /// <summary>Сохраняет версию в engine/version.txt</summary>
    private void SaveLocalVersion(string engineDir, string version)
    {
        File.WriteAllText(Path.Combine(engineDir, VersionFile), NormalizeVersion(version));
    }

    /// <summary>
    /// Проверяет обновление через raw.githubusercontent.com — без API лимитов.
    /// Читает .service/version.txt из репозитория Flowseal.
    /// </summary>
    public async Task<(UpdateInfo? update, string? error)> CheckForUpdateAsync(string engineDir, CancellationToken ct = default)
    {
        var (release, error) = await GetLatestReleaseAsync(ct).ConfigureAwait(false);
        if (release is null) return (null, error);

        var local = GetLocalVersion(engineDir);
        if (!IsNewerEngineVersion(local, release.Version)) return (null, null);

        return (release, null);
    }

    /// <summary>
    /// Получает информацию о последнем релизе движка.
    /// Пробует основной URL → пользовательские зеркала → hardcoded fallback-зеркала.
    /// Использует HttpClient с таймаутом 60с и Polly retry (3 попытки).
    /// </summary>
    public async Task<(UpdateInfo? update, string? error)> GetLatestReleaseAsync(CancellationToken ct = default)
    {
        var http = _httpClientFactory.CreateClient(HttpClientNames.Updater);

        // ═══ v1.6.0 (#60): Строим цепочку URL для проверки версии ═══
        var userMirrors = _getVersionMirrors?.Invoke();
        var versionUrls = FallbackHttpHelper.BuildUrlChain(
            RemoteVersionUrl,
            userMirrors,
            FallbackVersionUrls.Skip(1).ToArray()); // Все URL кроме первого (он уже primary)

        var fetchResult = await FallbackHttpHelper.TryFetchFromMirrorsAsync(
            versionUrls, http, _logger, "engine.version", ct).ConfigureAwait(false);

        if (fetchResult is null)
        {
            return (null, "Не удалось проверить версию движка ни через один источник.");
        }

        var (raw, mirrorIndex) = fetchResult.Value;
        var sourceLabel = mirrorIndex == 0 ? "Flowseal" : $"зеркало #{mirrorIndex}";

        if (string.IsNullOrWhiteSpace(raw))
            return (null, $"Пустая версия от {sourceLabel}");

        var remoteVersion = raw.Trim();
        // ═══════════════════════════════════════════════════════════════

        var packaged = PackagedFlowsealRelease.Current;
        if (Zapret2ReleaseRegex().IsMatch(NormalizeVersion(remoteVersion))
            || EngineUpdateIntegrityPolicy.VersionsMatch(remoteVersion, packaged.Pin.Version)
            || (Version.TryParse(NormalizeVersion(remoteVersion), out var remote)
                && Version.TryParse(packaged.Pin.Version, out var pinned) && remote < pinned))
        {
            _logger?.LogInformation("Flowseal: используем закреплённый релиз {Version} для канала zapret1 (версия источника: {RemoteVersion}).",
                packaged.Pin.Version, remoteVersion);
            return (new UpdateInfo
            {
                Version = packaged.Pin.Version,
                DownloadUrl = packaged.Source,
                ReleaseNotes = "Совместимый релиз Flowseal Zapret 1 из доверенного списка."
            }, null);
        }

        var zipUrl = string.Format(ZipUrlTemplate, remoteVersion);

        return (new UpdateInfo
        {
            Version = remoteVersion,
            DownloadUrl = zipUrl,
            ReleaseNotes = $"Загружено через {sourceLabel}"
        }, null);
    }

    /// <summary>Скачивает и устанавливает обновление c полным staging → backup → rollback.
    /// Для скачивания ZIP использует отдельный HttpClient с таймаутом 120+ секунд.</summary>
    public async Task<bool> InstallUpdateAsync(
        string engineDir,
        UpdateInfo update,
        Action<string> onProgress,
        CancellationToken ct = default)
    {
        if (Zapret2ReleaseRegex().IsMatch(NormalizeVersion(update.Version)))
        {
            _logger?.LogWarning("Версия Flowseal {Version} несовместима с каналом zapret1.", update.Version);
            onProgress($"❌ Flowseal {update.Version} использует zapret2. Этот раздел обновляет движок zapret1.");
            return false;
        }

        var tempZip     = Path.Combine(Path.GetTempPath(), "fluxroute_update.zip");
        var tempExtract = Path.Combine(Path.GetTempPath(), "fluxroute_update_extract");
        var stagingDir  = Path.Combine(engineDir, StagingDirName);
        var backupDir   = Path.Combine(engineDir, BackupDirName);

        try
        {
            // ── Шаг 1: Скачиваем ZIP с увеличенным таймаутом ──────────────────────
            onProgress($"📥 Источник: {update.DownloadUrl}");
            onProgress("⬇️ Скачиваем обновление (это может занять несколько минут)...");

            // TLS задаётся на уровне handler'а (SocketsHttpHandler.EnabledSslProtocols в
            // DefaultHttpClientFactory и явный SslProtocols у клиента скачивания). Устаревший
            // ServicePointManager на SocketsHttpHandler не влияет и даёт только SYSLIB0014.

            // Используем отдельный Named HttpClient с таймаутом 300c, retry и явным SSL
            using var http = _httpClientFactory.CreateClient(HttpClientNames.UpdaterDownload);
            var bytes = await http.GetByteArrayAsync(update.DownloadUrl, ct).ConfigureAwait(false);

            // Валидация размера ZIP (защита от HTML-страниц с ошибками)
            if (bytes.Length < 1024)
            {
                onProgress($"❌ Скачанный файл слишком мал ({bytes.Length} байт) — возможно, ошибка сервера");
                return false;
            }

            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            onProgress($"🔒 SHA-256: {hash}");

            // ═══ v1.7.2 (ревью 2, блокер 3): доверенный хеш. Пин из сборки релиза
            // либо ранее сохранённый хеш этой версии; первая загрузка
            // новой версии фиксируется после успешной установки (TOFU). ═══
            var integrity = EvaluateEngineIntegrity(engineDir, update.Version, hash, onProgress);
            if (!integrity.Accepted)
            {
                onProgress($"❌ {integrity.Reason}");
                return false;
            }

            await File.WriteAllBytesAsync(tempZip, bytes, ct).ConfigureAwait(false);

            // ── Шаг 2: Распаковываем в staging ────────────────────────────────────
            onProgress("📦 Распаковываем в staging-директорию...");
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            Directory.CreateDirectory(stagingDir);

            if (Directory.Exists(tempExtract))
                Directory.Delete(tempExtract, recursive: true);
            ZipFile.ExtractToDirectory(tempZip, tempExtract);

            var extractedRoot = FindEngineRoot(tempExtract);
            if (extractedRoot is null)
            {
                onProgress("❌ Не удалось найти файлы в архиве.");
                return false;
            }

            // Копируем в staging (не трогаем engine/ пока всё не готово)
            CopyDirectoryToStaging(extractedRoot, stagingDir);
            onProgress($"✅ Staging подготовлен: {CountFiles(stagingDir)} файлов");

            // ── Шаг 3: Верифицируем манифест staging ──────────────────────────────
            if (!VerifyStaging(stagingDir, onProgress))
                return false;

            // ── Шаг 4: Останавливаем zapret ───────────────────────────────────────
            // ═══ Ревью 4: завершаем только свои процессы движка и не трогаем общую службу драйвера. ═══
            StopOwnedEngineProcesses(engineDir, onProgress);

            await ReportWinDivertStateAsync(onProgress, ct).ConfigureAwait(false);

            // ── Шаг 5: Backup текущего engine/ ────────────────────────────────────
            onProgress("💾 Создаём резервную копию engine/...");
            if (Directory.Exists(backupDir))
                Directory.Delete(backupDir, recursive: true);
            if (Directory.Exists(engineDir))
                CopyDirectoryToStaging(engineDir, backupDir, skipNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { StagingDirName, BackupDirName });
            onProgress($"💾 Резервная копия создана: {CountFiles(backupDir)} файлов");

            // ── Шаг 6: Применяем staging → engine/ ────────────────────────────────
            onProgress("🔄 Применяем обновление...");
            var staging = ApplyStaging(stagingDir, engineDir, onProgress);

            if (staging.Failed.Count > 0)
            {
                onProgress($"⚠️ Не удалось записать {staging.Failed.Count} файл(ов). Откатываемся...");
                var rolled = TryRollback(backupDir, engineDir, onProgress);
                var deferredRestored = RestoreDeferredUpdates(backupDir, engineDir, onProgress);
                onProgress(rolled ? "↩️ Откат выполнен." : "❌ Откат не удался — проверьте папку .rollback вручную.");
                if (!deferredRestored)
                    onProgress("❌ Не удалось полностью восстановить очередь отложенного обновления; проверьте engine/pending-update.txt и файлы *.new.");
                return false;
            }

            if (staging.Deferred.Count > 0)
            {
                // ═══ Ревью 4: занятые файлы (обычно bin\WinDivert64.sys при загруженном драйвере)
                // не мешают обновлению и не требуют остановки общей службы драйвера: они будут
                // заменены при следующем запуске приложения. ═══
                onProgress($"ℹ️ Занятые файлы ({staging.Deferred.Count}) будут заменены при следующем запуске FluxRoute: "
                    + $"{string.Join(", ", staging.Deferred.Take(3))}");
            }

            // ── Шаг 7: Фиксируем установленную версию ────────────────────────────
            SaveLocalVersion(engineDir, update.Version);

            // TOFU pin записываем только после полного применения файлов и версии.
            // Ошибка распаковки, проверки, установки или rollback до этой точки не должна
            // навсегда закреплять хеш архива, который фактически не был установлен.
            if (integrity.ShouldRecordPin)
            {
                try
                {
                    _enginePinStore.SavePin(update.Version, hash);
                    onProgress($"🔐 Хеш версии {NormalizeVersion(update.Version)} зафиксирован для будущих обновлений.");
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    onProgress($"❌ Не удалось зафиксировать хеш версии {NormalizeVersion(update.Version)}: {ex.Message}. Откатываем обновление...");
                    var rolled = TryRollback(backupDir, engineDir, onProgress);
                    var deferredRestored = RestoreDeferredUpdates(backupDir, engineDir, onProgress);
                    var previousVersion = Path.Combine(backupDir, VersionFile);
                    var currentVersion = Path.Combine(engineDir, VersionFile);
                    try
                    {
                        if (File.Exists(previousVersion))
                            File.Copy(previousVersion, currentVersion, overwrite: true);
                        else if (File.Exists(currentVersion))
                            File.Delete(currentVersion);
                    }
                    catch (Exception restoreError) when (restoreError is not OutOfMemoryException)
                    {
                        onProgress($"❌ Не удалось восстановить version.txt: {restoreError.Message}");
                        rolled = false;
                    }

                    if (!rolled || !deferredRestored)
                        onProgress("❌ Откат после ошибки сохранения pin завершён не полностью; проверьте папку engine вручную.");
                    return false;
                }
            }

            onProgress($"✅ Обновление {NormalizeVersion(update.Version)} установлено!");

            // Чистим staging и backup после успешного обновления
            TryDeleteDir(stagingDir);
            TryDeleteDir(backupDir);

            return true;
        }
        catch (TaskCanceledException)
        {
            onProgress("❌ Сервер GitHub не отвечает. Проверьте интернет-соединение и попробуйте позже.");
            return false;
        }
        catch (OperationCanceledException)
        {
            onProgress("⚠️ Обновление отменено.");
            return false;
        }
        catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException)
        {
            onProgress("❌ Не удалось установить защищённое соединение с GitHub. Проверьте интернет-соединение или попробуйте скачать обновление вручную через браузер.");
            return false;
        }
        catch (HttpRequestException ex) when (ex.InnerException is TimeoutException)
        {
            onProgress("❌ Сервер GitHub не отвечает. Проверьте интернет-соединение и попробуйте позже.");
            return false;
        }
        catch (Exception ex)
        {
            onProgress($"❌ Ошибка: {ex.Message}");
            return false;
        }
        finally
        {
            try { File.Delete(tempZip); } catch { }
            try { Directory.Delete(tempExtract, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Проверяет целостность скачанного архива движка по зафиксированному или ранее сохранённому хешу
    /// (ревью 2, блокер 3). Ошибка проверки означает отказ от установки.
    /// </summary>
    private EngineIntegrityResult EvaluateEngineIntegrity(
        string engineDir,
        string version,
        string actualHash,
        Action<string> onProgress)
    {
        var packagedPin = PackagedFlowsealRelease.Current.Pin;
        var bundledPin = EngineUpdateIntegrityPolicy.VersionsMatch(packagedPin.Version, version)
            ? packagedPin
            : EnginePinFile.TryRead(engineDir);
        var knownPin = _enginePinStore.GetPin(version);
        var allowUnlisted = _getAllowUnlistedEngineVersions?.Invoke() ?? false;
        var result = EngineUpdateIntegrityPolicy.Decide(version, actualHash, bundledPin, knownPin, allowUnlisted);

        if (result.Accepted)
        {
            onProgress($"🔐 Проверка целостности движка: {result.Source}" +
                       (result.Reason is null ? string.Empty : $". {result.Reason}"));
        }

        _logger?.LogInformation(
            "Engine integrity check for {Version}: accepted={Accepted}, source={Source}, reason={Reason}",
            version, result.Accepted, result.Source, result.Reason);

        return result;
    }

    /// <summary>
    /// Сообщает состояние драйвера WinDivert и предупреждает, если его файл придётся заменить
    /// отложенно. Общая служба драйвера не останавливается (ревью 4).
    /// </summary>
    private async Task ReportWinDivertStateAsync(Action<string> onProgress, CancellationToken ct)
    {
        WinDivertStateSnapshot snapshot;
        try
        {
            snapshot = await _winDivertInspector.QueryAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            onProgress($"⚠️ Не удалось проверить состояние драйвера WinDivert: {ex.Message}");
            return;
        }

        if (snapshot.State is WinDivertServiceState.Stopped or WinDivertServiceState.NotInstalled)
            return;

        if (snapshot.MarkedForDeletion)
        {
            onProgress("⚠️ Служба WinDivert помечена Windows на удаление: файл драйвера будет заменён "
                + "при следующем запуске приложения (после перезагрузки Windows).");
            return;
        }

        onProgress($"ℹ️ Драйвер WinDivert: {snapshot.Describe()}. Общая служба драйвера не останавливается — "
            + "занятый файл драйвера будет заменён при следующем запуске FluxRoute.");
    }

    /// <summary>
    /// Завершает только свои процессы движка FluxRoute (по каталогу движка). Общая служба драйвера
    /// WinDivert и чужие <c>winws.exe</c> не затрагиваются (ревью 4).
    /// </summary>
    private static void StopOwnedEngineProcesses(string engineDir, Action<string> onProgress)
    {
        onProgress("⏹ Завершаем свои процессы движка перед заменой файлов...");
        var killed = OwnedProcessPolicy.KillOwned(engineDir, onProgress: onProgress);

        if (killed == 0)
            onProgress("ℹ️ Своих запущенных процессов движка не найдено.");
    }


    // ═══ Ревью 4: остановка служб (zapret, WinDivert) из обновления убрана полностью. ═══
    /// <summary>Ищет папку с BAT файлами внутри распакованного архива (до 2 уровней)</summary>
    private static string? FindEngineRoot(string extractRoot)
    {
        // Проверяем первый уровень вложенности
        foreach (var dir in Directory.EnumerateDirectories(extractRoot))
        {
            if (Directory.GetFiles(dir, "*.bat").Length > 0)
                return dir;

            // Проверяем второй уровень (для вложенных архивов)
            foreach (var subDir in Directory.EnumerateDirectories(dir))
            {
                if (Directory.GetFiles(subDir, "*.bat").Length > 0)
                    return subDir;
            }
        }

        // Или сразу в корне
        if (Directory.GetFiles(extractRoot, "*.bat").Length > 0)
            return extractRoot;

        return null;
    }

    // ── Вспомогательные методы ────────────────────────────────────────────────

    /// <summary>Проверяем что staging содержит минимально необходимые файлы запуска.</summary>
    private static bool VerifyStaging(string stagingDir, Action<string> onProgress)
    {
        var batFiles = Directory.GetFiles(stagingDir, "*.bat", SearchOption.AllDirectories);
        if (batFiles.Length == 0)
        {
            onProgress("❌ Staging не прошёл верификацию: *.bat файлы не найдены.");
            return false;
        }

        onProgress($"🔍 Верификация staging: *.bat файлов найдено — {batFiles.Length}");
        return true;
    }

    /// <summary>
    /// Копирует содержимое source в dest для staging и backup.
    /// Пользовательские файлы не копируются в staging, но сохраняются при backup.
    /// </summary>
    private static void CopyDirectoryToStaging(string source, string dest, HashSet<string>? skipNames = null)
    {
        Directory.CreateDirectory(dest);

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(source, file);
            var topSegment   = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];

            if (skipNames is not null && skipNames.Contains(topSegment, StringComparer.OrdinalIgnoreCase))
                continue;

            var destFile = Path.Combine(dest, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
            File.Copy(file, destFile, overwrite: true);
        }
    }

    /// <summary>
    /// Применяет staging → engine/. Пропускает пользовательские файлы.
    /// Возвращает список относительных путей файлов, которые не удалось записать.
    /// </summary>
    /// <summary>Итог применения staging: файлы с ошибкой и файлы, замену которых отложили.</summary>
    internal sealed record StagingApplyResult(List<string> Failed, List<string> Deferred);

    /// <summary>Только блокировки файла допускают отложенную замену при следующем запуске.</summary>
    internal static bool IsSharingOrLockViolation(IOException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var win32Error = exception.HResult & 0xFFFF;
        return win32Error is 32 or 33; // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
    }

    /// <summary>Удаляет временный файл, не роняя обновление при ошибке (ревью 5).</summary>
    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Временный файл удалит следующее обновление.
        }
    }

    internal static StagingApplyResult ApplyStaging(string stagingDir, string engineDir, Action<string> onProgress)
    {
        var failedFiles = new List<string>();
        var deferredFiles = new List<string>();

        foreach (var file in Directory.EnumerateFiles(stagingDir, "*", SearchOption.AllDirectories))
        {
            var fileName     = Path.GetFileName(file);
            if (IsUserFile(fileName)) continue;

            var relativePath = Path.GetRelativePath(stagingDir, file);
            var destFile     = Path.Combine(engineDir, relativePath);

            Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);

            try
            {
                if (!TryCopyFileWithRetry(file, destFile))
                {
                    // Файл заблокирован — пробуем атомарную замену через временное имя.
                    var tmp = destFile + ".upd";
                    File.Copy(file, tmp, overwrite: true);
                    File.Move(tmp, destFile, overwrite: true);
                }
            }
            catch (IOException writeError) when (IsSharingOrLockViolation(writeError))
            {
                // ═══ Ревью 4: занятый файл откладываем — его заменит приложение при следующем
                // запуске (PendingFileUpdates), без остановки чужого драйвера и чужих процессов. ═══
                // Промежуточный *.upd после неудачной замены не оставляем (ревью 5).
                TryDeleteFile(destFile + ".upd");

                try
                {
                    PendingFileUpdates.DeferFile(engineDir, file, relativePath);
                    deferredFiles.Add(relativePath);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    onProgress($"⚠️ Не удалось отложить {relativePath}: {ex.Message}");
                    failedFiles.Add(relativePath);
                }

                continue;
            }
            catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException)
            {
                // ACL, read-only, диск заполнен и прочие постоянные ошибки не исправятся при
                // следующем запуске. Считаем их ошибкой применения, чтобы инициировать rollback.
                TryDeleteFile(destFile + ".upd");
                onProgress($"⚠️ Не удалось записать {relativePath}: {writeError.Message}");
                failedFiles.Add(relativePath);
                continue;
            }

            try
            {
                // Актуальная версия уже в engine: старая отложенная копия этого же файла больше
                // не должна применяться при следующем запуске поверх более нового обновления.
                PendingFileUpdates.RemovePending(engineDir, relativePath);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                onProgress($"⚠️ Не удалось снять отложенную замену {relativePath}: {ex.Message}");
                failedFiles.Add(relativePath);
            }
        }

        if (failedFiles.Count > 0)
            onProgress($"⚠️ Не записаны: {string.Join(", ", failedFiles.Take(5))}");

        return new StagingApplyResult(failedFiles, deferredFiles);
    }

    /// <summary>
    /// Пытается откатить engine/ из backup. Возвращает true при полном успехе.
    /// </summary>
    internal static bool TryRollback(string backupDir, string engineDir, Action<string> onProgress)
    {
        if (!Directory.Exists(backupDir))
        {
            onProgress("❌ Backup-директория не найдена — откат невозможен.");
            return false;
        }

        onProgress("↩️ Откат: восстанавливаем файлы из .rollback...");
        var failed = new List<string>();

        // Сначала удаляем файлы, появившиеся только в staging: копирование backup поверх них
        // оставило бы новый исполняемый файл в уже откатившемся движке (например, если запись TOFU
        // pin завершилась ошибкой после успешного применения релиза).
        foreach (var file in Directory.EnumerateFiles(engineDir, "*", SearchOption.AllDirectories)
                     .Where(path => !IsUpdaterWorkingFile(engineDir, path)))
        {
            var relativePath = Path.GetRelativePath(engineDir, file);
            var backupFile = Path.Combine(backupDir, relativePath);
            if (File.Exists(backupFile))
                continue;

            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                onProgress($"⚠️ Откат: не удалось удалить новый файл {relativePath}: {ex.Message}");
                failed.Add(relativePath);
            }
        }

        foreach (var file in Directory.EnumerateFiles(backupDir, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(backupDir, file);
            var destFile     = Path.Combine(engineDir, relativePath);

            Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
            if (!TryCopyFileWithRetry(file, destFile))
                failed.Add(relativePath);
        }

        if (failed.Count > 0)
        {
            onProgress($"⚠️ Откат: не восстановлено {failed.Count} файл(ов).");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Возвращает очередь отложенной замены к состоянию до текущей попытки обновления.
    /// Backup создан до ApplyStaging и содержит прежний marker и все прежние *.new файлы.
    /// </summary>
    private static bool RestoreDeferredUpdates(string backupDir, string engineDir, Action<string> onProgress)
    {
        var success = true;
        try
        {
            foreach (var file in Directory.EnumerateFiles(engineDir, "*", SearchOption.AllDirectories)
                         .Where(path => path.EndsWith(PendingFileUpdates.PendingSuffix, StringComparison.OrdinalIgnoreCase))
                         .Where(path => !IsUpdaterWorkingFile(engineDir, path)))
            {
                try { File.Delete(file); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    onProgress($"⚠️ Не удалось удалить отложенный файл {Path.GetRelativePath(engineDir, file)}: {ex.Message}");
                    success = false;
                }
            }

            var backupMarker = Path.Combine(backupDir, PendingFileUpdates.MarkerFileName);
            var engineMarker = Path.Combine(engineDir, PendingFileUpdates.MarkerFileName);
            if (File.Exists(engineMarker))
                File.Delete(engineMarker);

            if (!Directory.Exists(backupDir))
                return false;

            foreach (var file in Directory.EnumerateFiles(backupDir, "*", SearchOption.AllDirectories)
                         .Where(path => path.EndsWith(PendingFileUpdates.PendingSuffix, StringComparison.OrdinalIgnoreCase)))
            {
                var relativePath = Path.GetRelativePath(backupDir, file);
                var destination = Path.Combine(engineDir, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }

            if (File.Exists(backupMarker))
                File.Copy(backupMarker, engineMarker, overwrite: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            onProgress($"⚠️ Не удалось восстановить очередь отложенного обновления: {ex.Message}");
            success = false;
        }

        return success;
    }

    private static bool IsUpdaterWorkingFile(string engineDir, string path)
    {
        var relativePath = Path.GetRelativePath(engineDir, path);
        var firstSegment = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return firstSegment.Equals(BackupDirName, StringComparison.OrdinalIgnoreCase)
            || firstSegment.Equals(StagingDirName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Повторяет копирование после остановки службы: Windows ещё может
    /// удерживать handle драйвера во время асинхронной выгрузки.
    /// </summary>
    private static bool TryCopyFileWithRetry(string source, string destination)
    {
        const int attempts = 12;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                File.Copy(source, destination, overwrite: true);
                return true;
            }
            catch (IOException) when (attempt + 1 < attempts)
            {
                Thread.Sleep(250);
            }
            catch (UnauthorizedAccessException) when (attempt + 1 < attempts)
            {
                Thread.Sleep(250);
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private static int CountFiles(string dir) =>
        Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count()
            : 0;

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    /// <summary>Файлы которые НЕ перезаписываем при обновлении (пользовательские)</summary>
    private static bool IsUserFile(string fileName)
    {
        var userFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ipset-exclude-user.txt",
            "list-general-user.txt",
            "list-exclude-user.txt"
        };
        return userFiles.Contains(fileName);
    }
}
