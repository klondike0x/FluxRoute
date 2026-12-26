using System.Diagnostics;
using FluxRoute.AI.Services;
using FluxRoute.Core.Models;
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
/// бюджет и цикл перезапусков мог продолжаться бесконечно.
///
/// Ревью 10: тесты больше не ограничиваются решением стража. Профиль создаётся реально, поэтому
/// <c>StartProtection()</c> фактически поднимает защиту, а результат автозапуска отражает РЕАЛЬНЫЙ
/// исход запуска — это отдельно проверяется для успешного старта и для старта без стратегии.
/// </summary>
[Collection("MainViewModelIntegration")]
public sealed class MainViewModelRestartIntegrationTests : IDisposable
{
    [Fact]
    public void ZapretLogSection_IncludesLaunchDiagnosticsForExport()
    {
        var section = MainViewModel.BuildZapretLogSection(["winws exited immediately", "WinDivert state: RUNNING"]);

        Assert.Contains("Лог Zapret / WinDivert", section, StringComparison.Ordinal);
        Assert.Contains("winws exited immediately", section, StringComparison.Ordinal);
        Assert.Contains("WinDivert state: RUNNING", section, StringComparison.Ordinal);
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "FluxRouteVmRestart", Guid.NewGuid().ToString("N"));

    public MainViewModelRestartIntegrationTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task AutomaticStart_WithRealProfile_ReportsActualSuccess()
    {
        var vm = CreateViewModel();
        try
        {
            SelectRealProfile(vm);

            Assert.True(await vm.StartProtectionAutomaticallyForTests());
            Assert.True(vm.IsRunning);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    [Fact]
    public async Task AutomaticStart_InvalidEngineExecutable_ReportsZapretError()
    {
        var vm = CreateViewModel();
        try
        {
            var engineDir = Path.Combine(_root, "engine");
            CreateDirectExitProfile(vm, engineDir);
            File.WriteAllText(Path.Combine(engineDir, "bin", "winws.exe"), "not a Windows executable");

            Assert.False(await vm.StartProtectionAutomaticallyForTests());
            Assert.False(vm.IsRunning);

            var message = Assert.Single(vm.ZapretLogs, log =>
                log.StartsWith("❌ Ошибка запуска:", StringComparison.Ordinal));
            var entry = LogsViewModel.CreateEntry(AppLogCategory.Zapret, message);
            Assert.True(LogsViewModel.MatchesCategory(entry, "Zapret", errorsOnly: true));
        }
        finally
        {
            vm.Cleanup();
        }
    }

    [Fact]
    public async Task ChangingProfile_RestartsProtectionWithGenerationReturnedByStop()
    {
        var vm = CreateViewModel();
        try
        {
            var engineDir = Path.Combine(_root, "engine");
            CreateLivingEngineProfile(vm, engineDir);
            vm.ShowProfileSwitchWarning = false;

            Assert.True(await vm.StartProtectionAutomaticallyForTests());
            Assert.True(vm.IsRunning);

            var alternateProfilePath = Path.Combine(engineDir, "alternate-profile.bat");
            File.WriteAllText(
                alternateProfilePath,
                "@echo off\r\nstart \"\" /b \"%~dp0bin\\winws.exe\" -n 120 127.0.0.1\r\nexit /b 0\r\n");
            vm.LoadProfiles();
            var alternateProfile = vm.Profiles.FirstOrDefault(profile =>
                string.Equals(profile.FileName, "alternate-profile.bat", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(alternateProfile);

            vm.SelectedProfile = alternateProfile;

            var timeout = Stopwatch.StartNew();
            while ((!vm.IsRunning || vm.RunningScriptName != alternateProfile.FileName)
                && timeout.Elapsed < TimeSpan.FromSeconds(15))
            {
                await Task.Delay(25);
            }

            Assert.True(vm.IsRunning, "защита должна автоматически запуститься после смены профиля");
            Assert.Equal(alternateProfile.FileName, vm.RunningScriptName);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualMode_WaitsForExit_AndHonorsUserStop(bool userStops)
    {
        var vm = CreateViewModel();
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            CreateLivingEngineProfile(vm, Path.Combine(_root, "engine"));
            Assert.True(await vm.StartProtectionAutomaticallyForTests());
            Assert.False(vm.OrchestratorEnabled);
            vm.TrackExitWait(exit.Task);

            var restart = vm.ApplyOrchestratorEnabledStateAsync();
            Assert.False(restart.IsCompleted);
            Assert.False(vm.IsRunning);
            if (userStops)
                vm.StopCommand.Execute(null);

            exit.SetResult();
            await restart.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(!userStops, vm.IsRunning);
        }
        finally
        {
            exit.TrySetResult();
            vm.Cleanup();
        }
    }

    [Fact]
    public async Task AutomaticStart_WithoutProfile_ReportsFailure()
    {
        var vm = CreateViewModel();
        try
        {
            // Профиля нет: автозапуск не состоялся и не должен отчитываться успехом (ревью 10).
            Assert.False(await vm.StartProtectionAutomaticallyForTests());
            Assert.False(vm.IsRunning);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    [Fact]
    public async Task AutomaticRestarts_ExhaustBudget_AndAreRefused()
    {
        var vm = CreateViewModel();
        try
        {
            SelectRealProfile(vm);

            var results = new List<bool>();
            for (var i = 0; i < 6; i++)
            {
                results.Add(await vm.StartProtectionAutomaticallyForTests());

                // Движок завершился сам (как при сбое) — следующий автозапуск снова проходит барьер.
                vm.SimulateEngineExitForTests();
            }

            Assert.Equal([true, true, true, true, true, false], results);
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
            SelectRealProfile(vm);

            for (var i = 0; i < 5; i++)
            {
                Assert.True(await vm.StartProtectionAutomaticallyForTests());
                vm.SimulateEngineExitForTests();
            }

            // Бюджет исчерпан и сам по себе не восстанавливается автоматическими запусками.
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
            SelectRealProfile(vm);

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

    [Fact]
    public void TgProxySettings_Reload_PreservesUserPortDcTargetsAndSecret()
    {
        const string dcIps = "2:149.154.167.220\n4:149.154.167.220";
        const string secret = "dd00112233445566778899aabbccddeeff";
        var vm = CreateViewModel(new TgProxySettings
        {
            Port = 1080,
            DcIps = dcIps,
            Secret = secret,
            AutoStartOnAppLaunch = false
        });

        try
        {
            Assert.Equal("1080", vm.TgProxyPort);
            Assert.Equal(dcIps, vm.TgProxyDcIps);
            Assert.Equal(secret, vm.TgProxySecret);

            // Симулируем сохранение перед закрытием и повторное чтение после перезапуска.
            vm.SaveSettings();
            var reloaded = new SettingsService(_root).Load().TgProxy;

            Assert.Equal(1080, reloaded.Port);
            Assert.Equal(dcIps, reloaded.DcIps);
            Assert.Equal(secret, reloaded.Secret);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    /// <summary>
    /// Ревью 9–10 (среднее): неудачный ручной запуск (стратегия не выбрана) не должен восстанавливать
    /// бюджет и снимать признак «остановлено пользователем»: иначе цикл перезапусков (issue #99)
    /// возобновлялся бы без реального запуска защиты.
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

    /// <summary>
    /// Ревью 9: завершение приложения — одна разделяемая операция. Все пути (кнопка, трей, обновление)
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
    /// Ревью 10: в последовательности завершения останавливается и защита — процесс движка больше не
    /// может работать, пока новая копия приложения уже заняла единственный экземпляр.
    /// </summary>
    [Fact]
    public async Task EnsureShutdownStarted_StopsProtection_BeforeSequenceCompletes()
    {
        var vm = CreateViewModel();
        try
        {
            SelectRealProfile(vm);
            Assert.True(await vm.StartProtectionAutomaticallyForTests());
            Assert.True(vm.IsRunning);

            await vm.RequestApplicationShutdownAsync();
            await vm.EnsureShutdownStartedAsync().WaitAsync(TimeSpan.FromSeconds(15));

            Assert.False(vm.IsRunning);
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
            inspector.Verify(i => i.TryResetDriverAsync(It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    /// <summary>
    /// Ревью 10 (обязательное действие 3): отмена во время ЗАБЛОКИРОВАННОГО чтения состояния драйвера
    /// не приводит ни к сбросу драйвера, ни к автоматическому перезапуску: диагностика прерывается.
    /// </summary>
    [Fact]
    public async Task Diagnostics_CancelledWhileQueryingDriver_DoesNotResetDriverOrRestart()
    {
        var inspector = new Mock<IWinDivertStateInspector>();

        // Чтение состояния «зависает», пока не отменят токен, — имитация занятого драйвера.
        inspector
            .Setup(i => i.QueryAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new WinDivertStateSnapshot(WinDivertServiceState.Running, false, "STATE : 4 RUNNING");
            });

        var vm = CreateViewModel(inspector.Object);
        vm.WinwsSearchAttempts = 1;
        vm.WinwsSearchIntervalMs = 10;
        try
        {
            using var cts = new CancellationTokenSource();
            var diagnostics = vm.HandleWinwsNotStartedAsync(cts.Token);

            await Task.Delay(120);
            await cts.CancelAsync();

            await diagnostics.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(vm.IsRunning);
            Assert.DoesNotContain(
                "winws.exe не найден после запуска BAT",
                string.Join("\n", vm.ZapretLogs),
                StringComparison.Ordinal);
            inspector.Verify(i => i.TryResetDriverAsync(It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    /// <summary>
    /// Ревью 10 (обязательное действие 3): если отмена пришла, пока идёт освобождение драйвера,
    /// повторный запуск защиты не выполняется — иначе отменённый сценарий поднял бы winws.exe заново.
    /// </summary>
    [Fact]
    public async Task Diagnostics_CancelledWhileResettingDriver_DoesNotRestartProtection()
    {
        var inspector = new Mock<IWinDivertStateInspector>();
        inspector
            .Setup(i => i.QueryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WinDivertStateSnapshot(
                WinDivertServiceState.Stopped,
                MarkedForDeletion: true,
                RawOutput: "STATE : 1 STOPPED (DELETE)"));
        inspector
            .Setup(i => i.TryResetDriverAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return true;
            });

        var vm = CreateViewModel(inspector.Object);
        vm.WinwsSearchAttempts = 1;
        vm.WinwsSearchIntervalMs = 10;
        try
        {
            using var cts = new CancellationTokenSource();
            var diagnostics = vm.HandleWinwsNotStartedAsync(cts.Token);

            await Task.Delay(120);
            await cts.CancelAsync();

            await diagnostics.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(vm.IsRunning);
            Assert.DoesNotContain(
                "защита запущена повторно",
                string.Join("\n", vm.ZapretLogs),
                StringComparison.Ordinal);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    /// <summary>
    /// Ревью 11: проверка на ЖИВОМ процессе движка. Профиль запускает реальный процесс из каталога
    /// движка (копия системной утилиты под именем <c>winws.exe</c>), и после последовательности
    /// завершения процесс обязан быть остановлен — до того как освобождён единственный экземпляр.
    /// </summary>
    [Fact]
    public async Task Shutdown_StopsLivingEngineProcess_BeforeSequenceCompletes()
    {
        var vm = CreateViewModel();
        try
        {
            var engineDir = Path.Combine(_root, "engine");
            CreateLivingEngineProfile(vm, engineDir);

            Assert.True(await vm.StartProtectionAutomaticallyForTests());

            var engineProcess = WaitForLivingEngineProcess(engineDir);
            Assert.False(engineProcess.HasExited, "движок должен работать до завершения приложения");

            await vm.RequestApplicationShutdownAsync();
            await vm.EnsureShutdownStartedAsync().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(engineProcess.HasExited, "движок обязан быть остановлен внутри последовательности завершения");
            Assert.False(vm.IsRunning);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    /// <summary>
    /// Создаёт профиль, запускающий ЖИВОЙ процесс движка: копия системной утилиты под именем
    /// <c>winws.exe</c> внутри каталога движка. Так проверяется реальная остановка, а не только факт
    /// запуска BAT (ревью 11).
    /// </summary>
    private static void CreateLivingEngineProfile(MainViewModel vm, string engineDir)
    {
        var binDir = Path.Combine(engineDir, "bin");
        Directory.CreateDirectory(binDir);

        File.Copy(
            Path.Combine(Environment.SystemDirectory, "ping.exe"),
            Path.Combine(binDir, "winws.exe"),
            overwrite: true);

        var profile = Path.Combine(engineDir, "living-profile.bat");
        File.WriteAllText(
            profile,
            "@echo off\r\nstart \"\" /b \"%~dp0bin\\winws.exe\" -n 120 127.0.0.1\r\nexit /b 0\r\n");

        vm.LoadProfiles();
        vm.SelectedProfile = vm.Profiles.FirstOrDefault(p =>
            string.Equals(p.FileName, "living-profile.bat", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(vm.SelectedProfile);
    }

    /// <summary>Ждёт появления живого процесса движка в каталоге движка (до 10 секунд).</summary>
    private static Process WaitForLivingEngineProcess(string engineDir)
    {
        var normalizedEngine = Path.GetFullPath(engineDir);

        for (var attempt = 0; attempt < 100; attempt++)
        {
            foreach (var candidate in Process.GetProcessesByName("winws"))
            {
                try
                {
                    var path = Path.GetFullPath(candidate.MainModule?.FileName ?? string.Empty);
                    if (path.StartsWith(normalizedEngine, StringComparison.OrdinalIgnoreCase))
                        return candidate;
                }
                catch
                {
                    // Процесс завершился или недоступен — ищем дальше.
                }

                candidate.Dispose();
            }

            Thread.Sleep(100);
        }

        throw new InvalidOperationException("Процесс движка не появился за 10 секунд.");
    }

    /// <summary>
    /// Ревью 12 (обязательное действие 7): гонка двух запусков. Старый трекер отменяется, новый
    /// получает свой токен; отменённый трекер не выполняет WinDivert recovery и не перезапускает защиту.
    /// </summary>
    [Fact]
    public async Task OldTracker_CancelledByNewLaunch_DoesNotRunDriverRecovery()
    {
        var inspector = new Mock<IWinDivertStateInspector>();
        var firstQueryEntered = new TaskCompletionSource();

        inspector
            .Setup(i => i.QueryAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async ct =>
            {
                // Первый вызов (старый запуск) ждёт отмену; второй (новый запуск) отвечает сразу.
                if (!firstQueryEntered.Task.IsCompleted)
                {
                    firstQueryEntered.SetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                }

                return new WinDivertStateSnapshot(WinDivertServiceState.Stopped, false, "STATE : 1 STOPPED");
            });
        inspector
            .Setup(i => i.TryResetDriverAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var vm = CreateViewModel(inspector.Object);
        vm.WinwsSearchAttempts = 1;
        vm.WinwsSearchIntervalMs = 10;
        try
        {
            using var oldBat = StartEmptyBatProcess();

            // Старый запуск: его трекер застревает в чтении состояния драйвера.
            var oldTracker = vm.TrackWinwsForTestsAsync(oldBat);
            await firstQueryEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Новый запуск — его трекер отменяет токен предыдущего.
            using var newBat = StartEmptyBatProcess();
            await vm.TrackWinwsForTestsAsync(newBat).WaitAsync(TimeSpan.FromSeconds(20));

            await oldTracker.WaitAsync(TimeSpan.FromSeconds(20));

            // Старый (отменённый) сценарий не должен был ни сбросить драйвер, ни перезапустить защиту.
            inspector.Verify(i => i.TryResetDriverAsync(It.IsAny<CancellationToken>()), Times.Never);
            Assert.False(vm.IsRunning);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    /// <summary>
    /// Ревью 12: проверяется именно состав production-последовательности (а не копия в тесте) —
    /// последним шагом перед освобождением экземпляра идёт ожидание завершения процессов движка.
    /// </summary>
    [Fact]
    public void ShutdownSteps_MatchProductionOrder()
    {
        var vm = CreateViewModel();
        try
        {
            Assert.Equal(
                [
                    "остановка поиска winws.exe",
                    "остановка защиты",
                    "остановка zapret2",
                    "draining TG-прокси",
                    "остановка хоста",
                    "ожидание завершения процессов движка"
                ],
                vm.ShutdownStepNames);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    /// <summary>
    /// Ревью 14 (обязательное действие 7): РЕАЛЬНЫЙ прямой запуск через `StartWinwsDirect`. Профиль
    /// запускает `winws.exe` из каталога движка (копия cmd.exe), который сразу завершается, поэтому
    /// прямой трекер обязан выполнить разбор раннего выхода. До исправления опубликованный токен
    /// отменялся сразу после создания и диагностика не выполнялась вовсе — тест это ловит.
    /// </summary>
    [Fact]
    public async Task DirectLaunch_EarlyExit_RunsDiagnostics()
    {
        var inspector = CreateWinDivertInspectorMock();
        var vm = CreateViewModel(inspector.Object);
        vm.WinwsSearchAttempts = 1;
        vm.WinwsSearchIntervalMs = 10;
        try
        {
            var engineDir = Path.Combine(_root, "engine");
            CreateDirectExitProfile(vm, engineDir);

            Assert.True(await vm.StartProtectionAutomaticallyForTests());

            var diagnosticsShown = false;
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline && !diagnosticsShown)
            {
                diagnosticsShown = string.Join("\n", vm.ZapretLogs)
                    .Contains("Служба драйвера WinDivert", StringComparison.Ordinal);

                if (!diagnosticsShown)
                    await Task.Delay(100);
            }

            Assert.True(diagnosticsShown, "разбор раннего выхода прямого запуска не выполнился");

            // Состояние драйвера читалось живым токеном этого запуска.
            inspector.Verify(i => i.QueryAsync(It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    /// <summary>
    /// Профиль с прямой строкой запуска `winws.exe`: движок — копия cmd.exe, которая сразу выходит
    /// (`/c exit`), поэтому срабатывает ветка раннего выхода.
    /// </summary>
    private void CreateDirectExitProfile(MainViewModel vm, string engineDir)
    {
        var binDir = Path.Combine(engineDir, "bin");
        Directory.CreateDirectory(binDir);

        File.Copy(
            Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Path.Combine(binDir, "winws.exe"),
            overwrite: true);

        var profile = Path.Combine(engineDir, "direct-exit.bat");
        File.WriteAllText(
            profile,
            "@echo off\r\n\"%~dp0bin\\winws.exe\" /c exit\r\n");

        vm.LoadProfiles();
        vm.SelectedProfile = vm.Profiles.FirstOrDefault(p =>
            string.Equals(p.FileName, "direct-exit.bat", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(vm.SelectedProfile);
    }

    /// <summary>Создаёт реальный профиль в каталоге движка и выбирает его.</summary>
    private void SelectRealProfile(MainViewModel vm)
    {
        var engineDir = Path.Combine(_root, "engine");
        Directory.CreateDirectory(engineDir);

        // BAT без строки запуска winws.exe: профиль поднимается совместимым путём через cmd.exe,
        // то есть защита запускается по-настоящему, но без внешнего драйвера.
        var profile = Path.Combine(engineDir, "test-profile.bat");
        File.WriteAllText(profile, "@echo off\r\nexit /b 0\r\n");

        vm.LoadProfiles();
        Assert.NotNull(vm.SelectedProfile ?? vm.Profiles.FirstOrDefault());
        vm.SelectedProfile = vm.Profiles.FirstOrDefault();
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

    private MainViewModel CreateViewModel(TgProxySettings tgProxySettings) =>
        CreateViewModel(CreateWinDivertInspectorMock().Object, tgProxySettings);

    private MainViewModel CreateViewModel(IWinDivertStateInspector inspector, TgProxySettings? tgProxySettings = null)
    {
        var engineDir = Path.Combine(_root, "engine");
        if (Directory.Exists(engineDir))
            Directory.Delete(engineDir, recursive: true);

        var settingsService = new SettingsService(_root);
        settingsService.Save(new AppSettings
        {
            FirstRunComplete = true,
            // Прокси и автозапуск профиля в тесте ничего не запускают.
            TgProxy = tgProxySettings ?? new TgProxySettings { AutoStartOnAppLaunch = false, Secret = string.Empty },
            TaskSchedulerAutoStart = false,
            AutoStartEnabled = false,
            AutoLaunchProfile = false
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
            winDivertStateInspector: inspector)
        {
            WinwsSearchAttempts = 2,
            WinwsSearchIntervalMs = 10,
            EngineDirOverride = engineDir
        };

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
        inspector
            .Setup(i => i.TryResetDriverAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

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
