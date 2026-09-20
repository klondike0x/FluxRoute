namespace FluxRoute.Core.Helpers;

/// <summary>
/// Последовательность завершения приложения: сначала отменяются фоновые операции, затем
/// останавливаются хост и сервисы, и только потом освобождается единственный экземпляр (ревью 4).
///
/// Если освободить единственный экземпляр раньше, новая копия приложения сможет стартовать, пока
/// старая ещё останавливает сервисы (winws.exe, драйвер WinDivert, TG-прокси). Освобождение
/// выполняется и при ошибке остановки, иначе следующий запуск не сможет получить блокировку.
///
/// Компонент используется реальным путём завершения (<c>App.StopHostAsync</c> и аварийной веткой
/// <c>App.OnExit</c>), поэтому тесты проверяют именно ту последовательность, что работает в приложении.
/// </summary>
public sealed class ApplicationShutdownCoordinator
{
    private readonly Func<Task> _stopBackgroundOperations;
    private readonly Func<Task> _stopHostAsync;
    private readonly Action _releaseSingleInstance;
    private readonly Action<Exception>? _onError;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _completed;

    /// <param name="stopBackgroundOperations">Отмена фоновых операций (восстановление DoH и т.п.).</param>
    /// <param name="stopHostAsync">Асинхронная остановка хоста и сервисов.</param>
    /// <param name="releaseSingleInstance">Освобождение единственного экземпляра приложения.</param>
    /// <param name="onError">Необязательный обработчик ошибки остановки.</param>
    public ApplicationShutdownCoordinator(
        Func<Task> stopBackgroundOperations,
        Func<Task> stopHostAsync,
        Action releaseSingleInstance,
        Action<Exception>? onError = null)
    {
        _stopBackgroundOperations = stopBackgroundOperations ?? throw new ArgumentNullException(nameof(stopBackgroundOperations));
        _stopHostAsync = stopHostAsync ?? throw new ArgumentNullException(nameof(stopHostAsync));
        _releaseSingleInstance = releaseSingleInstance ?? throw new ArgumentNullException(nameof(releaseSingleInstance));
        _onError = onError;
    }

    /// <summary>Выполнено ли завершение (повторные вызовы ничего не делают).</summary>
    public bool IsCompleted => _completed;

    /// <summary>Выполняет последовательность завершения один раз.</summary>
    public async Task RunAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_completed)
                return;

            _completed = true;

            try
            {
                await _stopBackgroundOperations().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _onError?.Invoke(ex);
            }

            try
            {
                await _stopHostAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _onError?.Invoke(ex);
            }
            finally
            {
                _releaseSingleInstance();
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
