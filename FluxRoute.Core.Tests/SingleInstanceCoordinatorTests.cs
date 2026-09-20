using FluxRoute.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Issue #103: второй экземпляр приложения поднимал второй значок в трее, а его выход гасил
/// winws первого. Здесь проверяется, что второй экземпляр не считается владельцем мьютекса
/// и умеет попросить первый показать окно.
/// </summary>
public sealed class SingleInstanceCoordinatorTests
{
    [Fact]
    public void TryAcquire_ReturnsTrueForFirstInstance_AndFalseForSecond()
    {
        var names = NewNames();
        using var first = new SingleInstanceCoordinator(names.Mutex, names.Event, acquireTimeoutMs: 200);
        using var second = new SingleInstanceCoordinator(names.Mutex, names.Event, acquireTimeoutMs: 200);

        Assert.True(first.TryAcquire());
        Assert.True(first.IsOwner);

        Assert.False(TryAcquireOnSeparateThread(second));
        Assert.False(second.IsOwner);
    }

    [Fact]
    public async Task RequestActivation_RaisesActivationRequestedOnFirstInstance()
    {
        var names = NewNames();
        using var first = new SingleInstanceCoordinator(names.Mutex, names.Event, acquireTimeoutMs: 200);
        Assert.True(first.TryAcquire());

        var activated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.ActivationRequested += (_, _) => activated.TrySetResult(true);

        using var second = new SingleInstanceCoordinator(names.Mutex, names.Event, acquireTimeoutMs: 200);
        Assert.False(TryAcquireOnSeparateThread(second));

        second.RequestActivation();

        var completed = await Task.WhenAny(activated.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(activated.Task, completed);
        Assert.True(await activated.Task);
    }

    /// <summary>
    /// Занять мьютекс «со стороны» можно только с отдельного потока: владение мьютексом потоковое,
    /// а Task.Run из пула потоков может выполнить работу на текущем потоке и получить владение
    /// рекурсивно. В реальности второй экземпляр — это всегда другой процесс.
    /// </summary>
    private static bool TryAcquireOnSeparateThread(SingleInstanceCoordinator guard)
    {
        var acquired = false;
        var thread = new Thread(() => acquired = guard.TryAcquire())
        {
            IsBackground = true,
            Name = "FluxRoute.SingleInstance.Tests"
        };

        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "Проверка мьютекса не завершилась вовремя.");
        return acquired;
    }

    [Fact]
    public void Release_AllowsAnotherInstanceToBecomeOwner()
    {
        var names = NewNames();
        var first = new SingleInstanceCoordinator(names.Mutex, names.Event, acquireTimeoutMs: 500);
        Assert.True(first.TryAcquire());

        // Перезапуск с правами: старый процесс отпускает мьютекс до старта нового.
        first.Release();

        using var second = new SingleInstanceCoordinator(names.Mutex, names.Event, acquireTimeoutMs: 500);
        Assert.True(second.TryAcquire());
        Assert.True(second.IsOwner);

        first.Dispose();
    }

    [Fact]
    public void TryAcquire_IsIdempotent_ForCurrentOwner()
    {
        var names = NewNames();
        using var guard = new SingleInstanceCoordinator(names.Mutex, names.Event, acquireTimeoutMs: 200);

        Assert.True(guard.TryAcquire());
        Assert.True(guard.TryAcquire());
    }

    [Fact]
    public void Dispose_ReleasesOwnership_AndIsIdempotent()
    {
        var names = NewNames();
        var first = new SingleInstanceCoordinator(names.Mutex, names.Event, acquireTimeoutMs: 300);
        Assert.True(first.TryAcquire());

        // Завершение приложения (Cleanup/OnExit) отпускает мьютекс: следующий запуск должен пройти.
        first.Dispose();
        first.Dispose();

        using var second = new SingleInstanceCoordinator(names.Mutex, names.Event, acquireTimeoutMs: 300);
        Assert.True(second.TryAcquire());
    }

    [Fact]
    public async Task RequestActivation_AfterShutdownOfFirstInstance_DoesNotThrow()
    {
        var names = NewNames();
        var first = new SingleInstanceCoordinator(names.Mutex, names.Event, acquireTimeoutMs: 300);
        Assert.True(first.TryAcquire());

        var activationCount = 0;
        first.ActivationRequested += (_, _) => Interlocked.Increment(ref activationCount);
        first.Dispose();

        using var second = new SingleInstanceCoordinator(names.Mutex, names.Event, acquireTimeoutMs: 300);
        Assert.True(second.TryAcquire());

        // Первый экземпляр уже завершился — просьба показать окно не должна падать.
        second.RequestActivation();
        await Task.Delay(200);

        Assert.Equal(0, activationCount);
    }

    [Fact]
    public void TryAcquire_AfterDispose_ThrowsObjectDisposed()
    {
        var names = NewNames();
        var guard = new SingleInstanceCoordinator(names.Mutex, names.Event, acquireTimeoutMs: 200);
        Assert.True(guard.TryAcquire());
        guard.Dispose();

        Assert.Throws<ObjectDisposedException>(() => guard.TryAcquire());
    }

    private static (string Mutex, string Event) NewNames()
    {
        var suffix = Guid.NewGuid().ToString("N");
        return ($@"Local\FluxRoute.Tests.{suffix}", $@"Local\FluxRoute.Tests.Activate.{suffix}");
    }
}
