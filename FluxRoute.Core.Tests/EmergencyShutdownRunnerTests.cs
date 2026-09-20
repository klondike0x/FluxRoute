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
    [Fact]
    public void Start_UsesForegroundThread_SoProcessCannotExitBeforeShutdown()
    {
        var runner = new EmergencyShutdownRunner(() => Task.CompletedTask, () => { });

        var thread = runner.Start();

        Assert.False(thread.IsBackground);
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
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
    /// Ревью 10: если остановка сервисов не завершается, аварийный путь всё равно освобождает
    /// экземпляр и завершает процесс (ограниченное ожидание), а не зависает навсегда.
    /// </summary>
    [Fact]
    public void Run_ReleasesInstance_WhenStopHangs()
    {
        var released = false;
        var errors = new List<Exception>();
        var stopEntered = new ManualResetEventSlim(false);
        var runner = new EmergencyShutdownRunner(
            async () =>
            {
                stopEntered.Set();
                await Task.Delay(Timeout.Infinite);
            },
            () => released = true,
            errors.Add)
        {
            StopTimeout = TimeSpan.FromMilliseconds(150)
        };

        runner.Run();

        Assert.True(stopEntered.IsSet);
        Assert.True(released);
        Assert.Contains(errors, ex => ex is TimeoutException);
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
