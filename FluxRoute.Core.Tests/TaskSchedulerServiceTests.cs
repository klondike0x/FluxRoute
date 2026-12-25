using FluxRoute.Core.Services;
using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Автозапуск через Планировщик задач (issue #103, ревью 1.7.2).
///
/// Раньше <c>CreateTask</c> работал напрямую с библиотекой Microsoft.Win32.TaskScheduler и не
/// ловил исключения вокруг <c>TaskService.FindTask</c>: когда Планировщик недоступен (нет прав,
/// служба выключена, COM возвращает null) оттуда прилетал <see cref="NullReferenceException"/>.
/// Теперь сервис возвращает результат и никогда не бросает, а тесты не зависят от того, доступен ли
/// Планировщик в окружении: логика проверяется на подменённом backend, а интеграционный тест
/// допускает оба исхода.
/// </summary>
public sealed class TaskSchedulerServiceTests
{
    // ═══ Логика сервиса на подменённом backend ═══

    [Fact]
    public void CreateTask_ReturnsSuccess_AndRegistersHighestPrivilegesTask()
    {
        var backend = new FakeTaskSchedulerBackend();
        var service = new TaskSchedulerService(backend);

        var result = service.CreateTask(@"C:\apps\FluxRoute\FluxRoute.exe", highPriority: true, delaySeconds: 15);

        Assert.True(result.Succeeded);
        Assert.Null(result.Error);
        Assert.NotNull(backend.LastRegistered);
        Assert.Equal(TaskSchedulerService.AutostartTaskName, backend.LastRegistered!.TaskName);
        Assert.Equal(TaskSchedulerService.AutostartArguments, backend.LastRegistered.Arguments);
        Assert.True(backend.LastRegistered.HighPriority);
        Assert.Equal(15, backend.LastRegistered.DelaySeconds);
    }

    [Fact]
    public void CreateTask_DoesNotDeleteExistingTask_BeforeRegistering()
    {
        // ═══ Ревью 2: предварительное удаление задачи означало бы потерю автозапуска, если
        // регистрация новой задачи не удалась. RegisterTaskDefinition перезаписывает задачу
        // атомарно, поэтому удалять её перед регистрацией не нужно.
        var backend = new FakeTaskSchedulerBackend { State = new AutostartTaskState(true, true) };
        var service = new TaskSchedulerService(backend);

        var result = service.CreateTask(@"C:\apps\FluxRoute\FluxRoute.exe");

        Assert.True(result.Succeeded);
        Assert.Equal(0, backend.DeleteCount);
        Assert.NotNull(backend.LastRegistered);
        Assert.Equal(TaskSchedulerService.AutostartTaskName, backend.LastRegistered!.TaskName);
    }

    [Fact]
    public void CreateTask_KeepsPreviousTask_WhenRegistrationFails()
    {
        var previous = new AutostartTaskState(Exists: true, RunsWithHighestPrivileges: true);
        var backend = new FakeTaskSchedulerBackend
        {
            State = previous,
            RegisterError = "Недостаточно прав для создания задачи в Планировщике."
        };
        var service = new TaskSchedulerService(backend);

        var result = service.CreateTask(@"C:\apps\FluxRoute\FluxRoute.exe");

        Assert.False(result.Succeeded);
        Assert.Equal(0, backend.DeleteCount);
        // Прежняя задача осталась на месте: пользователь не теряет автозапуск.
        Assert.Equal(previous, backend.Query(TaskSchedulerService.AutostartTaskName));
    }

    [Fact]
    public void CreateTask_WhenBackendThrowsNullReference_ReturnsFailureInsteadOfThrowing()
    {
        // Ровно тот сбой, из-за которого падали тесты: NRE из библиотеки Планировщика.
        var backend = new FakeTaskSchedulerBackend { RegisterThrows = new NullReferenceException("RootFolder недоступен") };
        var service = new TaskSchedulerService(backend);

        var result = service.CreateTask(@"C:\apps\FluxRoute\FluxRoute.exe");

        Assert.False(result.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Fact]
    public void CreateTask_ReportsRightsHint_WhenAccessIsDenied()
    {
        var backend = new FakeTaskSchedulerBackend { RegisterError = "Недостаточно прав для создания задачи в Планировщике. Запустите приложение от администратора." };
        var service = new TaskSchedulerService(backend);

        var result = service.CreateTask(@"C:\apps\FluxRoute\FluxRoute.exe");

        Assert.False(result.Succeeded);
        Assert.Contains("администратора", result.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateTask_RejectsEmptyExePath_WithoutTouchingBackend()
    {
        var backend = new FakeTaskSchedulerBackend();
        var service = new TaskSchedulerService(backend);

        var result = service.CreateTask("  ");

        Assert.False(result.Succeeded);
        Assert.Equal(0, backend.DeleteCount);
        Assert.Null(backend.LastRegistered);
    }

    [Fact]
    public void IsTaskExists_ReturnsFalse_WhenNoTask()
    {
        var service = new TaskSchedulerService(new FakeTaskSchedulerBackend());

        Assert.False(service.IsTaskExists());
    }

    [Fact]
    public void RemoveTask_DoesNotThrow_WhenBackendThrows()
    {
        var backend = new FakeTaskSchedulerBackend { DeleteThrows = new NullReferenceException("Планировщик недоступен") };
        var service = new TaskSchedulerService(backend);

        var exception = Record.Exception(service.RemoveTask);

        Assert.Null(exception);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void GetState_MapsBackendState(bool exists, bool elevated)
    {
        var service = new TaskSchedulerService(new FakeTaskSchedulerBackend
        {
            State = new AutostartTaskState(exists, elevated)
        });

        var state = service.GetState();

        Assert.Equal(exists, state.Exists);
        Assert.Equal(elevated, state.RunsWithHighestPrivileges);
    }

    // ═══ Интеграция с настоящим Планировщиком (исход зависит от прав окружения) ═══

    [Fact]
    public void CreateTask_WithRealPlanner_NeverThrows()
    {
        var service = new TaskSchedulerService();
        var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;

        try
        {
            var result = service.CreateTask(exePath);

            // Либо задача создана, либо получен понятный текст ошибки — исключений быть не должно.
            Assert.True(result.Succeeded || !string.IsNullOrWhiteSpace(result.Error));
        }
        finally
        {
            service.RemoveTask();
        }
    }

    [Fact]
    public void CreateAndRemoveTask_WithRealPlanner_KeepsStateConsistent()
    {
        var service = new TaskSchedulerService();
        var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;

        try
        {
            var result = service.CreateTask(exePath);
            if (!result.Succeeded)
            {
                // Окружение без прав на Планировщик: проверяем только безопасное поведение.
                Assert.False(service.IsTaskExists());
                return;
            }

            Assert.True(service.IsTaskExists());
            Assert.True(service.GetState().Exists);
        }
        finally
        {
            service.RemoveTask();
        }

        Assert.False(service.IsTaskExists());
    }

    // ═══ AppSettings — свойства v1.6.0 ═══

    [Fact]
    public void AppSettings_NewProperties_HaveCorrectDefaults()
    {
        var settings = new AppSettings();

        Assert.False(settings.TaskSchedulerAutoStart);
        Assert.False(settings.AutoLaunchProfile);
        Assert.True(settings.SyncDomainsWithUI); // По умолчанию включено
    }

    [Fact]
    public void AppSettings_NewProperties_RoundTrip()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"FluxRouteTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var svc = new SettingsService(tempDir);
            var original = new AppSettings
            {
                TaskSchedulerAutoStart = true,
                AutoLaunchProfile = true,
                SyncDomainsWithUI = false,
                LastProfileFileName = "test-profile.bat"
            };

            svc.Save(original);
            var loaded = svc.Load();

            Assert.True(loaded.TaskSchedulerAutoStart);
            Assert.True(loaded.AutoLaunchProfile);
            Assert.False(loaded.SyncDomainsWithUI);
            Assert.Equal("test-profile.bat", loaded.LastProfileFileName);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AppSettings_NewProperties_PreserveAfterMinimalSave()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"FluxRouteTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var svc = new SettingsService(tempDir);
            // Сохраняем только базовые значения
            svc.Save(new AppSettings { AutoLaunchProfile = true });

            var loaded = svc.Load();
            Assert.True(loaded.AutoLaunchProfile);
            Assert.False(loaded.TaskSchedulerAutoStart); // дефолт
            Assert.True(loaded.SyncDomainsWithUI); // дефолт (true)
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    /// <summary>Подменённый backend: позволяет проверить решения сервиса без Планировщика.</summary>
    private sealed class FakeTaskSchedulerBackend : ITaskSchedulerBackend
    {
        public AutostartTaskState State { get; set; } = new(false, false);

        public AutostartTaskDefinition? LastRegistered { get; private set; }

        /// <summary>Состояние задачи до попытки регистрации (для проверки «задача не потеряна»).</summary>
        public AutostartTaskState? PreviousState { get; private set; }

        public int DeleteCount { get; private set; }

        public string? RegisterError { get; set; }

        public Exception? RegisterThrows { get; set; }

        public Exception? DeleteThrows { get; set; }

        public bool TryRegister(AutostartTaskDefinition definition, out string? error)
        {
            if (RegisterThrows is not null)
                throw RegisterThrows;

            PreviousState ??= State;
            LastRegistered = definition;
            error = RegisterError;
            if (string.IsNullOrEmpty(RegisterError))
            {
                State = new AutostartTaskState(true, RunsWithHighestPrivileges: true);
            }
            else
            {
                // Прежнее состояние задачи сохраняется: регистрация не удалась, задача не удалялась.
                State = PreviousState ?? State;
            }

            return string.IsNullOrEmpty(RegisterError);
        }

        public bool TryDelete(string taskName, out string? error)
        {
            if (DeleteThrows is not null)
                throw DeleteThrows;

            DeleteCount++;
            State = new AutostartTaskState(false, false);
            error = null;
            return true;
        }

        public AutostartTaskState Query(string taskName) => State;
    }
}
