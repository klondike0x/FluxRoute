using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using Microsoft.Win32;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

using FluxRoute.Core.Services;
namespace FluxRoute.Updater.Services;

/// <summary>Информация о доступном обновлении самого приложения FluxRoute.</summary>
public sealed class AppUpdateInfo
{
    public string Version { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
    public string TagName { get; init; } = "";
}

public interface IAppUpdaterService
{
    /// <summary>Возвращает текущую версию из сборки (например "1.4.0").</summary>
    string GetCurrentVersion();

    /// <summary>Проверяет наличие нового релиза FluxRoute.
    /// Сначала GitHub REST API (с токеном если есть GH_TOKEN/GITHUB_TOKEN).
    /// При 403 или ошибке сети — авто-переключение на Atom-ленту (без лимитов).
    /// Результат кэшируется на 1 час.</summary>
    Task<(AppUpdateInfo? update, string? error)> CheckForAppUpdateAsync(CancellationToken ct = default);

    /// <summary>Скачивает новый exe и запускает bat-замену, затем завершает текущий процесс.</summary>
    Task<(bool success, string? error)> DownloadAndApplyAsync(AppUpdateInfo update, Action<string> onProgress, CancellationToken ct = default);
}

public class AppUpdaterService : IAppUpdaterService
{
    // GitHub REST API для получения последнего релиза
    private const string GitHubApiReleasesUrl =
        "https://api.github.com/repos/klondike0x/FluxRoute/releases/latest";

    // Atom-лента релизов — fallback при лимитах API (не является GitHub API, лимитов нет)
    private const string ReleasesAtomUrl =
        "https://github.com/klondike0x/FluxRoute/releases.atom";

    // Прямой URL скачивания (не API, CDN GitHub — лимитов нет)
    private const string DownloadUrlTemplate =
        "https://github.com/klondike0x/FluxRoute/releases/download/{0}/FluxRoute-{0}-portable.zip";

    private const string InstallerDownloadUrlTemplate =
        "https://github.com/klondike0x/FluxRoute/releases/download/{0}/FluxRoute-{0}-installer.exe";

    private const string InstallerRegistryKey = @"Software\FluxRoute";

    // Не делать HTTP-запрос чаще одного раза в час
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);

    private readonly IHttpClientFactory _httpClientFactory;

    // In-memory кэш: сохраняем результат последней проверки
    private (AppUpdateInfo? update, string? error) _cachedResult;
    private DateTime _cacheExpiresAt = DateTime.MinValue;

    private readonly ISignatureVerifier _signatureVerifier;
    private readonly Func<string> _getPublicKeyPath;

    public AppUpdaterService(
        IHttpClientFactory httpClientFactory,
        ISignatureVerifier? signatureVerifier = null,
        Func<string>? getPublicKeyPath = null)
    {
        _httpClientFactory = httpClientFactory;

        // ═══ Ревью 3: подпись манифеста релиза проверяется, когда это возможно (gpg + ключ + .asc). ═══
        _signatureVerifier = signatureVerifier ?? new GpgSignatureVerifier();
        _getPublicKeyPath = getPublicKeyPath
            ?? (() => Path.Combine(AppContext.BaseDirectory, UpdateSignaturePolicy.PublicKeyFileName));
    }

    /// <summary>Fallback для дизайнера / тестов.</summary>
    public AppUpdaterService() : this(new DefaultHttpClientFactory()) { }

    public virtual string GetCurrentVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
        var v = asm.GetName().Version;
        return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    public async Task<(AppUpdateInfo? update, string? error)> CheckForAppUpdateAsync(CancellationToken ct = default)
    {
        // Возвращаем кэш если TTL не истёк
        if (DateTime.UtcNow < _cacheExpiresAt)
            return _cachedResult;

        // ═══ ШАГ 1: Пробуем GitHub REST API ═══
        var (apiResult, apiError, apiWasRateLimited) = await TryGitHubApiAsync(ct).ConfigureAwait(false);

        if (apiResult is not null || apiError is null)
        {
            // API вернул результат (update или null = актуальная версия) — кэшируем и возвращаем
            _cachedResult = (apiResult, null);
            _cacheExpiresAt = DateTime.UtcNow + CacheTtl;
            return _cachedResult;
        }

        // Если API вернул 403 (rate limit) или сетевую ошибку — логируем и падаем на Atom
        if (apiWasRateLimited || apiError is not null)
        {
            System.Diagnostics.Trace.TraceInformation(
                $"AppUpdater: GitHub API недоступен ({apiError}). Переключаюсь на Atom-ленту.");

            return await TryAtomFallbackAsync(ct).ConfigureAwait(false);
        }

        // Недостижимо, но на всякий случай
        return (null, apiError ?? "Неизвестная ошибка");
    }

