using FluxRoute.Core.Models;
using FluxRoute.Core.Services;
using Moq;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Issue #90/#105 и ревью 1.7.2: сбой восстановления незавершённой DoH-операции не останавливает
/// запуск приложения, а таймаут восстановления — это настоящая отмена операции.
/// Прежняя реализация ограничивала только ожидание (WaitAsync), и после таймаута восстановление
/// продолжало менять DNS в фоне, накладываясь на ручную настройку DoH.
/// </summary>
public sealed class DohStartupRecoveryTests
{
    [Fact]
    public async Task RecoverAsync_InvokesPendingRecoveryBeforeStartupContinues()
    {
        var configuration = new Mock<IWindowsDohConfigurationService>();
        configuration.Setup(x => x.RecoverPendingOperationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DohApplyResult(true, "Восстановлено"));
        var recovery = new DohStartupRecovery(configuration.Object);

        var result = await recovery.RecoverAsync();

        Assert.True(result.Recovered);
        Assert.Null(result.Message);
        configuration.Verify(x => x.RecoverPendingOperationAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RecoverAsync_WhenRecoveryFails_ReportsFailureWithoutException()
    {
        var configuration = new Mock<IWindowsDohConfigurationService>();
        configuration.Setup(x => x.RecoverPendingOperationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DohApplyResult(false, "rollback failed"));
        var recovery = new DohStartupRecovery(configuration.Object);

        var result = await recovery.RecoverAsync();

        Assert.False(result.Recovered);
        Assert.NotNull(result.Message);
        Assert.Contains("rollback failed", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecoverAsync_WhenRecoveryThrows_ReturnsFailureInsteadOfException()
    {
        var configuration = new Mock<IWindowsDohConfigurationService>();
        configuration.Setup(x => x.RecoverPendingOperationAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("netsh недоступен"));
        var recovery = new DohStartupRecovery(configuration.Object);

        var result = await recovery.RecoverAsync();

        Assert.False(result.Recovered);
        Assert.Contains("netsh недоступен", result.Message!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecoverAsync_OnTimeout_CancelsInnerOperation()
    {
        using var cancellationObserved = new ManualResetEventSlim(false);
        var configuration = new Mock<IWindowsDohConfigurationService>();
        configuration.Setup(x => x.RecoverPendingOperationAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async token =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException)
                {
                    cancellationObserved.Set();
                    throw;
                }

                return new DohApplyResult(true, "не должно случиться");
            });

        var recovery = new DohStartupRecovery(configuration.Object, TimeSpan.FromMilliseconds(200));
        var result = await recovery.RecoverAsync();

        Assert.False(result.Recovered);
        Assert.NotNull(result.Message);
        Assert.True(
            cancellationObserved.Wait(TimeSpan.FromSeconds(5)),
            "Таймаут обязан отменить восстановление, а не просто перестать его ждать.");
    }

    [Fact]
    public async Task RecoverAsync_AfterTimeout_DoesNotPerformFurtherRestores()
    {
        var calls = 0;
        var configuration = new Mock<IWindowsDohConfigurationService>();
        configuration.Setup(x => x.RecoverPendingOperationAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async token =>
            {
                Interlocked.Increment(ref calls);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new DohApplyResult(true, "не должно случиться");
            });

        var recovery = new DohStartupRecovery(configuration.Object, TimeSpan.FromMilliseconds(150));
        var result = await recovery.RecoverAsync();
        Assert.False(result.Recovered);

        // Ждём заметно дольше таймаута: после отмены новых обращений к слоям DNS быть не должно.
        await Task.Delay(TimeSpan.FromMilliseconds(600));

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RecoverAsync_WhenRecoveryIgnoresCancellation_StillGivesUpByTimeout()
    {
        var neverCompletes = new TaskCompletionSource<DohApplyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var configuration = new Mock<IWindowsDohConfigurationService>();
        configuration.Setup(x => x.RecoverPendingOperationAsync(It.IsAny<CancellationToken>()))
            .Returns(neverCompletes.Task);

        var recovery = new DohStartupRecovery(configuration.Object, TimeSpan.FromMilliseconds(150));
        var result = await recovery.RecoverAsync();

        Assert.False(result.Recovered);
        Assert.NotNull(result.Message);
    }

    [Fact]
    public async Task RecoverAsync_WhenCallerCancels_ReportsCancellation()
    {
        using var cts = new CancellationTokenSource();
        var configuration = new Mock<IWindowsDohConfigurationService>();
        configuration.Setup(x => x.RecoverPendingOperationAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new DohApplyResult(true, "не должно случиться");
            });

        var recovery = new DohStartupRecovery(configuration.Object, TimeSpan.FromSeconds(30));
        var task = recovery.RecoverAsync(cts.Token);
        await cts.CancelAsync();
        var result = await task;

        Assert.False(result.Recovered);
        Assert.Contains("отменено", result.Message!, StringComparison.OrdinalIgnoreCase);
    }
}