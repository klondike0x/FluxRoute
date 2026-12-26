using Microsoft.Win32.TaskScheduler;

namespace FluxRoute.Services;

/// <summary>
/// Состояние задачи автозапуска в Планировщике.
/// </summary>
/// <param name="Exists">Задача существует.</param>
/// <param name="RunsWithHighestPrivileges">Задача запускается с высшими правами (RunLevel.Highest).</param>
public sealed record AutostartTaskState(bool Exists, bool RunsWithHighestPrivileges);

/// <summary>
/// Результат создания/обновления задачи автозапуска.
/// Раньше <c>CreateTask</c> мог выбросить исключение (в том числе <see cref="NullReferenceException"/>
/// из библиотеки при недоступном Планировщике), и вызывающая сторона разбирала текст исключения.
/// Теперь результат возвращается явно, а причина ошибки уже готова для пользователя.
/// </summary>
/// <param name="Succeeded">Задача создана или обновлена.</param>
/// <param name="Error">Понятное пользователю сообщение об ошибке, если создать не удалось.</param>
public sealed record AutostartTaskUpdateResult(bool Succeeded, string? Error)
{
    public static readonly AutostartTaskUpdateResult Success = new(true, null);

    public static AutostartTaskUpdateResult Failed(string error) => new(false, error);
}

/// <summary>
/// Описание задачи автозапуска: то, что нужно Планировщику, без зависимости от его типов.
/// </summary>
public sealed record AutostartTaskDefinition(
    string TaskName,
    string Description,
    string ExePath,
    string Arguments,
    bool HighPriority,
    int DelaySeconds);

/// <summary>
/// Доступ к Планировщику задач Windows. Вынесен отдельным интерфейсом как шов для тестов:
/// в тестовом окружении Планировщик может быть недоступен (нет прав, служба выключена,
/// COM-вызов возвращает null), и сервис обязан вести себя предсказуемо без исключений.
/// </summary>
public interface ITaskSchedulerBackend
{
    /// <summary>Создаёт или перезаписывает задачу.</summary>
    bool TryRegister(AutostartTaskDefinition definition, out string? error);

    /// <summary>Удаляет задачу, если она есть.</summary>
    bool TryDelete(string taskName, out string? error);

    /// <summary>Читает состояние задачи; при недоступности Планировщика возвращает «задачи нет».</summary>
    AutostartTaskState Query(string taskName);
}

/// <summary>
/// Интерфейс для управления задачей автозапуска через Планировщик задач Windows.
/// Надёжнее реестра — не блокируется антивирусами.
/// </summary>
public interface ITaskSchedulerService
{
    /// <summary>Создаёт задачу автозапуска FluxRoute при входе пользователя.</summary>
    /// <param name="exePath">Путь к исполняемому файлу.</param>
    /// <param name="highPriority">Установить высокий приоритет задачи (AboveNormal).</param>
    /// <param name="delaySeconds">Задержка запуска в секундах после входа в систему.</param>
    /// <returns>Результат операции; исключения не выбрасываются.</returns>
    AutostartTaskUpdateResult CreateTask(string exePath, bool highPriority = false, int delaySeconds = 30);

    /// <summary>Удаляет задачу автозапуска.</summary>
    void RemoveTask();

    /// <summary>Проверяет, существует ли задача автозапуска.</summary>
    bool IsTaskExists();

    /// <summary>
    /// Возвращает состояние задачи: существует ли она и с какими правами запускается.
    /// Нужно, чтобы отличить корректный автозапуск с правами от задачи, созданной прежней
    /// версией/вручную без <c>RunLevel.Highest</c> (issue #103).
    /// </summary>
    AutostartTaskState GetState();
}

/// <summary>
/// Реализация <see cref="ITaskSchedulerService"/> поверх <see cref="ITaskSchedulerBackend"/>.
/// </summary>
public sealed class TaskSchedulerService : ITaskSchedulerService
{
    /// <summary>Имя задачи автозапуска.</summary>
    public const string AutostartTaskName = "FluxRoute AutoStart";

    /// <summary>Аргумент запуска из автозапуска (политика прав распознаёт его как старт при входе).</summary>
    public const string AutostartArguments = "--minimized";

    private const string TaskDescription = "Автозапуск FluxRoute при входе пользователя в систему.";

    private readonly ITaskSchedulerBackend _backend;

    public TaskSchedulerService(ITaskSchedulerBackend? backend = null)
    {
        _backend = backend ?? new Win32TaskSchedulerBackend();
    }

    /// <inheritdoc/>
    public AutostartTaskUpdateResult CreateTask(string exePath, bool highPriority = false, int delaySeconds = 30)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return AutostartTaskUpdateResult.Failed("Не указан путь к FluxRoute.exe для задачи автозапуска.");

        var definition = new AutostartTaskDefinition(
            AutostartTaskName,
            TaskDescription,
            exePath,
            AutostartArguments,
            highPriority,
            delaySeconds);

        try
        {
            // ═══ Ревью 2: НЕ удаляем задачу перед регистрацией. RegisterTaskDefinition перезаписывает
            // существующую задачу атомарно, а предварительное удаление означало бы потерю автозапуска,
            // если регистрация новой задачи завершится ошибкой (например, откажут в правах).
            return _backend.TryRegister(definition, out var error)
                ? AutostartTaskUpdateResult.Success
                : AutostartTaskUpdateResult.Failed(error
                    ?? "Не удалось создать задачу автозапуска в Планировщике задач.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Дополнительный слой защиты: даже если backend не поймал ошибку сам
            // (NRE/COMException из библиотеки Планировщика), исключение не уйдёт наружу.
            return AutostartTaskUpdateResult.Failed(DescribePlannerFailure(ex));
        }
    }