    /// <summary>Пытается получить информацию о последнем релизе через GitHub REST API.
    /// Возвращает (null, null, false) если текущая версия актуальна.
    /// Возвращает (null, error, true) при 403 Rate Limit.
    /// Возвращает (null, error, false) при других ошибках.</summary>
    private async Task<(AppUpdateInfo? update, string? error, bool wasRateLimited)> TryGitHubApiAsync(CancellationToken ct)
    {
        try
        {
            using var http = _httpClientFactory.CreateClient(HttpClientNames.AppUpdater);
            http.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
            // Версия берётся из сборки: зашитая строка устаревала при каждом релизе (ревью 2).
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"FluxRoute/{GetCurrentVersion()}");

            // Если задан токен через переменную окружения — используем (увеличивает лимит с 60 до 5000/ч)
            var token = Environment.GetEnvironmentVariable("GH_TOKEN")
                     ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
            {
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using var response = await http.GetAsync(GitHubApiReleasesUrl, ct).ConfigureAwait(false);

            // ═══ 403 = Rate Limit Exceeded → Atom fallback ═══
            if ((int)response.StatusCode == 403)
            {
                var resetTime = response.Headers.TryGetValues("X-RateLimit-Reset", out var resetValues)
                    ? resetValues.FirstOrDefault()
                    : null;
                var errorMsg = "Превышен лимит GitHub API (403).";
                if (!string.IsNullOrWhiteSpace(token))
                    errorMsg += " Токен задан, но лимит исчерпан — подождите или проверьте токен.";
                else
                    errorMsg += " Без токена лимит 60 запросов/ч. Переключение на Atom...";
                return (null, errorMsg, true);
            }

            if (!response.IsSuccessStatusCode)
            {
                return (null, $"GitHub API вернул {(int)response.StatusCode}", false);
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            // Парсим tag_name из ответа
            using var doc = JsonDocument.Parse(json);
            var tagName = doc.RootElement.TryGetProperty("tag_name", out var tagProp)
                ? tagProp.GetString()
                : null;

            if (string.IsNullOrWhiteSpace(tagName))
            {
                return (null, "GitHub API: не найден tag_name", false);
            }

            if (!IsValidSemVerTag(tagName))
            {
                return (null, $"GitHub API: некорректный тег: {tagName}", false);
            }

            var remoteVersion = tagName.TrimStart('v', 'V');
            var localVersion = GetCurrentVersion();

            if (!System.Version.TryParse(remoteVersion, out var remote) ||
                !System.Version.TryParse(localVersion, out var local))
            {
                return (null, $"GitHub API: не удалось распознать версии: remote={remoteVersion}, local={localVersion}", false);
            }

            if (remote <= local)
            {
                return (null, null, false); // актуальная версия
            }

            return (new AppUpdateInfo
            {
                Version = remoteVersion,
                TagName = tagName,
                DownloadUrl = string.Format(DownloadUrlTemplate, tagName)
            }, null, false);
        }
        catch (HttpRequestException ex)
        {
            return (null, $"Ошибка сети при запросе к GitHub API: {ex.Message}", false);
        }
        catch (TaskCanceledException)
        {
            return (null, "Таймаут запроса к GitHub API", false);
        }
        catch (JsonException ex)
        {
            return (null, $"Ошибка парсинга ответа GitHub API: {ex.Message}", false);
        }
        catch (Exception ex)
        {
            return (null, $"GitHub API: {ex.Message}", false);
        }
    }

    /// <summary>Fallback: получает информацию о последнем релизе через Atom-ленту GitHub (без лимитов).</summary>
    private async Task<(AppUpdateInfo? update, string? error)> TryAtomFallbackAsync(CancellationToken ct)
    {
        try
        {
            using var http = _httpClientFactory.CreateClient(HttpClientNames.AppUpdater);
            var xml = await http.GetStringAsync(ReleasesAtomUrl, ct).ConfigureAwait(false);

            var tagName = ParseLatestTagFromAtom(xml);
            if (string.IsNullOrWhiteSpace(tagName))
            {
                _cachedResult = (null, "Atom: не удалось найти последний релиз");
                _cacheExpiresAt = DateTime.UtcNow + CacheTtl;
                return _cachedResult;
            }

            if (!IsValidSemVerTag(tagName))
            {
                _cachedResult = (null, $"Atom: некорректный тег релиза: {tagName}");
                _cacheExpiresAt = DateTime.UtcNow + CacheTtl;
                return _cachedResult;
            }

            var remoteVersion = tagName.TrimStart('v', 'V');
            var localVersion = GetCurrentVersion();

            if (!System.Version.TryParse(remoteVersion, out var remote) ||
                !System.Version.TryParse(localVersion, out var local))
            {
                _cachedResult = (null, $"Atom: не удалось распознать версии: remote={remoteVersion}, local={localVersion}");
                _cacheExpiresAt = DateTime.UtcNow + CacheTtl;
                return _cachedResult;
            }

            if (remote <= local)
            {
                _cachedResult = (null, null);
                _cacheExpiresAt = DateTime.UtcNow + CacheTtl;
                return _cachedResult;
            }

            _cachedResult = (new AppUpdateInfo
            {
                Version = remoteVersion,
                TagName = tagName,
                DownloadUrl = string.Format(DownloadUrlTemplate, tagName)
            }, null);
            _cacheExpiresAt = DateTime.UtcNow + CacheTtl;
            return _cachedResult;
        }
        catch (HttpRequestException ex)
        {
            _cachedResult = (null, $"Atom: ошибка сети: {ex.Message}");
            _cacheExpiresAt = DateTime.UtcNow + CacheTtl;
            return _cachedResult;
        }
        catch (TaskCanceledException)
        {
            _cachedResult = (null, "Atom: таймаут запроса");
            _cacheExpiresAt = DateTime.UtcNow + CacheTtl;
            return _cachedResult;
        }
        catch (Exception ex)
        {
            _cachedResult = (null, $"Atom: ошибка: {ex.Message}");
            _cacheExpiresAt = DateTime.UtcNow + CacheTtl;
            return _cachedResult;
        }
    }

    /// <summary>
    /// Проверяет, что тег соответствует semver и не содержит суффиксов форков.
    /// </summary>
    private static bool IsValidSemVerTag(string tag)
    {
        var clean = tag.TrimStart('v', 'V');
        return Version.TryParse(clean, out _) &&
               !tag.Contains("AI", StringComparison.OrdinalIgnoreCase) &&
               !tag.Contains("fork", StringComparison.OrdinalIgnoreCase) &&
               !tag.Contains("custom", StringComparison.OrdinalIgnoreCase) &&
               !tag.Contains("-", StringComparison.Ordinal); // без pre-release суффиксов
    }

    /// <summary>
    /// Извлекает тег последнего релиза из Atom XML.
    /// Atom-лента GitHub: первый &lt;entry&gt; = самый свежий релиз.
    /// Формат id внутри entry: tag:github.com,2008:Repository/123456789/v1.4.1
    /// </summary>
    private static string? ParseLatestTagFromAtom(string xml)
    {
        const string entryOpen = "<entry>";
        const string idOpen    = "<id>tag:github.com,";
        const string idClose   = "</id>";

        var entryStart = xml.IndexOf(entryOpen, StringComparison.Ordinal);
        if (entryStart < 0) return null;

        var idStart = xml.IndexOf(idOpen, entryStart, StringComparison.Ordinal);
        if (idStart < 0) return null;

        var idEnd = xml.IndexOf(idClose, idStart, StringComparison.Ordinal);
        if (idEnd < 0) return null;

        var idContent = xml[idStart..idEnd];
        var lastSlash = idContent.LastIndexOf('/');
        if (lastSlash < 0) return null;

        return idContent[(lastSlash + 1)..].Trim();
    }

    /// <summary>
    /// Определяет, запущено ли приложение из установки Inno Setup.
    /// Новые установщики оставляют маркер в HKLM, а fallback по unins*.exe
    /// поддерживает версии, установленные до появления маркера.
    /// </summary>
    public virtual bool IsInstallerInstallation()
    {
        var exePath = Process.GetCurrentProcess().MainModule?.FileName;
        var exeDirectory = string.IsNullOrWhiteSpace(exePath)
            ? null
            : Path.GetDirectoryName(exePath);

        if (string.IsNullOrWhiteSpace(exeDirectory))
            return false;

        var normalizedDirectory = NormalizeDirectoryPath(exeDirectory);

        if (OperatingSystem.IsWindows())
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var installKey = baseKey.OpenSubKey(InstallerRegistryKey);
                    var installLocation = installKey?.GetValue("InstallLocation") as string;

                    if (!string.IsNullOrWhiteSpace(installLocation) &&
                        string.Equals(
                            normalizedDirectory,
                            NormalizeDirectoryPath(installLocation),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    Trace.TraceInformation($"AppUpdater: не удалось проверить маркер installer: {ex.Message}");
                }
            }
        }

        try
        {
            return Directory.EnumerateFiles(exeDirectory, "unins*.exe", SearchOption.TopDirectoryOnly).Any();
        }
        catch (Exception ex)
        {
            Trace.TraceInformation($"AppUpdater: не удалось проверить uninstaller: {ex.Message}");
            return false;
        }
    }

