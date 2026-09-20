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
    /// <summary>
    /// Предельное ожидание остановки сервисов: если callback не завершился (зависший драйвер, занятый
    /// файл), приложение всё равно завершается — иначе «аварийный» путь мог бы не дать процессу выйти
    /// вообще (ревью 10). Значение согласовано с ожиданием остановки хоста.
    /// </summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Сколько раз повторить ожидание с эскалацией, прежде чем завершить процесс: отказ от вечного
    /// ожидания при зависшем сервисе или неубиваемом процессе (ревью 12).
    /// </summary>
    public int MaxTimeouts { get; init; } = 3;

    /// <summary>
    /// Принудительная остановка собственных процессов, выполняемая при истёкшем StopTimeout
    /// (эскалация перед завершением процесса). Не задана — эскалация пропускается.
    /// </summary>
    public Action? ForceStop { get; init; }

    /// <summary>
    /// Условие освобождения единственного экземпляра: пока оно не выполнено (свои процессы защиты
    /// живы), блокировка не снимается — её снимет ОС при завершении процесса (ревью 14). Не задано —
    /// освобождение выполняется как раньше.
    /// </summary>
    public Func<bool>? ReleasePrecondition { get; init; }

    /// <summary>
    /// Создаёт поток аварийного завершения: НЕ фоновый, поэтому процесс не завершится, пока остановка
    /// не выполнена. Вынесено отдельно, чтобы тест проверял признак потока, пока он жив (ревью 15).
    /// </summary>
    public static Thread CreateShutdownThread(Action body) =>
        new(new ThreadStart(body))
        {
            IsBackground = false,
            Name = "FluxRoute.EmergencyShutdown"
        };

    public Thread Start()
    {
        var thread = CreateShutdownThread(RunCore);

        IsRunning = true;
        thread.Start();
        return thread;
    }

    /// <summary>
    /// Выполняет последовательность синхронно — используется тестами и вызывающими, у которых есть
    /// возможность дождаться (например, завершение сеанса).
    /// </summary>
    public void Run() => RunCore();

    private bool SafePrecondition()
    {
        try
        {
            return ReleasePrecondition!();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _onError?.Invoke(ex);
            return false;   // при ошибке проверки блокировку не снимаем — безопаснее оставить её ОС
        }
    }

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

        // ═══ Ревью 11–12: не освобождаем единственный экземпляр, пока остановка не завершена, но и не
        // ждём вечно. Каждый истёкший StopTimeout запускает эскалацию (принудительная остановка своих
        // процессов), а после MaxTimeouts попыток путь сообщает о невозможности остановки и завершает
        // процесс: держать зомби-процесс, который сам не завершается и не даёт запуститься новой копии,
        // хуже, чем завершиться с явной записью в журнале. ═══
        var timeouts = 0;
        while (!stopped.Wait(StopTimeout))
        {
            timeouts++;
            _onError?.Invoke(new TimeoutException(
                $"Остановка сервисов длится дольше {StopTimeout.TotalSeconds:0} с "
                + $"(попытка {timeouts} из {MaxTimeouts}) — запускаем принудительную остановку."));

            try
            {
                ForceStop?.Invoke();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _onError?.Invoke(ex);
            }

            if (timeouts >= MaxTimeouts)
            {
                _onError?.Invoke(new TimeoutException(
                    $"Сервисы не остановились за {MaxTimeouts} попыток — завершаем процесс, "
                    + "чтобы не блокировать запуск новой копии приложения."));
                break;
            }
        }

        try
        {
            // ═══ Ревью 14: если предусловие не выполнено (свои процессы защиты ещё живы), блокировка
            // НЕ снимается — новая копия не должна стартовать при работающем старом движке. ═══
            if (ReleasePrecondition is null || SafePrecondition())
            {
                _releaseSingleInstance();
            }
            else
            {
                _onError?.Invoke(new InvalidOperationException(
                    "Единственный экземпляр не освобождён: свои процессы защиты ещё не остановлены."));
            }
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
