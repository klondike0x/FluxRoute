namespace FluxRoute.Core.Services;

/// <summary>Состояние kernel-службы драйвера WinDivert, как его видит этот компьютер.</summary>
public enum WinDivertServiceState
{
    /// <summary>Служба не установлена (sc query вернул 1060) — драйвер ещё не создавался.</summary>
    NotInstalled,

    /// <summary>Драйвер загружен (RUNNING).</summary>
    Running,

    /// <summary>Драйвер выгружен (STOPPED) — можно запускать winws.exe.</summary>
    Stopped,

    /// <summary>Драйвер запускается (START_PENDING).</summary>
    StartPending,

    /// <summary>Драйвер выгружается (STOP_PENDING) — обычно это и мешает новому winws.</summary>
    StopPending,

    /// <summary>Состояние прочитать не удалось (нет прав, sc.exe недоступен).</summary>
    Unknown
}

/// <summary>
/// Что делать после того, как winws.exe завершился сразу после запуска (issue #100).
/// </summary>
/// <param name="RetryAfterDriverReset">Есть смысл снять службу драйвера, дождаться выгрузки и повторить запуск.</param>
/// <param name="RebootRequired">Без перезагрузки Windows состояние не исправить.</param>
/// <param name="Message">Понятное пользователю объяснение для журнала.</param>
public sealed record WinDivertExitAdvice(bool RetryAfterDriverReset, bool RebootRequired, string Message);

/// <summary>
/// Разбирает состояние драйвера WinDivert и решает, что делать при мгновенном выходе winws.exe.
///
/// Защита в FluxRoute запускается как дочерний winws.exe, и при недоступном драйвере процесс молча
/// завершается (в журнале пользователя — «winws.exe завершился (код выхода: неизвестен)» через две
/// секунды после старта, защита не поднималась до перезагрузки ПК — issue #100). Здесь собраны
/// чистые решения: как читать вывод `sc query`, чем грозит «marked for deletion» и когда повтор
/// имеет смысл, а когда нужно честно сказать про перезагрузку.
/// </summary>
public static class WinDivertPreflightPolicy
{
    /// <summary>Имя kernel-службы драйвера WinDivert.</summary>
    public const string ServiceName = "WinDivert";

    /// <summary>Код `sc query`/`sc start` «служба не установлена».</summary>
    public const int ServiceNotInstalledExitCode = 1060;

    /// <summary>Код `ERROR_SERVICE_MARKED_FOR_DELETION`.</summary>
    public const int ServiceMarkedForDeletionExitCode = 1072;

    /// <summary>
    /// Классифицирует вывод <c>sc query WinDivert</c>. Неизвестный или пустой вывод — <see cref="WinDivertServiceState.Unknown"/>:
    /// по нему нельзя утверждать, что драйвер свободен.
    /// </summary>
    public static WinDivertServiceState ClassifyScQuery(string? output, int exitCode)
    {
        if (exitCode == ServiceNotInstalledExitCode)
            return WinDivertServiceState.NotInstalled;

        if (exitCode == ServiceMarkedForDeletionExitCode || IsMarkedForDeletion(output))
            return WinDivertServiceState.StopPending;

        if (string.IsNullOrWhiteSpace(output))
            return WinDivertServiceState.Unknown;

        if (output.Contains("STOP_PENDING", StringComparison.OrdinalIgnoreCase))
            return WinDivertServiceState.StopPending;

        if (output.Contains("START_PENDING", StringComparison.OrdinalIgnoreCase))
            return WinDivertServiceState.StartPending;

        if (output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
            return WinDivertServiceState.Running;

        if (output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
            return WinDivertServiceState.Stopped;

        return WinDivertServiceState.Unknown;
    }

    /// <summary>Признак «служба помечена на удаление» — снимается только перезагрузкой Windows.</summary>
    public static bool IsMarkedForDeletion(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && text.Contains("marked for deletion", StringComparison.OrdinalIgnoreCase);

    /// <summary>Человекочитаемое описание состояния для журнала и диагностического бандла.</summary>
    public static string Describe(WinDivertServiceState state) => state switch
    {
        WinDivertServiceState.NotInstalled => "не установлена (драйвер ещё не создавался)",
        WinDivertServiceState.Running => "запущена (драйвер загружен)",
        WinDivertServiceState.Stopped => "остановлена (драйвер выгружен)",
        WinDivertServiceState.StartPending => "запускается (START_PENDING)",
        WinDivertServiceState.StopPending => "выгружается или помечена на удаление (STOP_PENDING)",
        _ => "состояние неизвестно"
    };

    /// <summary>
    /// Решение после мгновенного выхода winws.exe.
    /// </summary>
    /// <param name="state">Состояние службы драйвера на момент разбора.</param>
    /// <param name="markedForDeletion">Windows сообщила о службе, помеченной на удаление.</param>
    /// <param name="driverFileMissing">Не найден файл драйвера (engine/bin/WinDivert64.sys) или winws.exe.</param>
    /// <param name="alreadyRetried">Повтор уже выполнялся в этом запуске — второй раз не повторяем.</param>
    public static WinDivertExitAdvice AdviseAfterImmediateExit(
        WinDivertServiceState state,
        bool markedForDeletion,
        bool driverFileMissing,
        bool alreadyRetried)
    {
        if (driverFileMissing)
        {
            return new WinDivertExitAdvice(
                RetryAfterDriverReset: false,
                RebootRequired: false,
                "Файлы драйвера или winws.exe не найдены в папке engine/bin. "
                + "Обновите движок Flowseal на вкладке обновлений или переустановите компоненты.");
        }

        if (markedForDeletion)
        {
            return new WinDivertExitAdvice(
                RetryAfterDriverReset: false,
                RebootRequired: true,
                "Служба драйвера WinDivert помечена Windows на удаление: пока её состояние не сброшено, "
                + "новый winws.exe запуститься не может. Нужна перезагрузка Windows — переустановка "
                + "приложения и «Освободить WinDivert» здесь не помогут.");
        }

        if (alreadyRetried)
        {
            return new WinDivertExitAdvice(
                RetryAfterDriverReset: false,
                RebootRequired: false,
                $"Повторный запуск после сброса драйвера не помог (состояние службы: {Describe(state)}). "
                + "Проверьте журнал winws.exe выше, исключения антивируса и целостность файлов движка.");
        }

        return state switch
        {
            // Драйвер держат остатки прошлого процесса: снимаем службу, ждём выгрузки, пробуем снова.
            WinDivertServiceState.Running or WinDivertServiceState.StopPending => new WinDivertExitAdvice(
                RetryAfterDriverReset: true,
                RebootRequired: false,
                $"Драйвер WinDivert остался в состоянии «{Describe(state)}» и не дал запуститься winws.exe. "
                + "Пробуем остановить драйвер и запустить защиту заново."),

            WinDivertServiceState.NotInstalled or WinDivertServiceState.Stopped => new WinDivertExitAdvice(
                RetryAfterDriverReset: false,
                RebootRequired: false,
                $"Служба драйвера: {Describe(state)} — драйвер не мешает запуску. "
                + "Причина выхода winws.exe выше в журнале: чаще всего это права администратора, "
                + "антивирус или заблокированный файл драйвера."),

            _ => new WinDivertExitAdvice(
                RetryAfterDriverReset: false,
                RebootRequired: false,
                "Состояние службы WinDivert прочитать не удалось (для этого нужны права администратора). "
                + "Запустите FluxRoute от имени администратора и повторите попытку.")
        };
    }
}
