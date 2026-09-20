using System;

namespace FluxRoute.Core.Models;

public enum AppLogCategory
{
    App,
    Orchestrator,
    ProfileScan,
    Process,
    TgProxy,
    Updater,
    Service,
    Error,

    /// <summary>События движка zapret/winws и драйвера WinDivert (issue #101).</summary>
    Zapret
}

public enum AppLogLevel
{
    Info,
    Warning,
    Error
}

public sealed class AppLogEntry
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
    public AppLogCategory Category { get; init; } = AppLogCategory.App;
    public AppLogLevel Level { get; init; } = AppLogLevel.Info;
    public string Message { get; init; } = string.Empty;

    public string TimeText => Timestamp.ToLocalTime().ToString("HH:mm:ss");

    public string CategoryText => GetCategoryText(Category);

    /// <summary>
    /// Отображаемое имя категории. События движка zapret/winws больше не подписываются «ИИ»:
    /// раньше запуск и остановка winws.exe попадали в категорию ИИ, и по журналу нельзя было
    /// понять, что происходило с защитой (issue #101).
    /// </summary>
    public static string GetCategoryText(AppLogCategory category) => category switch
    {
        AppLogCategory.App => "Приложение",
        AppLogCategory.Orchestrator => "Оркестратор",
        AppLogCategory.ProfileScan => "ИИ",
        AppLogCategory.Process => "Zapret",
        AppLogCategory.TgProxy => "TG Proxy",
        AppLogCategory.Updater => "Обновления",
        AppLogCategory.Service => "Сервис",
        AppLogCategory.Error => "Ошибки",
        AppLogCategory.Zapret => "Zapret",
        _ => category.ToString()
    };

    public string LevelText => Level switch
    {
        AppLogLevel.Warning => "WARN",
        AppLogLevel.Error => "ERROR",
        _ => "INFO"
    };

    public string DisplayText => $"[{TimeText}] [{CategoryText}] [{LevelText}] {Message}";

    public override string ToString() => DisplayText;
}
