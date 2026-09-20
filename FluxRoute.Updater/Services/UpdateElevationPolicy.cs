using System.Diagnostics;
using System.Security.Principal;
using System.Threading;

using FluxRoute.Core.Services;
namespace FluxRoute.Updater.Services;

/// <summary>
/// Политика прав для portable-обновления: нужно ли запускать BAT с <c>runas</c>.
///
/// BAT гасит только свои процессы движка (по каталогу установки) и не останавливает общий
/// драйвер WinDivert, но делает это с правами того, кто его запустил: из приложения без
/// повышения снять запущенный с правами winws.exe не удастся, поэтому нужен UAC.
/// Проверяются оба вида защиты — свои процессы движка и kernel-служба драйвера: у службы
/// WinDivert нет собственного процесса, поэтому проверка только по именам процессов считала
/// её снятой, BAT запускался без <c>runas</c>, доходил до ветки отмены и запускал СТАРУЮ
/// версию, хотя обновление уже вернуло успех (Codex P1, ревью #76).
/// </summary>
public static class UpdateElevationPolicy
{
    /// <summary>Имена процессов движка (WinDivert — драйвер, а не процесс, поэтому его здесь нет).</summary>
    public static readonly string[] EngineProcessNames = ["winws", "winws2"];

    /// <summary>
    /// Kernel-служба драйвера WinDivert: отдельная сущность SCM и общий ресурс для всех программ
    /// обхода DPI. Обновление её не останавливает (ревью 4), а состояние читается через `sc query`:
    /// так видно, что драйвер загружен и его файл придётся заменить отложенно.
    /// </summary>
    public const string DriverServiceName = "WinDivert";

    /// <summary>Код `sc query` «служба не установлена»: драйвера нет, права не нужны.</summary>
    private const int ServiceNotInstalledExitCode = 1060;

    /// <summary>
    /// true — запускать BAT с <c>Verb = "runas"</c>. Если процесс уже повышен, повторный запрос
    /// не нужен; если защита не запущена, обычная замена проходит без UAC.
    /// </summary>
    public static bool NeedsElevation(bool alreadyElevated, bool protectionStillRunning)
        => !alreadyElevated && protectionStillRunning;

    /// <summary>
    /// Готовит запуск портативного BAT: решение о правах → параметры запуска. Зонды передаются
    /// снаружи, чтобы тест проверял именно связку «защита осталась → Verb = runas»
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
    /// Осталась ли защита, которую BAT не снимёт без прав: процесс движка ИЛИ служба драйвера
    /// WinDivert. Именно эта связка решает, нужен ли `runas` (Codex P1, ревью #76).
    /// </summary>
    public static bool IsProtectionRunning(string engineDirectory) =>
        IsProtectionRunning(() => IsEngineProcessRunning(engineDirectory), IsDriverServiceRunning);

    /// <summary>
    /// Та же проверка с инжектируемыми зондами — чтобы тест фиксировал именно состав защиты:
    /// проверки только по именам процессов недостаточно, у kernel-службы WinDivert нет процесса.
    /// </summary>
    public static bool IsProtectionRunning(Func<bool> engineProcessProbe, Func<bool> driverServiceProbe)
    {
        ArgumentNullException.ThrowIfNull(engineProcessProbe);
        ArgumentNullException.ThrowIfNull(driverServiceProbe);

        return engineProcessProbe() || driverServiceProbe();
    }

    /// <summary>
    /// Остались ли запущенные процессы движка FluxRoute (только свои — по каталогу установки)
    /// или драйвер WinDivert (ревью 6: чужие <c>winws.exe</c> больше не влияют на решение об UAC).
    /// </summary>
    public static bool IsEngineProcessRunning(string engineDirectory) =>
        OwnedProcessPolicy.AnyOwnedRunning(engineDirectory);


    /// <summary>
    /// Асинхронная проверка «защита ещё работает»: свои процессы движка по каталогу установки и
    /// состояние службы драйвера WinDivert. Используется в portable-обновлении, где нельзя
    /// блокировать поток (ревью 8).
    /// </summary>
    public static async Task<bool> IsProtectionRunningAsync(string engineDirectory, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineDirectory);

        if (IsEngineProcessRunning(engineDirectory))
            return true;

        return await IsDriverServiceRunningAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Загружена ли служба драйвера WinDivert (асинхронно, с отменой). Состояние спрашиваем у SCM:
    /// процесса у kernel-драйвера нет, поэтому <see cref="IsEngineProcessRunning"/> его не видит.
    /// </summary>
    public static async Task<bool> IsDriverServiceRunningAsync(CancellationToken ct = default)
    {
        try
        {
            using var query = new Process
            {
                StartInfo = new ProcessStartInfo("sc.exe", $"query \"{DriverServiceName}\"")
                {
                    CreateNoWindow         = true,
                    UseShellExecute        = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true
                }
            };
            query.Start();

            try
            {
                await query.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                try { query.Kill(entireProcessTree: true); } catch { }
                return true;
            }

            var output = query.StandardOutput.ReadToEnd();
            return output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)
                || output.Contains("START_PENDING", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Служба может отсутствовать — тогда драйвер не держит файлы движка.
            return false;
        }
    }

    /// <summary>
    /// Синхронная проверка службы драйвера (для вызовов вне async-контекста: тесты, предварительные
    /// проверки). В обновлении используется <see cref="IsDriverServiceRunningAsync"/>.
    /// </summary>
    public static bool IsDriverServiceRunning()
    {
        try
        {
            using var query = new Process
            {
                StartInfo = new ProcessStartInfo("sc.exe", $"query \"{DriverServiceName}\"")
                {
                    CreateNoWindow         = true,
                    UseShellExecute        = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true
                }
            };
            query.Start();
            // ═══ Ревью 5: сначала ограниченное ожидание, и только затем чтение уже закрытого потока.
            // Для обновления используется асинхронная IsDriverServiceRunningAsync (ревью 8). ═══
            var exited = query.WaitForExit(5000);
            var output = exited ? query.StandardOutput.ReadToEnd() : string.Empty;
            if (!exited)
            {
                try { query.Kill(entireProcessTree: true); } catch { }
                return true;
            }

            return IsServiceRunning(output, query.ExitCode);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Классификация вывода `sc query`: true — службу придётся останавливать с правами.
    /// Определённый ответ даёт только `STOPPED` (или код 1060 — служба не установлена). `RUNNING`,
    /// `STOP_PENDING`, пустой и непонятный вывод считаем «осталась запущенной»: тихий отказ BAT,
    /// который удаляет скачанный архив и подсовывает старую версию, хуже лишнего запроса UAC.
    /// </summary>
    public static bool IsServiceRunning(string? queryOutput, int exitCode)
    {
        if (exitCode == ServiceNotInstalledExitCode)
            return false;

        if (string.IsNullOrWhiteSpace(queryOutput))
            return true;

        return !queryOutput.Contains("STOPPED", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Best-effort остановка движков без повышения прав: проходит для процессов того же
    /// пользователя и уровня целостности (обычный случай — защиту поднимало само приложение).
    /// Службу драйвера пробуем остановить там же, чтобы в непривилегированном сценарии не
    /// запрашивать UAC там, где защита действительно снимается.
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
