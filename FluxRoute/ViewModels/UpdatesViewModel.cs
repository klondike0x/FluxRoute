using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Application = System.Windows.Application;

using FluxRoute.Updater.Services;
using FluxRoute.Views;

namespace FluxRoute.ViewModels;

/// <summary>
/// Feature ViewModel для вкладки "Обновление".
/// Изолирует логику проверки/установки обновлений от MainViewModel.
/// </summary>
public sealed partial class UpdatesViewModel : ObservableObject
{
    private readonly IUpdaterService _updater;
    private readonly IAppUpdaterService _appUpdater;
    private readonly Func<string> _getEngineDir;
    private readonly Func<bool> _getAutoUpdateEnabled;
    private readonly Func<string> _getCurrentEngineVersion;
    private readonly Action<string> _setCurrentEngineVersion;
    private readonly Action _stopEngine;
    private readonly Action _loadProfiles;
    private readonly Action _refreshDiagnostics;
    private readonly Action<string> _addAppLog;
    private readonly Action<string> _addRecentLog;
    private readonly Func<Task<HostlistPendingEditsResult>> _requestApplicationShutdown;
    private readonly Func<Task> _completeShutdownAsync;

    private UpdateInfo? _pendingUpdate;
    private AppUpdateInfo? _pendingAppUpdate;

    public ObservableCollection<string> UpdateLogs { get; } = new();

    [ObservableProperty] private string updateStatus = "Не проверялось";
    [ObservableProperty] private bool isUpdating;
    [ObservableProperty] private bool isDownloadingEngine;
    [ObservableProperty] private string engineDownloadStatus = "";
    [ObservableProperty] private string currentEngineVersion = "—";
    [ObservableProperty] private string latestRemoteVersion = "—";
    [ObservableProperty] private string releaseNotes = "";

    // ── Обновление самого приложения ──────────────────────────────────────
    [ObservableProperty] private string currentAppVersion = "—";
    [ObservableProperty] private string latestAppVersion = "—";
    [ObservableProperty] private string appUpdateStatus = "Не проверялось";
    [ObservableProperty] private bool isCheckingAppUpdate;
    [ObservableProperty] private bool hasAppUpdate;

    public UpdatesViewModel(
        IUpdaterService updater,
        IAppUpdaterService appUpdater,
        Func<string> getEngineDir,
        Func<bool> getAutoUpdateEnabled,
        Func<string> getCurrentEngineVersion,
        Action<string> setCurrentEngineVersion,
        Action stopEngine,
        Action loadProfiles,
        Action refreshDiagnostics,
        Action<string> addAppLog,
        Action<string> addRecentLog,
        Func<Task<HostlistPendingEditsResult>> requestApplicationShutdown,
        Func<Task>? completeShutdownAsync = null)
    {
        _updater = updater;
        _appUpdater = appUpdater;
        _getEngineDir = getEngineDir;
        _getAutoUpdateEnabled = getAutoUpdateEnabled;
        _getCurrentEngineVersion = getCurrentEngineVersion;
        _setCurrentEngineVersion = setCurrentEngineVersion;
        _stopEngine = stopEngine;
        _loadProfiles = loadProfiles;
        _refreshDiagnostics = refreshDiagnostics;
        _addAppLog = addAppLog;
        _addRecentLog = addRecentLog;
        _requestApplicationShutdown = requestApplicationShutdown;
        // ═══ Ревью 6: путь обновления ждёт общую операцию завершения (draining → хост → экземпляр). ═══
        _completeShutdownAsync = completeShutdownAsync ?? (() => App.PrepareShutdownAsync());

        CurrentAppVersion = _appUpdater.GetCurrentVersion();
    }

    private string EngineDir => _getEngineDir();

    private void AddLog(string message)
    {
        UpdateLogs.Add(message);
        while (UpdateLogs.Count > 200)
            UpdateLogs.RemoveAt(0);
    }

    public async Task CheckOnStartupAsync()
    {
        if (!_getAutoUpdateEnabled()) return;

        var (update, _) = await _updater.CheckForUpdateAsync(EngineDir);
        if (update is null) return;

        _pendingUpdate = update;
        if (Application.Current != null && !Application.Current.Dispatcher.HasShutdownStarted)
        {
            _ = Application.Current.Dispatcher.InvokeAsync(() =>
            {
                UpdateStatus = $"Доступна новая версия: {update.Version}";

                if (CustomDialog.Show(
                    "⬆️ Обновление доступно",
                    $"Доступно обновление Flowseal zapret!\n\nВерсия: {update.Version}\n\nОбновить сейчас?",
                    "Обновить", "Позже"))
                    _ = InstallUpdateAsync();
            });
        }
    }

