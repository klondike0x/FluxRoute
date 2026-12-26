namespace FluxRoute.Core.Services;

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
/// Правила автозапуска FluxRoute 1.7.2 (issue #103).
///
/// FluxRoute всегда запускается с правами администратора: манифест приложения требует
/// <c>requireAdministrator</c>, поэтому Windows показывает UAC при каждом обычном запуске.
/// Собственного диалога прав и перезапуска через <c>runas</c> больше нет.
///
/// Автозапуск при входе в систему не должен показывать UAC, поэтому единственный корректный
/// способ — задача Планировщика с <c>RunLevel.Highest</c>. Запись в ветке Run повысить права
/// не может и при обязательном UAC приводит к запросу подтверждения при входе; её заменяют задачей.
///
/// Здесь только чистые решения: ни процессов, ни реестра, ни UAC — их применяет вызывающая сторона.
/// </summary>
public static class AdminStartupPolicy
{
    /// <summary>
    /// Определяет, нужно ли перевести автозапуск в Планировщик задач или убрать дублирующую
    /// запись из ветки Run.
    /// </summary>
    /// <param name="registryEnabled">Включён автозапуск через ветку Run.</param>
    /// <param name="taskEnabled">Включена настройка автозапуска через Планировщик.</param>
    /// <param name="taskRunsElevated">Существующая задача Планировщика запускается с высшими правами.</param>
    /// <param name="allowCreateTask">
    /// Разрешено ли включать автозапуск через Планировщик, если он выключен. true — при
    /// нормализации настроек при старте; false — при реакции на действия пользователя
    /// в интерфейсе, чтобы не включать автозапуск вопреки снятой галочке.
    /// </param>
    public static AutostartPlan BuildAutostartPlan(
        bool registryEnabled,
        bool taskEnabled,
        bool taskRunsElevated,
        bool allowCreateTask = true)
    {
        if (!registryEnabled && !taskEnabled)
            return AutostartPlan.None;

        if (taskEnabled)
        {
            return new AutostartPlan(
                CreateOrFixScheduledTask: !taskRunsElevated,
                EnableScheduledTaskSetting: false,
                // Ветка Run несовместима с обязательным UAC: после создания/исправления задачи
                // она дала бы лишний запрос подтверждения при входе в систему.
                RemoveRegistryEntry: registryEnabled);
        }

        // Осталась только старая запись Run. При старте переводим её в задачу Планировщика,
        // чтобы сохранить автозапуск и не показывать UAC при входе.
        return allowCreateTask
            ? new AutostartPlan(
                CreateOrFixScheduledTask: true,
                EnableScheduledTaskSetting: true,
                RemoveRegistryEntry: registryEnabled)
            : AutostartPlan.None;
    }
}
