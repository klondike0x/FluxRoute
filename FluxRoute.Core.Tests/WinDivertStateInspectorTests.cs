using FluxRoute.Core.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Ревью 1.7.2, issue #100: разбор состояния службы драйвера WinDivert через sc.exe.
/// Проверяется на подменённом <see cref="IProcessRunner"/> — без реального драйвера и прав.
/// </summary>
public sealed class WinDivertStateInspectorTests
{
    [Fact]
    public async Task QueryAsync_ReportsRunningDriver()
    {
        var runner = new FakeProcessRunner(("query", 0, "SERVICE_NAME: WinDivert\r\nSTATE : 4 RUNNING\r\n"));
        var inspector = new WinDivertStateInspector(runner);

        var snapshot = await inspector.QueryAsync();

        Assert.Equal(WinDivertServiceState.Running, snapshot.State);
        Assert.False(snapshot.MarkedForDeletion);
        Assert.Contains("RUNNING", snapshot.RawOutput, StringComparison.Ordinal);
        Assert.Single(runner.Invocations);
        Assert.Equal(WinDivertPreflightPolicy.ServiceName, runner.Invocations[0][2]);
    }

    [Fact]
    public async Task QueryAsync_DetectsServiceMarkedForDeletion()
    {
        var runner = new FakeProcessRunner(("query", 1072,
            "[SC] OpenService FAILED 1072:\r\nThe specified service has been marked for deletion.\r\n"));
        var inspector = new WinDivertStateInspector(runner);

        var snapshot = await inspector.QueryAsync();

        Assert.True(snapshot.MarkedForDeletion);
        Assert.Equal(WinDivertServiceState.StopPending, snapshot.State);
    }

    [Fact]
    public async Task QueryAsync_ReportsNotInstalled_WhenScReturns1060()
    {
        var runner = new FakeProcessRunner(("query", 1060, string.Empty));
        var inspector = new WinDivertStateInspector(runner);

        var snapshot = await inspector.QueryAsync();

        Assert.Equal(WinDivertServiceState.NotInstalled, snapshot.State);
    }

    [Fact]
    public async Task QueryAsync_ReportsUnknown_WhenRunnerFails()
    {
        var runner = new FakeProcessRunner(("query", 5, "[SC] OpenService FAILED 5:\r\nAccess is denied.\r\n"));
        var inspector = new WinDivertStateInspector(runner);

        var snapshot = await inspector.QueryAsync();

        Assert.Equal(WinDivertServiceState.Unknown, snapshot.State);
    }

    [Fact]
    public async Task TryResetDriverAsync_StopsDriver_AndWaitsUntilStopped()
    {
        // Первый запрос — драйвер загружен, второй (после sc stop) — выгружен.
        var runner = new FakeProcessRunner(
            ("query", 0, "STATE : 4 RUNNING\r\n"),
            ("stop", 0, string.Empty),
            ("query", 0, "STATE : 1 STOPPED\r\n"));
        var inspector = new WinDivertStateInspector(runner);

        var released = await inspector.TryResetDriverAsync();

        Assert.True(released);
        Assert.Contains("stop", runner.Invocations.Select(call => call.Count > 1 ? call[1] : string.Empty));
    }

    [Fact]
    public async Task TryResetDriverAsync_ReturnsTrue_WhenDriverAlreadyStopped()
    {
        var runner = new FakeProcessRunner(("query", 0, "STATE : 1 STOPPED\r\n"));
        var inspector = new WinDivertStateInspector(runner);

        var released = await inspector.TryResetDriverAsync();

        Assert.True(released);
        // Драйвер уже выгружен — команду stop не отправляем.
        Assert.DoesNotContain("stop", runner.Invocations.Select(call => call.Count > 1 ? call[1] : string.Empty));
    }

    [Fact]
    public async Task TryResetDriverAsync_ReturnsFalse_WhenServiceIsMarkedForDeletion()
    {
        var runner = new FakeProcessRunner(("query", 1072, "The specified service has been marked for deletion.\r\n"));
        var inspector = new WinDivertStateInspector(runner);

        var released = await inspector.TryResetDriverAsync();

        Assert.False(released);
        Assert.DoesNotContain("stop", runner.Invocations.Select(call => call.Count > 1 ? call[1] : string.Empty));
    }

    [Fact]
    public async Task TryResetDriverAsync_GivesUp_WhenDriverNeverUnloads()
    {
        // Драйвер остаётся загруженным: ожидание ограничено, бесконечного цикла быть не должно.
        var runner = new FakeProcessRunner(("query", 0, "STATE : 3 STOP_PENDING\r\n"), ("stop", 0, string.Empty));
        var inspector = new WinDivertStateInspector(runner, unloadTimeout: TimeSpan.FromMilliseconds(400));

        var released = await inspector.TryResetDriverAsync();

        Assert.False(released);
        Assert.Contains("stop", runner.Invocations.Select(call => call.Count > 1 ? call[1] : string.Empty));
    }

    [Fact]
    public async Task QueryAsync_RespectsCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var runner = new FakeProcessRunner(("query", 0, "STATE : 1 STOPPED\r\n"));
        var inspector = new WinDivertStateInspector(runner);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inspector.QueryAsync(cts.Token));
    }

    /// <summary>
    /// Подменённый запуск системных утилит: возвращает заранее заданные ответы по порядку вызовов.
    /// </summary>
    private sealed class FakeProcessRunner : IProcessRunner
    {
        private readonly Queue<(string Verb, int ExitCode, string Output)> _responses;
        private readonly (string Verb, int ExitCode, string Output) _fallback;

        public FakeProcessRunner(params (string Verb, int ExitCode, string Output)[] responses)
        {
            _responses = new Queue<(string, int, string)>(responses);
            _fallback = responses.Length > 0 ? responses[^1] : ("query", 0, string.Empty);
        }

        public List<List<string>> Invocations { get; } = [];

        public Task<ProcessRunResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            var invocation = new List<string> { fileName };
            invocation.AddRange(arguments);
            Invocations.Add(invocation);

            var verb = arguments.Count > 0 ? arguments[0].ToLowerInvariant() : "query";
            (string Verb, int ExitCode, string Output) response;
            if (_responses.Count > 0 && string.Equals(_responses.Peek().Verb, verb, StringComparison.OrdinalIgnoreCase))
            {
                response = _responses.Dequeue();
            }
            else if (_responses.Count > 0)
            {
                response = _responses.Dequeue();
            }
            else
            {
                response = _fallback;
            }

            return Task.FromResult(new ProcessRunResult(response.ExitCode, response.Output, string.Empty));
        }
    }
}