    [RelayCommand]
    private async Task CheckUpdates()
    {
        var currentVersion = _getCurrentEngineVersion();
        var dialog = CreateUpdateDialog("Flowseal Zapret", currentVersion);
        dialog?.ShowChecking("Проверяем обновление движка Flowseal…");
        dialog?.OpenModal();

        UpdateStatus = "🔍 Проверяем обновления...";
        LatestRemoteVersion = "…";

        // Один запрос вместо двух: GetLatestReleaseAsync вызываем один раз и
        // сами сравниваем версии, не вызывая CheckForUpdateAsync отдельно.
        var (latest, latestError) = await _updater.GetLatestReleaseAsync();

        if (latest is null)
        {
            LatestRemoteVersion = "—";
            var errMsg = latestError ?? "Неизвестная ошибка";
            UpdateStatus = $"❌ {errMsg}";
            _addAppLog($"Ошибка проверки: {errMsg}");
            AddLog($"❌ {errMsg}");
            dialog?.ShowError(errMsg, currentVersion);
            if (dialog is not null)
                await dialog.WaitForResultAsync();
            return;
        }

        LatestRemoteVersion = latest.Version;
        ReleaseNotes = latest.ReleaseNotes;

        var local = _updater.GetLocalVersion(EngineDir);
        var isOutdated = UpdaterService.IsNewerEngineVersion(local, latest.Version);

        if (!isOutdated)
        {
            UpdateStatus = $"✅ Актуальная версия ({_getCurrentEngineVersion()})";
            _addAppLog("Обновлений не найдено.");
            AddLog("✅ Обновлений не найдено");
            _pendingUpdate = null;
            dialog?.ShowUpToDate(currentVersion, latest.Version);
            if (dialog is not null)
                await dialog.WaitForResultAsync();
            return;
        }

        _pendingUpdate = latest;
        UpdateStatus = $"⬆️ Доступна версия {latest.Version}";
        _addAppLog($"Доступно обновление: {latest.Version}");
        AddLog($"⬆️ Доступно: {latest.Version}");
        dialog?.ShowUpdateAvailable(currentVersion, latest.Version, autoInstall: false);
        if (dialog is not null && await dialog.WaitForResultAsync())
            await InstallUpdateAsync();
    }

    [RelayCommand]
    private async Task InstallUpdates()
    {
        if (_pendingUpdate is null)
        {
            await CheckUpdates();
            if (_pendingUpdate is null)
            {
                UpdateStatus = "🔄 Принудительная проверка...";
                var (latest, forceError) = await _updater.GetLatestReleaseAsync();
                if (latest is null)
                {
                    var errMsg = forceError ?? "Неизвестная ошибка";
                    UpdateStatus = $"❌ {errMsg}";
                    AddLog($"❌ {errMsg}");
                    return;
                }

                if (!EngineUpdateIntegrityPolicy.VersionsMatch(_updater.GetLocalVersion(EngineDir), latest.Version))
                    return;

                if (!CustomDialog.Show(
                    "🔄 Принудительное обновление",
                    $"Локальная версия совпадает с последней ({latest.Version}).\n\nПринудительно переустановить Flowseal?\nЭто скачает и заменит все файлы engine/.",
                    "Переустановить", "Отмена", isDanger: true))
                {
                    UpdateStatus = $"✅ Актуальная версия ({_getCurrentEngineVersion()})";
                    return;
                }

                _pendingUpdate = latest;
                AddLog($"🔄 Принудительная переустановка {latest.Version}...");
            }
        }
        await InstallUpdateAsync();
    }

