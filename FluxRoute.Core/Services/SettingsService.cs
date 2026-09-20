using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluxRoute.Core.Models;

namespace FluxRoute.Core.Services;

public sealed class AppSettings
{
    // Стратегия
    public string? LastProfileFileName { get; set; }

    // ═══ v1.7.0: UI-Redesign — выбранный компонент при онбординге ═══
    /// <summary>"zapret", "zapret2" или "none"</summary>
    public string SelectedComponent { get; set; } = "zapret";

    // ═══ v1.6.0: Дефолтный профиль для триггеров ═══
    /// <summary>
    /// Имя файла профиля, который используется по умолчанию при возврате из триггера.
    /// Если не задан, используется профиль, который был активен до срабатывания триггера.
    /// </summary>
    public string? DefaultProfileFileName { get; set; }
    // ═══════════════════════════════════════════════

    // Оркестратор
    public string OrchestratorInterval { get; set; } = "1";
    public bool OrchestratorEnabled { get; set; } = false;
    public bool SiteYouTube { get; set; } = true;
    public bool SiteDiscord { get; set; } = true;
    public bool SiteGoogle { get; set; } = true;
    public bool SiteTwitch { get; set; } = true;
    public bool SiteInstagram { get; set; } = true;
    public bool SiteTelegram { get; set; } = true;
    public bool SiteTikTok { get; set; } = true;

    // Пользовательские пресеты конфигурации
    public List<ConfigPreset> Presets { get; set; } = new();

    // Пользовательские сайты для проверки
    public List<string> UserSites { get; set; } = new();

    // ═══ НОВЫЕ СВОЙСТВА ДЛЯ МЕНЕДЖЕРА ДОМЕНОВ ═══
    /// <summary>
    /// Список доменов для проверки (включения).
    /// </summary>
    public List<string> CustomTargetDomains { get; set; } = new();

    /// <summary>
    /// Список доменов для исключения из проверки.
    /// </summary>
    public List<string> CustomExcludeDomains { get; set; } = new();

    /// <summary>
    /// Вклад <c>list-exclude-user.txt</c> (вкладка «Домены» → «Исключения»), хранимый ОТДЕЛЬНО от
    /// <see cref="CustomExcludeDomains"/>: тот содержит объединение — вклад файла исключений плюс
    /// помеченные строки «!domain» файла доменов. Без раздельного хранения снятая в файле доменов
    /// пометка возвращалась бы из объединённой копии и переезжала в <c>list-exclude-user.txt</c>
    /// (Codex P2, ревью #76).
    ///
    /// <c>null</c> означает настройки прежних версий: поля ещё не было, и вклад нужно вывести из
    /// объединённого набора. Пустой список — это НАСТОЯЩИЙ (пустой) вклад, поэтому нормализация его
    /// не подменяет (Codex P2, ревью pullrequestreview-5191366024).
    /// </summary>
    public List<string>? CustomExcludeFileDomains { get; set; }
    // ═══════════════════════════════════════════

    // Рейтинг стратегий
    public List<ProfileRatingEntry> ProfileRatings { get; set; } = new();

    // Game Filter
    public string GameFilterProtocol { get; set; } = "TCP и UDP";

    // Обновления
    public bool AutoUpdateEnabled { get; set; } = false;

    // ═══ v1.7.0: UI-Redesign — простой/расширенный режим ═══
    public bool SimpleMode { get; set; } = false;

    // ═══ v1.7.0: UI-Redesign — онбординг ═══
    public bool FirstRunComplete { get; set; } = false;

    // ═══ v1.7.0: UI-Redesign — запоминание выбора прав админа ═══
    public bool RememberAdminChoice { get; set; } = false;
    public bool AdminChoiceContinueWithout { get; set; } = true;

