using System.IO;
using System.Net.Http;
using System.Diagnostics;
using System.Security.Principal;
using System.Windows;
using FluxRoute.AI.Services;
using FluxRoute.Core.Models;
using FluxRoute.Core.Services;
using FluxRoute.Services;
using FluxRoute.Updater.Services;
using FluxRoute.ViewModels;
using FluxRoute.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.Retry;
using Serilog;
using Serilog.Events;
using Application = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;

namespace FluxRoute;

public partial class App : Application
{
    private IHost? _host;

    /// <summary>Хост уже остановлен (асинхронный путь завершения) — повторно не останавливаем.</summary>
    private bool _hostStopped;

    /// <summary>
    /// Токен времени жизни приложения: фоновые операции (восстановление DoH) привязаны к нему и
    /// отменяются при завершении (ревью 3).
    /// </summary>
    private readonly CancellationTokenSource _lifetimeCts = new();

    /// <summary>
    /// Признак того, что аварийная последовательность завершения уже запущена: повторный OnExit
    /// (например, после Application.Shutdown()) не должен запускать её второй раз (ревью 10).
    /// </summary>
    private bool _shutdownRunnerStarted;

    /// <summary>Фоновое восстановление DoH: при завершении ограниченно дожидаемся его остановки.</summary>
    private Task? _dohRecoveryTask;

    /// <summary>
    /// Сторож единственного экземпляра (issue #103). Второй процесс не поднимает движок и трей,
    /// а просит уже запущенный экземпляр показать окно.
    /// </summary>
    private SingleInstanceCoordinator? _singleInstance;

    /// <summary>Сообщение о старте без прав для журнала главного окна (автозапуск при входе).</summary>
    private string? _adminStartupNotice;

    /// <summary>Сообщение о сбое восстановления DoH для журнала главного окна (issue #90, #105).</summary>
    private string? _dohRecoveryNotice;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        Log.Logger = ConfigureSerilog(new LoggerConfiguration()).CreateLogger();

        // ═══ v1.7.2: единственный экземпляр (issue #103) ═══
        // Автозапуск по реестру и по Планировщику одновременно (или повторный клик по ярлыку)
        // поднимали два процесса: два значка в трее, два запроса прав, а выход из одного мог
        // погасить защиту второго (раньше — глобальным taskkill winws.exe, сейчас такого нет).
        _singleInstance = new SingleInstanceCoordinator();

        // Обычный повторный запуск должен сразу запросить активацию первого экземпляра.
        // Контролируемые перезапуски дожидаются выхода старого процесса до старта новой копии.
        if (!await _singleInstance.TryAcquireAsync(timeoutMs: 0).ConfigureAwait(true))
        {
            Log.Warning("FluxRoute уже запущен — второй экземпляр завершается и показывает окно первого.");
            _singleInstance.RequestActivation();
            _singleInstance.Dispose();
            _singleInstance = null;
            Shutdown();
            return;
        }

        _singleInstance.ActivationRequested += OnActivationRequested;
        // ═══════════════════════════════════════════════════

