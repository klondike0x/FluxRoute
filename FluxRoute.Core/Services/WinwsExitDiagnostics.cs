namespace FluxRoute.Core.Services;

/// <summary>
/// Итог завершения winws.exe: код выхода, причина недоступности кода и время работы.
/// </summary>
/// <param name="ExitCode">Код выхода процесса, если его удалось прочитать.</param>
/// <param name="Error">Причина, по которой код выхода недоступен (для журнала и диагностики).</param>
/// <param name="Uptime">Сколько процесс проработал.</param>
/// <param name="IsEarlyExit">Процесс завершился сразу после запуска.</param>
public sealed record WinwsExitReport(int? ExitCode, string? Error, TimeSpan Uptime, bool IsEarlyExit);

/// <summary>
/// Единая диагностика завершения winws.exe для обоих вариантов запуска (issue #100, ревью 1.7.2).
///
/// Защита запускается двумя путями: напрямую дочерним процессом winws.exe и совместимым
/// запуском через BAT (cmd.exe). Раньше разбор «упал сразу после старта» был только у прямого
/// пути, а у BAT в журнале оставалось лишь «winws.exe завершился»: причина сбоя (занятый драйвер
/// WinDivert, отсутствие файлов движка) не находилась. Здесь общая логика для обоих путей.
/// </summary>
public static class WinwsExitDiagnostics
{
    /// <summary>Выход раньше этого времени считаем «завершился сразу после запуска».</summary>
    public static readonly TimeSpan EarlyExitWindow = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Собирает отчёт о завершении процесса.
    /// </summary>
    /// <param name="exitCode">Код выхода, если доступен.</param>
    /// <param name="error">Причина недоступности кода выхода.</param>
    /// <param name="uptime">Время работы процесса.</param>
    public static WinwsExitReport Describe(int? exitCode, string? error, TimeSpan uptime) =>
        new(exitCode, error, uptime, uptime < EarlyExitWindow);

    /// <summary>Строка для журнала: код выхода (или причина его отсутствия), время работы, признак раннего выхода.</summary>
    public static string ToLogMessage(WinwsExitReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var exitText = report.ExitCode is { } code
            ? $"код выхода: {code}"
            : $"код выхода: неизвестен ({report.Error ?? "процесс недоступен"})";

        return report.IsEarlyExit
            ? $"⚠️ winws.exe завершился сразу после запуска ({exitText}), работал {report.Uptime.TotalSeconds:0.0} с."
            : $"winws.exe завершился ({exitText}), работал {report.Uptime.TotalSeconds:0.0} с.";
    }
}