    // ═══ Ревью 3: режим доверия к обновлениям движка ═══
    /// <summary>
    /// Разрешать установку версий движка вне доверенного списка (хеш первой загрузки становится
    /// эталоном — TOFU). По умолчанию false: неизвестная версия отклоняется.
    /// </summary>
    public bool EngineUpdatesAllowUnlistedVersions { get; set; } = false;

    // Системные
    public bool AutoStartEnabled { get; set; } = false;
    public bool MinimizeToTray { get; set; } = false;
    public StartupWindowMode StartupWindowMode { get; set; } = StartupWindowMode.Minimal;

    // Предупреждение при смене стратегии
    public bool ShowProfileSwitchWarning { get; set; } = true;

    // ═══ v1.6.0: Автозапуск через планировщик ═══
    public bool TaskSchedulerAutoStart { get; set; } = false;

    // ═══ v1.6.0: Высокий приоритет автозагрузки ═══
    public bool HighPriorityStartupEnabled { get; set; } = false;

    // ═══ v1.6.0: Отложенный автозапуск (секунды) ═══
    public int DelayedAutoStartSeconds { get; set; } = 30;

    // ═══ v1.6.0: Автозапуск последнего профиля ═══
    public bool AutoLaunchProfile { get; set; } = false;

    // ═══ v1.6.0: Крестик сворачивает в трей ═══
    public bool CloseToTray { get; set; } = true;

    // ═══ v1.6.0: Синхронизация доменов с UI ═══
    public bool SyncDomainsWithUI { get; set; } = true;

    // ═══ v1.6.0: Fallback-зеркала для загрузок (#60, #58) ═══
    /// <summary>
    /// Пользовательские URL-зеркала для скачивания engine, ipset, hosts и tg-proxy.
    /// Если основной источник (Flowseal) недоступен, приложение пробует эти зеркала по порядку.
    /// Формат ключа: "engine.version", "engine.zip", "ipset", "hosts", "tgproxy.releases", "tgproxy.zip".
    /// Значение: список URL, разделённых переводом строки или запятой.
    /// Пример:
    /// {
    ///   "engine.version": "https://my-mirror.example.com/version.txt",
    ///   "ipset": "https://my-mirror.example.com/ipset.txt,https://mirror2.example.com/ipset.txt"
    /// }
    /// </summary>
    public Dictionary<string, string> FallbackMirrors { get; set; } = new();
    // ═══════════════════════════════════════════════════════════

    // TG WS Proxy
    public TgProxySettings TgProxy { get; set; } = new();

    // DNS-over-HTTPS
    public DohSettings Doh { get; set; } = new();

    public AiSettings Ai { get; set; } = new();
}

public sealed class DohSettings
{
    public bool Enabled { get; set; }
    public bool AutomaticSelection { get; set; } = true;
    public DohEncryptionMode EncryptionMode { get; set; } = DohEncryptionMode.EncryptedOnly;
    public string? SelectedProviderId { get; set; }
    public string? AppliedProviderId { get; set; }
    public DohEncryptionMode AppliedEncryptionMode { get; set; } = DohEncryptionMode.EncryptedOnly;
    public string? InterfaceName { get; set; }
    public bool PreviousDnsWasDhcp { get; set; }
    public List<string> PreviousDnsAddresses { get; set; } = new();
    public List<string> AppliedDnsAddresses { get; set; } = new();
    public DohOperationJournal? OperationJournal { get; set; }
}

public sealed class TgProxySettings
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 1443;
    public string Secret { get; set; } = "";
    public string Domain { get; set; } = "";
    public bool Verbose { get; set; } = false;
    public bool PreferIPv4 { get; set; } = true;
    public bool AutoStartOnAppLaunch { get; set; } = true;

    // DC → IP
    public string DcIps { get; set; } = "2:149.154.167.220\n4:149.154.167.220";

    // Cloudflare Proxy
    public bool CfProxyEnabled { get; set; } = true;
    public bool CfProxyPriority { get; set; } = false;
    public bool CfDomainEnabled { get; set; } = false;
    public string CfDomain { get; set; } = "";
    public string CfWorkerDomains { get; set; } = "";

    // Производительность
    public int BufKb { get; set; } = 256;
    public int PoolSize { get; set; } = 16;
    public double LogMaxMb { get; set; } = 5.0;
}

