using System.Diagnostics;
using System.Security.Principal;
using System.Threading;

using FluxRoute.Core.Services;
namespace FluxRoute.Updater.Services;

/// <summary>
/// Политика прав для portable-обновления: нужно ли запускать BAT с <c>runas</c>.
///
/// Portable BAT останавливает только процессы движка FluxRoute и не трогает общий драйвер
/// WinDivert. Поэтому UAC нужен только если собственный процесс движка остался запущен
/// (например, он был поднят с правами администратора).
/// </summary>
public static class UpdateElevationPolicy
{
    /// <summary>Имена процессов движка FluxRoute.</summary>
    public static readonly string[] EngineProcessNames = ["winws", "winws2"];

    /// <summary>
    /// true — запускать BAT с <c>Verb = "runas"</c>. Если процесс уже повышен, повторный запрос
    /// не нужен; если собственные процессы движка остановлены, обычная замена проходит без UAC.
    /// </summary>
    public static bool NeedsElevation(bool alreadyElevated, bool ownedEngineProcessStillRunning)
        => !alreadyElevated && ownedEngineProcessStillRunning;

    /// <summary>
    /// Готовит запуск портативного BAT: решение о правах → параметры запуска. Зонды передаются
    /// снаружи, чтобы тест проверял именно связку «свой процесс движка остался → Verb = runas»
    /// (очистка чужих процессов удалена в ревью 4: завершаются только свои процессы движка).
    /// </summary>
    public static ProcessStartInfo PreparePortableLaunch(
        string batPath,
        Func<bool> isElevatedProbe,
        Func<bool> protectionRunningProbe)
    {
        ArgumentNullException.ThrowIfNull(isElevatedProbe);
        ArgumentNullException.ThrowIfNull(protectionRunningProbe);

        return CreateBatLaunch(batPath, NeedsElevation(isElevatedProbe(), protectionRunningProbe()));
    }

    /// <summary>Запущен ли текущий процесс с правами администратора.</summary>
    public static bool IsProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            // Не смогли определить — считаем, что прав нет: лишний UAC безопаснее тихого отказа.
            return false;
        }
    }

    /// <summary>
    /// Собирает запуск BAT-заменщика: с запросом прав, когда защиту не удалось снять без них.
    /// Отдельный метод — чтобы тесты проверяли именно проброс <c>Verb</c>, а не только решение.
    /// </summary>
    public static ProcessStartInfo CreateBatLaunch(string batPath, bool needsElevation)
        => new()
        {
            FileName        = batPath,
            WindowStyle     = ProcessWindowStyle.Hidden,
            UseShellExecute = true,
            Verb            = needsElevation ? "runas" : string.Empty
        };

    /// <summary>
    /// Остались ли запущенные процессы движка FluxRoute (только свои — по каталогу установки).
    /// </summary>
    public static bool IsEngineProcessRunning(string engineDirectory) =>
        OwnedProcessPolicy.AnyOwnedRunning(engineDirectory);


    /// <summary>
    /// Best-effort остановка движков без повышения прав: проходит для процессов того же
    /// пользователя и уровня целостности (обычный случай — защиту поднимало само приложение).
    /// Если защиту поднимали с правами администратора, вызовы молча не сработают, и тогда
    /// <see cref="NeedsElevation"/> отправит BAT на путь с UAC.
    /// </summary>
    public static void StopEnginesBestEffort(string engineDirectory, Action<string>? onProgress = null)
    {
        // ═══ Ревью 4: завершаем ТОЛЬКО свои процессы движка (по каталогу движка FluxRoute).
        // Раньше здесь убивались все процессы с именами winws/winws2/WinDivert и останавливалась
        // общая служба драйвера — это затрагивало другие программы обхода DPI. ═══
        OwnedProcessPolicy.KillOwned(engineDirectory, onProgress: onProgress);
    }

    // ═══ Ревью 4: служба драйвера WinDivert общая для всех программ обхода DPI, поэтому
    // обновление её НЕ останавливает. Занятый файл драйвера заменяется отложенно при следующем
    // запуске приложения (FluxRoute.Core.Services.PendingFileUpdates). ═══
}
