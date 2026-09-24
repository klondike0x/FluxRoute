using System.Collections.Concurrent;
using FluxRoute.Core.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Гонки Start/Stop/Restart (issue #99, ревью 1.7.2 и ревью 2).
///
/// Проверяются обязательные свойства стража: поздний автоматический запуск видит Stop пользователя,
/// случившийся до проверки, устаревшее поколение не поднимает защиту, переходы состояния атомарны
/// и безопасны при параллельных вызовах, а частота автоматических перезапусков ограничена.
/// </summary>
public sealed class ProtectionLifecycleGuardTests
{
    [Fact]
    public void BeginStart_AfterUserStop_AllowsExplicitRecoveryStart()
    {
        var guard = new ProtectionLifecycleGuard();
        guard.BeginStop(userInitiated: true);
        Assert.True(guard.StoppedByUser);

        var recoveryGeneration = guard.BeginStart();

        Assert.False(guard.StoppedByUser);
        Assert.True(guard.TryBeginGuardedStart(
            recoveryGeneration,
            ProtectionRestartKind.Interactive,
            nowMilliseconds: 1,
            useLimiter: false,
            out _));
    }

    [Fact]
    public void DeferredStart_IsAllowed_WhenNothingChanged()
    {
        var guard = new ProtectionLifecycleGuard();
        guard.BeginStart();

        var generation = guard.BeginStop(userInitiated: false);

        Assert.True(guard.CanStartAutomatically(generation));
    }

    /// <summary>
    /// Сценарий из ревью: фоновый поток собирается разрешить авто-рестарт, пользователь нажимает
    /// Stop до самой проверки, и барьер обязан отказать. Порядок событий детерминированный.
    /// </summary>
    [Fact]
    public async Task LateAutomaticStart_SeesUserStop_ThatHappenedBeforeTheCheck()
    {
        var guard = new ProtectionLifecycleGuard();
        guard.BeginStart();

        using var scenarioReady = new ManualResetEventSlim(false);
        using var performCheck = new ManualResetEventSlim(false);

        var background = Task.Run(() =>
        {
            var generation = guard.Generation;
            scenarioReady.Set();
            performCheck.Wait();

            var allowed = guard.TryBeginGuardedStart(
                generation,
                ProtectionRestartKind.Interactive,
                Environment.TickCount64,
                useLimiter: true,
                out var reason);

            return (Allowed: allowed, Reason: reason);
        });

        Assert.True(scenarioReady.Wait(TimeSpan.FromSeconds(5)));

        // Пользователь нажимает Stop ровно между планированием и проверкой.
        guard.BeginStop(userInitiated: true);
        performCheck.Set();

        var result = await background;

        Assert.False(result.Allowed);
        Assert.Contains("Пользователь остановил", result.Reason!, StringComparison.Ordinal);
    }

    [Fact]
    public void DeferredStart_IsRefused_WhenStateChanged()
    {
        var guard = new ProtectionLifecycleGuard();
        guard.BeginStart();
        var generation = guard.BeginStop(userInitiated: false);

        guard.BeginStart();

        Assert.False(guard.CanStartAutomatically(generation));
    }

    [Fact]
    public void ManualStart_ClearsUserStopFlag()
    {
        var guard = new ProtectionLifecycleGuard();
        guard.BeginStop(userInitiated: true);

        var generation = guard.BeginStart();

        Assert.False(guard.StoppedByUser);
        Assert.True(guard.CanStartAutomatically(generation));
    }

    [Fact]
    public void Shutdown_BlocksEveryAutomaticStart()
    {
        var guard = new ProtectionLifecycleGuard();
        guard.BeginStart();
        var generation = guard.Generation;

        guard.MarkShutdown();

        Assert.True(guard.IsShuttingDown);
        Assert.False(guard.CanStartAutomatically(generation));

        var allowed = guard.TryBeginGuardedStart(
            guard.Generation,
            ProtectionRestartKind.Interactive,
            Environment.TickCount64,
            useLimiter: true,
            out var reason);

        Assert.False(allowed);
        Assert.Contains("завершается", reason!, StringComparison.Ordinal);
    }

    [Fact]
    public void AutomaticRestarts_AreLimited()
    {
        var guard = new ProtectionLifecycleGuard(new ProtectionRestartLimiter(
            maxRestartsInWindow: 3, window: TimeSpan.FromSeconds(30)));

        guard.BeginStart();
        var generation = guard.Generation;

        for (var i = 0; i < 3; i++)
        {
            Assert.True(guard.TryBeginGuardedStart(
                generation, ProtectionRestartKind.Interactive, 1_000 + i, useLimiter: true, out _));
        }

        var allowed = guard.TryBeginGuardedStart(
            generation, ProtectionRestartKind.Interactive, 1_100, useLimiter: true, out var reason);

        Assert.False(allowed);
        Assert.Contains("слишком часто", reason!, StringComparison.Ordinal);
    }

    [Fact]
    public void UserInitiatedRestarts_DoNotConsumeLimiterBudget()
    {
        var guard = new ProtectionLifecycleGuard(new ProtectionRestartLimiter(
            maxRestartsInWindow: 1, window: TimeSpan.FromMinutes(1)));

        guard.BeginStart();
        var generation = guard.Generation;

        for (var i = 0; i < 10; i++)
        {
            Assert.True(guard.TryBeginGuardedStart(
                generation, ProtectionRestartKind.Interactive, 1_000 + i, useLimiter: false, out _));
        }

        Assert.True(guard.TryBeginGuardedStart(
            generation, ProtectionRestartKind.Interactive, 2_000, useLimiter: true, out _));
    }

    [Fact]
    public void BatchOperations_HaveOwnBudget_AndDoNotConsumeInteractiveOne()
    {
        var guard = new ProtectionLifecycleGuard(new ProtectionRestartLimiter(
            maxRestartsInWindow: 2,
            window: TimeSpan.FromSeconds(30),
            maxBatchRestartsInWindow: 5,
            batchWindow: TimeSpan.FromMinutes(5)));

        guard.BeginStart();
        var generation = guard.Generation;

        for (var i = 0; i < 5; i++)
        {
            Assert.True(guard.TryBeginGuardedStart(
                generation, ProtectionRestartKind.Batch, 10_000 + i, useLimiter: true, out _));
        }

        Assert.False(guard.TryBeginGuardedStart(
            generation, ProtectionRestartKind.Batch, 10_100, useLimiter: true, out var batchReason));
        Assert.Contains("пакетной операции", batchReason!, StringComparison.Ordinal);

        Assert.True(guard.TryBeginGuardedStart(
            generation, ProtectionRestartKind.Interactive, 10_200, useLimiter: true, out _));
    }

    [Fact]
    public void ResetRestartLimiter_AllowsRestartsAgain_AfterUserAction()
    {
        var guard = new ProtectionLifecycleGuard(new ProtectionRestartLimiter(
            maxRestartsInWindow: 1, window: TimeSpan.FromMinutes(1)));

        guard.BeginStart();
        var generation = guard.Generation;

        Assert.True(guard.TryBeginGuardedStart(
            generation, ProtectionRestartKind.Interactive, 1_000, useLimiter: true, out _));
        Assert.False(guard.TryBeginGuardedStart(
            generation, ProtectionRestartKind.Interactive, 1_100, useLimiter: true, out _));

        guard.ResetRestartLimiter();

        Assert.True(guard.TryBeginGuardedStart(
            generation, ProtectionRestartKind.Interactive, 1_200, useLimiter: true, out _));
    }

    [Fact]
    public void Generation_IncreasesOnEveryTransition()
    {
        var guard = new ProtectionLifecycleGuard();

        var first = guard.BeginStart();
        var afterStop = guard.BeginStop(userInitiated: false);
        var afterStart = guard.BeginStart();
        var afterShutdown = guard.MarkShutdown();

        Assert.True(afterStop > first);
        Assert.True(afterStart > afterStop);
        Assert.True(afterShutdown > afterStart);
        Assert.Equal(afterShutdown, guard.Generation);
    }

    /// <summary>
    /// Параллельные переходы состояния не дают «рваных» решений: барьер либо пропускает запуск,
    /// либо отказывает с внятной причиной.
    /// </summary>
    [Fact]
    public async Task ConcurrentStartStopTransitions_KeepSnapshotCoherent()
    {
        var guard = new ProtectionLifecycleGuard();
        var failures = new ConcurrentQueue<string>();
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var starters = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var snapshot = guard.Snapshot();
                if (guard.TryBeginGuardedStart(
                        snapshot.Generation,
                        ProtectionRestartKind.Batch,
                        Environment.TickCount64,
                        useLimiter: false,
                        out var reason))
                {
                    if (guard.Snapshot().IsShuttingDown)
                        failures.Enqueue("Запуск разрешён после завершения приложения.");
                }
                else if (string.IsNullOrWhiteSpace(reason))
                {
                    failures.Enqueue("Отказ без причины.");
                }
            }
        })).ToArray();

        var stoppers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                guard.BeginStop(userInitiated: true);
                guard.BeginStart();
            }
        })).ToArray();

        await Task.WhenAll(starters.Concat(stoppers));

        Assert.Empty(failures);
    }

    /// <summary>
    /// Предохранитель вызывается из разных потоков: количество разрешённых перезапусков в окне
    /// не должно превышать лимит (регрессия на несинхронизированную очередь).
    /// </summary>
    [Fact]
    public void RestartLimiter_IsThreadSafe()
    {
        const int limit = 5;
        var guard = new ProtectionLifecycleGuard(new ProtectionRestartLimiter(
            maxRestartsInWindow: limit, window: TimeSpan.FromMinutes(5)));

        guard.BeginStart();
        var generation = guard.Generation;
        var accepted = 0;

        Parallel.For(0, 500, attempt =>
        {
            // Имя out-переменной задано явно: discard "_" конфликтует с параметром лямбды.
            if (guard.TryBeginGuardedStart(
                    generation, ProtectionRestartKind.Interactive, Environment.TickCount64, useLimiter: true, out var reason))
            {
                Interlocked.Increment(ref accepted);
            }
            else if (string.IsNullOrWhiteSpace(reason))
            {
                Interlocked.Increment(ref accepted);
            }
        });

        Assert.True(accepted <= limit, $"Разрешено {accepted} перезапусков при лимите {limit}.");
        Assert.Equal(limit, accepted);
    }
}

