namespace FluxRoute.Core.Helpers;

/// <summary>
/// Перезапуск приложения с правами администратора по запросу пользователя (ревью 6).
///
/// Порядок строго такой: сначала останавливаются хост и сервисы (внутри освобождается единственный
/// экземпляр) и лишь затем запускается копия с правами — иначе elevated-процесс начал бы работу
/// параллельно со старым экземпляром. Если запрос прав отменён, приложение всё равно завершается:
/// продолжать работу после уже остановленных сервисов нельзя.
///
/// Компонент используется реальным путём <c>App.RelaunchElevatedAfterHostStopAsync</c>, поэтому
/// тесты проверяют именно ту последовательность, что работает в приложении.
/// </summary>
public sealed class ElevationRelaunchCoordinator
{
    private readonly Func<bool> _restartElevated;
    private readonly Func<Task> _stopHostAndServices;
    private readonly Action _shutdown;
    private readonly Action<Exception>? _onError;

    /// <param name="restartElevated">Запуск копии с правами; false — пользователь отменил UAC.</param>
    /// <param name="stopHostAndServices">Остановка хоста и сервисов (и освобождение экземпляра).</param>
    /// <param name="shutdown">Закрытие приложения.</param>
    /// <param name="onError">Необязательный обработчик ошибок.</param>
    public ElevationRelaunchCoordinator(
        Func<bool> restartElevated,
        Func<Task> stopHostAndServices,
        Action shutdown,
        Action<Exception>? onError = null)
    {
        _restartElevated = restartElevated ?? throw new ArgumentNullException(nameof(restartElevated));
        _stopHostAndServices = stopHostAndServices ?? throw new ArgumentNullException(nameof(stopHostAndServices));
        _shutdown = shutdown ?? throw new ArgumentNullException(nameof(shutdown));
        _onError = onError;
    }

    /// <summary>Запущенная ли копия с правами (false — запрос прав отменён).</summary>
    public bool ElevatedCopyStarted { get; private set; }

    /// <summary>Выполняет последовательность: остановка сервисов → запуск копии с правами → выход.</summary>
    public async Task RunAsync()
    {
        try
        {
            await _stopHostAndServices().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _onError?.Invoke(ex);
        }

        try
        {
            ElevatedCopyStarted = _restartElevated();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ElevatedCopyStarted = false;
            _onError?.Invoke(ex);
        }

        _shutdown();
    }
}
