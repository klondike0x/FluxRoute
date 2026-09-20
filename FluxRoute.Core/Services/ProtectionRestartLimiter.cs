namespace FluxRoute.Core.Services;

/// <summary>
/// Вид перезапуска защиты: определяет допустимую частоту (ревью 1.7.2, issue #99).
/// </summary>
public enum ProtectionRestartKind
{
    /// <summary>
    /// Одиночный автоматический перезапуск: смена стратегии, восстановление после сбоя winws,
    /// срабатывание триггера. Такие перезапуски должны быть редкими — жёсткий лимит.
    /// </summary>
    Interactive,

    /// <summary>
    /// Пакетная операция: сканирование стратегий или Auto-Tune. Перезапусков много, но они
    /// ограничены прогрессом и отменяемы пользователем, поэтому лимит отдельный и выше.
    /// </summary>
    Batch
}

/// <summary>
/// Предохранитель от циклов «Stop—Start» защиты (issue #99).
///
/// Даже при корректной политике смены стратегии возможны источники, которые перезапускают защиту
/// слишком часто (обновление списка стратегий, срабатывание триггеров, повторные события сети).
/// Такой цикл виден пользователю как «CPU 5–9 %, интерфейс лагает», а в логе — как десятки запусков
/// winws.exe в секунду. Ограничитель даёт несколько перезапусков подряд и затем останавливает
/// автоматические перезапуски до окончания окна, оставляя решение пользователю.
///
/// Лимиты раздельные: одиночные автоматические перезапуски ограничены жёстко, пакетные операции
/// (сканирование, Auto-Tune) — своим бюджетом, иначе штатный скан из десятков стратегий
/// упирался бы в предохранитель.
/// </summary>
public sealed class ProtectionRestartLimiter
{
    private readonly int _maxRestartsInWindow;
    private readonly long _windowMs;
    private readonly int _maxBatchRestartsInWindow;
    private readonly long _batchWindowMs;
    // Очереди изменяются из разных потоков (фон разбора сбоя winws, UI-поток, оркестратор),
    // поэтому доступ к ним сериализован (ревью 2, блокер 1).
    private readonly object _sync = new();
    private readonly Queue<long> _restarts = new();
    private readonly Queue<long> _batchRestarts = new();

    /// <param name="maxRestartsInWindow">Сколько одиночных перезапусков допускается в окне.</param>
    /// <param name="window">Длительность окна наблюдения для одиночных перезапусков.</param>
    /// <param name="maxBatchRestartsInWindow">Сколько перезапусков допускается в пакетной операции.</param>
    /// <param name="batchWindow">Длительность окна для пакетных операций.</param>
    public ProtectionRestartLimiter(
        int maxRestartsInWindow = 5,
        TimeSpan? window = null,
        int maxBatchRestartsInWindow = 40,
        TimeSpan? batchWindow = null)
    {
        if (maxRestartsInWindow < 1)
            throw new ArgumentOutOfRangeException(nameof(maxRestartsInWindow), "Лимит перезапусков должен быть положительным.");

        if (maxBatchRestartsInWindow < 1)
            throw new ArgumentOutOfRangeException(nameof(maxBatchRestartsInWindow), "Лимит пакетных перезапусков должен быть положительным.");

        _maxRestartsInWindow = maxRestartsInWindow;
        _windowMs = (long)(window ?? TimeSpan.FromSeconds(30)).TotalMilliseconds;
        _maxBatchRestartsInWindow = maxBatchRestartsInWindow;
        _batchWindowMs = (long)(batchWindow ?? TimeSpan.FromMinutes(5)).TotalMilliseconds;
    }

    /// <summary>
    /// Разрешает ли предохранитель ещё один одиночный перезапуск. Разрешённый перезапуск сразу учитывается.
    /// </summary>
    /// <param name="nowMilliseconds">Текущая метка времени (например, Environment.TickCount64).</param>
    /// <param name="reason">Причина отказа — для журнала.</param>
    public bool TryBeginRestart(long nowMilliseconds, out string? reason) =>
        TryBeginRestart(ProtectionRestartKind.Interactive, nowMilliseconds, out reason);

    /// <summary>Разрешает ли предохранитель перезапуск указанного вида.</summary>
    public bool TryBeginRestart(ProtectionRestartKind kind, long nowMilliseconds, out string? reason)
    {
        lock (_sync)
        {
            var queue = kind == ProtectionRestartKind.Batch ? _batchRestarts : _restarts;
            var limit = kind == ProtectionRestartKind.Batch ? _maxBatchRestartsInWindow : _maxRestartsInWindow;
            var windowMs = kind == ProtectionRestartKind.Batch ? _batchWindowMs : _windowMs;

            DropExpired(queue, nowMilliseconds, windowMs);

            if (queue.Count >= limit)
            {
                reason = kind == ProtectionRestartKind.Batch
                    ? $"Перезапуски защиты в пакетной операции происходят слишком часто ({limit} за "
                        + $"{windowMs / 1000} с). Операция остановлена: проверьте причины сбоев winws.exe."
                    : $"Перезапуски защиты происходят слишком часто ({limit} за "
                        + $"{windowMs / 1000} с). Автоматический перезапуск остановлен: проверьте стратегию, "
                        + "смену сети и настройки оркестратора вручную.";
                return false;
            }

            queue.Enqueue(nowMilliseconds);
            reason = null;
            return true;
        }
    }

    /// <summary>Сбрасывает историю перезапусков (например, после ручного действия пользователя).</summary>
    public void Reset()
    {
        lock (_sync)
        {
            _restarts.Clear();
            _batchRestarts.Clear();
        }
    }

    /// <summary>Сколько одиночных перезапусков учтено в текущем окне.</summary>
    public int CountInWindow(long nowMilliseconds)
    {
        lock (_sync)
        {
            DropExpired(_restarts, nowMilliseconds, _windowMs);
            return _restarts.Count;
        }
    }

    private static void DropExpired(Queue<long> queue, long nowMilliseconds, long windowMs)
    {
        while (queue.Count > 0 && nowMilliseconds - queue.Peek() > windowMs)
            queue.Dequeue();
    }
}