public sealed class ConfigPreset
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";

    // Стратегия
    public string? ProfileFileName { get; set; }

    // Game Filter
    public bool GameFilterEnabled { get; set; } = false;
    public string GameFilterProtocol { get; set; } = "TCP и UDP";

    // IPSet
    public string IpSetMode { get; set; } = "loaded";

    // Авто-триггер по процессу (необязательно, напр. "rocketleague.exe")
    public string TriggerProcess { get; set; } = "";
}

public sealed class ProfileRatingEntry
{
    public string FileName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int Score { get; set; } = 0;
}

public interface ISettingsService
{
    string SettingsPath { get; }
    string BackupPath { get; }
    bool IsPortable { get; }

    AppSettings Load();
    void Save(AppSettings settings);
}

/// <summary>
/// Hybrid settings storage.
///
/// Portable builds keep settings next to FluxRoute.exe. Installed builds live under
/// Program Files, so their writable state is stored in the user's LocalAppData folder;
/// settings from the old installed location remain readable for migration.
/// The service also provides atomic save, backup, corrupt-file quarantine and defensive
/// normalization of nullable collections/nested settings.
/// </summary>
public sealed class SettingsService : ISettingsService
{
    private const string SettingsFileName = "fluxroute-settings.json";
    private const string UserDataDirectoryName = "FluxRoute";

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly string? _legacySettingsPath;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public SettingsService()
    {
        var appDirectory = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory);
        var installed = IsUnderProgramFiles(appDirectory);
        var settingsDirectory = installed
            ? GetUserSettingsDirectory(appDirectory)
            : appDirectory;

