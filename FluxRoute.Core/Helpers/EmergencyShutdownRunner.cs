namespace FluxRoute.Core.Helpers;

/// <summary>
/// Аварийное завершение приложения (ревью 9).
///
/// В штатных путях последовательность завершения ожидается явно (<c>await</c>). Аварийный путь
/// (<c>App.OnExit</c>) не может использовать <c>await</c>, но и «fire-and-forget» недопустим: процесс
/// завершился бы раньше, чем остановлены TG-прокси и хост, а единственный экземпляр оказался бы
/// свободен до фактической остановки сервисов.
///
/// Поэтому работа выполняется на <b>foreground-потоке</b>: пока он не завершится, операционная
/// система не завершит процесс. Вызывающий код возвращает управление сразу (UI-поток не блокируется,
/// AGENTS 02-ASYNC), а порядок «остановить сервисы → освободить экземпляр» гарантирован, потому что
/// освобождение идёт последним шагом внутри этого же потока.
/// </summary>
public sealed class EmergencyShutdownRunner
{
    private readonly Func<Task> _stopHostAndServices;
    private readonly Action _releaseSingleInstance;
    private readonly Action<Exception>? _onError;

    /// <param name="stopHostAndServices">Остановка фоновых сервисов и хоста.</param>
    /// <param name="releaseSingleInstance">Освобождение единственного экземпляра (последним шагом).</param>
    /// <param name="onError">Необязательный обработчик ошибок остановки.</param>
    public EmergencyShutdownRunner(
        Func<Task> stopHostAndServices,
        Action releaseSingleInstance,
        Action<Exception>? onError = null)
    {
        _stopHostAndServices = stopHostAndServices ?? throw new ArgumentNullException(nameof(stopHostAndServices));
        _releaseSingleInstance = releaseSingleInstance ?? throw new ArgumentNullException(nameof(releaseSingleInstance));
        _onError = onError;
    }

    /// <summary>Создан ли поток завершения (для тестов и диагностики).</summary>
    public bool IsRunning { get; private set; }

    /// <summary>
    /// Запускает аварийную остановку в foreground-потоке и сразу возвращает управление.
    /// </summary>
    /// <returns>Поток, который держит процесс живым до завершения остановки.</returns>
    public Thread Start()
    {
        var thread = new Thread(RunCore)
        {
            // false — поток НЕ фоновый: процесс не завершится, пока остановка не выполнена.
            IsBackground = false,
            Name = "FluxRoute.EmergencyShutdown"
        };

        IsRunning = true;
        thread.Start();
        return thread;
    }

    /// <summary>
    /// Выполняет последовательность синхронно — используется тестами и вызывающими, у которых есть
    /// возможность дождаться (например, завершение сеанса).
    /// </summary>
    public void Run() => RunCore();

    private void RunCore()
    {
        // ═══ Ожидание события (не Task.Wait/.Result/.GetAwaiter().GetResult): поток создан именно для
        // того, чтобы дождаться остановки сервисов и не дать процессу завершиться раньше. ═══
        using var stopped = new ManualResetEventSlim(initialState: false);

        _ = Task.Run(async () =>
        {
            try
            {
                await _stopHostAndServices().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _onError?.Invoke(ex);
            }
            finally
            {
                try { stopped.Set(); } catch (ObjectDisposedException) { }
            }
        });

        stopped.Wait();

        try
        {
            _releaseSingleInstance();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _onError?.Invoke(ex);
        }
        finally
        {
            IsRunning = false;
        }
    }
}