/// <summary>
/// Пакетные перезапуски (сканирование, Auto-Tune) не должны блокироваться жёстким лимитом
/// одиночных перезапусков — иначе штатный скан из десятков стратегий падал бы в предохранитель.
/// </summary>
public sealed class ProtectionRestartLimiterKindTests
{
    [Fact]
    public void InteractiveAndBatch_BudgetsAreIndependent()
    {
        var limiter = new ProtectionRestartLimiter(
            maxRestartsInWindow: 1,
            window: TimeSpan.FromSeconds(10),
            maxBatchRestartsInWindow: 3,
            batchWindow: TimeSpan.FromSeconds(10));

        Assert.True(limiter.TryBeginRestart(ProtectionRestartKind.Interactive, 0, out _));
        Assert.False(limiter.TryBeginRestart(ProtectionRestartKind.Interactive, 1, out var interactiveReason));
        Assert.Contains("слишком часто", interactiveReason!, StringComparison.Ordinal);

        Assert.True(limiter.TryBeginRestart(ProtectionRestartKind.Batch, 2, out _));
        Assert.True(limiter.TryBeginRestart(ProtectionRestartKind.Batch, 3, out _));
        Assert.True(limiter.TryBeginRestart(ProtectionRestartKind.Batch, 4, out _));
        Assert.False(limiter.TryBeginRestart(ProtectionRestartKind.Batch, 5, out var batchReason));
        Assert.Contains("пакетной операции", batchReason!, StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultOverload_CountsAsInteractiveRestart()
    {
        var limiter = new ProtectionRestartLimiter(maxRestartsInWindow: 1, window: TimeSpan.FromMinutes(1));

        Assert.True(limiter.TryBeginRestart(0, out _));
        Assert.False(limiter.TryBeginRestart(1, out _));
        Assert.Equal(1, limiter.CountInWindow(2));
    }

    [Fact]
    public void Constructor_RejectsNonPositiveBatchLimit()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ProtectionRestartLimiter(maxBatchRestartsInWindow: 0));
    }
}