        SettingsPath = Path.Combine(settingsDirectory, SettingsFileName);
        BackupPath = SettingsPath + ".bak";
        IsPortable = !installed;
        _legacySettingsPath = installed
            ? Path.Combine(appDirectory, SettingsFileName)
            : null;
    }

    /// <summary>Конструктор для юнит-тестов: позволяет задать произвольную директорию.</summary>
    public SettingsService(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        SettingsPath = Path.Combine(directory, SettingsFileName);
        BackupPath = SettingsPath + ".bak";
        IsPortable = true;
        _legacySettingsPath = null;
    }

    public string SettingsPath { get; }
    public string BackupPath { get; }
    public bool IsPortable { get; }

    public AppSettings Load()
    {
        if (TryLoad(SettingsPath, out var settings))
        {
            return Normalize(settings);
        }

        if (TryLoad(BackupPath, out var backupSettings))
        {
            TryRestoreBackupAsPrimary();
            return Normalize(backupSettings);
        }

        // Ранние установочные версии писали настройки рядом с exe в Program Files.
        // Читаем их как fallback, но не пытаемся обновлять защищённый каталог.
        if (_legacySettingsPath is not null)
        {
            if (TryLoad(_legacySettingsPath, out var legacySettings))
            {
                Trace.TraceInformation($"FluxRoute settings loaded from legacy path '{_legacySettingsPath}'.");
                return Normalize(legacySettings);
            }

            if (TryLoad(_legacySettingsPath + ".bak", out var legacyBackupSettings))
            {
                Trace.TraceWarning($"FluxRoute settings loaded from legacy backup '{_legacySettingsPath}.bak'.");
                return Normalize(legacyBackupSettings);
            }
        }

        return new AppSettings();
    }

    private static string GetUserSettingsDirectory(string appDirectory)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? appDirectory
            : Path.Combine(localAppData, UserDataDirectoryName);
    }

    private static bool IsUnderProgramFiles(string path)
    {
        return IsUnderDirectory(path, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles))
            || IsUnderDirectory(path, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
    }

    private static bool IsUnderDirectory(string path, string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return false;

        var normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var normalizedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

        return normalizedPath.Equals(normalizedDirectory, StringComparison.OrdinalIgnoreCase)
            || normalizedPath.StartsWith(
                normalizedDirectory + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var directory = Path.GetDirectoryName(SettingsPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{SettingsPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            var normalized = Normalize(settings);
            var json = JsonSerializer.Serialize(normalized, JsonOptions);
            File.WriteAllText(tempPath, json, Utf8NoBom);

            ReplaceFileAtomically(tempPath, SettingsPath, BackupPath);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"FluxRoute settings save failed. Path='{SettingsPath}'. Error='{ex}'");
            TryDeleteTempFile(tempPath);
            throw new IOException($"Не удалось сохранить настройки FluxRoute: {SettingsPath}", ex);
        }
    }

    private static bool TryLoad(string path, out AppSettings settings)
    {
        settings = new AppSettings();

        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var json = File.ReadAllText(path, Utf8NoBom);
            settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            return true;
        }
        catch (Exception ex)
        {
            Trace.TraceError($"FluxRoute settings load failed. Path='{path}'. Error='{ex}'");
            return false;
        }
    }

    private void TryRestoreBackupAsPrimary()
    {
        try
        {
            var directory = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            if (File.Exists(SettingsPath))
            {
                var corruptPath = $"{SettingsPath}.corrupt-{DateTimeOffset.Now:yyyyMMddHHmmss}";
                File.Move(SettingsPath, corruptPath, overwrite: true);
            }

            File.Copy(BackupPath, SettingsPath, overwrite: true);
            Trace.TraceWarning($"FluxRoute settings restored from backup. Backup='{BackupPath}', Target='{SettingsPath}'.");
        }
        catch (Exception ex)
        {
            Trace.TraceError($"FluxRoute settings backup restore failed. Backup='{BackupPath}', Target='{SettingsPath}'. Error='{ex}'");
        }
    }

    private static void ReplaceFileAtomically(string tempPath, string targetPath, string backupPath)
    {
        if (File.Exists(targetPath))
        {
            if (File.Exists(backupPath))
            {
                File.Delete(backupPath);
            }

            // On NTFS File.Replace is atomic and keeps the previous valid config in *.bak.
            File.Replace(tempPath, targetPath, backupPath, ignoreMetadataErrors: true);
            return;
        }

        File.Move(tempPath, targetPath);
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
            // The next save uses a unique temp filename, so a failed cleanup is not fatal.
        }
    }

    private static AppSettings Normalize(AppSettings settings)
    {
        settings.ProfileRatings ??= new List<ProfileRatingEntry>();
        settings.TgProxy ??= new TgProxySettings();
        settings.Doh ??= new DohSettings();
        settings.Doh.PreviousDnsAddresses ??= new List<string>();
        settings.Doh.AppliedDnsAddresses ??= new List<string>();
        settings.Ai ??= new AiSettings();
        settings.UserSites ??= new List<string>();
        settings.CustomTargetDomains ??= new List<string>();
        settings.CustomExcludeDomains ??= new List<string>();
        // CustomExcludeFileDomains намеренно НЕ инициализируем: null отличает настройки прежних
        // версий (поля ещё не было) от сохранённого пустого вклада, который надо сохранить как есть
        // (Codex P2, ревью pullrequestreview-5191366024).
        settings.Presets ??= new List<ConfigPreset>();
        settings.FallbackMirrors ??= new Dictionary<string, string>();

        // ═══ v1.6.0: Инициализация дефолтного профиля для триггеров (бэквард-совместимость) ═══
        // DefaultProfileFileName может быть null, это нормально — означает использовать текущий профиль
        // ═════════════════════════════════════════════════════════════════════════════════════

        // Миграция: сброс старого дефолтного домена www.google.com.
        if (settings.TgProxy.Domain == "www.google.com")
        {
            settings.TgProxy.Domain = "";
        }

        return settings;
    }
}
