using System.Diagnostics;
using FluxRoute.AI.Services;
using FluxRoute.Core.Services;
using FluxRoute.Services;
using FluxRoute.Updater.Services;
using FluxRoute.ViewModels;
using Moq;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Тесты собирают реальный <see cref="MainViewModel"/> (с фоновыми компонентами), поэтому выполняются
/// последовательно и не параллельно с другими классами: иначе прогон становится недетерминированным.
/// </summary>
[CollectionDefinition("MainViewModelIntegration", DisableParallelization = true)]
public sealed class MainViewModelIntegrationCollection;

/// <summary>
/// Интеграционные тесты жизненного цикла защиты на реальном <see cref="MainViewModel"/>.
///
/// Проверяется связка «барьер + сброс бюджета» (issue #99): раньше <c>StartProtection()</c> безусловно
/// вызывал <c>ResetRestartLimiter()</c>, поэтому каждый автоматический перезапуск заново выдавал полный
/// бюджет и цикл перезапусков мог продолжаться бесконечно. Дополнительно проверяются единая операция
/// завершения приложения и диагностика отсутствующего winws.exe (issue #100, ревью 8).
///
/// Тесты идут тем же путём, что и приложение. Каталог движка пуст, поэтому профиль не запускается:
/// проверяется решение стража, а не запуск процессов.
/// </summary>
[Collection("MainViewModelIntegration")]
public sealed class MainViewModelRestartIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "FluxRouteVmRestart", Guid.NewGuid().ToString("N"));

    public MainViewModelRestartIntegrationTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task AutomaticRestarts_ExhaustBudget_AndAreRefused()
    {
        var vm = CreateViewModel();
        try
        {
            var results = new List<bool>();
            for (var i = 0; i < 6; i++)
                results.Add(await vm.StartProtectionAutomaticallyForTests());

            Assert.Equal([true, true, true, true, true, false], results);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    /// <summary>
    /// Ревью 9 (среднее): неудачный ручной запуск (стратегия не выбрана, BAT отсутствует) не должен
    /// восстанавливать бюджет и снимать признак «остановлено пользователем»: иначе цикл перезапусков
    /// (issue #99) возобновлялся бы без реального запуска защиты.
    /// </summary>
    [Fact]
    public async Task FailedUserStart_DoesNotRestoreBudget()
    {
        var vm = CreateViewModel();
        try
        {
            for (var i = 0; i < 6; i++)
                await vm.StartProtectionAutomaticallyForTests();

            // В тестовом окружении профиль не выбран: ручной запуск завершается неудачей.
            vm.StartCommand.Execute(null);

            Assert.Contains("Стратегия не выбрана", string.Join("\n", vm.Logs), StringComparison.Ordinal);
            Assert.False(await vm.StartProtectionAutomaticallyForTests());
        }
        finally
        {
            vm.Cleanup();
        }
    }

    [Fact]
    public async Task AutomaticStart_DoesNotRestoreBudget_ByItself()
    {
        var vm = CreateViewModel();
        try
        {
            for (var i = 0; i < 5; i++)
            {
                Assert.True(await vm.StartProtectionAutomaticallyForTests());
            }

            // Бюджет исчерпан и сам по себе не восстанавливается автоматическими запусками.
            Assert.False(await vm.StartProtectionAutomaticallyForTests());
            Assert.False(await vm.StartProtectionAutomaticallyForTests());
            Assert.False(await vm.StartProtectionAutomaticallyForTests());
        }
        finally
        {
            vm.Cleanup();
        }
    }

    [Fact]
    public async Task UserStop_BlocksFollowingAutomaticRestarts()
    {
        var vm = CreateViewModel();
        try
        {
            Assert.True(await vm.StartProtectionAutomaticallyForTests());

            // Явный Stop пользователя запрещает автоматические перезапуски до следующего запуска.
            vm.StopCommand.Execute(null);

            Assert.False(await vm.StartProtectionAutomaticallyForTests());
        }
        finally
        {
            vm.Cleanup();
        }
    }

    /// <summary>
    /// Ревью 8: завершение приложения — одна разделяемая операция. Все пути (кнопка, трей, обновление)
    /// получают одну и ту же задачу, а последовательность выполняется ровно один раз.
    /// </summary>
    [Fact]
    public async Task EnsureShutdownStarted_ReturnsSameTask_AndRunsSequenceOnce()
    {
        var vm = CreateViewModel();
        try
        {
            await vm.RequestApplicationShutdownAsync();

            var first = vm.EnsureShutdownStartedAsync();
            var second = vm.EnsureShutdownStartedAsync();

            Assert.Same(first, second);

            await first.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, vm.ShutdownSequenceRuns);
            Assert.True(vm.IsApplicationShutdownRequested);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    /// <summary>
    /// Ревью 9 (issue #100): проверяется РЕАЛЬНЫЙ путь поиска — <c>TrackWinwsAsync</c> запускается на
    /// процессе BAT, winws.exe не появляется, и ветка «не найден» обязана выполнить диагностику.
    /// Удаление этого вызова делает тест падающим, поэтому проверка не сводится к helper'у.
    /// </summary>
    [Fact]
    public async Task TrackWinws_WithoutWinws_ProducesDriverDiagnostics_AndStops()
    {
        var vm = CreateViewModel();
        vm.WinwsSearchAttempts = 3;
        vm.WinwsSearchIntervalMs = 10;
        try
        {
            using var bat = StartEmptyBatProcess();

            await vm.TrackWinwsForTestsAsync(bat).WaitAsync(TimeSpan.FromSeconds(20));

            var zapretLogs = string.Join("\n", vm.ZapretLogs);

            Assert.Contains("winws.exe не найден после запуска BAT", zapretLogs, StringComparison.Ordinal);
            Assert.Contains("Состояние драйвера WinDivert", zapretLogs, StringComparison.Ordinal);
            Assert.Contains("остановлена (драйвер выгружен)", zapretLogs, StringComparison.Ordinal);
            Assert.False(vm.IsRunning);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    /// <summary>
    /// Ревью 9: если трекер отменён (Stop пользователя или запуск нового сценария) до того, как
    /// winws.exe найден, диагностика НЕ выполняется: иначе отменённый трекер мог бы сбросить общий
    /// драйвер WinDivert под уже работающим новым экземпляром защиты.
    /// </summary>
    [Fact]
    public async Task TrackWinws_CancelledDuringSearch_DoesNotRunDiagnostics()
    {
        var inspector = CreateWinDivertInspectorMock();
        var vm = CreateViewModel(inspector.Object);
        vm.WinwsSearchAttempts = 50;
        vm.WinwsSearchIntervalMs = 20;
        try
        {
            using var bat = StartEmptyBatProcess();

            var tracking = vm.TrackWinwsForTestsAsync(bat);
            vm.CancelWinwsTrackingForTests();   // эквивалент нажатия Stop во время поиска

            await tracking.WaitAsync(TimeSpan.FromSeconds(20));

            Assert.DoesNotContain(
                "winws.exe не найден после запуска BAT",
                string.Join("\n", vm.ZapretLogs),
                StringComparison.Ordinal);

            // Самое важное: драйвер не сбрасывался под возможной новой защитой.
            inspector.Verify(i => i.TryResetDriverAsync(), Times.Never);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    /// <summary>
    /// Запускает процесс BAT, который сразу завершается: winws.exe взят не будет.
    /// </summary>
    private static Process StartEmptyBatProcess()
    {
        var script = Path.Combine(Path.GetTempPath(), $"fluxroute-empty-{Guid.NewGuid():N}.bat");
        File.WriteAllText(script, "@echo off\r\nexit /b 0\r\n");
        return Process.Start(new ProcessStartInfo(script) { UseShellExecute = false, CreateNoWindow = true })!;
    }

    private MainViewModel CreateViewModel() => CreateViewModel(CreateWinDivertInspectorMock().Object);

    private MainViewModel CreateViewModel(IWinDivertStateInspector inspector)
    {
        var engineDir = Path.Combine(_root, "engine");
        if (Directory.Exists(engineDir))
            Directory.Delete(engineDir, recursive: true);

        var settingsService = new SettingsService(_root);
        settingsService.Save(new AppSettings
        {
            FirstRunComplete = true,
            // Прокси и автозапуск профиля в тесте ничего не запускают.
            TgProxy = new TgProxySettings { AutoStartOnAppLaunch = false, Secret = string.Empty },
            TaskSchedulerAutoStart = false,
            AutoStartEnabled = false,
            AutoLaunchProfile = false,
            RememberAdminChoice = false
        });

        var registry = new AiStrategyRegistry(Path.Combine(_root, "ai-registry.json"));
        registry.Load();
        var history = new AiHistoryStore(Path.Combine(_root, "ai-history.jsonl"));
        var materializer = new BatMaterializer();
        var fingerprints = new NetworkFingerprintProvider();
        var evolver = new StrategyEvolver(
            registry,
            history,
            materializer,
            () => engineDir,
            () => settingsService.Load().Ai);

        var updater = new Mock<IUpdaterService>();
        updater.Setup(x => x.GetLocalVersion(It.IsAny<string>())).Returns("0.0.0");

        var taskScheduler = new Mock<ITaskSchedulerService>();
        taskScheduler.Setup(x => x.GetState()).Returns(new AutostartTaskState(false, false));

        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(new HttpClient());

        var vm = new MainViewModel(
            settingsService,
            updater.Object,
            new Mock<IAppUpdaterService>().Object,
            new Mock<IConnectivityChecker>().Object,
            fingerprints,
            new NetworkChangeWatcher(fingerprints),
            registry,
            history,
            new BanditSelector(registry, new Random(1234)),
            evolver,
            materializer,
            httpClientFactory.Object,
            taskScheduler: taskScheduler.Object,
            winDivertStateInspector: inspector);

        // Ревью 8: детерминированный журнал — параллельный тест мог создать Application, и без шва
        // обновления журнала уходили бы в чужой диспетчер асинхронно.
        vm.UiThreadOverride = action =>
        {
            action();
            return Task.CompletedTask;
        };

        return vm;
    }

    /// <summary>
    /// Инспектор драйвера: служба остановлена. Для диагностики отсутствующего winws.exe этого
    /// достаточно: совет не требует повтора запуска, поэтому тест проверяет именно диагностику
    /// (вариант с повтором закрыт тестами <c>WinDivertPreflightPolicy</c>).
    /// </summary>
    private static Mock<IWinDivertStateInspector> CreateWinDivertInspectorMock()
    {
        var inspector = new Mock<IWinDivertStateInspector>();
        inspector
            .Setup(i => i.QueryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WinDivertStateSnapshot(
                WinDivertServiceState.Stopped,
                MarkedForDeletion: false,
                RawOutput: "STATE : 1 STOPPED"));

        return inspector;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Каталог может быть занят наблюдателем файлов — на результат теста это не влияет.
        }
    }
}