        try
        {
            _host = Host.CreateDefaultBuilder(e.Args)
                .UseContentRoot(AppContext.BaseDirectory)
                .UseSerilog((_, _, loggerConfiguration) => ConfigureSerilog(loggerConfiguration))
                .ConfigureServices(ConfigureApplicationServices)
                .Build();

            // ═══ Ревью 4: применяем отложенные файлы движка (обычно bin\WinDivert64.sys, который
            // был занят при обновлении). Делается до старта защиты, когда драйвер ещё не загружен. ═══
            ApplyPendingEngineUpdates();

            await _host.StartAsync();

            // ═══ v1.7.2 (issue #90, #105): восстановление незавершённой DoH-операции больше не
            // блокирует запуск и не роняет его. Раньше ошибка восстановления доходила до catch ниже
            // и пользователь видел «Критическая ошибка запуска» — приложение не стартовало вообще,
            // даже после переустановки (журнал операции хранится в пользовательских настройках).
            // Настройки DoH применяются через IDohSystemConfigurationService, который сам
            // повторяет восстановление перед применением, поэтому здесь достаточно фоновой попытки.
            // ═══ Ревью 3: фоновая задача привязана к токену времени жизни приложения и
            // дожидается завершения при выходе. ═══
            _dohRecoveryTask = RecoverPendingDohOperationAsync(_lifetimeCts.Token);

            Log.Information("FluxRoute application host started. Arguments: {Arguments}", e.Args);

            var settingsService = _host.Services.GetRequiredService<ISettingsService>();

            if (!IsRunningAsAdmin())
            {
                Log.Warning("FluxRoute is running without administrator privileges.");

                var adminSettings = settingsService.Load();
                // ═══ v1.7.2: автозапуск не спрашивает права и не перезапускается через UAC (issue #103) ═══
                var isAutostartLaunch = IsAutostartLaunch(e.Args);
                var decision = AdminStartupPolicy.Decide(
                    isElevated: false,
                    isAutostartLaunch: isAutostartLaunch,
                    rememberChoice: adminSettings.RememberAdminChoice,
                    continueWithoutAdmin: adminSettings.AdminChoiceContinueWithout);

                if (decision == AdminStartupAction.RelaunchElevated)
                {
                    Log.Information("Admin prompt skipped: restarting as admin (remembered).");

                    // ═══ Ревью 11–12: порядок «остановить → освободить блокировку → запустить копию»
                    // соблюдается и в запомненном сценарии. Раньше копия с правами запускалась ДО
                    // остановки старого процесса и лишь ждала блокировку (до 10 секунд), что при
                    // медленной остановке сервисов заканчивалось отказом запуска. ═══
                    // Продолжаем на UI dispatcher: ниже вызываются WPF Shutdown/MessageBox.
                    await StopHostAndReleaseAsync().ConfigureAwait(true);

                    if (RestartAsAdmin(e.Args))
                    {
                        Shutdown();
                        return;
                    }

                    // ═══ Ревью 13: хост уже остановлен, а единственный экземпляр освобождён — продолжать
                    // инициализацию нельзя (обращение к _host.Services упало бы). Завершаем приложение
                    // аккуратно и сообщаем пользователю: защиту можно поднять повторным запуском. ═══
                    Log.Warning("Remembered administrator elevation failed or was cancelled after host stop; shutting down.");

                    WpfMessageBox.Show(
                        "Запуск с правами администратора отменён.\n\n"
                        + "FluxRoute закрывается, потому что службы уже были остановлены. "
                        + "Запустите приложение снова и выберите режим без прав администратора.",
                        "Перезапуск отменён",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);

                    Shutdown();
                    return;

                }

                if (decision == AdminStartupAction.ContinueWithNotice)
                {
                    // Автозапуск при входе в систему: запрос UAC здесь повторялся бы на каждом
                    // логине и блокировал вход. Права для автозапуска даёт задача Планировщика.
                    _adminStartupNotice = "FluxRoute запущен из автозапуска без прав администратора. "
                        + "Чтобы автозапуск запускался сразу с правами, включите «Использовать планировщик для автозапуска».";
                    Log.Information("Autostart launch without administrator privileges: UAC prompt skipped.");
                }

                if (decision == AdminStartupAction.PromptUser)
                {
                    // Временно переключаем, чтобы закрытие диалога не завершило приложение.
                    ShutdownMode = ShutdownMode.OnExplicitShutdown;

                    // ═══ Ревью 5: единственный экземпляр НЕ освобождается до показа диалога. Иначе
                    // копия с правами, запущенная кнопкой «Перезапустить», начинала бы работу, пока
                    // старый хост ещё останавливает сервисы. ═══
                    var prompt = new AdminPromptWindow();
                    prompt.ShowDialog();

                    if (prompt.ChoiceMade && prompt.RememberChoice)
                    {
                        adminSettings.RememberAdminChoice = true;
                        adminSettings.AdminChoiceContinueWithout = prompt.ContinueWithoutAdmin;
                        TrySaveAdminSettings(settingsService, adminSettings);
                        Log.Information("Admin choice saved: continueWithout={Choice}", prompt.ContinueWithoutAdmin);
                    }

                    if (prompt.RestartRequested)
                    {
                        // ═══ Ревью 5: сначала останавливаем хост и сервисы (и только затем освобождается
                        // единственный экземпляр), после чего запускаем копию с правами. ═══
                        Log.Information("User requested restart as administrator.");
                        await RelaunchElevatedAfterHostStopAsync(e.Args).ConfigureAwait(true);
                        return;
                    }

                    if (!prompt.ChoiceMade || !prompt.ContinueWithoutAdmin)
                    {
                        Log.Information("User did not choose to continue without administrator privileges.");
                        Shutdown();
                        return;
                    }

                    // Пользователь остался без прав: блокировку мы не отпускали, экземпляр наш.
                    if (_singleInstance is not null && !_singleInstance.IsOwner)
                    {
                        Log.Warning("Единственный экземпляр потерян — завершаемся.");
                        Shutdown();
                        return;
                    }
                }
            }

            ShutdownMode = ShutdownMode.OnMainWindowClose;

            // ═══ v1.7.0: Онбординг при первом запуске ═══
            var settings = settingsService.Load();

            // Миграция старых установок: профиль уже был выбран, но ранняя версия
            // не сохраняла FirstRunComplete при последующих изменениях настроек.
            if (!settings.FirstRunComplete && !string.IsNullOrWhiteSpace(settings.LastProfileFileName))
            {
                settings.FirstRunComplete = true;
                settingsService.Save(settings);
                Log.Information("Онбординг восстановлен как завершённый для существующей установки.");
            }

            var onboardingCompletedNow = false;
            if (!settings.FirstRunComplete)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;

                var onboardingVm = new ViewModels.OnboardingViewModel();
                var engineDir = Path.Combine(AppContext.BaseDirectory, "engine");
                onboardingVm.LoadProfiles(engineDir);

                if (onboardingVm.AvailableStrategies.Count == 0)
                {
                    // Нет стратегий — engine ещё не скачан. Пропускаем онбординг,
                    // FirstRunComplete НЕ ставим, чтобы окно показалось в следующий раз.
                    Log.Warning("Онбординг пропущен: engine/ не содержит .bat файлов.");
                }
                else
                {
                    var onboardingWindow = new Views.OnboardingWindow { DataContext = onboardingVm };
                    var dialogResult = onboardingWindow.ShowDialog();

                    if (dialogResult == true)
                    {
                        settings.SelectedComponent = onboardingVm.SelectedComponent;
                        settings.LastProfileFileName = onboardingVm.SelectedStrategyFileName;
                        settings.SiteYouTube = onboardingVm.ProbeYouTubeEnabled;
                        settings.SiteDiscord = onboardingVm.ProbeDiscordEnabled;
                        settings.FirstRunComplete = true;
                        settingsService.Save(settings);
                        onboardingCompletedNow = onboardingVm.ShouldRunInitialCheck;
                        Log.Information("Онбординг завершён. Компонент: {Component}, стратегия: {Strategy}",
                            onboardingVm.SelectedComponent, onboardingVm.SelectedStrategyFileName);
                    }
                    else
                    {
                        // Пользователь закрыл окно — оставляем FirstRunComplete=false,
                        // чтобы первичная настройка снова открылась при следующем запуске.
                        Log.Information("Онбординг закрыт без завершения настройки.");
                    }
                }
            }

