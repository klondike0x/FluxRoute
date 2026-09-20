using FluxRoute.Core.Helpers;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Тесты аварийного завершения (ревью 9).
///
/// Раньше аварийный путь использовал «fire-and-forget»: процесс мог завершиться раньше, чем
/// остановятся сервисы, а единственный экземпляр освобождался до их остановки. Теперь остановка
/// выполняется на foreground-потоке, поэтому процесс не завершается, пока последовательность
/// «остановить сервисы → освободить экземпляр» не выполнена.
/// </summary>
public sealed class EmergencyShutdownRunnerTests
{
    /// <summary>
    /// Ревью 15: признак потока проверяется, ПОКА он жив (чтение <c>IsBackground</c> у завершившегося
    /// потока бросает <c>ThreadStateException</c> и делало тест нестабильным). Поток удерживается
    /// событием до проверки.
    /// </summary>
    [Fact]
    public void CreateShutdownThread_UsesForegroundThread_SoProcessCannotExitBeforeShutdown()
    {
        using var release = new ManualResetEventSlim(false);

        var thread = EmergencyShutdownRunner.CreateShutdownThread(() => release.Wait(TimeSpan.FromSeconds(10)));
        thread.Start();

        try
        {
            Assert.False(thread.IsBackground);
        }
        finally
        {
            release.Set();
        }

        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void Start_RunsForegroundThread_AndCompletes()
    {
        var runner = new EmergencyShutdownRunner(() => Task.CompletedTask, () => { });

        var thread = runner.Start();

        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        Assert.False(runner.IsRunning);
    }

    [Fact]
    public void Run_StopsServicesBeforeReleasingSingleInstance()
    {
        var order = new List<string>();
        var runner = new EmergencyShutdownRunner(
            () => { order.Add("stop"); return Task.CompletedTask; },
            () => order.Add("release"));

        runner.Run();

        Assert.Equal(["stop", "release"], order);
    }

    [Fact]
    public void Run_ReleasesSingleInstance_EvenWhenStopFails()
    {
        var released = false;
        var errors = new List<Exception>();
        var runner = new EmergencyShutdownRunner(
            () => throw new InvalidOperationException("остановка не удалась"),
            () => released = true,
            errors.Add);

        runner.Run();

        Assert.True(released);
        Assert.Single(errors);
        Assert.False(runner.IsRunning);
    }

    [Fact]
    public void Run_DoesNotThrow_WhenReleaseFails()
    {
        var errors = new List<Exception>();
        var runner = new EmergencyShutdownRunner(
            () => Task.CompletedTask,
            () => throw new IOException("файл занят"),
            errors.Add);

        var exception = Record.Exception(runner.Run);

        Assert.Null(exception);
        Assert.Single(errors);
    }

    /// <summary>
    /// Ревью 11: медленная остановка НЕ освобождает единственный экземпляр раньше времени. Новая копия
    /// не может стартовать, пока защита и сервисы ещё работают; о задержке аварийный путь сообщает.
    /// </summary>
    [Fact]
    public void Run_KeepsInstanceLocked_WhileStopIsStillRunning()
    {
        var releasedWhileStopping = false;
        var released = false;
        var stopFinished = false;
        var errors = new List<Exception>();
        var warnings = new List<string>();
        var runner = new EmergencyShutdownRunner(
            async () =>
            {
                await Task.Delay(250);
                stopFinished = true;
            },
            () =>
            {
                releasedWhileStopping = !stopFinished;
                released = true;
            },
            ex => { errors.Add(ex); warnings.Add(ex.Message); })
        {
            // Медленная, но завершающаяся остановка: интервал ожидания короче её длительности,
            // а число попыток достаточно, чтобы дождаться (ревью 12).
            StopTimeout = TimeSpan.FromMilliseconds(100),
            MaxTimeouts = 5
        };

        runner.Run();

        Assert.True(released);
        Assert.False(releasedWhileStopping, "экземпляр освобождён, пока остановка сервисов ещё выполнялась");
        Assert.NotEmpty(warnings);   // о задержке сообщено в журнал
        Assert.False(runner.IsRunning);
    }

    /// <summary>
    /// Ревью 12: при зависшей остановке аварийный путь не ждёт вечно — каждый истёкший интервал
    /// запускает принудительную остановку, а после MaxTimeouts попыток процесс завершается с записью.
    /// </summary>
    [Fact]
    public void Run_EscalatesAndGivesUp_WhenStopNeverCompletes()
    {
        var escalated = 0;
        var released = false;
        var errors = new List<Exception>();
        var runner = new EmergencyShutdownRunner(
            () => Task.Delay(Timeout.Infinite),
            () => released = true,
            errors.Add)
        {
            StopTimeout = TimeSpan.FromMilliseconds(30),
            MaxTimeouts = 3,
            ForceStop = () => Interlocked.Increment(ref escalated)
        };

        runner.Run();

        Assert.Equal(3, escalated);
        Assert.True(released);   // завершение всё равно доходит до освобождения экземпляра
        Assert.Contains(errors, ex => ex.Message.Contains("завершаем процесс", StringComparison.Ordinal));
        Assert.False(runner.IsRunning);
    }

    [Fact]
    public void Run_WaitsForSlowStop_BeforeRelease()
    {
        var releaseAfterStop = false;
        var runner = new EmergencyShutdownRunner(
            async () =>
            {
                await Task.Delay(150);
                releaseAfterStop = true;
            },
            () => Assert.True(releaseAfterStop, "экземпляр освобождён до завершения остановки сервисов"));

        runner.Run();

        Assert.True(releaseAfterStop);
    }
}
