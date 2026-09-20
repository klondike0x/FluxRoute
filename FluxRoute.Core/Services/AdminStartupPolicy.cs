namespace FluxRoute.Core.Services;

/// <summary>
/// Что приложение должно сделать при старте, если запущено без прав администратора.
/// </summary>
public enum AdminStartupAction
{
    /// <summary>Продолжаем запуск как есть — права для этого запуска не нужны.</summary>
    Continue,

    /// <summary>Продолжаем запуск, но вместо запроса UAC показываем уведомление (автозапуск при входе).</summary>
    ContinueWithNotice,

    /// <summary>Спрашиваем пользователя: продолжать без прав или перезапуститься с правами.</summary>
    PromptUser,

    /// <summary>Перезапускаем процесс с правами администратора (runas).</summary>
    RelaunchElevated
}

/// <summary>
/// План приведения автозапуска к состоянию, при котором вход в систему не требует UAC.
/// </summary>
/// <param name="CreateOrFixScheduledTask">Создать или пересоздать задачу Планировщика с высшими правами.</param>
/// <param name="EnableScheduledTaskSetting">Включить настройку «Использовать планировщик для автозапуска».</param>
/// <param name="RemoveRegistryEntry">Убрать запись автозапуска из ветки Run (она не умеет elevated-старт).</param>
public sealed record AutostartPlan(
    bool CreateOrFixScheduledTask,
    bool EnableScheduledTaskSetting,
    bool RemoveRegistryEntry)
{
    /// <summary>Автозапуск выключен или уже настроен правильно — менять нечего.</summary>
    public static readonly AutostartPlan None = new(false, false, false);

    /// <summary>План ничего не меняет в системе.</summary>
    public bool IsEmpty => !CreateOrFixScheduledTask && !EnableScheduledTaskSetting && !RemoveRegistryEntry;
}

/// <summary>
/// Правила запуска FluxRoute в зависимости от прав и способа запуска (issue #103).
///
/// Раньше при запомненном выборе «запускать с правами» приложение на каждом старте
/// перезапускалось через <c>runas</c> — то есть на каждый вход в систему вылезал UAC,
/// а при отказе показывался модальный диалог. Автозапуск из ветки Run повысить права
/// не может в принципе, поэтому единственный корректный способ «запускаться сразу с правами» —
/// задача Планировщика с <c>RunLevel.Highest</c>.
///
/// Здесь только чистые решения: ни процессов, ни реестра, ни UAC — их применяет вызывающая сторона.
/// </summary>
public static class AdminStartupPolicy
{
    /// <summary>Признак запуска из автозапуска: и Планировщик, и ветка Run передают «--minimized».</summary>
    public const string AutostartArgument = "--minimized";

    /// <summary>
    /// Нужно ли показывать диалог прав, перезапускаться с правами или работать дальше молча.
    /// </summary>
    /// <param name="isElevated">Процесс уже с правами администратора.</param>
    /// <param name="isAutostartLaunch">Запуск из автозапуска (вход в систему), а не пользователем вручную.</param>
    /// <param name="rememberChoice">Пользователь выбрал «запоминать выбор прав».</param>
    /// <param name="continueWithoutAdmin">Запомненный выбор «продолжать без прав».</param>
    public static AdminStartupAction Decide(
        bool isElevated,
        bool isAutostartLaunch,
        bool rememberChoice,
        bool continueWithoutAdmin)
    {
        // Права уже есть — ни UAC, ни диалог не нужны.
        if (isElevated)
            return AdminStartupAction.Continue;

        // Автозапуск при входе в систему: UAC здесь недопустим — диалог или запрос прав
        // блокирует вход и повторяется при каждом логине, пока пользователь его не отменит.
        // Права для автозапуска даёт только задача Планировщика (см. BuildAutostartPlan).
        if (isAutostartLaunch)
            return AdminStartupAction.ContinueWithNotice;

        if (rememberChoice)
        {
            return continueWithoutAdmin
                ? AdminStartupAction.Continue
                : AdminStartupAction.RelaunchElevated;
        }

        return AdminStartupAction.PromptUser;
    }

    /// <summary>
    /// Определяет, нужно ли перевести автозапуск в Планировщик задач или убрать дублирующую
    /// запись из ветки Run.
    /// </summary>
    /// <param name="registryEnabled">Включён автозапуск через ветку Run (всегда без прав).</param>
    /// <param name="taskEnabled">Включена настройка автозапуска через Планировщик.</param>
    /// <param name="taskRunsElevated">Существующая задача Планировщика запускается с высшими правами.</param>
    /// <param name="wantsElevation">Пользователь хочет, чтобы приложение работало с правами.</param>
    /// <param name="allowCreateTask">
    /// Разрешено ли включать автозапуск через Планировщик, если он выключен. true — при
    /// нормализации настроек при старте (пользователь просил «всегда с правами»); false — при
    /// реакции на действия пользователя в интерфейсе, чтобы не отменять снятую галочку.
    /// </param>
    public static AutostartPlan BuildAutostartPlan(
        bool registryEnabled,
        bool taskEnabled,
        bool taskRunsElevated,
        bool wantsElevation,
        bool allowCreateTask = true)
    {
        if (!registryEnabled && !taskEnabled)
            return AutostartPlan.None;

        if (!wantsElevation)
        {
            // Обе записи одновременно — это два запуска, два значка в трее и два экземпляра.
            // Планировщик надёжнее (задержка, приоритет), поэтому оставляем его.
            return registryEnabled && taskEnabled
                ? AutostartPlan.None with { RemoveRegistryEntry = true }
                : AutostartPlan.None;
        }

        if (taskEnabled)
        {
            return new AutostartPlan(
                CreateOrFixScheduledTask: !taskRunsElevated,
                EnableScheduledTaskSetting: false,
                // Ветка Run не умеет elevated-старт: при живом Планировщике она даёт второй
                // экземпляр без прав и запрос UAC при входе.
                RemoveRegistryEntry: registryEnabled);
        }

        return allowCreateTask
            ? new AutostartPlan(
                CreateOrFixScheduledTask: true,
                EnableScheduledTaskSetting: true,
                RemoveRegistryEntry: registryEnabled)
            : AutostartPlan.None;
    }
}
