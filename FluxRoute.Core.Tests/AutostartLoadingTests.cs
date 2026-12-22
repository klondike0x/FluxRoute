using FluxRoute.AI.Services;
using FluxRoute.Core.Services;
using FluxRoute.Services;
using FluxRoute.Updater.Services;
using FluxRoute.ViewModels;
using Moq;

namespace FluxRoute.Core.Tests;

[Collection("MainViewModelIntegration")]
public sealed class AutostartLoadingTests
{
    [Theory]
    [InlineData(true, true, true, 75)]
    [InlineData(true, false, true, 75)]
    [InlineData(false, false, false, 0)]
    public void Load_CreatesOnlyMissingOrInsufficientTask_WithSavedOptions(
        bool exists, bool elevated, bool rememberElevation, int delay)
    {
        var root = Directory.CreateTempSubdirectory("fluxroute-autostart-");
        MainViewModel? vm = null;
        try
        {
            var settings = new SettingsService(root.FullName);
            settings.Save(new AppSettings
            {
                FirstRunComplete = true,
                AutoUpdateEnabled = false,
                AutoStartEnabled = false,
                AutoLaunchProfile = false,
                TaskSchedulerAutoStart = true,
                RememberAdminChoice = rememberElevation,
                AdminChoiceContinueWithout = !rememberElevation,
                HighPriorityStartupEnabled = true,
                DelayedAutoStartSeconds = delay,
                TgProxy = new TgProxySettings { AutoStartOnAppLaunch = false }
            });
            var scheduler = new Mock<ITaskSchedulerService>();
            scheduler.Setup(s => s.GetState()).Returns(new AutostartTaskState(exists, elevated));
            scheduler.Setup(s => s.CreateTask(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>()))
                .Returns(AutostartTaskUpdateResult.Success);
            var registry = new AiStrategyRegistry(Path.Combine(root.FullName, "ai-registry.json"));
            registry.Load();
            var history = new AiHistoryStore(Path.Combine(root.FullName, "ai-history.jsonl"));
            var materializer = new BatMaterializer();
            var fingerprints = new NetworkFingerprintProvider();
            var evolver = new StrategyEvolver(registry, history, materializer,
                () => Path.Combine(root.FullName, "engine"), () => settings.Load().Ai);
            var updater = new Mock<IUpdaterService>();
            updater.Setup(u => u.GetLocalVersion(It.IsAny<string>())).Returns("0.0.0");
            var http = new Mock<IHttpClientFactory>();
            vm = new MainViewModel(settings, updater.Object, Mock.Of<IAppUpdaterService>(),
                Mock.Of<IConnectivityChecker>(), fingerprints, new NetworkChangeWatcher(fingerprints),
                registry, history, new BanditSelector(registry, new Random(1234)), evolver,
                materializer, http.Object, taskScheduler: scheduler.Object,
                winDivertStateInspector: Mock.Of<IWinDivertStateInspector>());

            Assert.True(vm.TaskSchedulerAutoStart);
            scheduler.Verify(s => s.GetState(), Times.Once);
            scheduler.Verify(s => s.CreateTask(It.IsAny<string>(), true, delay),
                elevated ? Times.Never() : Times.Once());
            scheduler.VerifyNoOtherCalls();
        }
        finally
        {
            vm?.Cleanup();
            root.Delete(recursive: true);
        }
    }
}
