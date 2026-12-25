namespace FluxRoute.Core.Services;

/// <summary>Результат восстановления незавершённой DoH-операции при старте приложения.</summary>
/// <param name="Recovered">Незавершённая операция найдена и успешно откатана (или её не было).</param>
/// <param name="Message">Понятное пользователю описание результата для журнала.</param>
public sealed record DohStartupRecoveryResult(bool Recovered, string? Message);

public interface IDohStartupRecovery
{
    /// <summary>
    /// Восстанавливает незавершённую DoH-операцию. Никогда не выбрасывает исключения:
    /// сбой восстановления не должен мешать запуску приложения (issue #90, #105).
    /// </summary>
    Task<DohStartupRecoveryResult> RecoverAsync(CancellationToken ct = default);
}

/// <summary>
/// Восстанавливает незавершённую DoH-транзакцию.
///
/// Раньше этот шаг выполнялся до создания главного окна и бросал исключение при неудаче, из-за чего
/// пользователь получал «Критическая ошибка запуска: не удалось восстановить незавершённую операцию
/// DoH» и приложение не запускалось вообще — в том числе после переустановки, потому что журнал
/// операции хранится в пользовательских настройках (issue #90, #105).
///
/// Теперь восстановление ограничено по времени и сообщает результат, а решение о показе
/// уведомления принимает вызывающая сторона.
/// </summary>
public sealed class DohStartupRecovery : IDohStartupRecovery
{
    /// <summary>Предельное время восстановления: зависший netsh/powershell не должен держать приложение.</summary>
    public static readonly TimeSpan DefaultRecoveryTimeout = TimeSpan.FromSeconds(30);

    private readonly IWindowsDohConfigurationService _configurationService;
    private readonly TimeSpan _recoveryTimeout;

    public DohStartupRecovery(
        IWindowsDohConfigurationService configurationService,
        TimeSpan? recoveryTimeout = null)
    {
        _configurationService = configurationService;
        _recoveryTimeout = recoveryTimeout ?? DefaultRecoveryTimeout;
    }

    public async Task<DohStartupRecoveryResult> RecoverAsync(CancellationToken ct = default)
    {
        // ═══ v1.7.2 (ревью #90): таймаут — это ОТМЕНА операции, а не отказ от ожидания.
        // Прежняя реализация ограничивала только ожидание (WaitAsync), а восстановление продолжало
        // работать с CancellationToken.None: после таймаута оно дописывало DNS в фоне и могло
        // наложиться на ручную настройку DoH.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_recoveryTimeout);

        var recoveryTask = _configurationService.RecoverPendingOperationAsync(timeoutCts.Token);
        try
        {
            var recovery = await recoveryTask
                // Страховка от реализации, которая игнорирует токен: ожидание всё равно ограничено.
                .WaitAsync(_recoveryTimeout, ct)
                .ConfigureAwait(false);

            return recovery.IsSuccess
                ? new DohStartupRecoveryResult(true, null)
                : new DohStartupRecoveryResult(false, recovery.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new DohStartupRecoveryResult(false, "Восстановление DoH отменено.");
        }
        catch (OperationCanceledException)
        {
            return new DohStartupRecoveryResult(
                false,
                "Восстановление незавершённой операции DoH остановлено по таймауту и повторится при "
                + "следующем применении настроек DoH. Если DNS работает неправильно, примените настройки "
                + "DoH заново от имени администратора.");
        }
        catch (TimeoutException)
        {
            // ═══ v1.7.2 (ревью #90): таймаут обязан ОТМЕНИТЬ операцию, а не только перестать её ждать:
            // иначе восстановление продолжит менять DNS в фоне и наложится на ручную настройку.
            try { timeoutCts.Cancel(); } catch (ObjectDisposedException) { }
            _ = ObserveInnerCompletionAsync(recoveryTask);

            return new DohStartupRecoveryResult(
                false,
                "Восстановление незавершённой операции DoH длится слишком долго, остановлено и повторится позже. "
                + "Если DNS работает неправильно, примените настройки DoH заново от имени администратора.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Никакая ошибка восстановления не должна мешать запуску приложения.
            return new DohStartupRecoveryResult(
                false,
                "Не удалось восстановить незавершённую операцию DoH: " + ex.Message);
        }
    }

    /// <summary>
    /// Ограниченно ждёт завершения отменённой операции, чтобы её исключение не осталось
    /// необработанным. Само ожидание не влияет на запуск приложения.
    /// </summary>
    private static async Task ObserveInnerCompletionAsync(Task inner)
    {
        try
        {
            await inner.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Операция отменена или не завершилась вовремя — больше делать нечего.
        }
    }
}
