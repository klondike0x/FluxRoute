using CommunityToolkit.Mvvm.Input;
using FluxRoute.Services;
using FluxRoute.Views;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Application = System.Windows.Application;

namespace FluxRoute.ViewModels;

public partial class MainViewModel
{
    private TgWsProxyServer? _tgWsProxy;
    private bool _tgProxyTabVisited;

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool tgProxyRunning;

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string tgProxyReplyStatus = "";

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool tgProxyInstalled;

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool isTgProxyDownloading;

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string tgProxyDownloadStatus = "";

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string tgProxyVersion = "C# встроенный";

    public ObservableCollection<string> TgProxyLogs { get; } = new();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string tgProxyHost = "127.0.0.1";
    partial void OnTgProxyHostChanged(string value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string tgProxyPort = "1443";
    partial void OnTgProxyPortChanged(string value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string tgProxySecret = "";
    partial void OnTgProxySecretChanged(string value) => SaveSettings();

    // Kept for compatibility with existing settings. Native mode uses the configured
    // SNI/Cloudflare domain instead of launching a Python script.
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string tgProxyDomain = "";
    partial void OnTgProxyDomainChanged(string value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool tgProxyVerbose;
    partial void OnTgProxyVerboseChanged(bool value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool tgProxyPreferIPv4 = true;
    partial void OnTgProxyPreferIPv4Changed(bool value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool tgProxyAutoStartOnAppLaunch = true;
    partial void OnTgProxyAutoStartOnAppLaunchChanged(bool value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string tgProxyDcIps = "4:149.154.167.220";
    partial void OnTgProxyDcIpsChanged(string value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool tgProxyCfEnabled = true;
    partial void OnTgProxyCfEnabledChanged(bool value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool tgProxyCfPriority = false;
    partial void OnTgProxyCfPriorityChanged(bool value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool tgProxyCfUsePlainWebSocket = true;
    partial void OnTgProxyCfUsePlainWebSocketChanged(bool value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool tgProxyCfDomainEnabled;
    partial void OnTgProxyCfDomainEnabledChanged(bool value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string tgProxyCfDomain = "";
    partial void OnTgProxyCfDomainChanged(string value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string tgProxyCfWorkerDomains = "";
    partial void OnTgProxyCfWorkerDomainsChanged(string value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string tgProxyBufKb = "256";
    partial void OnTgProxyBufKbChanged(string value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string tgProxyPoolSize = "16";
    partial void OnTgProxyPoolSizeChanged(string value) => SaveSettings();

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string tgProxyLogMaxMb = "5.0";
    partial void OnTgProxyLogMaxMbChanged(string value) => SaveSettings();

    public string TgProxyToggleText => TgProxyRunning ? "⏹ Остановить прокси" : "▶ Запустить прокси";

    partial void OnTgProxyRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(TgProxyToggleText));
        OnPropertyChanged(nameof(ActiveServicesCount));
        OnPropertyChanged(nameof(ActiveServicesSummary));
        OnPropertyChanged(nameof(TgProxySummaryText));
        OnPropertyChanged(nameof(TgProxySummaryBrush));
    }

    public void OnTgProxyTabActivated()
    {
        if (_tgProxyTabVisited) return;
        _tgProxyTabVisited = true;
        EnsureTgProxyStateInitialized();
    }

    public void InitializeTgProxyOnStartup()
    {
        EnsureTgProxyStateInitialized();
        if (!TgProxyAutoStartOnAppLaunch || TgProxyRunning) return;
        if (string.IsNullOrWhiteSpace(TgProxySecret))
        {
            AddTgProxyLog("⏭ Автозапуск TG WS Proxy пропущен: secret не задан.");
            return;
        }
        StartTgProxy();
    }


    /// <summary>
    /// Проверяет, не занят ли порт TG-прокси посторонним процессом, и сообщает об этом в журнал.
    ///
    /// ═══ Ревью 3: принудительное завершение процессов убрано. Раньше здесь перебирались все
    /// <c>python</c>-процессы и читался их <c>MainModule</c> — обращение к модулям чужих процессов
    /// может блокироваться (в том числе при других правах), а завершение по одному лишь пути
    /// исполняемого файла рисковало затронуть процессы, к FluxRoute не относящиеся. ═══
    /// </summary>
    private async Task ReportTgProxyPortOwnerIfBusyAsync()
    {
        try
        {
            if (!int.TryParse(TgProxyPort, out var port))
                return;

            var owner = await FindTcpPortOwnerAsync(port).ConfigureAwait(true);
            if (owner is null)
                return;

            AddTgProxyLog($"⚠️ Порт {port} уже занят: {owner}.");
            AddTgProxyLog("⚠️ Закройте программу, занявшую порт, и запустите прокси снова.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceInformation($"Проверка занятости порта TG Proxy пропущена: {ex.Message}");
        }
    }

    /// <summary>
    /// Возвращает описание процесса, слушающего порт (например «TgWsProxy (PID 1234)»), иначе null.
    /// PID берётся из <c>netstat -ano</c>; <c>MainModule</c> не используется (только имя процесса).
    /// </summary>
    internal static async Task<string?> FindTcpPortOwnerAsync(int port)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "netstat.exe",
            Arguments = "-ano -p tcp",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true
        };

        using var process = Process.Start(startInfo);
        if (process is null)
            return null;

        // ═══ Ревью 3: ограниченное ожидание и асинхронное чтение — синхронный ReadToEnd()
        // мог блокировать поток сколь угодно долго при занятой таблице TCP. ═══
        string output;
        try
        {
            output = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return null;
        }

        var suffix = $":{port}";
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0
                || !trimmed.StartsWith("TCP", StringComparison.OrdinalIgnoreCase)
                || !trimmed.Contains("LISTENING", StringComparison.OrdinalIgnoreCase))
                continue;

            var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5 || !parts[1].EndsWith(suffix, StringComparison.Ordinal))
                continue;

            var pidText = parts[^1];
            if (!int.TryParse(pidText, out var pid))
                continue;

            string name;
            try
            {
                using var owner = Process.GetProcessById(pid);
                name = owner.ProcessName;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                name = "неизвестный процесс";
            }

            return $"{name} (PID {pid})";
        }

        return null;
    }
    private void EnsureTgProxyStateInitialized()
    {
        // The proxy is part of FluxRoute now; no Python files or download are required.
        TgProxyInstalled = true;
        TgProxyVersion = "C# встроенный";
        if (string.IsNullOrWhiteSpace(TgProxySecret))
            GenerateTgProxySecret(silent: true);
    }

    [RelayCommand]
    private Task DownloadTgProxyAsync()
    {
        EnsureTgProxyStateInitialized();
        TgProxyDownloadStatus = "✅ TG WS Proxy уже встроен в FluxRoute";
        AddTgProxyLog("ℹ️ TG WS Proxy работает на встроенной C#-реализации — Python не требуется.");
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void GenerateTgProxySecret()
    {
        GenerateTgProxySecret(silent: false);
    }

    private void GenerateTgProxySecret(bool silent)
    {
        TgProxySecret = "dd" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        if (!silent) AddTgProxyLog("🔑 Secret сгенерирован");
    }

    [RelayCommand]
    private async Task ToggleTgProxyAsync()
    {
        if (TgProxyRunning)
        {
            // ═══ Ревью 3: остановка ждёт завершения активных сессий (draining), чтобы они
            // не меняли состояние маршрутов после Stop. ═══
            await StopTgProxyAsync().ConfigureAwait(true);
        }
        else
        {
            StartTgProxy();
        }
    }

    private void StartTgProxy() => _ = StartTgProxyAsync();

    private async Task StartTgProxyAsync()
    {
        if (IsTgProxyDownloading)
        {
            AddTgProxyLog("⏳ Идёт подготовка прокси, подождите завершения...");
            return;
        }

        if (!TryParseSecret(TgProxySecret, out byte[] secret))
        {
            AddTgProxyLog("❌ Некорректный Secret: требуется 32 hex-символа.");
            return;
        }

        if (!int.TryParse(TgProxyPort, out int port) || port is < 1 or > 65535)
        {
            AddTgProxyLog("❌ Некорректный порт TG WS Proxy.");
            return;
        }

        var targets = ParseDataCenterTargets(TgProxyDcIps);
        int bufferSize = int.TryParse(TgProxyBufKb, out int kb) && kb > 0
            ? Math.Clamp(kb, 32, 4096) * 1024
            : 256 * 1024;
        int maxConcurrentSessions = int.TryParse(TgProxyPoolSize, out int poolSize)
            ? Math.Clamp(poolSize, 1, 64)
            : 16;

        // Клиент DoH приходит из DI (именованный HttpClient), а не создаётся внутри резолвера.
        var server = new TgWsProxyServer(_httpClientFactory);
        server.Log += AppendTgLog;
        server.FirstResponse += details => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_tgWsProxy == server) TgProxyReplyStatus = $"Первый ответ в последней подтверждённой сессии: {details}";
        });
        try
        {
            server.Start(new TgWsProxyOptions
            {
                ListenHost = string.IsNullOrWhiteSpace(TgProxyHost) ? "127.0.0.1" : TgProxyHost.Trim(),
                ListenPort = port,
                Secret = secret,
                DataCenterTargets = targets,
                CloudflareEnabled = TgProxyCfEnabled,
                CloudflarePriority = TgProxyCfPriority,
                CfUsePlainWebSocket = TgProxyCfUsePlainWebSocket,
                CloudflareDomainEnabled = TgProxyCfDomainEnabled,
                CloudflareDomain = TgProxyCfDomain.Trim(),
                CloudflareWorkerDomains = ParseDomainList(TgProxyCfWorkerDomains),
                BufferSize = bufferSize,
                MaxConcurrentSessions = maxConcurrentSessions,
                PreferIPv4 = TgProxyPreferIPv4,
                Verbose = TgProxyVerbose
            });
            _tgWsProxy = server;
            TgProxyReplyStatus = "Ответов от маршрутов пока нет";
            TgProxyRunning = true;
            AddTgProxyLog("▶ TG WS Proxy запущен (встроенный C#)");
            AddTgProxyLog($"Слушает: {TgProxyHost}:{port}");
        }
        catch (Exception ex)
        {
            server.Dispose();
            AddTgProxyLog($"❌ Ошибка запуска TG WS Proxy: {ex.Message}");

            // ═══ Ревью 3: диагностика занятого порта выполняется только при сбое запуска,
            // а не при старте приложения (раньше это запускало netstat в конструкторе VM). ═══
            await ReportTgProxyPortOwnerIfBusyAsync().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Останавливает прокси и ограниченно ждёт завершения активных сессий (ревью 3).
    /// </summary>
    private async Task StopTgProxyAsync()
    {
        var server = _tgWsProxy;
        _tgWsProxy = null;
        TgProxyReplyStatus = "";
        TgProxyRunning = false;

        if (server is null)
            return;

        try
        {
            // ═══ Ревью 4: StopAsync дожидается draining сессий и только затем освобождает
            // DNS-резолвер (disposeAfterStop) — раньше Dispose() освобождал его сразу. ═══
            await server.StopAsync(disposeAfterStop: true).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AddTgProxyLog($"⚠ Ошибка остановки: {ex.Message}");
        }
    }

    private void StopTgProxy() => _ = StopTgProxyAsync();

    /// <summary>Останавливает TG-прокси и дожидается завершения сессий (используется при выходе).</summary>
    public Task StopTgProxyOnExitAsync() => StopTgProxyAsync();

    [RelayCommand]
    private Task CheckTgProxyUpdates()
    {
        TgProxyDownloadStatus = "ℹ️ Встроенная C#-реализация обновляется вместе с FluxRoute";
        AddTgProxyLog("ℹ️ Отдельное обновление TG WS Proxy не требуется: реализация встроена в приложение.");
        return Task.CompletedTask;
    }

    private void ClearTgProxyLogs() => TgProxyLogs.Clear();

    private void AddTgProxyLog(string message)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => AddTgProxyLog(message));
            return;
        }

        TgProxyLogs.Add(message);
        while (TgProxyLogs.Count > 500)
            TgProxyLogs.RemoveAt(0);

        long maxBytes = GetTgProxyLogMaxBytes();
        long totalBytes = 0;
        foreach (string entry in TgProxyLogs)
            totalBytes += Encoding.UTF8.GetByteCount(entry);

        while (TgProxyLogs.Count > 0 && totalBytes > maxBytes)
        {
            totalBytes -= Encoding.UTF8.GetByteCount(TgProxyLogs[0]);
            TgProxyLogs.RemoveAt(0);
        }
    }

    private long GetTgProxyLogMaxBytes()
    {
        double megabytes;
        if (!double.TryParse(TgProxyLogMaxMb, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out megabytes)
            && !double.TryParse(TgProxyLogMaxMb, out megabytes))
            megabytes = 5.0;

        return (long)(Math.Clamp(megabytes, 0.5, 100.0) * 1024 * 1024);
    }

    private void AppendTgLog(string message) => AddTgProxyLog(message);

    public void StopTgProxyOnExit() => StopTgProxy();

    private string TgDeepLink =>
        $"tg://proxy?server={Uri.EscapeDataString(TgProxyHost)}&port={TgProxyPort}&secret={TgProxySecret}";

    [RelayCommand]
    private void OpenInTelegram()
    {
        if (!TryParseSecret(TgProxySecret, out _))
        {
            AddTgProxyLog("❌ Secret не задан.");
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(TgDeepLink)
            {
                UseShellExecute = true
            });
            AddTgProxyLog("🔗 Открыта ссылка настройки прокси в Telegram.");
        }
        catch (Exception ex) { AddTgProxyLog($"❌ Не удалось открыть Telegram: {ex.Message}"); }
    }

    [RelayCommand]
    private void CopyTgProxyLink()
    {
        if (!TryParseSecret(TgProxySecret, out _))
        {
            AddTgProxyLog("❌ Secret не задан.");
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(TgDeepLink);
            AddTgProxyLog("📋 Ссылка TG Proxy скопирована.");
        }
        catch (Exception ex) { AddTgProxyLog($"❌ Не удалось скопировать ссылку: {ex.Message}"); }
    }

    private static bool TryParseSecret(string value, out byte[] secret)
    {
        secret = Array.Empty<byte>();
        string raw = value?.Trim() ?? string.Empty;
        if (raw.StartsWith("dd", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("ee", StringComparison.OrdinalIgnoreCase))
            raw = raw[2..];
        if (raw.Length != 32) return false;
        try
        {
            secret = Convert.FromHexString(raw);
            return secret.Length == 16;
        }
        catch (FormatException) { return false; }
    }

    private static IReadOnlyList<string> ParseDomainList(string value)
    {
        return (value ?? string.Empty)
            .Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(domain => domain.Contains('.', StringComparison.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
    private static IReadOnlyDictionary<int, string> ParseDataCenterTargets(string value)
    {
        var result = new Dictionary<int, string>();
        foreach (string line in (value ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = line.IndexOf(':');
            if (separator <= 0 || separator == line.Length - 1) continue;
            if (int.TryParse(line[..separator].Trim(), out int dc))
                result[dc] = line[(separator + 1)..].Trim();
        }
        return result;
    }
}
