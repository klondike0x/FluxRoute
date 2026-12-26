namespace FluxRoute.Core.Services;

/// <summary>Снимок состояния драйвера WinDivert для журнала и диагностики.</summary>
/// <param name="State">Разобранное состояние службы.</param>
/// <param name="MarkedForDeletion">Windows сообщила, что служба помечена на удаление.</param>
/// <param name="RawOutput">Сырой вывод `sc query` — пригодится в диагностическом бандле.</param>
public sealed record WinDivertStateSnapshot(
    WinDivertServiceState State,
    bool MarkedForDeletion,
    string RawOutput)
{
    /// <summary>Описание для журнала.</summary>
    public string Describe() => WinDivertPreflightPolicy.Describe(State);
}

public interface IWinDivertStateInspector
{
    /// <summary>Читает состояние службы драйвера WinDivert.</summary>
    Task<WinDivertStateSnapshot> QueryAsync(CancellationToken ct = default);

    /// <summary>
    /// Пробует освободить драйвер: `sc stop WinDivert` и ожидание перехода в STOPPED.
    /// </summary>
    /// <returns>true — драйвер выгружен (или службы нет) и запуск стоит повторить.</returns>
    Task<bool> TryResetDriverAsync(CancellationToken ct = default);
}

/// <summary>
/// Работает с kernel-службой WinDivert через `sc.exe`. Служба нужна winws.exe для перехвата
/// трафика; если она осталась занятой или помечена на удаление, новый winws.exe завершается
/// сразу после старта (issue #100).
/// </summary>
public sealed class WinDivertStateInspector : IWinDivertStateInspector
{
    /// <summary>Сколько ждём фактической выгрузки драйвера после `sc stop`.</summary>
    public static readonly TimeSpan DefaultUnloadTimeout = TimeSpan.FromSeconds(12);

    private static readonly TimeSpan UnloadPollInterval = TimeSpan.FromMilliseconds(300);

    private readonly IProcessRunner _processRunner;
    private readonly TimeSpan _unloadTimeout;

    /// <param name="processRunner">Запуск системных утилит (sc.exe).</param>
    /// <param name="unloadTimeout">Предельное время ожидания выгрузки драйвера (в тестах задаётся короче).</param>
    public WinDivertStateInspector(IProcessRunner processRunner, TimeSpan? unloadTimeout = null)
    {
        _processRunner = processRunner;
        _unloadTimeout = unloadTimeout ?? DefaultUnloadTimeout;
    }

    public async Task<WinDivertStateSnapshot> QueryAsync(CancellationToken ct = default)
    {
        try
        {
            var result = await _processRunner
                .RunAsync("sc.exe", ["query", WinDivertPreflightPolicy.ServiceName], ct)
                .ConfigureAwait(false);

            var state = WinDivertPreflightPolicy.ClassifyScQuery(result.StandardOutput, result.ExitCode);
            var marked = WinDivertPreflightPolicy.IsMarkedForDeletion(result.StandardOutput)
                || WinDivertPreflightPolicy.IsMarkedForDeletion(result.StandardError)
                || result.ExitCode == WinDivertPreflightPolicy.ServiceMarkedForDeletionExitCode;

            return new WinDivertStateSnapshot(state, marked, result.StandardOutput);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new WinDivertStateSnapshot(WinDivertServiceState.Unknown, false, ex.Message);
        }
    }

    public async Task<bool> TryResetDriverAsync(CancellationToken ct = default)
    {
        var before = await QueryAsync(ct).ConfigureAwait(false);
        if (before.MarkedForDeletion)
            return false; // снимается только перезагрузкой Windows

        if (before.State is WinDivertServiceState.Stopped or WinDivertServiceState.NotInstalled)
            return true;

        try
        {
            await _processRunner
                .RunAsync("sc.exe", ["stop", WinDivertPreflightPolicy.ServiceName], ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Нет прав или служба недоступна — состояние всё равно проверим ниже.
        }

        var deadline = DateTimeOffset.UtcNow + _unloadTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();

            var current = await QueryAsync(ct).ConfigureAwait(false);
            if (current.MarkedForDeletion)
                return false;

            if (current.State is WinDivertServiceState.Stopped or WinDivertServiceState.NotInstalled)
                return true;

            try
            {
                await Task.Delay(UnloadPollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
        }

        return false;
    }
}
