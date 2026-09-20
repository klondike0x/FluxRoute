using FluxRoute.AI.Services;
using FluxRoute.Core.Services;
using FluxRoute.Services;
using FluxRoute.Updater.Services;
using FluxRoute.ViewModels;
using Moq;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Тесты собирают реальный <see cref="MainViewModel"/> (с фоновыми компонентами), поэтому выполняются
/// последовательно и не параллельно с остальными классами: иначе прогон становится недетерминированным.
/// </summary>
[CollectionDefinition("MainViewModelIntegration", DisableParallelization = true)]
public sealed class MainViewModelIntegrationCollection;

/// <summary>
/// Интеграционный тест ограничителя автоматических перезапусков на реальном <see cref="MainViewModel"/>
/// (ревью 3, блокер 1).
///
/// Проверяется связка «барьер + сброс бюджета»: раньше <c>StartProtection()</c> безусловно вызывал
/// <c>ResetRestartLimiter()</c>, поэтому каждый автоматический перезапуск заново выдавал полный бюджет
/// и цикл перезапусков (issue #99) мог продолжаться бесконечно.
///
/// Тест идёт тем же путём, что и приложение (<c>StartProtectionAutomaticallyAsync</c> →
/// <c>StartProtection</c>). Каталог движка пуст, поэтому профиль не запускается: проверяется решение
/// стража, а не запуск процессов.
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

    [Fact]
    public async Task UserStart_RestoresBudget_ForFollowingAutomaticRestarts()
    {
        var vm = CreateViewModel();
        try
        {
            for (var i = 0; i < 6; i++)
                await vm.StartProtectionAutomaticallyForTests();

            // Пользователь запускает защиту вручную — бюджет автоматических перезапусков восстанавливается.
            vm.StartCommand.Execute(null);

            Assert.True(await vm.StartProtectionAutomaticallyForTests());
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

    private MainViewModel CreateViewModel()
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

        return new MainViewModel(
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
            winDivertStateInspector: new Mock<IWinDivertStateInspector>().Object);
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