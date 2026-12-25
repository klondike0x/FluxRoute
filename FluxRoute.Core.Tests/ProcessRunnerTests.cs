using System.Diagnostics;
using FluxRoute.Core.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Ревью 2 (критическое замечание): таймаут DoH-восстановления опирается на отмену, а отмена должна
/// быть действенной — процесс <c>netsh</c>/<c>powershell</c> обязан быть убит, а не продолжать работу
/// в фоне. Здесь это проверяется на реальном дочернем процессе.
/// </summary>
public sealed class ProcessRunnerTests
{
    [Fact]
    public async Task RunAsync_ReturnsOutputAndExitCode()
    {
        var runner = new ProcessRunner();

        var result = await runner.RunAsync("cmd.exe", ["/c", "echo FLUXROUTE-OUTPUT"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("FLUXROUTE-OUTPUT", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_KillsProcess_WhenCancelled()
    {
        var runner = new ProcessRunner();
        using var cts = new CancellationTokenSource();
        var stopwatch = Stopwatch.StartNew();

        var run = runner.RunAsync("cmd.exe", ["/c", "ping -n 30 127.0.0.1 >nul"], cts.Token);
        await Task.Delay(400);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        stopwatch.Stop();

        // ping на 30 итераций длится ~29 секунд: если бы процесс не был убит, ожидание затянулось бы.
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15),
            $"Отмена не остановила процесс: ожидание заняло {stopwatch.Elapsed.TotalSeconds:0.0} с.");
    }

    [Fact]
    public async Task RunAsync_KillsWholeProcessTree_WhenCancelled()
    {
        var runner = new ProcessRunner();
        using var cts = new CancellationTokenSource();
        var marker = $"fluxroute-tree-{Guid.NewGuid():N}";

        // ping запускается как дочерний процесс cmd.exe: проверяем, что отмена убивает всё дерево.
        var run = runner.RunAsync(
            "cmd.exe",
            ["/c", $"title {marker} & ping -n 30 127.0.0.1 >nul"], cts.Token);

        await Task.Delay(600);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        await Task.Delay(700);
        var leftovers = Process.GetProcessesByName("PING");
        try
        {
            Assert.True(leftovers.Length == 0, $"После отмены остались дочерние процессы ping: {leftovers.Length}");
        }
        finally
        {
            foreach (var process in leftovers)
                process.Dispose();
        }
    }
}