using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using FluxRoute.Core.Models;
using FluxRoute.Core.Services;
using FluxRoute.Views;
using Application = System.Windows.Application;

namespace FluxRoute.ViewModels;

public partial class MainViewModel
{
    #region Win32 API

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool Process32First(IntPtr snapshot, ref PROCESSENTRY32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool Process32Next(IntPtr snapshot, ref PROCESSENTRY32 entry);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    #endregion

    private bool _repairProtectionInProgress;
    private bool _startedViaBatFallback;

    /// <summary>
    /// Свои процессы winws.exe, найденные при отслеживании: нужны, чтобы не «подцепить» чужой движок
    /// и чтобы корректно их освободить (ревью 3).
    /// </summary>
    // ═══ Ревью 11: словарь заполняется из фонового BAT-трекера, а перечисляется и очищается при
    // остановке/завершении — обычный Dictionary в этой роли давал исключения и потерю PID. ═══
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Process> _ownedWinwsProcesses = new();

    /// <summary>Предельное время ожидания UI-потока при автоматическом запуске защиты (ревью 3).</summary>
    private static readonly TimeSpan UiStartTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Причина последнего отказа автоматического запуска (для журнала и тестов).</summary>
    internal string? LastAutomaticStartRefusal { get; private set; }

    /// <summary>Берёт один из найденных своих процессов winws.exe (остальные освобождаются).</summary>
    private Process? TakeOwnedWinwsProcess()
    {
        Process? first = null;
        foreach (var owned in FindOwnedWinwsProcesses())
        {
            if (first is null)
            {
                first = owned;
                continue;
            }

            owned.Dispose();
        }

        return first;
    }

    // ═══ v1.7.2: разбор мгновенного выхода winws.exe (issue #100) ═══
    /// <summary>Сколько строк вывода winws.exe пишем в журнал на один запуск.</summary>
    private const int WinwsOutputLineLimit = 40;

    private DateTimeOffset _winwsStartedAt;
    private int _winwsOutputLines;
    private int _winwsImmediateExitAttempts;

    /// <summary>Временная копия BAT-профиля с перехватом вывода (<c>start /B</c>), если её создали.</summary>
    private string? _captureBatPath;

    [RelayCommand]
    private void RefreshProfiles()
    {
        Logs.Add("Обновляем список стратегий...");
        LoadProfiles();
        RefreshDiagnostics();
    }

    /// <summary>
    /// v1.6.0: Переустанавливает выбранную стратегию — удаляет .bat и перезаписывает из оригинала.
    /// Полезно после ручного редактирования или при повреждении файла.
    /// </summary>
    [RelayCommand]
    private void ReinstallProfile(ProfileItem? profile)
    {
        if (profile is null)
        {
            AddToRecentLogs("❌ Стратегия не выбрана");
            return;
        }

        if (!CustomDialog.Show(
                "🔄 Переустановить стратегию",
                $"Удалить «{profile.DisplayName}» и перезаписать из оригинала?\nФайл: {profile.FileName}",
                "Переустановить", "Отмена", isDanger: true))
            return;

        try
        {
            var targetPath = profile.FullPath;
            var wasRunning = IsRunning;
            var wasSelected = SelectedProfile == profile;

            if (wasRunning)
                StopProtection(userInitiated: false);

            if (File.Exists(targetPath))
                File.Delete(targetPath);

            var backupPath = targetPath + ".bak";
            if (File.Exists(backupPath))
            {
                File.Copy(backupPath, targetPath);
                Logs.Add($"✅ Восстановлено из резервной копии: {profile.DisplayName}");
            }
            else
            {
                File.WriteAllText(targetPath,
                    $"@echo off\n" +
                    $"rem [{profile.DisplayName}] — переустановлен {DateTime.Now:yyyy-MM-dd HH:mm}\n" +
                    $"rem Оригинальный файл будет восстановлен при следующем обновлении engine.\n" +
                    $"echo [FluxRoute] Стратегия '{profile.DisplayName}' ожидает восстановления из engine.\n" +
                    $"pause\n",
                    new UTF8Encoding(false));
                Logs.Add($"⚠️ Резервная копия не найдена. Создан placeholder для {profile.DisplayName}.");
                Logs.Add($"💡 Запустите обновление engine на вкладке «Обновление» для полного восстановления.");
            }

            LoadProfiles();

            if (wasSelected)
            {
                var restored = Profiles.FirstOrDefault(p =>
                    string.Equals(p.FileName, profile.FileName, StringComparison.OrdinalIgnoreCase));
                SelectedProfile = restored ?? Profiles.FirstOrDefault();
            }

            AddToRecentLogs($"🔄 Стратегия переустановлена: {profile.DisplayName}");

            if (wasRunning && SelectedProfile is not null)
            {
                // ═══ v1.7.2 (ревью 2): отложенный запуск идёт через общий барьер, и проверка
                // состояния выполняется уже внутри UI-callback.
                var restartGeneration = _protectionLifecycle.Generation;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(800).ConfigureAwait(false);
                    await StartProtectionAutomaticallyAsync(
                        restartGeneration,
                        ProtectionRestartKind.Interactive,
                        "переустановка стратегии",
                        useLimiter: false,
                        precondition: () => SelectedProfile is not null).ConfigureAwait(false);
                });
            }
        }
        catch (Exception ex)
        {
            Logs.Add($"❌ Ошибка переустановки: {ex.Message}");
            AddToRecentLogs($"❌ Ошибка: {ex.Message}");
        }
    }

    [RelayCommand]
    private void ToggleStartStop()
    {
        if (IsRunning)
            Stop();
        else
            Start();
    }
    [RelayCommand]
    private async Task RepairProtectionAsync()
    {
        if (_repairProtectionInProgress)
            return;

        _repairProtectionInProgress = true;
        try
        {
            Logs.Add("🛠 Восстанавливаем защиту…");

            if (IsZapret2Selected)
            {
                await RepairZapret2Command.ExecuteAsync(null);
                return;
            }

            // Нажатие «Восстановить» — явное намерение снова запустить защиту: оно снимает
            // прежний user-stop barrier. Новый Stop во время ожидания создаст следующее поколение
            // и всё ещё отменит это восстановление.
            var repairGeneration = _protectionLifecycle.BeginStart();
            if (IsRunning)
            {
                repairGeneration = StopProtection(userInitiated: false);
                await Task.Delay(800);
            }

            var repairStarted = await StartProtectionAutomaticallyAsync(
                repairGeneration,
                ProtectionRestartKind.Interactive,
                "восстановление защиты",
                useLimiter: false).ConfigureAwait(true);

            if (!repairStarted)
                return;

            await Task.Delay(600);
            RefreshDiagnostics();
            AddToRecentLogs("🛠 Защита перезапущена из вкладки «Сервис»");
        }
        catch (Exception ex)
        {
            AddZapretLog($"❌ Не удалось восстановить защиту: {ex.Message}");
            AddToRecentLogs("❌ Ошибка восстановления защиты");
        }
        finally
        {
            _repairProtectionInProgress = false;
        }
    }

    /// <summary>
    /// Полностью очищает зависшее состояние Zapret1 и запускает выбранную стратегию заново.
    /// WinDivert намеренно не удаляется: для замены драйвера есть отдельная команда.
    /// </summary>
    [RelayCommand]
    private async Task FullRecoveryAsync()
    {
        if (_repairProtectionInProgress)
            return;

        if (!CustomDialog.Show(
                "Полное восстановление",
                "FluxRoute остановит текущую защиту, остановит и удалит службу zapret, "
                + "после чего заново запустит выбранную стратегию.\n\n"
                + "WinDivert удаляться не будет. Активные соединения через Zapret будут прерваны.",
                "Восстановить",
                "Отмена",
                isDanger: true))
            return;

        _repairProtectionInProgress = true;
        try
        {
            Logs.Add("🧰 Запускаем полное восстановление Zapret…");

            if (IsZapret2Selected)
            {
                await RepairZapret2Command.ExecuteAsync(null).ConfigureAwait(true);
                return;
            }

            // Подтверждённое полное восстановление — явная команда запуска; снимаем старый Stop
            // до асинхронной очистки, чтобы последующий Stop пользователя мог отменить восстановление.
            var recoveryGeneration = _protectionLifecycle.BeginStart();
            if (IsRunning)
                recoveryGeneration = StopProtection(userInitiated: false);

            await Task.Delay(800).ConfigureAwait(true);

            // ═══ Ревью 5: служба zapret — отдельная установка, а не наша. Полное восстановление
            // выполняется по явной команде пользователя, поэтому сообщаем о последствиях в журнале. ═══
            AddZapretLog("⚠️ Полное восстановление остановит и удалит службу zapret — если её использует "
                + "другая программа обхода DPI, она перестанет работать.");

            using var cleanup = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c net stop zapret >nul 2>&1 & sc.exe delete zapret >nul 2>&1",
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });

            if (cleanup is null)
            {
                AddZapretLog("❌ Не удалось запустить полную очистку службы zapret.");
                AddToRecentLogs("❌ Ошибка полного восстановления");
                return;
            }

            try
            {
                await cleanup.WaitForExitAsync()
                    .WaitAsync(TimeSpan.FromSeconds(12))
                    .ConfigureAwait(true);
            }
            catch (TimeoutException)
            {
                AddZapretLog("⚠️ Очистка службы zapret выполняется дольше ожидаемого времени.");
            }

            await Task.Delay(500).ConfigureAwait(true);

            var recoveryStarted = await StartProtectionAutomaticallyAsync(
                recoveryGeneration,
                ProtectionRestartKind.Interactive,
                "полное восстановление",
                useLimiter: false).ConfigureAwait(true);

            if (!recoveryStarted)
                return;

            await Task.Delay(900).ConfigureAwait(true);
            RefreshDiagnostics();

            if (IsRunning)
            {
                Logs.Add("✅ Полное восстановление Zapret завершено.");
                AddToRecentLogs("✅ Zapret полностью восстановлен");
            }
            else
            {
                AddZapretLog("❌ После полного восстановления winws.exe не запустился.");
                AddToRecentLogs("❌ Zapret не запустился после восстановления");
            }
        }
        catch (Exception ex)
        {
            AddZapretLog($"❌ Ошибка полного восстановления: {ex.Message}");
            AddToRecentLogs("❌ Ошибка полного восстановления");
        }
        finally
        {
            _repairProtectionInProgress = false;
        }
    }

    /// <summary>
    /// Принудительно освобождает WinDivert перед заменой/удалением его драйвера.
    /// Регистрация службы удаляется только после явного подтверждения пользователя.
    /// </summary>
    [RelayCommand]
    private async Task ReleaseWinDivertAsync()
    {
        if (!CustomDialog.Show(
                "Освободить WinDivert",
                "Будет остановлена защита, запущенная FluxRoute, и удалена регистрация службы WinDivert.\n\n"
                + "Это нужно перед заменой WinDivert64.sys. При следующем запуске драйвер будет создан заново.\n\n"
                + "⚠️ Служба WinDivert — общая для всех программ обхода DPI: если её используют другие "
                + "программы (например, отдельная установка zapret), они перестанут работать до повторного запуска.",
                "Освободить",
                "Отмена",
                isDanger: true))
            return;

        try
        {
            Logs.Add("🧹 Останавливаем защиту перед очисткой WinDivert…");
            if (IsZapret2Selected)
                await StopZapret2Async().ConfigureAwait(true);
            else if (IsRunning)
                StopProtection(userInitiated: true);

            await Task.Delay(500).ConfigureAwait(true);

            using var cleanup = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c sc.exe stop WinDivert & sc.exe delete WinDivert",
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });

            if (cleanup is null)
            {
                Logs.Add("❌ Не удалось запустить очистку WinDivert.");
                return;
            }

            try
            {
                await cleanup.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(true);
            }
            catch (TimeoutException)
            {
                Logs.Add("⚠️ Команды WinDivert выполняются дольше ожидаемого времени.");
            }

            RefreshDiagnostics();
            Logs.Add("✅ Команды sc.exe для WinDivert выполнены.");
            AddToRecentLogs("🧹 WinDivert освобождён для замены драйвера");
        }
        catch (Exception ex)
        {
            Logs.Add($"❌ Не удалось освободить WinDivert: {ex.Message}");
            AddToRecentLogs("❌ Ошибка очистки WinDivert");
        }
    }


    /// <summary>Команда запуска защиты (пользовательское действие).</summary>
    [RelayCommand]
    private void Start() => StartProtection(userInitiated: true);

    /// <summary>
    /// Команда остановки защиты. Всегда считается явным действием пользователя: после неё
    /// автоматические перезапуски запрещены до следующего запуска (ревью 1.7.2).
    /// </summary>
    [RelayCommand]
    private void Stop() => StopProtection(userInitiated: true);

    /// <param name="userInitiated">
    /// true — запуск нажал пользователь: бюджет автоматических повторов сбрасывается, и после
    /// сбоя движка пользователь снова получает полную попытку восстановления (ревью 2).
    /// </param>
    /// <returns>true — запуск действительно инициирован; false — запуск не состоялся (нет стратегии,
    /// нет BAT, уже запущено, приложение завершается) — ревью 10.</returns>
    private bool StartProtection(bool userInitiated = false)
    {
        // ═══ Ревью 4: после MarkShutdown() защиту не поднимаем — ни вручную, ни отложенным
        // callback'ом (иначе winws.exe стартовал уже во время закрытия приложения). ═══
        if (_protectionLifecycle.IsShuttingDown || _isCleaningUp)
        {
            AddZapretLog("⏹ Запуск защиты отменён: приложение завершается.");
            return false;
        }

        if (IsRunning)
        {
            AddZapretLog("Процесс уже запущен.");
            return false;
        }

        // ═══ Ревью 9 (среднее): проверки выполняются ДО смены поколения и сброса бюджета. Иначе
        // неудачный ручной запуск (нет выбранной стратегии или BAT) снимал бы признак «остановлено
        // пользователем» и возвращал полный бюджет автоматических перезапусков — цикл (issue #99)
        // мог бы возобновиться без реального запуска защиты. ═══
        if (SelectedProfile is null)
        {
            Logs.Add("Стратегия не выбрана.");
            AddToRecentLogs("❌ Стратегия не выбрана");
            return false;
        }

        if (!File.Exists(SelectedProfile.FullPath))
        {
            Logs.Add($"BAT не найден: {SelectedProfile.FullPath}");
            AddToRecentLogs("❌ BAT не найден");
            return false;
        }

        // ═══ v1.7.2 (ревью 3): новое поколение и снятие признака «остановлено пользователем».
        // Бюджет предохранителя сбрасывает ТОЛЬКО пользовательский запуск: если сбрасывать его
        // на каждом автоматическом старте, ограничитель перестаёт работать и цикл перезапусков
        // (issue #99) может продолжаться бесконечно. Барьерные проверки автоматических путей
        // выполняются до вызова этого метода и расходуют бюджет. ═══
        _protectionLifecycle.BeginStart();
        if (userInitiated)
        {
            _protectionLifecycle.ResetRestartLimiter();
            _winwsImmediateExitAttempts = 0;
        }

        if (IsZapret2Selected)
        {
            _ = StartZapret2Async();
            return true;
        }

        try
        {
            SyncCustomHostlist();
            ProfileBatLauncher.PrepareRuntime(EngineDir);

            if (ProfileBatLauncher.TryCreateLaunchPlan(SelectedProfile.FullPath, EngineDir, out var plan, out var parseError) && plan is not null)
            {
                StartWinwsDirect(plan);
                return true;
            }

            AddZapretLog($"⚠️ Прямой запуск winws.exe недоступен: {parseError}");
            AddZapretLog("⚠️ Использую совместимый запуск через BAT/cmd.exe.");
            StartViaBatFallback();
            return true;
        }
        catch (Exception ex)
        {
            Logs.Add($"Ошибка запуска: {ex.Message}");
            AddToRecentLogs("❌ Ошибка запуска");
            return false;
        }
    }

    /// <summary>
    /// Единственный путь автоматического запуска защиты (issue #99, ревью 2).
    ///
    /// Барьер жизненного цикла (поколение, Stop пользователя, завершение приложения) и
    /// предохранитель частоты проверяются НЕПОСРЕДСТВЕННО в UI-callback, а не только при
    /// планировании: между планированием и выполнением пользователь успевает нажать Stop.
    /// Сам запуск идёт на UI-потоке, поэтому Stop пользователя не может «проскочить» внутрь.
    /// </summary>
    /// <param name="generation">Поколение, в котором сценарий начался.</param>
    /// <param name="kind">Вид перезапуска: одиночный или пакетный (сканирование, Auto-Tune).</param>
    /// <param name="operation">Название операции для журнала.</param>
    /// <param name="useLimiter">false — для перезапусков, инициированных пользователем.</param>
    /// <param name="precondition">Дополнительное условие запуска (проверяется на UI-потоке).</param>
    /// <returns>true — защита запущена.</returns>
    private Task<bool> StartProtectionAutomaticallyAsync(
        long generation,
        ProtectionRestartKind kind,
        string operation,
        bool useLimiter = true,
        Func<bool>? precondition = null)
    {
        if (UiThreadOverride is not null)
        {
            // Хедлесс-тесты явно подменяют UI-переход; не маршалируем их в Application,
            // созданный параллельным тестом на другом потоке.
            return Task.FromResult(TryStartAutomatically(generation, kind, operation, useLimiter, precondition));
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            // Хедлесс-прогон (тесты, CLI): UI-потока нет, маршалировать некуда — выполняем здесь.
            return Task.FromResult(TryStartAutomatically(generation, kind, operation, useLimiter, precondition));
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return Task.FromResult(false);

        if (dispatcher.CheckAccess())
            return Task.FromResult(TryStartAutomatically(generation, kind, operation, useLimiter, precondition));

        // ═══ Ревью 3: ожидание UI-потока ограничено. Если диспетчер не обслуживается
        // (приложение завершается, поток занят длительной операцией), автозапуск отменяется
        // вместо бесконечного ожидания. ═══
        var dispatcherOperation = dispatcher.InvokeAsync(
            () => TryStartAutomatically(generation, kind, operation, useLimiter, precondition));

        return AwaitUiStartAsync(this, dispatcherOperation.Task, dispatcherOperation, operation);
    }

    /// <summary>
    /// Решение о запуске защиты: барьер жизненного цикла и предохранитель частоты.
    /// Выполняется на UI-потоке (или напрямую в хедлесс-режиме).
    /// </summary>
    private bool TryStartAutomatically(
        long generation,
        ProtectionRestartKind kind,
        string operation,
        bool useLimiter,
        Func<bool>? precondition)
    {
        // ═══ Ревью 4: сначала проверяем, нужен ли запуск вообще, и только потом расходуем бюджет
        // предохранителя — иначе ненужная попытка «съедала» один из пяти автоматических перезапусков. ═══
        if (IsRunning || (precondition is not null && !precondition()))
            return false;

        if (!_protectionLifecycle.TryBeginGuardedStart(
                generation, kind, Environment.TickCount64, useLimiter, out var refusalReason))
        {
            AddZapretLog($"⏹ Автозапуск защиты отменён ({operation}): {refusalReason}");
            AddToRecentLogs("⏹ Автозапуск защиты отменён");
            return false;
        }

        // ═══ Ревью 10: возвращаем ФАКТИЧЕСКИЙ результат запуска, а не только решение стража: иначе
        // автозапуск считался успешным, когда защита не поднималась (нет стратегии, нет BAT, ошибка). ═══
        return StartProtection(userInitiated: false);
    }

    /// <summary>Ограниченно ждёт выполнения автозапуска на UI-потоке.</summary>
    private static async Task<bool> AwaitUiStartAsync(
        MainViewModel viewModel,
        Task<bool> uiStart,
        System.Windows.Threading.DispatcherOperation uiStartOperation,
        string operation)
    {
        try
        {
            return await uiStart.WaitAsync(UiStartTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // ═══ Ревью 4: снимаем операцию с очереди диспетчера — иначе она выполнится позже,
            // когда UI-поток освободится (в том числе уже при завершении приложения). ═══
            try { uiStartOperation.Abort(); } catch (InvalidOperationException) { }

            viewModel.LastAutomaticStartRefusal = $"UI-поток не ответил за {UiStartTimeout.TotalSeconds:0} с";
            Debug.WriteLine($"Автозапуск защиты отменён ({operation}): UI-поток не ответил.");
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            viewModel.LastAutomaticStartRefusal = ex.Message;
            Debug.WriteLine($"Автозапуск защиты отменён ({operation}): {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Тестовый шов: имитирует автоматический перезапуск защиты (сбой winws.exe) через тот же путь,
    /// которым пользуется приложение, — вместе с расходом бюджета предохранителя.
    ///
    /// Решение принимается на текущем потоке: в тестах нет UI-диспетчера приложения, а ожидание
    /// чужого диспетчера делало бы проверку недетерминированной.
    /// </summary>
    internal Task<bool> StartProtectionAutomaticallyForTests() =>
        Task.FromResult(TryStartAutomatically(
            _protectionLifecycle.Generation,
            ProtectionRestartKind.Interactive,
            "тест: автоматический перезапуск",
            useLimiter: true,
            precondition: () => !IsRunning));

    /// <summary>
    /// Перезапуск защиты по смене выбранной стратегии (issue #99, ревью 1.7.2).
    /// Страж проверяет поколение, явный Stop пользователя и частоту перезапусков.
    /// </summary>
    private void RestartProtectionForSelectionChange()
    {
        // Метод вызывается из OnSelectedProfileChanged на UI-потоке, поэтому дополнительное
        // маршалирование не нужно: Stop и Start не могут быть разделены действием пользователя.
        if (!_protectionLifecycle.TryBeginGuardedStart(
                _protectionLifecycle.Generation,
                ProtectionRestartKind.Interactive,
                Environment.TickCount64,
                useLimiter: true,
                out var refusalReason))
        {
            Logs.Add($"⚠️ {refusalReason}");
            AddToRecentLogs("⚠️ Частые перезапуски защиты остановлены");
            return;
        }

        // StopProtection вызывает BeginStop и возвращает новое поколение. Старое поколение
        // инвалидировало бы отложенный запуск сразу после смены профиля (Codex P1, ревью 17).
        var restartGeneration = StopProtection(userInitiated: false);

        // ═══ Ревью 13: перед новым запуском дожидаемся завершения остановленного движка, иначе
        // старый процесс мог ещё держать WinDivert, когда поднимается новый. ═══
        _ = RestartAfterStopAsync(restartGeneration, "перезапуск после смены профиля");
    }

    /// <summary>
    /// Дожидается остановки защиты и запускает её заново ЧЕРЕЗ ЗАЩИЩЁННЫЙ путь: проверяются поколение
    /// (Stop пользователя или завершение приложения отменяют отложенный запуск), признак «остановлено
    /// пользователем»). Лимит для смены профиля уже учтён, ручное переключение режима его не расходует.
    /// </summary>
    private async Task RestartAfterStopAsync(long restartGeneration, string reason)
    {
        await AwaitPendingExitWaitsAsync().ConfigureAwait(true);

        if (restartGeneration != _protectionLifecycle.Generation)
        {
            Debug.WriteLine("Отложенный перезапуск защиты отменён: состояние изменилось (Stop пользователя или завершение).");
            return;
        }

        await StartProtectionAutomaticallyAsync(
            restartGeneration,
            ProtectionRestartKind.Interactive,
            reason,
            useLimiter: false).ConfigureAwait(true);
    }

    private void StartWinwsDirect(WinwsLaunchPlan plan)
    {
        var winws = ProfileBatLauncher.StartWinws(plan);
        _startedViaBatFallback = false;
        _trackedPids = new HashSet<uint> { (uint)winws.Id };

        StatusText = "Запущено";
        CurrentStrategy = SelectedProfile?.DisplayName ?? "—";
        RunningScriptName = SelectedProfile?.FileName ?? "—";
        _runStartedAt = DateTimeOffset.Now;
        _runningProcess = winws;
        PidText = SafePidText(winws);
        IsRunning = true;

        // ═══ v1.7.2 (issue #100): фиксируем время старта и читаем вывод winws.exe в журнал —
        // без этого причина мгновенного выхода движка оставалась неизвестной.
        _winwsStartedAt = DateTimeOffset.Now;
        _winwsOutputLines = 0;
        _ = PumpWinwsOutputAsync(winws);

        AddZapretLog($"Прямой запуск winws.exe: {RunningScriptName}");
        AddZapretLog($"winws.exe запущен как дочерний процесс FluxRoute, PID: {winws.Id}");
        AddToRecentLogs($"✅ Запущен (PID: {winws.Id})");

        // ═══ Ревью 13: задача прямого трекера сохраняется так же, как BAT-трекера, и ожидается при
        // завершении приложения — иначе прямой трекер мог продолжить recovery после Stop. ═══
        TrackWinwsTask(TrackDirectWinwsAsync(winws));

        RefreshDiagnostics();
        UpdateRuntimeInfo();
        TryStartOrchestratorIfEnabled();
    }

    private void StartViaBatFallback()
    {
        // ═══ v1.7.2 (ревью 2, блокер 2): профили Flowseal запускают winws.exe через
        // `start "…" /min`, то есть в отдельном окне консоли — вывод движка не попадает в наши
        // потоки. Запускаем переписанную копию профиля (start /B + подставленные пути), тогда
        // stdout/stderr winws.exe читаются как в прямом режиме. Если переписать не удалось,
        // работаем исходным профилем и честно пишем об этом в журнал.
        var captureFriendly = BatLaunchDiagnostics.TryCreateCaptureFriendlyBat(
            SelectedProfile!.FullPath, out var rewrite);
        _captureBatPath = captureFriendly ? rewrite.BatPath : null;

        if (captureFriendly)
        {
            AddZapretLog($"🎯 Перехват вывода движка включён ({rewrite.RewrittenStartCommands} команд запуска переведены на start /B).");
        }
        else
        {
            AddZapretLog($"⚠️ Вывод winws.exe не перехватывается: {rewrite.Reason}");
        }

        var psi = ProfileBatLauncher.CreateFallbackStartInfo(rewrite.BatPath, EngineDir);

        var cmdProcess = Process.Start(psi);
        if (cmdProcess is null)
        {
            AddZapretLog("Не удалось запустить процесс.");
            AddToRecentLogs("❌ Ошибка запуска");
            return;
        }

        _startedViaBatFallback = true;
        StatusText = "Запущено";
        CurrentStrategy = SelectedProfile.DisplayName;
        RunningScriptName = SelectedProfile.FileName;
        _runStartedAt = DateTimeOffset.Now;
        IsRunning = true;

        _winwsStartedAt = DateTimeOffset.Now;
        _winwsOutputLines = 0;
        _ = PumpWinwsOutputAsync(cmdProcess, "bat", "bat:err");

        AddZapretLog($"Запуск через BAT: {RunningScriptName}");
        AddToRecentLogs($"▶ Запуск: {RunningScriptName}");

        // ═══ Ревью 11: задача трекера сохраняется — при завершении приложения её отменяют и ждут,
        // чтобы поиск не продолжил работу (и не сбросил драйвер) после остановки защиты. ═══
        TrackWinwsTask(TrackWinwsAsync(cmdProcess));

        RefreshDiagnostics();
        UpdateRuntimeInfo();
        TryStartOrchestratorIfEnabled();
    }

    private async Task TrackDirectWinwsAsync(Process winws)
    {
        // ═══ Ревью 13–14: у прямого трекера собственный токен, который он передаёт в recovery. CTS
        // создаётся РОВНО ОДИН раз (раньше повторное создание отменяло уже опубликованный токен, и
        // разбор раннего выхода завершался, не начавшись), а общее изменяемое поле не используется. ═══
        _hideWindowsCts?.Cancel();
        _hideWindowsCts = new CancellationTokenSource();
        var ct = _hideWindowsCts.Token;

        try
        {
            // Даём процессу короткое время на запуск и обновляем дерево PID без WinEventHook.
            for (var i = 0; i < 20 && !ct.IsCancellationRequested; i++)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);

                try
                {
                    var pids = GetProcessTreePids((uint)winws.Id);
                    pids.Add((uint)winws.Id);
                    _trackedPids = pids;
                }
                catch
                {
                    // Процесс мог завершиться между проверками.
                }
            }

            await winws.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stop() was requested.
        }
        catch (ObjectDisposedException)
        {
            // Процесс уже был очищен при Stop().
        }
        catch (InvalidOperationException)
        {
            // Процесс мог завершиться/стать недоступным во время переключения стратегий.
        }

        if (!ct.IsCancellationRequested)
        {
            var (directExitCode, directExitError) = SafeExitCode(winws);
            var directReport = WinwsExitDiagnostics.Describe(
                directExitCode, directExitError, DateTimeOffset.Now - _winwsStartedAt);
            await RunOnUiThreadAsync(() =>
            {
                // За время ожидания диспетчера пользователь мог уже сменить профиль.
                if (ct.IsCancellationRequested || !ReferenceEquals(_runningProcess, winws)) return;
                if (!directReport.IsEarlyExit)
                    _winwsImmediateExitAttempts = 0;
                StatusText = "Не запущено";
                CurrentStrategy = "—";
                RunningScriptName = "—";
                PidText = "—";
                UptimeText = "—";
                _runStartedAt = null;
                _runningProcess = null;
                IsRunning = false;
                AddZapretLog(WinwsExitDiagnostics.ToLogMessage(directReport));
                AddToRecentLogs("⏹ Завершён");
            }).ConfigureAwait(false);

            // ═══ v1.7.2 (issue #100): мгновенный выход разбираем сразу — обычно это занятый
            // драйвер WinDivert, и без разбора пользователь видел только «Завершён».
            if (directReport.IsEarlyExit)
            {
                // ═══ Ревью 11–14: разбор получает ЛОКАЛЬНЫЙ токен этого трекера; новый запуск отменяет
                // его, поэтому отменённый сценарий не сбрасывает драйвер и не поднимает защиту заново. ═══
                await HandleImmediateWinwsExitAsync(allowDriverRetry: true, ct: ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Читает stdout/stderr запущенного процесса в журнал приложения (issue #100).
    /// Без этого сообщение движка о причине отказа (например, недоступный WinDivert) терялось.
    /// Одинаково работает и для прямого winws.exe, и для совместимого запуска через BAT.
    /// </summary>
    private async Task PumpWinwsOutputAsync(Process winws, string stdoutPrefix = "winws", string stderrPrefix = "winws:err")
    {
        try
        {
            await Task.WhenAll(
                    ReadWinwsStreamAsync(winws.StandardOutput, stdoutPrefix),
                    ReadWinwsStreamAsync(winws.StandardError, stderrPrefix))
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceInformation($"Чтение вывода winws.exe прервано: {ex.Message}");
        }
    }

    private async Task ReadWinwsStreamAsync(StreamReader reader, string prefix)
    {
        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return; // поток закрылся вместе с процессом
            }

            if (line is null)
                return;

            if (string.IsNullOrWhiteSpace(line))
                continue;

            var lineNumber = Interlocked.Increment(ref _winwsOutputLines);
            if (lineNumber <= WinwsOutputLineLimit)
            {
                await RunOnUiThreadAsync(() => AddZapretLog($"[{prefix}] {line}")).ConfigureAwait(false);
            }
            else if (lineNumber == WinwsOutputLineLimit + 1)
            {
                await RunOnUiThreadAsync(() =>
                    AddZapretLog($"[{prefix}] …вывод winws.exe далее не записывается (лимит {WinwsOutputLineLimit} строк)")).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Обрабатывает случай, когда winws.exe не удалось обнаружить после старта (в том числе когда он
    /// успел завершиться до опроса). Выполняет ту же диагностику, что и при мгновенном выходе:
    /// состояние драйвера WinDivert, при необходимости повторный запуск, понятное сообщение в журнале
    /// (issue #100, ревью 8).
    /// </summary>
    /// <param name="ct">
    /// Токен трекера: при Stop пользователя или новом запуске сценария разбор причины не выполняется
    /// (ревью 9) — иначе отменённый трекер мог бы сбросить общий драйвер WinDivert под новой защитой.
    /// </param>
    internal async Task HandleWinwsNotStartedAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return;

        try
        {
            var snapshot = await _winDivertInspector.QueryAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return;

            var report = WinwsExitDiagnostics.Describe(
                exitCode: null,
                error: "процесс не обнаружен после запуска (завершился до опроса)",
                uptime: TimeSpan.Zero);

            await RunOnUiThreadAsync(() =>
            {
                AddZapretLog("winws.exe не найден после запуска BAT.");
                AddZapretLog(WinwsExitDiagnostics.ToLogMessage(report));
                AddZapretLog($"Состояние драйвера WinDivert: {snapshot.Describe()}");
                AddToRecentLogs("❌ winws.exe не найден");
                StatusText = "Не запущено";
                IsRunning = false;
            }).ConfigureAwait(false);

            var advice = WinDivertPreflightPolicy.AdviseAfterImmediateExit(
                snapshot.State,
                markedForDeletion: snapshot.MarkedForDeletion,
                driverFileMissing: !DriverFilesPresent(),
                alreadyRetried: _winwsImmediateExitAttempts > 0);
            await RunOnUiThreadAsync(() => AddZapretLog(advice.Message)).ConfigureAwait(false);

            // Драйвер помечен на удаление или сбойный — без перезагрузки запуск не восстановить.
            if (!advice.RetryAfterDriverReset && !advice.RebootRequired)
                return;

            await HandleImmediateWinwsExitAsync(allowDriverRetry: advice.RetryAfterDriverReset, ct: ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Отмена (Stop пользователя или новый запуск) — молча выходим: диагностика не нужна (ревью 10).
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await RunOnUiThreadAsync(() =>
                AddZapretLog($"⚠️ Не удалось разобрать причину отсутствия winws.exe: {ex.Message}")).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Тестовый шов: имитирует неожиданное завершение движка (<c>IsRunning = false</c> без явного Stop
    /// пользователя) — так проверяются реальные автоматические перезапуски и расход бюджета (ревью 10).
    /// </summary>
    internal void SimulateEngineExitForTests() => StopProtection(userInitiated: false);

    /// <summary>
    /// Разбирает причину мгновенного выхода winws.exe: проверяет состояние службы драйвера WinDivert,
    /// при необходимости освобождает драйвер и повторяет запуск один раз, а если состояние без
    /// перезагрузки неисправимо — сообщает об этом прямо (issue #100).
    /// </summary>
    private async Task HandleImmediateWinwsExitAsync(bool allowDriverRetry, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return;

        try
        {
            var snapshot = await _winDivertInspector.QueryAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return;
            var driverFileMissing = !DriverFilesPresent();
            var alreadyRetried = _winwsImmediateExitAttempts >= 1;
            var advice = WinDivertPreflightPolicy.AdviseAfterImmediateExit(
                snapshot.State, snapshot.MarkedForDeletion, driverFileMissing, alreadyRetried);

            await RunOnUiThreadAsync(() =>
            {
                AddZapretLog($"🔎 Служба драйвера WinDivert: {snapshot.Describe()}");
                AddZapretLog($"⚠️ {advice.Message}");
                AddToRecentLogs("⚠️ Защита не запустилась");
            }).ConfigureAwait(false);

            // ═══ v1.7.2 (ревью #100): в режиме совместимого запуска через BAT процессом управляет
            // BAT, поэтому диагноз пишем, но повторный запуск не делаем — иначе профиль поднимется дважды.
            if (!advice.RetryAfterDriverReset || !allowDriverRetry)
                return;

            _winwsImmediateExitAttempts++;
            if (ct.IsCancellationRequested)
                return;

            var released = await _winDivertInspector.TryResetDriverAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return;
            if (!released)
            {
                await RunOnUiThreadAsync(() =>
                {
                    AddZapretLog("⚠️ Драйвер WinDivert не освободился. Остановите защиту, закройте другие программы "
                        + "обхода DPI (zapret/GoodbyeDPI) и попробуйте снова; если не помогает — нужна перезагрузка Windows.");
                    AddToRecentLogs("⚠️ Драйвер WinDivert занят");
                }).ConfigureAwait(false);
                return;
            }

            // Даём Windows завершить выгрузку драйвера и пробуем поднять защиту ещё раз.
            try
            {
                await Task.Delay(800, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // ═══ v1.7.2 (ревью 2): автоматический повтор — барьер и предохранитель проверяются
            // внутри UI-callback, поэтому Stop пользователя, нажатый за время ожидания, отменяет повтор.
            var driverGeneration = _protectionLifecycle.Generation;
            var retried = await StartProtectionAutomaticallyAsync(
                driverGeneration,
                ProtectionRestartKind.Interactive,
                "повтор после сброса драйвера").ConfigureAwait(false);

            if (retried)
                AddZapretLog("🔄 Драйвер освобождён — защита запущена повторно.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await RunOnUiThreadAsync(() =>
                AddZapretLog($"⚠️ Не удалось разобрать причину выхода winws.exe: {ex.Message}")).ConfigureAwait(false);
        }
    }

    /// <summary>Есть ли на месте файлы драйвера WinDivert (64-битный или 32-битный).</summary>
    private bool DriverFilesPresent() =>
        File.Exists(WinDivertSys64Path) || File.Exists(WinDivertSysPath);

    /// <summary>Время ожидания завершения своего процесса после Kill (в фоне, UI-поток не блокируется).</summary>
    private const int ProcessExitWaitMs = 3000;

    /// <summary>
    /// Сколько раз повторять остановку своих процессов, прежде чем завершить приложение с записью в
    /// журнал: защита от вечного ожидания при неубиваемом процессе (ревью 12).
    /// </summary>
    private const int MaxOwnedProcessStopAttempts = 3;

    /// <summary>
    /// Возвращает задачу ожидания завершения уже убитого процесса движка.
    ///
    /// ═══ Ревью 11: ожидание обязано быть awaitable и действительно дожидаться: пока процесс движка
    /// завершается, единственный экземпляр освобождать нельзя — иначе новая копия стартует при ещё
    /// работающем старом движке. Выполняется в фоне, чтобы не блокировать UI-поток (ревью 10). ═══
    /// </summary>
    private static Task<bool> WaitForExitAsync(int pid, int milliseconds) =>
        Task.Run(() =>
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                bool exited = process.WaitForExit(milliseconds);
                if (!exited)
                    Debug.WriteLine($"Процесс {pid} не завершился за {milliseconds} мс.");
                return exited;
            }
            catch (ArgumentException)
            {
                // Процесс уже завершился до того, как worker открыл его по PID.
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"Ожидание завершения процесса {pid} не выполнено: {ex.Message}");
                return false;
            }
        });

    /// <summary>
    /// Токен КОНКРЕТНОГО запуска: сохраняется трекером этого запуска и передаётся в разбор раннего
    /// выхода. Новый запуск отменяет предыдущий токен и заменяет поле, поэтому старый сценарий не может
    /// получить уже «новый» (не отменённый) токен и сбросить драйвер (ревью 12).
    /// </summary>
    private CancellationToken _launchDiagnosticToken = CancellationToken.None;

    /// <summary>Синхронизация доступа к списку задач трекеров.</summary>
    private readonly object _winwsTrackerSync = new();

    /// <summary>Запланированные фоновые ожидания завершения своих процессов (ревью 11).</summary>
    private readonly System.Collections.Concurrent.ConcurrentBag<Task> _pendingExitWaits = new();

    internal void TrackExitWait(Task wait) => _pendingExitWaits.Add(wait);

    /// <summary>
    /// Задачи отслеживания winws.exe (прямой запуск и BAT). Хранятся все: следующий запуск может
    /// перезаписать одну ссылку, но при завершении приложения дожидаемся КАЖДОЙ задачи (ревью 11–14).
    /// </summary>
    private readonly List<Task> _winwsTrackerTasks = [];

    private void TrackWinwsTask(Task trackerTask)
    {
        lock (_winwsTrackerSync)
        {
            _winwsTrackerTasks.RemoveAll(task => task.IsCompleted);
            _winwsTrackerTasks.Add(trackerTask);
        }
    }

    /// <summary>
    /// Планирует фоновое ожидание завершения процесса по PID: сам процесс открывается ВНУТРИ задачи,
    /// поэтому объект не используется после <c>Dispose</c> (ревью 11).
    /// </summary>
    private void ScheduleExitWait(int pid) =>
        TrackExitWait(Task.Run(() =>
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (!process.WaitForExit(ProcessExitWaitMs))
                    Debug.WriteLine($"Процесс {pid} не завершился за {ProcessExitWaitMs} мс.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"Ожидание завершения процесса {pid} не выполнено: {ex.Message}");
            }
        }));

    /// <summary>
    /// Останавливает поиск winws.exe (BAT-трекер) и дожидается его завершения: отменённый трекер не
    /// должен ни разбирать причину, ни сбрасывать драйвер после завершения приложения (ревью 11).
    /// </summary>
    internal async Task StopWinwsTrackingAsync()
    {
        try
        {
            _hideWindowsCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Трекер уже завершён.
        }

        Task[] trackers;
        lock (_winwsTrackerSync)
            trackers = _winwsTrackerTasks.ToArray();

        if (trackers.Length == 0)
            return;

        try
        {
            await Task.WhenAll(trackers).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Ожидаемое поведение при отмене.
        }
        catch (TimeoutException)
        {
            Debug.WriteLine("Поиск winws.exe не завершился за 5 секунд — продолжаем завершение приложения.");
        }
    }

    /// <summary>
    /// Дожидается завершения ВСЕХ запланированных ожиданий процессов — вызывается перед освобождением
    /// единственного экземпляра, чтобы новая копия не стартовала при ещё живом движке (ревью 11–12).
    /// </summary>
    internal async Task AwaitPendingExitWaitsAsync()
    {
        var pending = _pendingExitWaits.ToArray();
        if (pending.Length == 0)
            return;

        try
        {
            await Task.WhenAll(pending)
                .WaitAsync(TimeSpan.FromMilliseconds(ProcessExitWaitMs + 1000))
                .ConfigureAwait(true);
        }
        catch (TimeoutException)
        {
            Debug.WriteLine("Не все ожидания завершения процессов истекли вовремя.");
        }

        // ═══ Ревью 12: если после ожиданий свои процессы всё ещё живы, добиваем их повторно и
        // проверяем фактическое отсутствие — иначе блокировка могла бы освободиться при живом движке. ═══
        await EnsureOwnedProcessesStoppedAsync([]).ConfigureAwait(true);
    }

    /// <summary>
    /// Дожидается завершения процессов и, если что-то осталось, повторяет остановку с проверкой:
    /// освобождать единственный экземпляр можно только когда своих процессов защиты не осталось.
    /// Число попыток ограничено, чтобы завершение не превращалось в вечное ожидание (ревью 12).
    /// </summary>
    private async Task EnsureOwnedProcessesStoppedAsync(IReadOnlyCollection<Task<bool>> waits)
    {
        var currentWaits = waits;

        for (var attempt = 0; attempt < MaxOwnedProcessStopAttempts; attempt++)
        {
            if (currentWaits.Count > 0)
            {
                try
                {
                    bool[] exited = await Task.WhenAll(currentWaits)
                        .WaitAsync(TimeSpan.FromMilliseconds(ProcessExitWaitMs + 1000))
                        .ConfigureAwait(true);
                    if (exited.Any(result => !result))
                        Debug.WriteLine($"Попытка {attempt + 1}: ожидание сообщило, что процесс ещё жив.");
                }
                catch (TimeoutException)
                {
                    Debug.WriteLine($"Попытка {attempt + 1}: свои процессы защиты ещё не завершились.");
                }
            }

            var remaining = await Task.Run(CollectOwnedProtectionProcesses).ConfigureAwait(true);
            if (remaining.Count == 0)
                return;

            if (attempt == MaxOwnedProcessStopAttempts - 1)
                break;

            foreach (var process in remaining)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Debug.WriteLine($"Процесс защиты {process.Id} не удалось завершить повторно: {ex.Message}");
                }
            }

            currentWaits = remaining.Select(process => WaitForExitAsync(process.Id, ProcessExitWaitMs)).ToList();
            foreach (var process in remaining)
                process.Dispose();
        }

        var stillRunning = await Task.Run(() => CollectOwnedProtectionProcesses().Count).ConfigureAwait(true);
        if (stillRunning > 0)
        {
            // Единственный экземпляр НЕ освобождается: блокировку снимет ОС при завершении процесса,
            // поэтому новая копия не стартует при живом движке (ревью 13–15).
            var message = $"Свои процессы защиты не завершились за {MaxOwnedProcessStopAttempts} попыток "
                + $"({stillRunning} шт.) — единственный экземпляр не освобождается.";
            Debug.WriteLine(message);
            AddZapretLog($"⚠️ {message}");
        }
    }

    /// <summary>
    /// Принудительная остановка своих процессов защиты для аварийного пути (эскалация при зависшей
    /// остановке): выполняется синхронно и не ждёт результата — вызывается уже по истечении таймаута
    /// (ревью 13).
    /// </summary>
    internal void ForceStopProtectionForEmergencyExit()
    {
        foreach (var process in CollectOwnedProtectionProcesses())
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"Аварийная остановка процесса защиты {process.Id} не удалась: {ex.Message}");
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    /// <summary>Число попыток поиска winws.exe после старта BAT (по умолчанию 100 = ~10 секунд).</summary>
    internal int WinwsSearchAttempts { get; set; } = 100;

    /// <summary>Пауза между попытками поиска winws.exe, мс.</summary>
    internal int WinwsSearchIntervalMs { get; set; } = 100;

    /// <summary>
    /// Прогон РЕАЛЬНОГО пути поиска winws.exe (ревью 9): тест запускает процесс BAT и убеждается, что
    /// ветка «winws.exe не найден» действительно выполняет диагностику, а при отмене — не выполняет.
    /// </summary>
    internal Task TrackWinwsForTestsAsync(Process cmdProcess) => TrackWinwsAsync(cmdProcess);

    /// <summary>Отменяет текущий трекер (эквивалент Stop пользователя) — для тестов отмены.</summary>
    internal void CancelWinwsTrackingForTests() => _hideWindowsCts?.Cancel();

    private async Task TrackWinwsAsync(Process cmdProcess)
    {
        // ═══ Ревью 12: сначала отменяем токен предыдущего запуска, затем публикуем токен текущего —
        // разбор раннего выхода получает именно токен СВОЕГО запуска. ═══
        _hideWindowsCts?.Cancel();
        _hideWindowsCts = new CancellationTokenSource();
        var ct = _hideWindowsCts.Token;
        _launchDiagnosticToken = ct;
        Process? winws = null;

        try
        {
            for (var i = 0; i < WinwsSearchAttempts && !ct.IsCancellationRequested; i++)
            {
                try
                {
                    await Task.Delay(WinwsSearchIntervalMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Отмена (Stop пользователя или новый сценарий) — выходим из поиска без исключения.
                    break;
                }

                var rootPid = SafeHasExited(cmdProcess) ? 0 : (uint)cmdProcess.Id;
                var pids = rootPid > 0 ? GetProcessTreePids(rootPid) : new HashSet<uint>();

                // ═══ Ревью 3: отслеживаем только СВОЙ движок — процесс из дерева запущенного BAT
                // или winws.exe из каталога движка FluxRoute, а не любой winws в системе. ═══
                foreach (var owned in FindOwnedWinwsProcesses())
                {
                    pids.Add((uint)owned.Id);
                    _ownedWinwsProcesses[owned.Id] = owned;
                }

                _trackedPids = pids;

                if (winws is null)
                    winws = TakeOwnedWinwsProcess();

                if (winws is not null)
                    break;
            }

            // ═══ Ревью 9: если пользователь нажал Stop (или запустился новый сценарий) во время
            // поиска, трекер отменён и НЕ разбирает причину: иначе старый трекер мог бы сбросить
            // общий драйвер WinDivert уже под работающим новым экземпляром защиты. ═══
            if (ct.IsCancellationRequested)
                return;

            if (winws is null)
            {
                // ═══ Ревью 8: движок успел запуститься и завершиться до опроса (или не стартовал
                // вовсе). Раньше здесь был только текст «winws.exe не найден» без разбора причины —
                // теперь это тот же путь диагностики, что и при прямом запуске (issue #100). ═══
                await HandleWinwsNotStartedAsync(ct).ConfigureAwait(false);
                return;
            }

            await RunOnUiThreadAsync(() =>
            {
                if (ct.IsCancellationRequested) return;
                _trackedPids = new HashSet<uint>(_trackedPids) { (uint)winws.Id };
                _runningProcess = winws;
                PidText = SafePidText(winws);
                AddZapretLog($"winws.exe запущен, PID: {winws.Id}");
                AddToRecentLogs($"✅ Запущен (PID: {winws.Id})");
            }).ConfigureAwait(false);

            await winws.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stop() was requested.
        }
        catch (ObjectDisposedException)
        {
            // Процесс уже был очищен при Stop().
        }
        catch (InvalidOperationException)
        {
            // Процесс мог завершиться/стать недоступным во время переключения стратегий.
        }

        if (!ct.IsCancellationRequested)
        {
            var (batExitCode, batExitError) = winws is null ? ((int?)null, (string?)null) : SafeExitCode(winws);
            var batReport = WinwsExitDiagnostics.Describe(
                batExitCode, batExitError, DateTimeOffset.Now - _winwsStartedAt);

            await RunOnUiThreadAsync(() =>
            {
                if (ct.IsCancellationRequested) return;
                StatusText = "Не запущено";
                CurrentStrategy = "—";
                RunningScriptName = "—";
                PidText = "—";
                UptimeText = "—";
                _runStartedAt = null;
                _runningProcess = null;
                IsRunning = false;
                AddZapretLog(WinwsExitDiagnostics.ToLogMessage(batReport));
                AddToRecentLogs("⏹ Завершён");
            }).ConfigureAwait(false);

            // ═══ v1.7.2 (ревью #100): совместимый запуск через BAT получает ту же диагностику
            // раннего выхода, что и прямой: состояние драйвера WinDivert и понятное объяснение.
            if (batReport.IsEarlyExit)
            {
                // Локальный токен этого трекера, а не общее изменяемое поле (ревью 14).
                await HandleImmediateWinwsExitAsync(allowDriverRetry: false, ct: ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Остановка защиты с указанием источника.
    /// </summary>
    /// <param name="userInitiated">
    /// true — кнопка/трей/выход: автоматические перезапуски после такой остановки запрещены;
    /// false — служебная остановка внутри перезапуска, отложенный запуск того же сценария возможен.
    /// </param>
    /// <returns>Поколение жизненного цикла после остановки — его проверяет отложенный запуск.</returns>
    private long StopProtection(bool userInitiated)
    {
        var generation = _protectionLifecycle.BeginStop(userInitiated);

        if (IsZapret2Selected)
        {
            _ = StopZapret2Async();
            return generation;
        }

        _hideWindowsCts?.Cancel();

        var pidsToKill = new HashSet<uint>(_trackedPids);

        if (_runningProcess is not null && !SafeHasExited(_runningProcess))
        {
            try
            {
                pidsToKill.UnionWith(GetProcessTreePids((uint)_runningProcess.Id));
            }
            catch
            {
                // ignored
            }
        }

        // ═══ Ревью 3: в BAT-режиме добавляем только СВОИ winws.exe (из каталога движка FluxRoute
        // либо уже отслеживаемые), чтобы не завершить движок другого приложения. ═══
        if (_startedViaBatFallback)
        {
            foreach (var owned in FindOwnedWinwsProcesses())
            {
                pidsToKill.Add((uint)owned.Id);
                owned.Dispose();
            }

            foreach (var tracked in _ownedWinwsProcesses)
                pidsToKill.Add((uint)tracked.Key);
        }

        if (pidsToKill.Count == 0)
        {
            AddZapretLog("Нет запущенного процесса.");
            AddToRecentLogs("⏹ Нет активного процесса");
            StatusText = "Не запущено";
            IsRunning = false;
            return generation;
        }

        var killed = 0;
        foreach (var pid in pidsToKill)
        {
            try
            {
                using var p = Process.GetProcessById((int)pid);
                p.Kill(entireProcessTree: true);

                // ═══ Ревью 10–11: ожидание освобождения файлов движка не блокирует UI-поток и не
                // использует объект после Dispose — задача запоминается и ожидается при завершении
                // приложения до освобождения единственного экземпляра. ═══
                ScheduleExitWait((int)pid);
                killed++;
            }
            catch
            {
                // ignored
            }
        }

        AddZapretLog($"Остановлено процессов: {killed} ({RunningScriptName})");
        AddToRecentLogs($"⏹ Остановлено: {RunningScriptName}");

        _trackedPids = [];
        _runningProcess = null;
        _startedViaBatFallback = false;
        ReleaseOwnedWinwsProcesses();
        CleanupCaptureBat();

        StatusText = "Остановлено";
        CurrentStrategy = "—";
        RunningScriptName = "—";
        PidText = "—";
        UptimeText = "—";
        IsRunning = false;
        _runStartedAt = null;

        // Останавливаем сервисы оркестратора вместе с Zapret (флаг OrchestratorEnabled не меняем).
        if (!_suppressOrchestratorStop)
            StopOrchestratorServices();

        RefreshDiagnostics();
        UpdateRuntimeInfo();
        return generation;
    }

    /// <summary>
    /// Завершает ТОЛЬКО процессы защиты FluxRoute: отслеживаемые PID и winws.exe, запущенный из
    /// каталога движка приложения (ревью 3). Глобальное завершение чужих <c>winws.exe</c> не используется,
    /// чтобы не убить движок другого приложения.
    /// </summary>
    /// <summary>
    /// Останавливает свои процессы защиты и ДОЖИДАЕТСЯ их завершения (ревью 10–11).
    ///
    /// Убийство и ожидание выполняются в фоне (UI-поток не блокируется), а состояние модели —
    /// <c>IsRunning</c>, <c>StatusText</c>, ссылки на процессы — меняется только на UI-потоке:
    /// изменения из фонового потока нарушали бы потокобезопасность WPF (ревью 11).
    /// </summary>
    internal async Task KillOwnedProtectionProcessesAsync()
    {
        var processes = await Task.Run(CollectOwnedProtectionProcesses).ConfigureAwait(true);
        var killed = processes.Count;
        var waits = new List<Task<bool>>(processes.Count);

        foreach (var process in processes)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                waits.Add(WaitForExitAsync(process.Id, ProcessExitWaitMs));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"Процесс защиты {process.Id} не остановлен: {ex.Message}");
            }
        }

        // ═══ Ожидание завершения ВСЕХ своих процессов — до освобождения единственного экземпляра.
        // Ревью 12: по истечении срока ожидание не «сдаётся» — оставшиеся процессы добиваются повторно
        // с проверкой, что своих процессов не осталось (число попыток ограничено). ═══
        await EnsureOwnedProcessesStoppedAsync(waits).ConfigureAwait(true);

        foreach (var process in processes)
            process.Dispose();

        killed += await Task.Run(() =>
            OwnedProcessPolicy.KillOwned(EngineBinDir, onProgress: message => AddZapretLog(message))).ConfigureAwait(true);

        // Ожидания, запланированные при обычной остановке защиты, тоже должны завершиться.
        await AwaitPendingExitWaitsAsync().ConfigureAwait(true);

        // Состояние модели — только на UI-потоке.
        await RunOnUiThreadAsync(() => ApplyProtectionStoppedState(killed)).ConfigureAwait(true);
    }

    /// <summary>
    /// Собирает процессы защиты FluxRoute: отслеживаемые PID (только свои) и winws.exe из каталога
    /// движка. Выполняется в фоне и не меняет состояние модели (ревью 11).
    /// </summary>
    private List<Process> CollectOwnedProtectionProcesses()
    {
        var processes = new List<Process>();

        foreach (var pid in new HashSet<uint>(_trackedPids))
        {
            try
            {
                var process = Process.GetProcessById((int)pid);
                if (!IsOwnedProtectionProcess(process))
                {
                    process.Dispose();
                    continue;
                }

                processes.Add(process);
            }
            catch
            {
                // Процесс уже завершился или недоступен.
            }
        }

        foreach (var candidate in FindOwnedWinwsProcesses())
            processes.Add(candidate);

        return processes;
    }

    /// <summary>
    /// Синхронная остановка своих процессов (тесты и вызовы вне async-контекста): решения принимаются
    /// по тем же процессам, что и в асинхронном пути, и ожидание завершения действительно выполняется.
    /// </summary>
    internal void KillOwnedProtectionProcesses()
    {
        var processes = CollectOwnedProtectionProcesses();
        var killed = processes.Count;

        foreach (var process in processes)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Процесс уже завершился или недоступен.
            }
        }

        foreach (var process in processes)
        {
            try { process.WaitForExit(ProcessExitWaitMs); } catch { }
            process.Dispose();
        }

        killed += OwnedProcessPolicy.KillOwned(EngineBinDir, onProgress: message => AddZapretLog(message));
        ApplyProtectionStoppedState(killed);
    }

    /// <summary>Приводит состояние модели к «защита остановлена» — вызывается на UI-потоке (ревью 11).</summary>
    private void ApplyProtectionStoppedState(int killed)
    {
        if (killed > 0)
            AddZapretLog($"Остановлено своих процессов защиты: {killed}");

        _runningProcess = null;
        _trackedPids = [];
        _startedViaBatFallback = false;
        ReleaseOwnedWinwsProcesses();
        CleanupCaptureBat();
        StatusText = "Остановлено";
        IsRunning = false;
    }
    /// <summary>Освобождает ссылки на отслеживаемые процессы winws.exe.</summary>
    private void ReleaseOwnedWinwsProcesses()
    {
        foreach (var tracked in _ownedWinwsProcesses.Values)
        {
            try { tracked.Dispose(); } catch { }
        }

        _ownedWinwsProcesses.Clear();
    }

    /// <summary>Относится ли процесс к защите FluxRoute: он запущен из каталога движка приложения.</summary>
    internal bool IsOwnedProtectionProcess(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);

        // ═══ Ревью 4: вместо MainModule (обращение к модулям чужого процесса может блокироваться)
        // путь берём через QueryFullProcessImageName, а границу каталога проверяет общая политика. ═══
        var path = ProcessPathResolver.Resolve(process.Id);
        return OwnedProcessPolicy.IsInsideDirectory(path, EngineBinDir);
    }

    /// <summary>Находит winws.exe, принадлежащие FluxRoute (по пути исполняемого файла).</summary>
    private IEnumerable<Process> FindOwnedWinwsProcesses()
    {
        List<Process> owned = [];
        foreach (var info in OwnedProcessPolicy.EnumerateOwned(EngineBinDir))
        {
            try
            {
                owned.Add(Process.GetProcessById(info.Pid));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Процесс уже завершился — пропускаем.
            }
        }

        return owned;
    }

    /// <summary>Удаляет временную копию профиля, созданную для перехвата вывода движка.</summary>
    private void CleanupCaptureBat()
    {
        var captureBat = _captureBatPath;
        _captureBatPath = null;
        if (string.IsNullOrWhiteSpace(captureBat))
            return;

        try
        {
            if (File.Exists(captureBat))
                File.Delete(captureBat);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Временный файл лежит в %TEMP% и будет очищен системой.
            Trace.TraceInformation($"Не удалось удалить временный BAT перехвата: {ex.Message}");
        }
    }

    private static HashSet<uint> GetProcessTreePids(uint rootPid)
    {
        var pids = new HashSet<uint> { rootPid };
        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == INVALID_HANDLE_VALUE || snapshot == IntPtr.Zero)
            return pids;

        try
        {
            var entries = new List<(uint pid, uint parentPid)>();
            var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };

            if (Process32First(snapshot, ref entry))
            {
                do
                {
                    entries.Add((entry.th32ProcessID, entry.th32ParentProcessID));
                }
                while (Process32Next(snapshot, ref entry));
            }

            var queue = new Queue<uint>();
            queue.Enqueue(rootPid);

            while (queue.Count > 0)
            {
                var parent = queue.Dequeue();
                foreach (var (pid, parentPid) in entries)
                {
                    if (parentPid == parent && pids.Add(pid))
                        queue.Enqueue(pid);
                }
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return pids;
    }

    /// <summary>
    /// Код выхода процесса. Раньше причина недоступности кода терялась — в журнале оставалось
    /// «код выхода: неизвестен», и разобрать сбой не получалось (issue #100).
    /// </summary>
    private static (int? Code, string? Error) SafeExitCode(Process process)
    {
        try
        {
            return (process.ExitCode, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (null, ex.Message);
        }
    }



    private static bool SafeHasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch
        {
            return true;
        }
    }

    private static string SafePidText(Process process)
    {
        try
        {
            return process.Id.ToString();
        }
        catch
        {
            return "—";
        }
    }

    private async Task RunOnUiThreadAsync(Action action)
    {
        // ═══ Ревью 8: тестовый шов — детерминированное выполнение без зависимости от чужого
        // Application в параллельном прогоне. ═══
        if (UiThreadOverride is not null)
        {
            await UiThreadOverride(action).ConfigureAwait(false);
            return;
        }

        var app = Application.Current;
        if (app is null)
        {
            // ═══ Ревью 8: без UI-потока (тесты, CLI) выполняем действие на текущем потоке —
            // иначе журнал и состояние молча теряли бы сообщения (диагностика #100 тому пример). ═══
            action();
            return;
        }

        if (app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished)
            return;

        if (app.Dispatcher.CheckAccess())
        {
            action();
            return;
        }

        // ═══ Ревью 8: ожидание UI-потока ограничено. Если диспетчер не обслуживается (приложение
        // завершается или поток занят длительной операцией), не залипаем навсегда — журнал важнее
        // обновления конкретной строки. ═══
        try
        {
            await app.Dispatcher.InvokeAsync(action).Task.WaitAsync(UiThreadTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Debug.WriteLine("RunOnUiThreadAsync: UI-поток не ответил за отведённое время.");
        }
    }

    /// <summary>Предельное ожидание UI-потока для служебных обновлений журнала и состояния.</summary>
    private static readonly TimeSpan UiThreadTimeout = TimeSpan.FromSeconds(5);
}