    internal async Task InstallUpdateAsync()
    {
        if (_pendingUpdate is null) return;
        IsUpdating = true;
        _stopEngine();

        var success = await _updater.InstallUpdateAsync(EngineDir, _pendingUpdate,
            msg =>
            {
                if (Application.Current != null && !Application.Current.Dispatcher.HasShutdownStarted)
                {
                    _ = Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        UpdateStatus = msg;
                        _addAppLog(msg);
                        AddLog(msg);
                    });
                }
            });

        if (success)
        {
            _setCurrentEngineVersion(_updater.GetLocalVersion(EngineDir));
            _pendingUpdate = null;
            _loadProfiles();
        }
        else
        {
            AddLog("⚠️ Нажмите «Обновить» для повторной попытки");
        }

        IsUpdating = false;
    }

    // ── Команды обновления приложения ────────────────────────────────────────

    [RelayCommand]
    private async Task CheckAppUpdate()
    {
        var dialog = CreateUpdateDialog("FluxRoute", CurrentAppVersion);
        dialog?.ShowChecking("Проверяем новую версию FluxRoute…");
        dialog?.OpenModal();

        IsCheckingAppUpdate = true;
        AppUpdateStatus = "🔍 Проверяем обновление FluxRoute...";
        HasAppUpdate = false;
        _pendingAppUpdate = null;

        var (update, error) = await _appUpdater.CheckForAppUpdateAsync();

        if (error is not null)
        {
            AppUpdateStatus = $"❌ {error}";
            AddLog($"❌ FluxRoute: {error}");
            dialog?.ShowError(error, CurrentAppVersion);
        }
        else if (update is null)
        {
            AppUpdateStatus = $"✅ Актуальная версия FluxRoute ({CurrentAppVersion})";
            LatestAppVersion = CurrentAppVersion;
            AddLog("✅ FluxRoute: обновлений нет");
            dialog?.ShowUpToDate(CurrentAppVersion, CurrentAppVersion);
        }
        else
        {
            _pendingAppUpdate = update;
            HasAppUpdate = true;
            LatestAppVersion = update.Version;
            AppUpdateStatus = $"⬆️ Доступна FluxRoute v{update.Version}";
            AddLog($"⬆️ FluxRoute: доступна версия {update.Version}");
            dialog?.ShowUpdateAvailable(CurrentAppVersion, update.Version, autoInstall: false);
        }

        IsCheckingAppUpdate = false;
        if (dialog is not null && await dialog.WaitForResultAsync() && _pendingAppUpdate is not null)
            await InstallAppUpdate();
    }

    private static UpdateCheckDialog? CreateUpdateDialog(string componentName, string currentVersion)
    {
        if (Application.Current?.Dispatcher is not { HasShutdownStarted: false })
            return null;

        return new UpdateCheckDialog(componentName, currentVersion);
    }

    [RelayCommand]
    private async Task InstallAppUpdate()
    {
        if (_pendingAppUpdate is null)
        {
            await CheckAppUpdate();
            if (_pendingAppUpdate is null) return;
        }

        var update = _pendingAppUpdate;

        if (!CustomDialog.Show(
            "⬆️ Обновление FluxRoute",
            $"Будет установлена FluxRoute v{update.Version}.\n\n" +
            $"Приложение автоматически перезапустится после установки.\n\n" +
            $"Установить сейчас?",
            "Установить", "Отмена"))
            return;

        AppUpdateStatus = "⬇️ Загружаем...";
        _addAppLog($"Установка FluxRoute v{update.Version}...");

        var (success, error) = await _appUpdater.DownloadAndApplyAsync(
            update,
            msg =>
            {
                if (Application.Current != null && !Application.Current.Dispatcher.HasShutdownStarted)
                    _ = Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        AppUpdateStatus = msg;
                        AddLog(msg);
                        _addAppLog(msg);
                    });
            });

        if (success)
        {
            AddLog($"✅ FluxRoute v{update.Version} установлен, перезапуск...");

            // Правки хостлистов сохраняются до завершения. Отказаться от завершения нельзя: апдейтер
            // ждёт завершения процесса перед заменой файлов. Если записать сам хостлист не удалось,
            // содержимое лежит в каталоге восстановления, а если и копию записать не получилось —
            // сообщаем, что правки потеряны (Codex P2, ревью pullrequestreview-5191807645
            // и pullrequestreview-5191837234).
            switch (await _requestApplicationShutdown().ConfigureAwait(true))
            {
                case HostlistPendingEditsResult.PreservedToRecovery:
                    AddLog("⚠️ Правки хостлистов записать не удалось — копия в каталоге восстановления");
                    _addAppLog("⚠️ Правки хостлистов сохранены в каталог восстановления: запись в сам хостлист не удалась");
                    break;
                case HostlistPendingEditsResult.NotPreserved:
                    AddLog("⚠️ Правки хостлистов сохранить не удалось — ни в файл, ни в копию");
                    _addAppLog("⚠️ Правки хостлистов потеряны: запись в файл и в копию не удалась");
                    break;
            }

            // ═══ Ревью 6: путь обновления ждёт ТУ ЖЕ операцию завершения, что и закрытие окна:
            // draining TG-прокси → остановка хоста → освобождение экземпляра → закрытие приложения.
            // Отдельный вызов PrepareShutdownAsync отсюда убран — он мог остановить хост раньше
            // окончания draining. ═══
            await _completeShutdownAsync().ConfigureAwait(true);
        }
        else
        {
            AppUpdateStatus = $"❌ {error}";
            AddLog($"❌ {error}");
        }
    }

    public async Task AutoDownloadEngineAsync()
    {
        // ═══ Ревью 3: автоскачивание начинается с диалога подтверждения, поэтому без UI-потока
        // оно невозможно и не должно выполняться: иначе блокирующее ожидание диспетчера
        // останавливало конструктор MainViewModel (тесты, хедлесс-режим). ═══
        if (Application.Current is null)
            return;

        IsDownloadingEngine = true;
        EngineDownloadStatus = "🔍 Поиск последней версии Flowseal...";

        try
        {
            var (update, error) = await _updater.GetLatestReleaseAsync();
            if (update is null)
            {
                if (Application.Current != null && !Application.Current.Dispatcher.HasShutdownStarted)
                {
                    _ = Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        EngineDownloadStatus = $"❌ {error ?? "Не удалось получить информацию о релизе"}";
                        _addAppLog($"❌ Flowseal: {error ?? "неизвестная ошибка"}");
                        IsDownloadingEngine = false;
                    });
                }
                return;
            }

            var confirmed = false;
            if (Application.Current != null && !Application.Current.Dispatcher.HasShutdownStarted)
            {
                confirmed = await Application.Current.Dispatcher.InvokeAsync(() =>
                    CustomDialog.Show(
                        "⬇️ Скачивание Flowseal",
                        $"Для работы FluxRoute необходим движок Flowseal (v{update.Version}).\n\n" +
                        $"Источник: официальный GitHub-репозиторий\n" +
                        $"github.com/Flowseal/zapret-discord-youtube\n\n" +
                        $"Ссылка на скачивание:\n{update.DownloadUrl}\n\n" +
                        $"Это open-source проект — исходный код доступен публично.\n" +
                        $"После скачивания SHA-256 хеш будет отображён в логах.",
                        "Скачать", "Отмена"));
            }

            if (!confirmed)
            {
                if (Application.Current != null && !Application.Current.Dispatcher.HasShutdownStarted)
                {
                    _ = Application.Current.Dispatcher.InvokeAsync(() =>
                    {
                        EngineDownloadStatus = "⏹ Скачивание отменено пользователем";
                        _addAppLog("⏹ Пользователь отменил скачивание Flowseal");
                        IsDownloadingEngine = false;
                    });
                }
                return;
            }

            var success = await _updater.InstallUpdateAsync(EngineDir, update,
                msg =>
                {
                    if (Application.Current is not null && !Application.Current.Dispatcher.HasShutdownStarted)
                    {
                        _ = Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            EngineDownloadStatus = msg;
                            _addAppLog(msg);
                        });
                    }
                });

            if (Application.Current != null && !Application.Current.Dispatcher.HasShutdownStarted)
            {
                _ = Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (success)
                    {
                        _setCurrentEngineVersion(_updater.GetLocalVersion(EngineDir));
                        EngineDownloadStatus = $"✅ Flowseal {update.Version} установлен!";
                        _addAppLog($"✅ Flowseal {update.Version} установлен автоматически");
                        _addRecentLog($"✅ Flowseal {update.Version} установлен");
                        _loadProfiles();
                        _refreshDiagnostics();
                    }
                    else
                    {
                        _addAppLog("❌ Установка Flowseal не завершена");
                        _addRecentLog("❌ Ошибка установки Flowseal");
                    }
                    IsDownloadingEngine = false;
                });
            }
        }
        catch (Exception ex)
        {
            if (Application.Current != null && !Application.Current.Dispatcher.HasShutdownStarted)
            {
                _ = Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    EngineDownloadStatus = $"❌ Ошибка: {ex.Message}";
                    _addAppLog($"❌ Автоскачивание Flowseal: {ex.Message}");
                    IsDownloadingEngine = false;
                });
            }
        }
    }
}