            ShutdownMode = ShutdownMode.OnMainWindowClose;
            // ════════════════════════════════════

            var mainWindow = _host.Services.GetRequiredService<MainWindow>();
            MainWindow = mainWindow;
            mainWindow.Show();

            if (onboardingCompletedNow && mainWindow.DataContext is MainViewModel mainViewModel)
                _ = mainViewModel.RunInitialProfileCheckAsync();

            // Автозапуск без прав: вместо модального запроса UAC пишем понятное сообщение в журнал (issue #103).
            if (_adminStartupNotice is { } startupNotice)
            {
                _adminStartupNotice = null;
                ReportStartupNotice(startupNotice, "⚠️ Запуск без прав администратора");
            }

            // Сбой восстановления DoH, если фоновая попытка успела завершиться до создания окна (issue #90, #105).
            ReportDohRecoveryNotice();

            if (TrayPopupService.IsPreviewRequested())
            {
                mainWindow.Hide();
                mainWindow.ShowInTaskbar = false;
                if (_host.Services.GetRequiredService<ITrayPopupService>() is TrayPopupService popup)
                    popup.ShowPreview();
            }
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "FluxRoute failed to start.");

            WpfMessageBox.Show(
                $"FluxRoute не удалось запустить.\n\n{ex.Message}",
                "Критическая ошибка запуска",
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            Shutdown(-1);
        }
    }

    /// <summary>
    /// Отменяет фоновые операции приложения (восстановление DoH) и останавливает хост.
    ///
    /// ═══ Ревью 10: НЕ освобождает единственный экземпляр. Порядок завершения задаёт одна
    /// последовательность (<c>MainViewModel.ShutdownApplicationAsync</c>): остановка защиты →
    /// TG-прокси → хост → **освобождение экземпляра последним** → закрытие приложения. Если бы хост
    /// освобождал экземпляр здесь, новая копия могла бы стартовать до остановки <c>winws.exe</c>.
    /// ═══
    /// </summary>
    public async Task StopHostAsync()
    {
        var host = _host;
        if (host is null || _hostStopped)
            return;

        _hostStopped = true;

        try
        {
            await StopBackgroundOperationsAsync().ConfigureAwait(false);

            Log.Information("Stopping FluxRoute application host.");
            await host.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error(ex, "FluxRoute application host stopped with errors.");
        }
        finally
        {
            try { host.Dispose(); } catch { }
            _host = null;
        }
    }

    /// <summary>
    /// Останавливает хост И освобождает единственный экземпляр — используется путями, которым нужно
    /// освободить блокировку до запуска новой копии (перезапуск с правами, аварийный выход без VM).
    /// </summary>
    public async Task StopHostAndReleaseAsync()
    {
        await StopHostAsync().ConfigureAwait(false);
        ReleaseSingleInstance();
    }

    /// <summary>
    /// Полная остановка перед перезапуском с правами (ревью 11–12): та же последовательность, что и при
    /// обычном завершении — остановка поиска winws.exe и своих процессов защиты, draining TG-прокси,
    /// остановка хоста, и только затем освобождение единственного экземпляра.
    /// </summary>
    internal async Task StopEverythingForElevationAsync()
    {
        var viewModel = MainWindow?.DataContext as MainViewModel;
        if (viewModel is not null)
        {
            // Последовательность завершения освобождает единственный экземпляр последним шагом.
            await viewModel.EnsureShutdownStartedAsync().ConfigureAwait(false);
            return;
        }

        var hook = ShutdownPreparationHook;
        if (hook is not null)
        {
            try
            {
                await hook().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Warning(ex, "Остановка фоновых сервисов перед перезапуском с правами завершилась ошибкой.");
            }
        }

        await StopHostAndReleaseAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Перезапуск с правами по запросу пользователя из диалога прав: сначала полностью останавливаем
    /// хост и сервисы (и освобождаем единственный экземпляр), затем запускаем копию с правами (ревью 5).
    /// </summary>
    private async Task RelaunchElevatedAfterHostStopAsync(string[] arguments)
    {
        // ═══ Ревью 6, 11–12: порядок «остановить → освободить блокировку → запустить копию» соблюдает
        // та же полная последовательность, что и обычное завершение (защита, TG-прокси, хост), поэтому
        // копия с правами не ждёт блокировку и не стартует при работающем старом движке. ═══
        var coordinator = new Core.Helpers.ElevationRelaunchCoordinator(
            () => RestartAsAdmin(arguments),
            StopEverythingForElevationAsync,
            Shutdown,
            ex => Log.Error(ex, "Не удалось перезапустить приложение с правами администратора."));

        await coordinator.RunAsync().ConfigureAwait(true);

        if (!coordinator.ElevatedCopyStarted)
            Log.Warning("Administrator elevation was cancelled or failed after shutdown.");
    }

    /// <summary>
    /// Освобождает единственный экземпляр (вызывается последним шагом последовательности завершения).
    /// </summary>
    public static void ReleaseSingleInstanceForShutdown()
    {
        if (Current is App app)
            app.ReleaseSingleInstance();
    }

    /// <summary>
    /// Хук остановки фоновых сервисов приложения (TG WS Proxy с draining), который ставит
    /// <c>MainViewModel</c>. Используется аварийным путём завершения, когда ViewModel недоступна
    /// (например, сбой до создания главного окна) — ревью 5, 10.
    /// </summary>
    internal static Func<Task>? ShutdownPreparationHook { get; set; }

    /// <summary>
    /// Отменяет фоновые операции приложения (восстановление DoH) и ограниченно ждёт их завершения,
    /// чтобы они не меняли состояние после освобождения мьютекса (ревью 3).
    /// </summary>
    private async Task StopBackgroundOperationsAsync()
    {
        try
        {
            if (!_lifetimeCts.IsCancellationRequested)
                await _lifetimeCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Токен уже освобождён при завершении.
        }

        var recovery = _dohRecoveryTask;
        if (recovery is null)
            return;

        try
        {
            // Восстановление DoH ограничено по времени внутри самого сервиса; здесь не блокируем поток.
            await recovery.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Log.Warning("Восстановление DoH при старте не завершилось за 3 с — продолжаем выход.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warning(ex, "Ошибка ожидания фонового восстановления DoH при завершении.");
        }
    }

    /// <summary>
    /// Применяет отложенные обновления файлов движка и сообщает результат в журнал.
    /// </summary>
    private static void ApplyPendingEngineUpdates()
    {
        try
        {
            var engineDirectory = Core.Services.OwnedProcessPolicy.GetEngineDirectory(AppContext.BaseDirectory);
            if (Core.Services.PendingFileUpdates.Read(engineDirectory).Count == 0)
                return;

            var result = Core.Services.PendingFileUpdates.Apply(engineDirectory);

            if (result.Applied > 0)
                Log.Information("Применено отложенных файлов движка: {Count}.", result.Applied);

            if (result.Remaining.Count > 0)
            {
                Log.Warning("Файлы движка всё ещё заняты ({Files}); повторим при следующем запуске.",
                    string.Join(", ", result.Remaining));
            }

            // ═══ Ревью 5: маркер с путями за пределами engine/ игнорируется (защита от подмены). ═══
            if (result.Rejected is { Count: > 0 })
            {
                Log.Warning("Отклонены небезопасные записи в {Marker}: {Files}",
                    Core.Services.PendingFileUpdates.MarkerFileName,
                    string.Join(", ", result.Rejected));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warning(ex, "Не удалось применить отложенные файлы движка.");
        }
    }

    /// <summary>Освобождение мьютекса единственного экземпляра с записью ошибок (для тестов и вызовов извне).</summary>
    internal void ReleaseSingleInstanceForTests() => ReleaseSingleInstance();

    /// <summary>
    /// Готовит приложение к завершению: останавливает хост и отпускает мьютекс единственного экземпляра.
    /// Вызывается из путей выхода перед <c>Application.Shutdown()</c>.
    /// </summary>
    public static Task PrepareShutdownAsync() =>
        Current is App app ? app.StopHostAsync() : Task.CompletedTask;

    /// <summary>Освобождает мьютекс единственного экземпляра (идемпотентно).</summary>
    private void ReleaseSingleInstance()
    {
        _singleInstance?.Dispose();
        _singleInstance = null;
    }

    /// <summary>
    /// Второй экземпляр попросил показать окно: разворачиваем и активируем главное окно
    /// вместо запуска дублирующего процесса (issue #103).
    /// </summary>
    private void OnActivationRequested(object? sender, EventArgs e)
    {
        var dispatcher = Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                if (MainWindow is null)
                    return;

                if (!MainWindow.IsVisible)
                    MainWindow.Show();

                if (MainWindow.WindowState == WindowState.Minimized)
                    MainWindow.WindowState = WindowState.Normal;

                MainWindow.ShowInTaskbar = true;
                MainWindow.Activate();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Warning(ex, "Не удалось показать окно по запросу второго экземпляра.");
            }
        }));
    }

    /// <summary>
    /// Показывает сообщение о проблеме старта в журнале главного окна (окно уже создано).
    /// </summary>
    private void ReportStartupNotice(string message, string recentLogMessage)
    {
        if (MainWindow?.DataContext is MainViewModel viewModel)
            viewModel.ReportStartupNotice(message, recentLogMessage);
        else
            Log.Information("Сообщение журнала, показанное до создания окна: {Message}", message);
    }

    /// <summary>
    /// Фоновое восстановление незавершённой DoH-операции (issue #90, #105).
    /// Результат попадает в журнал главного окна — запуск приложения от него не зависит.
    /// </summary>
    private async Task RecoverPendingDohOperationAsync(CancellationToken ct)
    {
        try
        {
            var recovery = _host!.Services.GetRequiredService<IDohStartupRecovery>();
            var result = await recovery.RecoverAsync(ct).ConfigureAwait(false);

            if (result.Recovered)
            {
                if (result.Message is { } successMessage)
                    Log.Information("DoH startup recovery: {Message}", successMessage);
                return;
            }

            var message = result.Message
                ?? "Не удалось восстановить незавершённую операцию DoH.";
            Log.Warning("DoH startup recovery failed: {Message}", message);
            _dohRecoveryNotice = message;
            ReportDohRecoveryNotice();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Восстановление DoH не должно влиять на запуск приложения.
            Log.Warning(ex, "Неожиданная ошибка восстановления DoH при старте.");
        }
    }

    /// <summary>
    /// Показывает сообщение о сбое восстановления DoH в журнале главного окна (если оно уже создано).
    /// </summary>
    private void ReportDohRecoveryNotice()
    {
        var dispatcher = Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        // RecoverPendingDohOperationAsync продолжает работу без захвата UI-контекста. Даже чтение
        // MainWindow.DataContext должно выполняться внутри dispatcher callback.
        dispatcher.BeginInvoke(new Action(() =>
        {
            if (_dohRecoveryNotice is not { } notice
                || MainWindow?.DataContext is not MainViewModel viewModel)
                return;

            _dohRecoveryNotice = null;
            viewModel.ReportStartupNotice(notice, "⚠️ Незавершённая операция DoH не восстановлена");
        }));
    }

    /// <summary>
    /// Признак запуска из автозапуска: и Планировщик задач, и ветка Run передают «--minimized».
    /// </summary>
    private static bool IsAutostartLaunch(string[] arguments) =>
        arguments.Contains(AdminStartupPolicy.AutostartArgument, StringComparer.OrdinalIgnoreCase);

    private static void TrySaveAdminSettings(ISettingsService settingsService, AppSettings settings)
    {
        try
        {
            settingsService.Save(settings);
        }
        catch (Exception ex)
        {
            // Выбор режима прав — необязательная настройка. Если старый portable-каталог
            // недоступен для записи, приложение всё равно должно продолжить запуск.
            Log.Warning(ex, "Не удалось сохранить выбор режима прав администратора; продолжаем запуск.");
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_shutdownRunnerStarted)
            {
                // Последовательность завершения уже запущена (штатный путь или предыдущий вызов).
                return;
            }

            var viewModel = MainWindow?.DataContext as MainViewModel;

            if (viewModel is not null || _host is not null)
            {
                // ═══ Ревью 9–10: аварийный путь завершения. Остановка идёт в foreground-потоке
                // (EmergencyShutdownRunner): UI-поток не блокируется (AGENTS 02-ASYNC), но процесс не
                // завершится раньше, чем выполнена ТА ЖЕ последовательность, что и при обычном
                // закрытии: остановка защиты → TG-прокси → хост → освобождение единственного
                // экземпляра последним. ═══
                _shutdownRunnerStarted = true;
                Log.Warning("Аварийное завершение: запущена полная последовательность остановки в отдельном потоке.");

                var runner = new Core.Helpers.EmergencyShutdownRunner(
                    () => viewModel is not null
                        ? viewModel.EnsureShutdownStartedAsync()
                        : StopHostAndReleaseAsync(),
                    ReleaseSingleInstance,
                    ex => Log.Error(ex, "Аварийное завершение приложения завершилось ошибкой."))
                {
                    // ═══ Ревью 13: production-путь тоже эскалирует — при зависшей остановке свои
                    // процессы защиты принудительно завершаются, а не только пишется предупреждение. ═══
                    ForceStop = () => viewModel?.ForceStopProtectionForEmergencyExit(),

                    // Ревью 14: аварийный путь тоже не освобождает блокировку при живых своих процессах.
                    ReleasePrecondition = () => viewModel is null || !viewModel.HasOwnedProtectionProcesses
                };

                _ = runner.Start();
            }
            else
            {
                // Хост не создавался вовсе (например, второй экземпляр) — освобождаем экземпляр.
                ReleaseSingleInstance();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "FluxRoute application host stopped with errors.");
        }
        finally
        {
            Log.Information("FluxRoute application exited with code {ExitCode}.", e.ApplicationExitCode);
            Log.CloseAndFlush();
            base.OnExit(e);
        }
    }

    private static void ConfigureApplicationServices(IServiceCollection services)
    {
        // ── Клиент для проверки версии обновлений движка (короткие запросы) ──────
        // Стандартный resilience handler с настроенными таймаутами:
        // - TotalRequestTimeout: 60с (вся операция с учётом retry)
        // - AttemptTimeout: 30с (одна попытка)
        // - SamplingDuration: 60с (>= 2 * AttemptTimeout, требование circuit breaker)
        // - Retry: 3 попытки с экспоненциальной задержкой + jitter
        services.AddHttpClient(FluxRoute.Updater.Services.HttpClientNames.Updater, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(60);
            client.DefaultRequestHeaders.Add("User-Agent", "FluxRoute-Updater");
        })
        .AddStandardResilienceHandler()
        .Configure(options =>
        {
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(60);
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(30);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(60);
            options.Retry.MaxRetryAttempts = 3;
            options.Retry.Delay = TimeSpan.FromSeconds(1);
            options.Retry.BackoffType = DelayBackoffType.Exponential;
            options.Retry.UseJitter = true;
        });

        // ── Клиент для скачивания ZIP-архива обновлений (большие файлы) ──────────
        // Явный HttpClientHandler с SslProtocols — SocketsHttpHandler НЕ использует
        // ServicePointManager.SecurityProtocol, а на некоторых системах дефолт не включает Tls12/Tls13.
        // - TotalRequestTimeout: 300с (5 минут)
        // - AttemptTimeout: 120с (2 минуты на попытку)
        // - SamplingDuration: 240с (>= 2 * AttemptTimeout)
        // - Retry: 3 попытки с экспоненциальной задержкой + jitter
        services.AddHttpClient(FluxRoute.Updater.Services.HttpClientNames.UpdaterDownload, client =>
        {
            client.Timeout = TimeSpan.FromMinutes(5);
            client.DefaultRequestHeaders.Add("User-Agent", "FluxRoute-Updater");
        })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
            SslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
            UseProxy = true,
        })
        .AddStandardResilienceHandler()
        .Configure(options =>
        {
            options.TotalRequestTimeout.Timeout = TimeSpan.FromMinutes(5);
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(120);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(240);
            options.Retry.MaxRetryAttempts = 3;
            options.Retry.Delay = TimeSpan.FromSeconds(2);
            options.Retry.BackoffType = DelayBackoffType.Exponential;
            options.Retry.UseJitter = true;
        });

        // Named HttpClient для проверки обновлений самого приложения FluxRoute (GitHub API + Atom)
        services.AddHttpClient(FluxRoute.Updater.Services.HttpClientNames.AppUpdater, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "FluxRoute-AppUpdater");
        })
        .AddStandardResilienceHandler();

        // Named HttpClient для загрузки модов с GitHub (архивы, поэтому таймаут больше)
        services.AddHttpClient(FluxRoute.Core.Services.HttpClientNames.Mods, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(60);
            client.DefaultRequestHeaders.Add("User-Agent", "FluxRoute-Mods");
        })
        .AddStandardResilienceHandler();

        // Named HttpClient для проверки связности (оркестратор)
        services.AddHttpClient(FluxRoute.Core.Services.HttpClientNames.Connectivity, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.Add("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            client.DefaultRequestHeaders.Add("Accept-Language", "ru-RU,ru;q=0.9,en-US;q=0.8,en;q=0.7");
        })
        .AddStandardResilienceHandler();

        // ═══ НОВЫЙ: Named HttpClient для ServiceViewModel (IPSet, Hosts) ═══

        // Client for DNS-over-HTTPS wire-format requests.
        services.AddHttpClient(FluxRoute.Core.Services.HttpClientNames.Doh, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(8);
            client.DefaultRequestHeaders.Add("User-Agent", $"FluxRoute-DoH/{AppVersionText}");
        })
        .AddStandardResilienceHandler(options =>
        {
            options.Retry.MaxRetryAttempts = 2;
            options.Retry.Delay = TimeSpan.FromMilliseconds(250);
            options.Retry.BackoffType = DelayBackoffType.Exponential;
            options.Retry.UseJitter = true;
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(4);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(8);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(10);
        });        services.AddHttpClient("Service", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Add("User-Agent", "FluxRoute-Service");
            client.DefaultRequestHeaders.Add("Accept", "text/plain,application/json");
        })
        .AddStandardResilienceHandler();
        // ════════════════════════════════════════════════════════════════════

        // ════════════════════════════════════════════════════════════════

        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IUpdaterService>(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            var logger = sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<UpdaterService>>();
            var settings = sp.GetRequiredService<ISettingsService>();

            // ═══ v1.6.0 (#60): Передаём функцию получения зеркал из настроек ═══
            Func<IReadOnlyList<string>>? getVersionMirrors = () =>
            {
                var s = settings.Load();
                if (s.FallbackMirrors.TryGetValue("engine.version", out var raw)
                    && !string.IsNullOrWhiteSpace(raw))
                {
                    return raw.Split(new[] { '\n', '\r', ',' },
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                }
                return Array.Empty<string>();
            };
            // ═══════════════════════════════════════════════════════════════

            // ═══ v1.7.2 (ревью #100): состояние драйвера WinDivert проверяется перед заменой файлов движка ═══
            var winDivertInspector = sp.GetRequiredService<IWinDivertStateInspector>();
            var updaterService = new UpdaterService(factory, logger, getVersionMirrors, winDivertInspector);

            // ═══ Ревью 3: версии движка вне доверенного списка принимаются только с явного согласия. ═══
            var settingsService = sp.GetRequiredService<ISettingsService>();
            updaterService.SetAllowUnlistedEngineVersionsProvider(
                () => settingsService.Load().EngineUpdatesAllowUnlistedVersions);

            return updaterService;
        });
        services.AddSingleton<IAppUpdaterService, AppUpdaterService>();
        services.AddSingleton<IConnectivityChecker, ConnectivityChecker>();
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        services.AddSingleton<IDnsAdapterService, DnsAdapterService>();
        services.AddSingleton<IDohSystemConfigurationService, DohPowerShellService>();
        services.AddSingleton<IDohProviderService, DohProviderService>();
        services.AddSingleton<IDohSelectionService, DohSelectionService>();
        services.AddSingleton<IWindowsDohConfigurationService, WindowsDohConfigurationService>();
        services.AddSingleton<IDohStartupRecovery, DohStartupRecovery>();
        services.AddSingleton<IDohProviderSwitchService, DohProviderSwitchService>();
        services.AddSingleton<DohViewModel>();
        services.AddSingleton<ITaskSchedulerService, TaskSchedulerService>();
        services.AddSingleton<IModManager>(sp =>
        {
            var logger = sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ModManager>>();
            var modsPath = Path.Combine(AppContext.BaseDirectory, "mods");
            var enginePath = Path.Combine(AppContext.BaseDirectory, "engine");

            // ═══ Ревью 3: ModManager получает клиент из DI (фабрика ниже), а не создаёт HttpClient сам. ═══
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            return new ModManager(modsPath, logger, enginePath, factory);
        });
        services.AddSingleton<ModsViewModel>();

        services.AddSingleton<NetworkFingerprintProvider>();
        services.AddSingleton(sp =>
        {
            var settingsService = sp.GetRequiredService<ISettingsService>();
            var dir = Path.GetDirectoryName(settingsService.SettingsPath)!;
            var registryPath = Path.Combine(dir, "fluxroute-ai-strategies.json");
            var registry = new AiStrategyRegistry(registryPath);
            registry.Load();
            return registry;
        });
        services.AddSingleton(sp =>
        {
            var settingsService = sp.GetRequiredService<ISettingsService>();
            var dir = Path.GetDirectoryName(settingsService.SettingsPath)!;
            return new AiHistoryStore(Path.Combine(dir, "fluxroute-ai-history.jsonl"));
        });
        services.AddSingleton<BatMaterializer>();
        services.AddSingleton(sp =>
            new BanditSelector(sp.GetRequiredService<AiStrategyRegistry>(), new Random()));
        services.AddSingleton(sp =>
            new StrategyEvolver(
                sp.GetRequiredService<AiStrategyRegistry>(),
                sp.GetRequiredService<AiHistoryStore>(),
                sp.GetRequiredService<BatMaterializer>(),
                () => Path.Combine(AppContext.BaseDirectory, "engine"),
                () => sp.GetRequiredService<ISettingsService>().Load().Ai));

        services.AddSingleton(sp =>
            new NetworkChangeWatcher(sp.GetRequiredService<NetworkFingerprintProvider>()));
        services.AddSingleton<INetworkTrafficCounterSource, NetworkInterfaceTrafficCounterSource>();
        services.AddSingleton<INetworkTrafficMonitor, NetworkTrafficMonitor>();

        services.AddSingleton<IZapret2ProcessHost, Zapret2ProcessHost>();        services.AddSingleton<IZapret2DiagnosticsService, Zapret2DiagnosticsService>();
        services.AddSingleton<IZapret2StatusService, Zapret2StatusService>();
        services.AddSingleton<IZapret2RecoveryService, Zapret2RecoveryService>();
        // ═══ v1.7.2: состояние службы драйвера WinDivert для разбора мгновенного выхода winws (issue #100) ═══
        services.AddSingleton<IWinDivertStateInspector, WinDivertStateInspector>();
        // ═══ Ревью 3: проверка подписи манифеста релиза (GPG) ═══
        services.AddSingleton<GpgSignatureVerifier>();

        // ═══ v1.7.0: НОВОЕ — сервис исключений антивируса ═══
        services.AddSingleton<IAntivirusExclusionService, AntivirusExclusionService>();

        services.AddSingleton<MainViewModel>(sp =>
        {
            var settingsService = sp.GetRequiredService<ISettingsService>();
            var updaterService = sp.GetRequiredService<IUpdaterService>();
            var appUpdaterService = sp.GetRequiredService<IAppUpdaterService>();
            var connectivity = sp.GetRequiredService<IConnectivityChecker>();
            var fingerprints = sp.GetRequiredService<NetworkFingerprintProvider>();
            var networkWatcher = sp.GetRequiredService<NetworkChangeWatcher>();
            var registry = sp.GetRequiredService<AiStrategyRegistry>();
            var historyStore = sp.GetRequiredService<AiHistoryStore>();
            var bandit = sp.GetRequiredService<BanditSelector>();
            var evolver = sp.GetRequiredService<StrategyEvolver>();
            var materializer = sp.GetRequiredService<BatMaterializer>();
            var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
            var taskScheduler = sp.GetRequiredService<ITaskSchedulerService>();
            var trayIcon = sp.GetRequiredService<TrayIconService>();
            var networkTrafficMonitor = sp.GetRequiredService<INetworkTrafficMonitor>();
            var antivirusExclusion = sp.GetRequiredService<IAntivirusExclusionService>();
            var zapret2Status = sp.GetRequiredService<IZapret2StatusService>();
            var zapret2Diagnostics = sp.GetRequiredService<IZapret2DiagnosticsService>();
            var zapret2Recovery = sp.GetRequiredService<IZapret2RecoveryService>();
            var winDivertStateInspector = sp.GetRequiredService<IWinDivertStateInspector>();            var modsViewModel = sp.GetRequiredService<ModsViewModel>();
            var doh = sp.GetRequiredService<DohViewModel>();

            return new MainViewModel(
                settingsService,
                updaterService,
                appUpdaterService,
                connectivity,
                fingerprints,
                networkWatcher,
                registry,
                historyStore,
                bandit,
                evolver,
                materializer,
                httpClientFactory,
                modsViewModel,
                taskScheduler,
                trayIcon,
                doh,
                networkTrafficMonitor,
                antivirusExclusion,
                zapret2Status,
                zapret2Diagnostics,
                zapret2Recovery,
                winDivertStateInspector);
        });
        services.AddSingleton<ITrayPopupService, TrayPopupService>();
        services.AddSingleton<TrayIconService>();
        services.AddSingleton<MainWindow>();
    }

    private static LoggerConfiguration ConfigureSerilog(LoggerConfiguration loggerConfiguration)
    {
        var logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FluxRoute",
            "logs");

        Directory.CreateDirectory(logDirectory);

        return loggerConfiguration
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("System", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.File(
                path: Path.Combine(logDirectory, "fluxroute-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                shared: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext} {Message:lj}{NewLine}{Exception}");
    }

    /// <summary>
    /// Версия приложения для клиентских User-Agent: берётся из сборки, чтобы строки не устаревали
    /// при релизах (ревью 2).
    /// </summary>
    private static string AppVersionText { get; } =
        (System.Reflection.Assembly.GetEntryAssembly() ?? System.Reflection.Assembly.GetExecutingAssembly())
        .GetName().Version?.ToString(3) ?? "0.0.0";

    private static bool IsRunningAsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static bool RestartAsAdmin(string[] arguments)
    {
        try
        {
            var exePath = Core.Helpers.AppPathResolver.TryGetExecutablePath();
            if (exePath is null)
                return false;

            var startInfo = new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);

            return Process.Start(startInfo) is not null;
        }
        catch
        {
            // Пользователь отменил UAC или новый процесс не удалось запустить.
            return false;
        }
    }
}
