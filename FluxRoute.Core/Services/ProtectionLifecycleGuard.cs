using System.Diagnostics;

namespace FluxRoute.Core.Services;

/// <summary>
/// Атомарный снимок состояния жизненного цикла защиты: поколение, признак «остановлено
/// пользователем» и признак завершения приложения читаются одной операцией, поэтому решения
/// никогда не принимаются по «рваному» набору флагов (ревью 2, блокер 1).
/// </summary>
/// <param name="Generation">Поколение запусков/остановок.</param>
/// <param name="StoppedByUser">Пользователь остановил защиту и не запускал её заново.</param>
/// <param name="IsShuttingDown">Приложение завершается.</param>
[DebuggerDisplay("Generation={Generation}, StoppedByUser={StoppedByUser}, ShuttingDown={IsShuttingDown}")]
public readonly record struct ProtectionLifecycleSnapshot(long Generation, bool StoppedByUser, bool IsShuttingDown)
{
    /// <summary>Разрешён ли автоматический запуск, начатый в этом поколении.</summary>
    public bool AllowsAutomaticStart(long requestedGeneration) =>
        !IsShuttingDown && !StoppedByUser && requestedGeneration == Generation;

    /// <summary>Проверка с пояснением причины отказа.</summary>
    public bool TryAllow(long requestedGeneration, out string? refusalReason)
    {
        if (IsShuttingDown)
        {
            refusalReason = "Приложение завершается — автоматический перезапуск защиты отменён.";
            return false;
        }

        if (StoppedByUser)
        {
            refusalReason = "Пользователь остановил защиту — автоматический перезапуск не выполняется.";
            return false;
        }

        if (requestedGeneration != Generation)
        {
            refusalReason = "Состояние защиты изменилось — устаревший автоматический перезапуск отменён.";
            return false;
        }

        refusalReason = null;
        return true;
    }
}

/// <summary>
/// Поколение жизненного цикла защиты и защита от гонок Start/Stop/Restart (issue #99, ревью 2).
///
/// Защита запускается и останавливается из нескольких мест (кнопки, пресеты, оркестратор,
/// восстановление, отложенные перезапуски), и между «остановил» и «запустил» проходит время.
/// Поздний callback одного сценария мог поднять winws.exe уже после того, как пользователь нажал
/// Stop, или перезапустить защиту поверх чужого перезапуска.
///
/// Все переходы состояния (старт, остановка, завершение приложения) выполняются под одним
/// внутренним мьютексом, а решения принимаются по атомарному снимку <see cref="Snapshot"/>.
/// Проверку барьера нужно выполнять НЕПОСРЕДСТВЕННО перед запуском (в том числе внутри
/// UI-callback), а не только при планировании: между планированием и запуском пользователь
/// успевает нажать Stop.
/// </summary>
public sealed class ProtectionLifecycleGuard
{
    private readonly object _sync = new();
    private readonly ProtectionRestartLimiter _restartLimiter;
    private long _generation;
    private bool _stoppedByUser;
    private bool _shuttingDown;

    public ProtectionLifecycleGuard(ProtectionRestartLimiter? restartLimiter = null)
    {
        _restartLimiter = restartLimiter ?? new ProtectionRestartLimiter();
    }

    /// <summary>Текущее поколение жизненного цикла защиты.</summary>
    public long Generation
    {
        get
        {
            lock (_sync)
            {
                return _generation;
            }
        }
    }

    /// <summary>Защита остановлена явным действием пользователя и не поднимается автоматически.</summary>
    public bool StoppedByUser
    {
        get
        {
            lock (_sync)
            {
                return _stoppedByUser;
            }
        }
    }

    /// <summary>Приложение завершается: автоматические запуски запрещены.</summary>
    public bool IsShuttingDown
    {
        get
        {
            lock (_sync)
            {
                return _shuttingDown;
            }
        }
    }

    /// <summary>Атомарный снимок состояния — основа всех решений о запуске.</summary>
    public ProtectionLifecycleSnapshot Snapshot()
    {
        lock (_sync)
        {
            return new ProtectionLifecycleSnapshot(_generation, _stoppedByUser, _shuttingDown);
        }
    }

    /// <summary>
    /// Защита запускается. Снимает признак «остановлено пользователем» и выдаёт новое поколение.
    /// </summary>
    /// <returns>Поколение запуска — его передают в отложенные сценарии.</returns>
    public long BeginStart()
    {
        lock (_sync)
        {
            _stoppedByUser = false;
            return ++_generation;
        }
    }

    /// <summary>
    /// Защита останавливается.
    /// </summary>
    /// <param name="userInitiated">
    /// true — остановку запросил пользователь (кнопка Stop, выход, удаление стратегии):
    /// автоматические перезапуски после неё запрещены. false — служебная остановка внутри
    /// перезапуска, отложенный запуск того же сценария остаётся возможным.
    /// </param>
    /// <returns>Поколение, которое должно совпасть у отложенного запуска этого же сценария.</returns>
    public long BeginStop(bool userInitiated)
    {
        lock (_sync)
        {
            if (userInitiated)
                _stoppedByUser = true;

            return ++_generation;
        }
    }

    /// <summary>Приложение завершается: автоматические запуски запрещены, защита считается остановленной.</summary>
    public long MarkShutdown()
    {
        lock (_sync)
        {
            _shuttingDown = true;
            _stoppedByUser = true;
            return ++_generation;
        }
    }

    /// <summary>Разрешён ли автоматический запуск, задуманный в поколении <paramref name="generation"/>.</summary>
    public bool CanStartAutomatically(long generation) => Snapshot().AllowsAutomaticStart(generation);

    /// <summary>
    /// Единый барьер перед автоматическим запуском: атомарно проверяет состояние жизненного цикла
    /// и (опционально) расходует бюджет предохранителя частоты.
    /// </summary>
    /// <param name="generation">Поколение, в котором сценарий начался.</param>
    /// <param name="kind">Вид перезапуска (одиночный или пакетный).</param>
    /// <param name="nowMilliseconds">Текущая метка времени (<see cref="Environment.TickCount64"/>).</param>
    /// <param name="useLimiter">
    /// false — для перезапусков, инициированных пользователем (кнопка, пресет, восстановление):
    /// их частоту ограничивает сам пользователь, а предохранитель нужен от автоматических циклов.
    /// </param>
    /// <param name="refusalReason">Причина отказа — для журнала.</param>
    public bool TryBeginGuardedStart(
        long generation,
        ProtectionRestartKind kind,
        long nowMilliseconds,
        bool useLimiter,
        out string? refusalReason)
    {
        // ═══ Ревью 5: проверка жизненного цикла и расход бюджета выполняются под ОДНОЙ блокировкой
        // стража. Раньше между Snapshot() и обращением к предохранителю состояние могло измениться
        // (например, пользователь нажал Stop), и разрешение выдавалось бы по устаревшему снимку. ═══
        lock (_sync)
        {
            var snapshot = new ProtectionLifecycleSnapshot(_generation, _stoppedByUser, _shuttingDown);
            if (!snapshot.TryAllow(generation, out refusalReason))
                return false;

            return !useLimiter || _restartLimiter.TryBeginRestart(kind, nowMilliseconds, out refusalReason);
        }
    }

    /// <summary>Сбрасывает историю предохранителя — например, после ручного запуска пользователя.</summary>
    public void ResetRestartLimiter() => _restartLimiter.Reset();
}