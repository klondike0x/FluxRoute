using System.IO;
using System.Text;
using System.Threading;

namespace FluxRoute.Services;

/// <summary>
/// Гарантирует единственный запущенный экземпляр FluxRoute и позволяет попросить уже
/// работающий экземпляр показать окно (issue #103).
///
/// ═══ Ревью 4: вместо <c>Mutex</c> используется блокировка файла. Мьютекс принадлежит потоку,
/// который его занял, поэтому освободить его из аварийного пути завершения (другой поток) нельзя.
/// Блокировка файла снимается из любого потока и автоматически освобождается операционной системой
/// при завершении процесса — поэтому «зависший» после падения файл не блокирует следующий запуск. ═══
/// </summary>
public sealed class SingleInstanceCoordinator : IDisposable
{
    /// <summary>Путь к файлу блокировки по умолчанию (профиль пользователя).</summary>
    public static string DefaultLockFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FluxRoute",
        "fluxroute.lock");

    /// <summary>Имя события активации по умолчанию.</summary>
    public const string DefaultActivationEventName = @"Local\FluxRoute.Activate";

    /// <summary>
    /// Ожидание блокировки при старте. Перезапуск с правами (runas) и перезапуск после обновления
    /// поднимают новый процесс до того, как старый реально завершится, поэтому мгновенная попытка
    /// заняла бы блокировку и новый экземпляр молча вышел.
    /// </summary>
    private const int AcquireTimeoutMs = 10_000;

    private const int RetryDelayMs = 50;

    private readonly string _lockFilePath;
    private readonly string _activationEventName;
    private readonly int _acquireTimeoutMs;
    private readonly object _sync = new();

    private FileStream? _lockStream;
    private EventWaitHandle? _activationEvent;
    private RegisteredWaitHandle? _activationRegistration;
    private bool _disposed;

    public SingleInstanceCoordinator(
        string? lockFilePath = null,
        string? activationEventName = null,
        int acquireTimeoutMs = AcquireTimeoutMs)
    {
        _lockFilePath = string.IsNullOrWhiteSpace(lockFilePath) ? DefaultLockFilePath : lockFilePath;
        _activationEventName = string.IsNullOrWhiteSpace(activationEventName)
            ? DefaultActivationEventName
            : activationEventName;
        _acquireTimeoutMs = acquireTimeoutMs;
    }

    /// <summary>Другой экземпляр попросил показать окно (приходит из пула потоков).</summary>
    public event EventHandler? ActivationRequested;

    /// <summary>Владеет ли этот экземпляр блокировкой (то есть является ли первым).</summary>
    public bool IsOwner
    {
        get
        {
            lock (_sync)
            {
                return _lockStream is not null;
            }
        }
    }

    /// <summary>
    /// Пытается стать единственным экземпляром.
    /// </summary>
    /// <param name="timeoutMs">
    /// Сколько ждать освобождения блокировки. По умолчанию ждём, пока завершится предыдущий процесс
    /// (перезапуск с правами); при повторном захвате после снятого диалога ждать не нужно.
    /// </param>
    /// <returns>true — этот процесс первый и может продолжать запуск.</returns>
    /// <summary>
    /// Синхронный захват. Ожидание идёт с короткими паузами, поэтому вызывать его следует вне
    /// UI-потока (в приложении используется <see cref="TryAcquireAsync"/>).
    /// </summary>
    public bool TryAcquire(int? timeoutMs = null)
    {
        ThrowIfDisposed();

        var deadline = Environment.TickCount64 + (timeoutMs ?? _acquireTimeoutMs);
        while (true)
        {
            if (TryAcquireOnce())
                return true;

            if (Environment.TickCount64 >= deadline)
                return false;

            Thread.Sleep(RetryDelayMs);
        }
    }

    /// <summary>
    /// Асинхронный захват: ожидание предыдущего процесса (например, перезапуск с правами или после
    /// обновления) не блокирует UI-поток (ревью 5, золотое правило «не блокируй UI thread»).
    /// </summary>
    public async Task<bool> TryAcquireAsync(int? timeoutMs = null, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        var deadline = Environment.TickCount64 + (timeoutMs ?? _acquireTimeoutMs);
        while (true)
        {
            if (TryAcquireOnce())
                return true;

            if (Environment.TickCount64 >= deadline)
                return false;

            await Task.Delay(RetryDelayMs, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Одна попытка занять блокировку.</summary>
    private bool TryAcquireOnce()
    {
        lock (_sync)
        {
            if (_lockStream is not null)
                return true;

            var directory = Path.GetDirectoryName(_lockFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            try
            {
                // FileShare.None: второй процесс не откроет файл, пока первый его держит.
                var stream = new FileStream(
                    _lockFilePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);

                try
                {
                    var pid = Encoding.UTF8.GetBytes(Environment.ProcessId.ToString());
                    stream.SetLength(0);
                    stream.Write(pid, 0, pid.Length);
                    stream.Flush();
                }
                catch (IOException)
                {
                    // Информация о владельце — только для диагностики.
                }

                _lockStream = stream;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        StartActivationListener();
        return true;
    }

    /// <summary>
    /// Просит уже запущенный экземпляр показать окно. Вызывается вторым процессом перед выходом.
    /// </summary>
    public void RequestActivation()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(_activationEventName, out var handle))
                return;

            using (handle)
            {
                handle.Set();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Второй экземпляр всё равно завершится: сообщить о неудаче активации некуда.
        }
    }

    /// <summary>
    /// Освобождает единственный экземпляр. В отличие от мьютекса, блокировку файла можно снять из
    /// любого потока — в том числе из аварийного пути завершения приложения (ревью 4).
    /// </summary>
    public void Release()
    {
        FileStream? stream;
        lock (_sync)
        {
            stream = _lockStream;
            _lockStream = null;
        }

        try { stream?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        try
        {
            if (_activationRegistration is not null)
                _activationRegistration.Unregister(null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Отмена ожидания события не критична при завершении.
        }

        _activationRegistration = null;
        Release();

        try { _activationEvent?.Dispose(); } catch { }
        _activationEvent = null;
    }

    private void StartActivationListener()
    {
        try
        {
            _activationEvent ??= new EventWaitHandle(
                initialState: false,
                mode: EventResetMode.AutoReset,
                name: _activationEventName);

            _activationRegistration = ThreadPool.RegisterWaitForSingleObject(
                _activationEvent,
                (_, timedOut) =>
                {
                    if (timedOut || _disposed)
                        return;

                    try
                    {
                        ActivationRequested?.Invoke(this, EventArgs.Empty);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // Активация окна не должна ронять приложение.
                    }
                },
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Событие активации — удобство, а не условие работы: без него второй запуск
            // просто завершается, не показывая окно первого экземпляра.
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