    /// <inheritdoc/>
    public void RemoveTask()
    {
        try
        {
            _backend.TryDelete(AutostartTaskName, out _);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Удаление необязательной задачи не должно ломать приложение.
        }
    }

    /// <inheritdoc/>
    public bool IsTaskExists()
    {
        try
        {
            return _backend.Query(AutostartTaskName).Exists;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public AutostartTaskState GetState()
    {
        try
        {
            return _backend.Query(AutostartTaskName);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AutostartTaskState(Exists: false, RunsWithHighestPrivileges: false);
        }
    }

    /// <summary>Переводит сбой Планировщика в понятный пользователю текст.</summary>
    private static string DescribePlannerFailure(Exception exception) => exception switch
    {
        UnauthorizedAccessException => RightsRequiredMessage,
        System.Security.SecurityException => RightsRequiredMessage,
        _ => $"Планировщик задач недоступен ({exception.GetType().Name}: {exception.Message})."
    };

    /// <summary>Текст для случая нехватки прав: повышение решает проблему.</summary>
    public const string RightsRequiredMessage =
        "Недостаточно прав для создания задачи в Планировщике. Запустите приложение от администратора.";
}

/// <summary>
/// Работа с настоящим Планировщиком задач. Любая ошибка COM/доступа/недоступного Планировщика
/// преобразуется в результат: <see cref="TaskService.FindTask"/> и <c>RootFolder</c> библиотеки
/// Microsoft.Win32.TaskScheduler могут бросить <see cref="NullReferenceException"/>, когда служба
/// планировщика недоступна, и это не должно доходить до пользователя и тестов.
/// </summary>
public sealed class Win32TaskSchedulerBackend : ITaskSchedulerBackend
{
    public bool TryRegister(AutostartTaskDefinition definition, out string? error)
    {
        ArgumentNullException.ThrowIfNull(definition);
        error = null;

        try
        {
            using var taskService = new TaskService();
            var rootFolder = taskService.RootFolder;
            if (rootFolder is null)
            {
                error = PlannerUnavailable;
                return false;
            }

            var taskDefinition = taskService.NewTask();
            taskDefinition.RegistrationInfo.Description = definition.Description;
            taskDefinition.Principal.RunLevel = TaskRunLevel.Highest;
            taskDefinition.Principal.LogonType = TaskLogonType.InteractiveToken;
            taskDefinition.Settings.DisallowStartIfOnBatteries = false;
            taskDefinition.Settings.StopIfGoingOnBatteries = false;
            taskDefinition.Settings.ExecutionTimeLimit = TimeSpan.Zero; // без ограничения
            taskDefinition.Settings.AllowHardTerminate = false;
            taskDefinition.Settings.Priority = definition.HighPriority
                ? System.Diagnostics.ProcessPriorityClass.AboveNormal
                : System.Diagnostics.ProcessPriorityClass.Normal;

            var logonTrigger = new LogonTrigger();
            if (definition.DelaySeconds > 0)
                logonTrigger.Delay = TimeSpan.FromSeconds(definition.DelaySeconds);

            taskDefinition.Triggers.Add(logonTrigger);
            taskDefinition.Actions.Add(new ExecAction(definition.ExePath, definition.Arguments, null));

            rootFolder.RegisterTaskDefinition(definition.TaskName, taskDefinition);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            error = RightsRequired;
            return false;
        }
        catch (System.Security.SecurityException)
        {
            error = RightsRequired;
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Сюда попадают в том числе NullReferenceException/COMException из библиотеки, когда
            // Планировщик недоступен: пользователю нужен понятный текст, а не «Object reference».
            error = $"{PlannerUnavailable} ({ex.GetType().Name}: {ex.Message})";
            return false;
        }
    }

    public bool TryDelete(string taskName, out string? error)
    {
        error = null;

        try
        {
            using var taskService = new TaskService();
            var existing = taskService.FindTask(taskName, false);
            if (existing is null)
                return true;

            taskService.RootFolder?.DeleteTask(taskName, false);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            error = RightsRequired;
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Задача могла быть уже удалена, Планировщик — недоступен: удаление не критично.
            error = $"{PlannerUnavailable} ({ex.GetType().Name}: {ex.Message})";
            return false;
        }
    }

    public AutostartTaskState Query(string taskName)
    {
        try
        {
            using var taskService = new TaskService();
            var task = taskService.FindTask(taskName, false);
            if (task is null)
                return new AutostartTaskState(Exists: false, RunsWithHighestPrivileges: false);

            // RunLevel читаем из определения задачи: только Highest даёт старт при входе в систему
            // без запроса UAC. Если определение прочитать не удалось, считаем права неполными,
            // чтобы сервис пересоздал задачу.
            var runsElevated = task.Definition?.Principal?.RunLevel == TaskRunLevel.Highest;
            return new AutostartTaskState(Exists: true, RunsWithHighestPrivileges: runsElevated);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Планировщик недоступен (нет прав, служба выключена) — задачи для нас нет.
            return new AutostartTaskState(Exists: false, RunsWithHighestPrivileges: false);
        }
    }

    private const string RightsRequired =
        "Недостаточно прав для создания задачи в Планировщике. Запустите приложение от администратора.";

    private const string PlannerUnavailable =
        "Планировщик задач недоступен.";
}