    /// <summary>Возвращает пакет обновления в зависимости от типа текущей установки.</summary>
    public virtual string GetPreferredDownloadUrl(AppUpdateInfo update)
    {
        ArgumentNullException.ThrowIfNull(update);

        if (!IsInstallerInstallation())
            return update.DownloadUrl;

        var tagName = string.IsNullOrWhiteSpace(update.TagName)
            ? $"v{update.Version}"
            : update.TagName;

        return string.Format(InstallerDownloadUrlTemplate, tagName);
    }

    /// <summary>
    /// Проверяет GPG-подпись манифеста релиза, если в окружении есть gpg и ключ релизов;
    /// иначе установка продолжается с проверкой хеша и предупреждением (ревью 3).
    /// </summary>
    /// <summary>
    /// Проверяет GPG-подпись <b>того же</b> файла манифеста, по которому сверялся пакет.
    /// Если gpg и публичный ключ релизов есть — подпись обязательна (ревью 4).
    /// </summary>
    /// <param name="manifestPath">Путь к уже скачанному манифесту (использован для проверки хеша).</param>
    /// <param name="tagName">Тег релиза для адреса файла подписи.</param>
    /// <param name="onProgress">Сообщения в журнал.</param>
    /// <param name="ct">Токен отмены.</param>
    private async Task<SignatureVerificationResult> VerifyManifestSignatureAsync(
        string manifestPath,
        string tagName,
        Action<string> onProgress,
        CancellationToken ct)
    {
        var gpgPath = _signatureVerifier.GpgPath;
        var publicKeyPath = _getPublicKeyPath();

        if (!UpdateSignaturePolicy.IsVerificationAvailable(gpgPath, publicKeyPath)
            || !await _signatureVerifier.IsUsableAsync(ct).ConfigureAwait(false))
        {
            var skipped = UpdateSignaturePolicy.DecideSignatureUnavailable(
                verificationAvailable: false,
                details: null);
            onProgress($"⚠️ {skipped.Reason}");
            return skipped;
        }

        var signaturePath = Path.Combine(Path.GetDirectoryName(manifestPath) ?? Path.GetTempPath(), UpdateSignaturePolicy.SignatureFileName);

        try
        {
            using var http = _httpClientFactory.CreateClient(HttpClientNames.AppUpdater);
            var signatureUrl = UpdateSignaturePolicy.BuildSignatureUrl(tagName);
            var bytes = await http.GetByteArrayAsync(signatureUrl, ct).ConfigureAwait(false);
            await File.WriteAllBytesAsync(signaturePath, bytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            TryDeleteFile(signaturePath);
            var failed = UpdateSignaturePolicy.DecideSignatureUnavailable(verificationAvailable: true, details: ex.Message);
            onProgress($"❌ {failed.Reason}");
            return failed;
        }

        try
        {
            var result = await _signatureVerifier
                .VerifyAsync(manifestPath, signaturePath, publicKeyPath, ct)
                .ConfigureAwait(false);

            onProgress(result.Verified
                ? "🔏 Подпись манифеста релиза подтверждена GPG-ключом (проверен тот же файл манифеста, что и хеш пакета)"
                : $"⚠️ {result.Reason}");

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return UpdateSignaturePolicy.Decide(
                verificationPossible: true,
                signatureVerified: false,
                details: ex.Message);
        }
        finally
        {
            TryDeleteFile(signaturePath);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceInformation($"AppUpdater: не удалось удалить {path}: {ex.Message}");
        }
    }

    /// <summary>
    /// Проверяет скачанный артефакт по опубликованному манифесту релиза (SHA256SUMS.txt).
    /// ═══ v1.7.2 (ревью): раньше хеш только печатался в журнал. Теперь несовпадение или отсутствие
    /// манифеста означает отказ от установки — обновление не применяется.
    /// </summary>
    internal async Task<(bool ok, string? error)> VerifyArtifactIntegrityAsync(
        AppUpdateInfo update,
        string artifactFileName,
        string actualHash,
        Action<string> onProgress,
        CancellationToken ct)
    {
        var tagName = string.IsNullOrWhiteSpace(update.TagName) ? $"v{update.Version}" : update.TagName.Trim();
        var manifestUrl = UpdateIntegrityPolicy.BuildManifestUrl(tagName);

        // ═══ Ревью 4–5: манифест скачивается ОДИН раз в приватный уникальный каталог, и хеш пакета,
        // и GPG-подпись проверяются по одному и тому же файлу; после проверки подписи хеш манифеста
        // перепроверяется, поэтому подмена файла в промежутке обнаруживается (TOCTOU). ═══
        using var workspace = new UpdateManifestWorkspace
        {
        };
        var manifestPath = workspace.ManifestPath;

        try
        {
            onProgress("🔎 Сверяем хеш пакета с SHA256SUMS.txt релиза...");
            using var http = _httpClientFactory.CreateClient(HttpClientNames.AppUpdater);
            var content = await http.GetStringAsync(manifestUrl, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(manifestPath, content, ct).ConfigureAwait(false);

            var manifest = UpdateManifest.Parse(content);
            if (manifest is null)
            {
                return (false,
                    "Манифест целостности релиза пуст или не разобран — обновление не применено. "
                    + "Скачайте релиз вручную со страницы Releases.");
            }

            if (!manifest.Verify(artifactFileName, actualHash, out var reason))
            {
                return (false,
                    $"Проверка целостности обновления не пройдена: {reason}. Обновление не применено — "
                    + "скачайте релиз вручную со страницы Releases.");
            }

            onProgress("✅ Хеш пакета совпал с SHA256SUMS.txt релиза");

            var manifestHashBefore = UpdateIntegrityPolicy.ComputeFileHash(manifestPath);

            // Подпись проверяется по ЭТОМУ ЖЕ файлу манифеста.
            var signature = await VerifyManifestSignatureAsync(manifestPath, tagName, onProgress, ct)
                .ConfigureAwait(false);
            if (!signature.AllowsInstallation)
                return (false, signature.Reason);

            // ═══ Ревью 5, 13: тот же ли манифест остался после проверки подписи. Проверка выполняется
            // ВСЕГДА, в том числе в режиме «только SHA-256» (без GPG): иначе манифест можно было бы
            // подменить между проверкой и установкой, и доверие опиралось бы лишь на скачанный хеш. ═══
            if (!string.Equals(
                    manifestHashBefore,
                    UpdateIntegrityPolicy.ComputeFileHash(manifestPath),
                    StringComparison.OrdinalIgnoreCase))
            {
                return (false,
                    "Манифест релиза изменился во время проверки подписи — обновление не применено. "
                    + "Скачайте релиз вручную со страницы Releases.");
            }

            return (true, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (false,
                $"Не удалось проверить целостность обновления ({ex.Message}) — обновление не применено. "
                + "Скачайте релиз вручную со страницы Releases.");
        }
    }

    private static string NormalizeDirectoryPath(string path)
    {
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public async Task<(bool success, string? error)> DownloadAndApplyAsync(
        AppUpdateInfo update,
        Action<string> onProgress,
        CancellationToken ct = default)
    {
        var exePath = Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrWhiteSpace(exePath))
            return (false, "Не удалось определить путь к исполняемому файлу");

        // Предварительная проверка: exe доступен для чтения
        try
        {
            using var testStream = File.Open(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        catch (Exception ex)
        {
            return (false, $"Нет доступа к исполняемому файлу: {ex.Message}");
        }

        var exeDir = Path.GetDirectoryName(exePath)!;
        var installerInstallation = IsInstallerInstallation();
        var downloadUrl = GetPreferredDownloadUrl(update);
        var tempZip = Path.Combine(Path.GetTempPath(), $"FluxRoute_{update.Version}.zip");
        var tempInstaller = Path.Combine(Path.GetTempPath(), $"FluxRoute_{update.Version}_installer.exe");
        var tempDir = Path.Combine(Path.GetTempPath(), $"FluxRoute_{update.Version}_extracted");
        var batPath = Path.Combine(Path.GetTempPath(), "_FluxRoute_updater.bat");
        var tempArtifact = installerInstallation ? tempInstaller : tempZip;

        try
        {
            // ── 1. Скачиваем zip ──────────────────────────────────────────
            var packageName = installerInstallation ? "installer" : "portable-архив";
            onProgress($"⬇️ Скачиваем FluxRoute v{update.Version} ({packageName})...");

            using var http = _httpClientFactory.CreateClient(HttpClientNames.AppUpdater);

            using var response = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                return (false, $"Ошибка скачивания: {(int)response.StatusCode} {response.ReasonPhrase}");

            await using (var stream = await response.Content.ReadAsStreamAsync(ct))
            await using (var file = File.Create(tempArtifact))
                await stream.CopyToAsync(file, ct);

            // Проверяем что скачанный пакет не пустой
            var artifactInfo = new FileInfo(tempArtifact);
            if (!artifactInfo.Exists || artifactInfo.Length < 1024)
                return (false, $"Скачанный файл повреждён или пуст (размер: {artifactInfo.Length} байт)");

            var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(tempArtifact, ct)));
            onProgress($"🔒 SHA-256: {hash}");

            // ═══ v1.7.2 (ревью): доверенный хеш из манифеста релиза обязателен для установки ═══
            var artifactFileName = Path.GetFileName(new Uri(downloadUrl).AbsolutePath);
            var integrity = await VerifyArtifactIntegrityAsync(update, artifactFileName, hash, onProgress, ct)
                .ConfigureAwait(false);
            if (!integrity.ok)
            {
                TryDeleteArtifacts(batPath, tempZip, tempDir);
                return (false, integrity.error);
            }

            onProgress("✅ Загрузка завершена");

            if (installerInstallation)
            {
                // Installer сам запросит UAC, обновит существующую установку по AppId
                // и не затронет пользовательские файлы, которых нет в publish/.
                var installerPid = Process.GetCurrentProcess().Id;
                var installerExePath = Path.Combine(exeDir, Path.GetFileName(exePath));

                // ═══ Ревью 4: BAT завершает только процессы нашего движка (по каталогу установки)
                // и не останавливает общую службу драйвера WinDivert. ═══
                var engineDirectory = OwnedProcessPolicy.GetEngineDirectory(exeDir);
                var ownedKillCommand = OwnedProcessPolicy.BuildOwnedKillPowerShellCommand(engineDirectory);
                var ownedRunningCheck = OwnedProcessPolicy.BuildOwnedRunningCheckPowerShellCommand(engineDirectory);
                var installerBat = $"""
                    @echo off
                    chcp 65001 > nul
                    echo [FluxRoute Updater] Ожидаем завершения процесса PID {installerPid}...
                    :waitloop
                    tasklist /FI "PID eq {installerPid}" 2>NUL | find /I "{installerPid}" > NUL
                    if not errorlevel 1 (
                        timeout /t 1 /nobreak > nul
                        goto waitloop
                    )
                    echo [FluxRoute Updater] Завершаем только свои процессы движка (%~dp0engine), не трогая другие программы...
                    powershell -NoProfile -ExecutionPolicy Bypass -Command "{ownedKillCommand}"
                    echo [FluxRoute Updater] Ожидаем завершения своих процессов движка...
                    set /a wait_winws_count=0
                    :wait_winws_after_installer
                    powershell -NoProfile -ExecutionPolicy Bypass -Command "{ownedRunningCheck}"
                    if not errorlevel 1 goto engines_stopped_after_installer
                    set /a wait_winws_count+=1
                    if %wait_winws_count% GEQ 30 goto update_abort_after_installer
                    timeout /t 1 /nobreak > nul
                    goto wait_winws_after_installer

                    :update_abort_after_installer
                    echo [FluxRoute Updater] Свои процессы движка не завершились за 30 секунд. Обновление отменено.
                    del /F /Q "{tempInstaller}" > nul 2>&1
                    start "" "{installerExePath}"
                    exit /b 1
                    :engines_stopped_after_installer
                    echo [FluxRoute Updater] Устанавливаем v{update.Version} через installer...
                    start "" /wait "{tempInstaller}" /SILENT /NORESTART /CLOSEAPPLICATIONS
                    if errorlevel 1 exit /b 1
                    del /F /Q "{tempInstaller}" > nul 2>&1
                    echo [FluxRoute Updater] Запускаем FluxRoute v{update.Version}...
                    start "" "{installerExePath}"
                    del "%~f0"
                    """;

                await File.WriteAllTextAsync(batPath, installerBat, System.Text.Encoding.UTF8, ct);
                onProgress("🚀 Запускаем installer с правами администратора...");

                Process.Start(UpdateElevationPolicy.CreateBatLaunch(batPath, needsElevation: true));

                return (true, null);
            }

            // ── 2. Распаковываем portable zip ─────────────────────────────
            onProgress("📦 Распаковываем архив...");
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
            ZipFile.ExtractToDirectory(tempZip, tempDir);

            var extractedExe = Directory.GetFiles(tempDir, "FluxRoute.exe", SearchOption.AllDirectories)
                                         .FirstOrDefault();
            if (extractedExe is null)
                return (false, "FluxRoute.exe не найден внутри архива");

            onProgress("✅ Архив распакован");

            // ── 3. Записываем bat-заменщик ────────────────────────────────
            var pid        = Process.GetCurrentProcess().Id;
            // ═══ Ревью 4: только свои процессы, без глобальных taskkill и без остановки WinDivert. ═══
            var portableEngineDirectory = OwnedProcessPolicy.GetEngineDirectory(exeDir);
            var portableOwnedKillCommand = OwnedProcessPolicy.BuildOwnedKillPowerShellCommand(portableEngineDirectory);
            var portableOwnedRunningCheck = OwnedProcessPolicy.BuildOwnedRunningCheckPowerShellCommand(portableEngineDirectory);
            var newExeName = Path.GetFileName(exePath);
            var newExePath = Path.Combine(exeDir, newExeName);
            var extractedSourceDir = Path.GetDirectoryName(extractedExe)!;
            var enginePinExistsCommand = FluxRoute.Core.Services.AppUpdateCopyPolicy
                .BuildEnginePinExistsCommand(extractedSourceDir);
            var enginePinRobocopyCommand = FluxRoute.Core.Services.AppUpdateCopyPolicy
                .BuildEnginePinRobocopyCommand(extractedSourceDir, exeDir);

            // ═══ v1.7.2 (issue #100): аргументы копирования берём из общего правила обновления,
            // чтобы portable и installer исключали один и тот же набор (engine/ и mods/).
            var robocopyArguments = FluxRoute.Core.Services.AppUpdateCopyPolicy
                .BuildRobocopyCommand(extractedSourceDir, exeDir);
            var touchSourceCommand = FluxRoute.Core.Services.AppUpdateCopyPolicy
                .BuildTouchSourceCommand(extractedSourceDir);

            var bat = $"""
                @echo off
                chcp 65001 > nul
                echo [FluxRoute Updater] Ожидаем завершения процесса PID {pid}...
                :waitloop
                tasklist /FI "PID eq {pid}" 2>NUL | find /I "{pid}" > NUL
                if not errorlevel 1 (
                    timeout /t 1 /nobreak > nul
                    goto waitloop
                )
                echo [FluxRoute Updater] Завершаем только свои процессы движка (%~dp0engine), не трогая другие программы...
                powershell -NoProfile -ExecutionPolicy Bypass -Command "{portableOwnedKillCommand}"
                echo [FluxRoute Updater] Ожидаем завершения своих процессов движка...
                set /a wait_winws_count=0
                :wait_winws_after_update
                powershell -NoProfile -ExecutionPolicy Bypass -Command "{portableOwnedRunningCheck}"
                if not errorlevel 1 goto engines_stopped_after_update
                set /a wait_winws_count+=1
                if %wait_winws_count% GEQ 30 goto update_abort_after_update
                timeout /t 1 /nobreak > nul
                goto wait_winws_after_update

                :update_abort_after_update
                echo [FluxRoute Updater] Свои процессы движка не завершились за 30 секунд. Обновление отменено.
                del /F /Q "{tempZip}" > nul 2>&1
                rd /S /Q "{tempDir}" > nul 2>&1
                start "" "{newExePath}"
                rem Окно updater скрыто, поэтому об отказе сообщаем отдельной консолью:
                rem иначе UI уже отрапортовал успех, а пользователь просто видит прежнюю версию.
                start "" cmd /c "echo [FluxRoute Updater] Обновление не установлено: свои процессы движка не остановились. Запущена прежняя версия. & timeout /t 25 /nobreak > nul"
                exit /b 1
                :engines_stopped_after_update
                {enginePinExistsCommand}
                echo [FluxRoute Updater] Обновляем bundled pin доверия движка, сохраняя остальные файлы engine/...
                robocopy {enginePinRobocopyCommand}
                set "engine_pin_copy_code=%ERRORLEVEL%"
                if %engine_pin_copy_code% GEQ 8 goto update_abort_engine_pin
                echo [FluxRoute Updater] Обновляем время изменения файлов пакета (чтобы robocopy не пропустил их)...
                {touchSourceCommand}
                echo [FluxRoute Updater] Устанавливаем v{update.Version}...
                rem ═══ v1.7.2 (issue #100): engine/ и mods/ не перезаписываем. Движок Flowseal
                rem обновляется отдельно, а подмена engine\bin\WinDivert64.sys у ещё загруженного
                rem драйвера ломала запуск winws.exe до перезагрузки Windows. Настройки и логи
                rem пользователя тоже не трогаем. Тот же набор исключений использует installer
                rem (AppUpdateCopyPolicy.PreservedDirectories), поэтому поведение совпадает.
                robocopy {robocopyArguments}
                set "robocopy_code=%ERRORLEVEL%"
                rem У robocopy коды 0..7 — успех (файлы скопированы), 8 и выше — ошибка.
                if %robocopy_code% GEQ 8 (
                    echo [FluxRoute Updater] Ошибка копирования файлов обновления (robocopy %robocopy_code%).
                    pause
                    exit /b 1
                )
                if not exist "{exeDir}\engine\bin\WinDivert64.sys" (
                    echo [FluxRoute Updater] Внимание: engine\bin\WinDivert64.sys не найден — обновите движок Flowseal в приложении.
                    timeout /t 8 /nobreak > nul
                )
                echo [FluxRoute Updater] Файлы приложения обновлены (engine/ и mods/ сохранены).
                echo [FluxRoute Updater] Очищаем временные файлы...
                del /F /Q "{tempZip}" > nul 2>&1
                rd /S /Q "{tempDir}" > nul 2>&1
                echo [FluxRoute Updater] Запускаем FluxRoute v{update.Version}...
                start "" "{newExePath}"
                del "%~f0"
                exit /b 0

                :update_abort_engine_pin
                echo [FluxRoute Updater] Не удалось обновить bundled pin доверия движка. Приложение не обновлено.
                del /F /Q "{tempZip}" > nul 2>&1
                rd /S /Q "{tempDir}" > nul 2>&1
                start "" "{newExePath}"
                start "" cmd /c "echo [FluxRoute Updater] Пакет не содержит доступный engine\flowseal-pin.txt или не удалось скопировать его. & timeout /t 25 /nobreak > nul"
                exit /b 1
                """;

            await File.WriteAllTextAsync(batPath, bat, System.Text.Encoding.UTF8, ct);

            // ── 4. Снимаем защиту и запускаем bat через ShellExecute ───────
            // Сначала пробуем остановить только свои процессы движка без повышения прав. Если
            // собственный winws остался (например, он запущен с правами администратора), BAT нужен UAC.
            // Общую службу WinDivert не останавливаем, поэтому её состояние на решение о правах не влияет.
            UpdateElevationPolicy.StopEnginesBestEffort(OwnedProcessPolicy.GetEngineDirectory(exeDir), onProgress);
            var launcherEngineDirectory = OwnedProcessPolicy.GetEngineDirectory(exeDir);

            var ownedEngineProcessStillRunning = UpdateElevationPolicy
                .IsEngineProcessRunning(launcherEngineDirectory);

            var launch = UpdateElevationPolicy.PreparePortableLaunch(
                batPath,
                UpdateElevationPolicy.IsProcessElevated,
                () => ownedEngineProcessStillRunning);

            onProgress(string.Equals(launch.Verb, "runas", StringComparison.Ordinal)
                ? "🔐 Защита запущена с правами администратора — запрашиваем права для её остановки..."
                : "🚀 Запускаем установщик...");

            try
            {
                Process.Start(launch);
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // ERROR_CANCELLED — пользователь отказался от UAC. Ничего не заменено, поэтому
                // возвращаем честный отказ: UI не должен рапортовать об успешном обновлении.
                TryDeleteArtifacts(batPath, tempZip, tempDir);
                return (false, "Обновление отменено: для остановки защиты требуются права администратора. "
                             + "Остановите защиту и повторите обновление.");
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"Ошибка обновления: {ex.Message}");
        }
    }

    /// <summary>Удаляет временные файлы обновления, если запуск BAT не состоялся.</summary>
    private static void TryDeleteArtifacts(string batPath, string tempZip, string tempDir)
    {
        try
        {
            if (File.Exists(batPath))
                File.Delete(batPath);
        }
        catch
        {
            // Временный BAT удалится при следующей уборке — срывом обновления это не является.
        }

        try
        {
            if (File.Exists(tempZip))
                File.Delete(tempZip);
        }
        catch
        {
        }

        try
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
        catch
        {
        }
    }
}
