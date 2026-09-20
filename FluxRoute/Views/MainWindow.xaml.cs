using System.IO;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Navigation;
using FluxRoute.AI.Services;
using FluxRoute.Core.Services;
using FluxRoute.Services;
using FluxRoute.Updater.Services;
using FluxRoute.ViewModels;
using Microsoft.Extensions.Logging;


namespace FluxRoute.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly TrayIconService _trayIcon;
    private readonly ILogger<MainWindow>? _logger;
    private bool _isClosingConfirmed;
    private bool _lastVisualEngineRunning;

    // Таймер для троттлинга (защита от дёрганий таблетки при частом ресайзе окна)
    private readonly System.Windows.Threading.DispatcherTimer _navIndicatorResizeTimer;
    private readonly System.Windows.Threading.DispatcherTimer _sidebarAnimationTimer;
    private readonly Stopwatch _sidebarAnimationClock = new();
    private double _sidebarAnimationFrom;
    private double _sidebarAnimationTarget = double.NaN;
    private const double SidebarAnimationDurationMs = 180;
    private HomeLayoutMode? _appliedHomeLayoutMode;

    // Parameterless constructor is intentionally kept for the WPF designer
    // and as a safe fallback if the window is ever instantiated outside DI.
    public MainWindow()
        : this(CreateDesignTimeViewModel(), CreateDesignTimeTrayIconService(), null)
    {
    }

    private static TrayIconService CreateDesignTimeTrayIconService() =>
        new(new TrayPopupService());

    /// <summary>
    /// ⚠️ WARNING: This method duplicates DI registration from App.xaml.cs.
    /// When changing service registration in App.xaml.cs, update this method too.
    /// </summary>
    private static MainViewModel CreateDesignTimeViewModel()
    {
        var settings = new SettingsService();
        var dir = Path.GetDirectoryName(settings.SettingsPath)!;
        var registry = new AiStrategyRegistry(Path.Combine(dir, "fluxroute-ai-strategies.json"));
        registry.Load();
        var history = new AiHistoryStore(Path.Combine(dir, "fluxroute-ai-history.jsonl"));
        var materializer = new BatMaterializer();
        var fingerprints = new NetworkFingerprintProvider();

        // ✅ Фабрика для design-time (чтобы не ломался конструктор MainViewModel)
        var httpClientFactory = FluxRoute.Core.Services.DefaultHttpClientFactory.Instance;

        return new MainViewModel(
            settings,
            new UpdaterService(httpClientFactory),
            new AppUpdaterService(httpClientFactory),
            new ConnectivityChecker(httpClientFactory),
            fingerprints,
            new NetworkChangeWatcher(fingerprints),
            registry,
            history,
            new BanditSelector(registry, new Random()),
            new StrategyEvolver(registry, history, materializer,
                () => Path.Combine(AppContext.BaseDirectory, "engine"),
                () => settings.Load().Ai),
            materializer,
            httpClientFactory,
            taskScheduler: new TaskSchedulerService(),
            // ═══ Ревью 3: зависимости обязательны — design-time фабрика передаёт их явно. ═══
            winDivertStateInspector: new WinDivertStateInspector(new ProcessRunner()));
    }

    public MainWindow(MainViewModel viewModel, TrayIconService trayIcon, ILogger<MainWindow>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(trayIcon);

        InitializeComponent();

        // Ограничиваем maximized-окно рабочей областью монитора,
        // чтобы оно не перекрывало панель задач и не выходило за экран.
        SourceInitialized += OnSourceInitialized;

        _vm = viewModel;
        _trayIcon = trayIcon;
        _logger = logger;

        _lastVisualEngineRunning = _vm.IsAnyEngineRunning;

        DataContext = _vm;
        ApplyStartupWindowSize();

        // ═══ v1.7.0: Привязка DataContext для хоста HostlistsPage ═══
        if (HostlistsTab is not null)
            HostlistsTab.DataContext = _vm.Hostlists;

        // Инициализируем подсветку и адаптивную раскладку после построения визуального дерева.
        Loaded += (_, _) =>
        {
            SidebarControl?.AnimateNavIndicator(_vm.SelectedTabIndex, animate: false);
            ApplyHomeLayout();
            UpdateSidebarExpansion();
        };

        // Моды — отдельный ViewModel, устанавливаем DataContext программно
        // (XAML-привязка {Binding ModsViewModel} ненадёжна: свойство nullable)
        // Tray icon
        _trayIcon.SetVisible(true);
        _trayIcon.ShowRequested += OnTrayShowRequested;
        _trayIcon.ExitRequested += OnTrayExitRequested;
        UpdateTrayMenu();

        // ═══ v1.7.0: Подписка на перезапуск защиты из трея ═══
        if (_trayIcon.TryGetPopupService() is TrayPopupService popupService)
            popupService.RestartProtectionRequested += OnTrayRestartProtectionRequested;

        _vm.ProfileSwitchNotification += OnProfileSwitched;

        // Auto-scroll service log
        _vm.ServiceLogs.CollectionChanged += ServiceLogs_CollectionChanged;

        _vm.PropertyChanged += OnViewModelPropertyChanged;

        // Unified logs tab
        _vm.UnifiedLogEntries.CollectionChanged += UnifiedLogEntries_CollectionChanged;

        // Debounce тяжёлой перестройки после паузы в потоке SizeChanged.
        _navIndicatorResizeTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(AdaptiveSidebarLayout.ResizeDebounceMilliseconds)
        };
        _sidebarAnimationTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _sidebarAnimationTimer.Tick += SidebarAnimationTimer_Tick;
        _navIndicatorResizeTimer.Tick += OnNavIndicatorResizeTimerTick;

        // Обновление таблетки при ресайзе
        SizeChanged += OnWindowSizeChanged;

        // Если запуск с --minimized (автозапуск через планировщик), сворачиваем в трей.
        // Также сворачиваем если MinimizeToTray == true (пользовательская настройка).
        // НЕЛЬЗЯ вызывать Hide() в конструкторе — WPF ещё не отрисовал окно,
        // и планировщик задач покажет «битое» окно. Откладываем до Loaded.
        var args = Environment.GetCommandLineArgs();
        if (args.Contains("--minimized", StringComparer.OrdinalIgnoreCase) || _vm.MinimizeToTray)
        {
            Loaded += OnLoadedForMinimizedStart;
            _logger?.LogInformation("Minimized start scheduled — window will hide after Loaded (--minimized={Arg}, MinimizeToTray={Setting}).",
                args.Contains("--minimized", StringComparer.OrdinalIgnoreCase), _vm.MinimizeToTray);
        }

        _logger?.LogInformation("Main window initialized.");
    }

    private void ApplyStartupWindowSize(bool centerWindow = false)
    {
        var workArea = SystemParameters.WorkArea;
        var size = StartupWindowLayout.FitToWorkArea(
            _vm.StartupWindowMode,
            workArea.Width,
            workArea.Height);

        // Apply the selected startup profile to the already opened window.
        var previousWidth = ActualWidth > 0 ? ActualWidth : Width;
        var previousHeight = ActualHeight > 0 ? ActualHeight : Height;
        var previousCenterX = double.IsNaN(Left) ? double.NaN : Left + previousWidth / 2;
        var previousCenterY = double.IsNaN(Top) ? double.NaN : Top + previousHeight / 2;

        if (centerWindow && WindowState == WindowState.Maximized)
            WindowState = WindowState.Normal;

        Width = size.Width;
        Height = size.Height;

        if (!centerWindow || double.IsNaN(previousCenterX) || double.IsNaN(previousCenterY))
            return;

        // Keep the current center so switching modes does not jump the window.
        Left = previousCenterX - Width / 2;
        Top = previousCenterY - Height / 2;
    }

    private void OnProfileSwitched(object? sender, string profileName)
    {
        _trayIcon.ShowBalloon("FluxRoute", $"Стратегия переключена: {profileName}");
        _trayIcon.UpdateTooltip($"FluxRoute — {profileName}");
        _logger?.LogInformation("Active profile switched to {ProfileName}.", profileName);
    }

    /// <summary>
    /// Отложенное сворачивание в трей для автозапуска (--minimized).
    /// Вызывается после полной отрисовки окна, чтобы избежать
    /// «битого» рендеринга при запуске через Планировщик задач.
    /// </summary>
    private void OnLoadedForMinimizedStart(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoadedForMinimizedStart;
        Hide();
        ShowInTaskbar = false;
        _logger?.LogInformation("Main window hidden to tray after Loaded (--minimized).");
    }

    private void OnTrayShowRequested(object? sender, EventArgs e)
    {
        Show();
        ShowInTaskbar = true;
        WindowState = WindowState.Normal;
        Activate();
    }

    // ═══ v1.7.0: Перезапуск защиты из трея ═══
    private void OnTrayRestartProtectionRequested(object? sender, EventArgs e)
    {
        if (_vm.IsRunning)
        {
            _vm.StopCommand.Execute(null);
            _ = Task.Delay(800).ContinueWith(
                _ => Dispatcher.InvokeAsync(() =>
                {
                    // ═══ Ревью 4: без блокирующего Invoke и без запуска при завершении приложения:
                    // отложенный callback не должен поднимать защиту после Cleanup(). ═══
                    if (_vm.IsShuttingDown)
                        return;

                    _vm.StartCommand.Execute(null);
                }),
                TaskScheduler.Default);
        }
    }

    private void OnTrayExitRequested(object? sender, EventArgs e)
    {
        // Сначала подтверждаем выход, затем защищаем несохранённое редактирование хостлистов.
        if (!CustomDialog.Show(
                "Завершить работу FluxRoute?",
                "Все активные службы (WinDivert, WinWS) будут остановлены, защита прекратит работу.",
                "Завершить",
                "Отмена",
                isDanger: true))
            return;

        if (!_vm.Hostlists.TryLeave())
            return;

        _isClosingConfirmed = true;

        // ═══ Ревью 3: окно закрывается только после полной остановки хоста, сервисов и освобождения
        // мьютекса единственного экземпляра (см. ShutdownAfterConfirmationAsync). ═══
        _ = ShutdownAfterConfirmationAsync();
    }

    /// <summary>
    /// Последовательное завершение: сначала останавливаются хост и сервисы (и только затем
    /// освобождается мьютекс единственного экземпляра), после чего приложение закрывается.
    /// </summary>
    private async Task ShutdownAfterConfirmationAsync()
    {
        try
        {
            await _vm.ConfirmCloseAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Ошибка последовательного завершения приложения.");
            System.Windows.Application.Current?.Shutdown();
        }
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);

        // В maximized-режиме внешние углы должны быть прямыми.
        if (RootBorder is not null)
            RootBorder.CornerRadius = WindowState == WindowState.Maximized
                ? new CornerRadius(0)
                : new CornerRadius(16);

        // Сворачивание (—): стандартное поведение Windows — окно остаётся на панели задач.
        // Трей — только через кнопку закрытия (CloseToTray).
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);

        // Явное закрытие приложения (обновление или подтверждённый выход)
        // не должно попадать под подтверждение или сворачивание в трей.
        if (_vm.IsApplicationShutdownRequested)
            _isClosingConfirmed = true;

        // ═══ v1.6.0: Feature #21 — Крестик сворачивает в трей ═══
        if (_vm.CloseToTray && !_isClosingConfirmed)
        {
            e.Cancel = true;
            Hide();
            ShowInTaskbar = false;
            _trayIcon.ShowBalloon("FluxRoute", "Приложение свёрнуто в трей");
            return;
        }
        // ═══════════════════════════════════════════════════════════

        if (!_isClosingConfirmed)
        {
            e.Cancel = true;

            if (CustomDialog.Show(
                    "Завершить работу FluxRoute?",
                    "Все активные службы (WinDivert, WinWS) будут остановлены, защита прекратит работу.",
                    "Завершить",
                    "Отмена",
                    isDanger: true)
                && _vm.Hostlists.TryLeave())
            {
                _isClosingConfirmed = true;
                _logger?.LogInformation("User confirmed FluxRoute shutdown from main window.");

                // ═══ Ревью 3: запускаем последовательное завершение вместо немедленного Close():
                // иначе новая копия приложения могла стартовать до остановки старой. ═══
                _ = ShutdownAfterConfirmationAsync();
            }

            return;
        }

        _logger?.LogInformation("Main window is closing. Starting application shutdown cleanup.");

        // Останавливаем winws.exe через ViewModel
        if (_vm.IsRunning)
            _vm.StopCommand.Execute(null);

        // TG WS Proxy останавливается в асинхронном пути завершения (ConfirmCloseAsync),
        // который дожидается draining сессий (ревью 4).

        // Очищаем ресурсы ViewModel (останавливаем оркестратор и таймеры)
        _vm.Cleanup();

        // Завершаем только СВОИ процессы защиты (профиль FluxRoute + драйвер WinDivert):
        // глобальный taskkill мог убить winws.exe другого приложения (ревью 3).
        _vm.KillOwnedProtectionProcesses();

        _trayIcon.ShowRequested -= OnTrayShowRequested;
        _trayIcon.ExitRequested -= OnTrayExitRequested;
        _vm.ProfileSwitchNotification -= OnProfileSwitched;
        _vm.ServiceLogs.CollectionChanged -= ServiceLogs_CollectionChanged;
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        SizeChanged -= OnWindowSizeChanged;
        _navIndicatorResizeTimer.Stop();
        _navIndicatorResizeTimer.Tick -= OnNavIndicatorResizeTimerTick;
        _sidebarAnimationTimer.Stop();
        _sidebarAnimationTimer.Tick -= SidebarAnimationTimer_Tick;
        _sidebarAnimationClock.Stop();

        _trayIcon.Dispose();
        _logger?.LogInformation("Main window cleanup completed.");
    }

    private void ServiceLogs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // ServiceLogScroll moved to ServicePage — autoscroll handled there
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedTabIndex))
        {
            SidebarControl.AnimateNavIndicator(_vm.SelectedTabIndex);
        }

        if (e.PropertyName == nameof(MainViewModel.StartupWindowMode))
        {
            ApplyStartupWindowSize(centerWindow: true);
        }

        if (e.PropertyName == nameof(MainViewModel.IsSidebarExpanded))
            AnimateSidebar(_vm.IsSidebarExpanded);

        if (e.PropertyName is nameof(MainViewModel.IsRunning) or nameof(MainViewModel.IsAnyEngineRunning))
        {
            var engineRunning = _vm.IsAnyEngineRunning;
            if (engineRunning != _lastVisualEngineRunning)
            {
                _lastVisualEngineRunning = engineRunning;
                _trayIcon.UpdateIcon(engineRunning);
                UpdateTrayMenu();

                if (engineRunning)
                {
                    // Burst: кольца расходятся наружу при включении любого движка.
                    PlayWave(outward: true, strength: 0.65, duration: 1400);
                    var startDelay = new System.Windows.Threading.DispatcherTimer
                    {
                        Interval = TimeSpan.FromMilliseconds(1500)
                    };
                    startDelay.Tick += (_, _) => { startDelay.Stop(); StartIdlePulse(); };
                    startDelay.Start();
                }
                else
                {
                    StopIdlePulse();
                    // Burst: кольца схлопываются внутрь при выключении движка.
                    PlayWave(outward: false, strength: 0.65, duration: 1400);
                }
            }
        }
        if (e.PropertyName is nameof(MainViewModel.SelectedProfile)
            or nameof(MainViewModel.OrchestratorEnabled)
            or nameof(MainViewModel.TgProxyRunning)
            or nameof(MainViewModel.GameFilterEnabled))
        {
            UpdateTrayMenu();
        }
    }

    /// <summary>
    /// Синхронизирует контекстное меню трея с текущим состоянием ViewModel.
    /// </summary>
    private void UpdateTrayMenu()
    {
        _trayIcon.UpdateMenu(
            strategy: _vm.SelectedProfile?.DisplayName,
            protectionRunning: _vm.IsRunning,
            orchestratorRunning: _vm.OrchestratorEnabled,
            tgProxyRunning: _vm.TgProxyRunning,
            gameFilterEnabled: _vm.GameFilterEnabled);
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Во время системного live-resize не запускаем тяжёлый WPF layout на каждый пиксель.
        // Один проход выполняется после короткой паузы в потоке SizeChanged.
        _navIndicatorResizeTimer.Stop();
        _navIndicatorResizeTimer.Start();
    }

    private void OnNavIndicatorResizeTimerTick(object? sender, EventArgs e)
        {
            // Останавливаем таймер, чтобы он не срабатывал повторно
            _navIndicatorResizeTimer.Stop();

            var tab = _vm.SelectedTabIndex;

            // Откладываем вызов до момента, когда WPF полностью завершит
            // пересчёт layout (DispatcherPriority.Render).
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, new Action(() =>
            {
                SidebarControl?.AnimateNavIndicator(tab);
            }));

            // Авто-разворот Sidebar при ширине ≥ 1200
            UpdateSidebarExpansion();
            ApplyHomeLayout();
        }

        private void ApplyHomeLayout()
        {
            var requestedMode = AdaptiveHomeLayout.FromWindowWidth(ActualWidth);
            if (!AdaptiveHomeLayout.ShouldApply(_appliedHomeLayoutMode, requestedMode))
                return;

            HomeTab?.ApplyLayout(requestedMode);
            _appliedHomeLayoutMode = requestedMode;
        }

        private void UpdateSidebarExpansion()
        {
            var shouldExpand = AdaptiveSidebarLayout.ShouldExpand(ActualWidth);
            var requiresVisualSync = AdaptiveSidebarLayout.RequiresVisualSync(
                shouldExpand,
                SidebarControl.IsExpanded,
                SidebarColumn.Width.Value);

            if (_vm.IsSidebarExpanded != shouldExpand)
            {
                // PropertyChanged запустит AnimateSidebar ровно один раз.
                _vm.IsSidebarExpanded = shouldExpand;
                return;
            }

            // При старте VM уже может содержать правильное значение, а View — ещё нет.
            if (requiresVisualSync)
                AnimateSidebar(shouldExpand);
        }

        private void AnimateSidebar(bool expanded)
        {
            if (SidebarControl is null) return;
            SidebarControl.IsExpanded = expanded;
            AnimateSidebarWidth(SidebarColumn.Width.Value, expanded ? 241.0 : 66.0);
        }

        private void AnimateSidebarWidth(double from, double to)
        {
            if (!AdaptiveSidebarLayout.ShouldStartAnimation(
                    _sidebarAnimationTimer.IsEnabled,
                    _sidebarAnimationTarget,
                    to))
            {
                return;
            }

            _sidebarAnimationTimer.Stop();
            _sidebarAnimationFrom = double.IsFinite(from) ? from : to;
            _sidebarAnimationTarget = to;
            _sidebarAnimationClock.Restart();
            _sidebarAnimationTimer.Start();
        }

        private void SidebarAnimationTimer_Tick(object? sender, EventArgs e)
        {
            var progress = _sidebarAnimationClock.Elapsed.TotalMilliseconds / SidebarAnimationDurationMs;
            if (progress >= 1)
            {
                SidebarColumn.Width = new GridLength(_sidebarAnimationTarget);
                _sidebarAnimationTimer.Stop();
                _sidebarAnimationClock.Stop();
                return;
            }

            SidebarColumn.Width = new GridLength(
                AdaptiveSidebarLayout.InterpolateWidth(
                    _sidebarAnimationFrom,
                    _sidebarAnimationTarget,
                    progress));
        }

    // ── Wave pulse (делегируем в HomePage UserControl) ──

    private void PlayWave(bool outward, double strength, int duration)
        => HomeTab?.PlayWave(outward, strength, duration);

    private void StartIdlePulse()
        => HomeTab?.StartIdlePulse();

    private void StopIdlePulse()
        => HomeTab?.StopIdlePulse();

    private void TitleBar_MinimizeRequested(object sender, System.Windows.RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void TitleBar_MaximizeRequested(object sender, System.Windows.RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void TitleBar_CloseRequested(object sender, System.Windows.RoutedEventArgs e)
        => Close();

    /// <summary>
    /// Останавливает службу драйвера WinDivert на завершении приложения.
    ///
    /// ═══ Ревью 3: глобальное завершение процессов <c>winws.exe</c> убрано — оно могло убить
    /// движок другого приложения. Свои процессы завершает <c>MainViewModel.KillOwnedProtectionProcesses</c>
    /// (только отслеживаемые PID и winws из каталога движка FluxRoute). ═══
    /// </summary>
    private static void StopWinDivertDriverService()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c taskkill /IM winws.exe /F >nul 2>&1 & net stop WinDivert >nul 2>&1",
                CreateNoWindow = true,
                UseShellExecute = false
            };
            Process.Start(psi)?.WaitForExit(5000);
        }
        catch
        {
        }
    }

    private void UnifiedLogEntries_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (LogsTab is null || !_vm.LogsAutoScroll)
            return;
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                LogsTab.ScrollToEnd();  // ← вызываем метод UserControl
            }
            catch { }
        }));
    }

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTTOP = 12;
    private const int HTBOTTOM = 15;
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;

    private static readonly Dictionary<string, int> ResizeEdges = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Top"] = HTTOP,
        ["Bottom"] = HTBOTTOM,
        ["Left"] = HTLEFT,
        ["Right"] = HTRIGHT,
        ["TopLeft"] = HTTOPLEFT,
        ["TopRight"] = HTTOPRIGHT,
        ["BottomLeft"] = HTBOTTOMLEFT,
        ["BottomRight"] = HTBOTTOMRIGHT,
    };

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private void ResizeGrip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (sender is not FrameworkElement { Tag: string tag }
            || !ResizeEdges.TryGetValue(tag, out var htCode))
            return;

        var hwnd = new WindowInteropHelper(this).Handle;
        ReleaseCapture();
        PostMessage(hwnd, WM_NCLBUTTONDOWN, (IntPtr)htCode, IntPtr.Zero);
    }

    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const double MinimumWindowWidth = AdaptiveHomeLayout.MinimumWindowWidth;
    private const double MinimumWindowHeight = AdaptiveHomeLayout.MinimumWindowHeight;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        SourceInitialized -= OnSourceInitialized;
        if (PresentationSource.FromVisual(this) is HwndSource source)
            source.AddHook(WindowMessageHook);
    }

    private static IntPtr WindowMessageHook(
        IntPtr hwnd,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (message != WmGetMinMaxInfo)
            return IntPtr.Zero;

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
            return IntPtr.Zero;

        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
            return IntPtr.Zero;

        var minMaxInfo = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        var workArea = monitorInfo.WorkArea;
        var monitorArea = monitorInfo.MonitorArea;

        minMaxInfo.MaxPosition.X = workArea.Left - monitorArea.Left;
        minMaxInfo.MaxPosition.Y = workArea.Top - monitorArea.Top;
        minMaxInfo.MaxSize.X = workArea.Right - workArea.Left;
        minMaxInfo.MaxSize.Y = workArea.Bottom - workArea.Top;

        // Сохраняем WPF-ограничения минимального размера после перехвата сообщения.
        var dpi = GetDpiForWindow(hwnd);
        if (dpi == 0)
            dpi = 96;
        minMaxInfo.MinTrackSize.X = (int)Math.Ceiling(MinimumWindowWidth * dpi / 96d);
        minMaxInfo.MinTrackSize.Y = (int)Math.Ceiling(MinimumWindowHeight * dpi / 96d);

        Marshal.StructureToPtr(minMaxInfo, lParam, fDeleteOld: false);
        handled = true;
        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo monitorInfo);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect MonitorArea;
        public NativeRect WorkArea;
        public uint Flags;
    }
}
