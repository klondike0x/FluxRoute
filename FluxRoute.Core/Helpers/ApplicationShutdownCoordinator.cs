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
    private readonly IReadOnlyList<(string Name, Func<Task> Step)> _steps;
    private readonly Func<Task> _stopBackgroundOperations;
    private readonly Func<Task> _stopHostAsync;
    private readonly Action _releaseSingleInstance;
    private readonly Action<Exception>? _onError;
    private readonly Func<bool>? _releasePrecondition;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _completed;

    /// <summary>
    /// Последовательность завершения произвольной длины (ревью 11): шаги выполняются строго по порядку,
    /// а освобождение единственного экземпляра — последним. Используется реальным путём завершения
    /// (<c>MainViewModel.ShutdownApplicationAsync</c>), поэтому тесты проверяют именно ту
    /// последовательность, что работает в приложении.
    /// </summary>
    /// <param name="steps">Шаги в порядке выполнения (остановка защиты, TG-прокси, хоста и т.д.).</param>
    /// <param name="releaseSingleInstance">Освобождение единственного экземпляра — последний шаг.</param>
    /// <param name="onError">Необязательный обработчик ошибки шага.</param>
    /// <param name="releasePrecondition">
    /// Необязательное условие освобождения: пока оно не выполнено (например, свои процессы защиты ещё
    /// живы), единственный экземпляр НЕ освобождается — блокировку снимет ОС при завершении процесса
    /// (ревью 13).
    /// </param>
    public ApplicationShutdownCoordinator(
        IReadOnlyList<(string Name, Func<Task> Step)> steps,
        Action releaseSingleInstance,
        Action<Exception>? onError = null,
        Func<bool>? releasePrecondition = null)
    {
        _steps = steps ?? throw new ArgumentNullException(nameof(steps));
        _releaseSingleInstance = releaseSingleInstance ?? throw new ArgumentNullException(nameof(releaseSingleInstance));
        _onError = onError;
        _releasePrecondition = releasePrecondition;
        _stopBackgroundOperations = static () => Task.CompletedTask;
        _stopHostAsync = static () => Task.CompletedTask;
    }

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
        _steps = [];
    }

    /// <summary>Выполнено ли завершение (повторные вызовы ничего не делают).</summary>
    public bool IsCompleted => _completed;

    private bool SafePrecondition()
    {
        try
        {
            return _releasePrecondition!();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _onError?.Invoke(ex);
            return false;   // при ошибке проверки блокировку не снимаем — безопаснее оставить её ОС
        }
    }

    /// <summary>Выполняет последовательность завершения один раз; освобождение экземпляра — последним.</summary>
    public async Task RunAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_completed)
                return;

            _completed = true;

            if (_steps.Count > 0)
            {
                foreach (var (name, step) in _steps)
                {
                    try
                    {
                        await step().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        _onError?.Invoke(new InvalidOperationException($"Шаг завершения «{name}» завершился ошибкой.", ex));
                    }
                }
            }
            else
            {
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
            }

            // ═══ Освобождение единственного экземпляра — ПОСЛЕДНИМ шагом (ревью 10–11) и только при
            // выполненном предусловии. Ревью 13: пока свои процессы защиты живы, блокировка НЕ
            // снимается — иначе новая копия стартовала бы при работающем старом движке. Если условие не
            // выполнено, блокировку снимает операционная система при завершении процесса. ═══
            if (_releasePrecondition is not null && !SafePrecondition())
            {
                _onError?.Invoke(new InvalidOperationException(
                    "Единственный экземпляр не освобождён: свои процессы защиты ещё не остановлены."));
                return;
            }

            try
            {
                _releaseSingleInstance();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _onError?.Invoke(ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}