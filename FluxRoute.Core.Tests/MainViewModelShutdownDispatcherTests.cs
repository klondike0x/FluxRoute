using System.Windows.Threading;
using FluxRoute.ViewModels;

namespace FluxRoute.Core.Tests;

public sealed class MainViewModelShutdownDispatcherTests
{
    [Fact]
    public async Task AwaitShutdownOperation_WhenDispatcherAbortsCallback_RunsFallback()
    {
        using var allowDispatcherToRun = new ManualResetEventSlim();
        var dispatcherReady = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcherThread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcherReady.TrySetResult(dispatcher);
            allowDispatcherToRun.Wait();
            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "Aborted shutdown dispatcher test"
        };
        dispatcherThread.SetApartmentState(ApartmentState.STA);
        dispatcherThread.Start();

        Dispatcher? dispatcherForCleanup = null;
        try
        {
            Dispatcher dispatcher = await dispatcherReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            dispatcherForCleanup = dispatcher;
            var operation = dispatcher.InvokeAsync<Task>(() => Task.CompletedTask);
            Assert.True(operation.Abort());
            var fallbackCalls = 0;

            await MainViewModel.AwaitShutdownOperationOrFallbackAsync(
                operation,
                TimeSpan.FromSeconds(1),
                () =>
                {
                    Interlocked.Increment(ref fallbackCalls);
                    return Task.CompletedTask;
                });

            Assert.Equal(DispatcherOperationStatus.Aborted, operation.Status);
            Assert.Equal(1, fallbackCalls);
        }
        finally
        {
            allowDispatcherToRun.Set();
            dispatcherForCleanup?.BeginInvokeShutdown(DispatcherPriority.Send);
            dispatcherThread.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task AwaitShutdownOperation_WhenCallbackStillPending_AbortsItBeforeFallback()
    {
        using var allowDispatcherToRun = new ManualResetEventSlim();
        var dispatcherReady = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcherThread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcherReady.TrySetResult(dispatcher);
            allowDispatcherToRun.Wait();
            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "Pending shutdown dispatcher test"
        };
        dispatcherThread.SetApartmentState(ApartmentState.STA);
        dispatcherThread.Start();

        Dispatcher? dispatcherForCleanup = null;
        try
        {
            Dispatcher dispatcher = await dispatcherReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            dispatcherForCleanup = dispatcher;
            var callbackCalls = 0;
            var operation = dispatcher.InvokeAsync<Task>(() =>
            {
                Interlocked.Increment(ref callbackCalls);
                return Task.CompletedTask;
            });
            var fallbackCalls = 0;

            await MainViewModel.AwaitShutdownOperationOrFallbackAsync(
                operation,
                TimeSpan.FromMilliseconds(50),
                () =>
                {
                    Interlocked.Increment(ref fallbackCalls);
                    return Task.CompletedTask;
                });

            Assert.Equal(DispatcherOperationStatus.Aborted, operation.Status);
            Assert.Equal(0, callbackCalls);
            Assert.Equal(1, fallbackCalls);
        }
        finally
        {
            allowDispatcherToRun.Set();
            dispatcherForCleanup?.BeginInvokeShutdown(DispatcherPriority.Send);
            dispatcherThread.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task AwaitShutdownOperation_WhenCallbackAlreadyStarted_DoesNotStartFallbackSequence()
    {
        var dispatcherReady = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shutdownCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcherThread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcherReady.TrySetResult(dispatcher);
            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "Shutdown dispatcher test"
        };
        dispatcherThread.SetApartmentState(ApartmentState.STA);
        dispatcherThread.Start();

        Dispatcher? dispatcherForCleanup = null;
        try
        {
            Dispatcher dispatcher = await dispatcherReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            dispatcherForCleanup = dispatcher;
            var operation = dispatcher.InvokeAsync<Task>(() =>
            {
                callbackReturned.TrySetResult();
                return shutdownCompletion.Task;
            });

            await callbackReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(SpinWait.SpinUntil(
                () => operation.Status == DispatcherOperationStatus.Completed,
                TimeSpan.FromSeconds(5)));

            var fallbackCalls = 0;
            Task shutdown = MainViewModel.AwaitShutdownOperationOrFallbackAsync(
                operation,
                TimeSpan.FromMilliseconds(50),
                () =>
                {
                    Interlocked.Increment(ref fallbackCalls);
                    return Task.CompletedTask;
                });

            await Task.Delay(100);
            Assert.False(shutdown.IsCompleted);
            Assert.Equal(0, fallbackCalls);

            shutdownCompletion.TrySetResult();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(0, fallbackCalls);
        }
        finally
        {
            dispatcherForCleanup?.BeginInvokeShutdown(DispatcherPriority.Send);
            dispatcherThread.Join(TimeSpan.FromSeconds(5));
        }
    }
}
