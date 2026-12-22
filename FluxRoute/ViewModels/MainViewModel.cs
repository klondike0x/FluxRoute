using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluxRoute.AI.Services;
using FluxRoute.Core.Models;
using FluxRoute.Core.Services;
using FluxRoute.Services;
using FluxRoute.Updater.Services;
using FluxRoute.Views;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;
using Application = System.Windows.Application;

namespace FluxRoute.ViewModels;

public partial class MainViewModel : ObservableObject
{
    public bool IsApplicationShutdownRequested { get; private set; }

    /// <summary>
    /// Запрос программного завершения приложения (обновление, подтверждённый выход). Перед выходом
    /// сохраняем незаписанные правки хостлистов: путь обновления завершает приложение в обход
    /// подтверждения закрытия, поэтому буфер редактора пропадал молча
    /// (Codex P2, ревью pullrequestreview-5191769205).
    ///
    /// Возвращает итог сохранения, чтобы вызывающий сообщил пользователю, уцелели ли правки
    /// (Codex P2, ревью pullrequestreview-5191807645 и pullrequestreview-5191837234).
    /// </summary>
    /// <summary>
    /// Синхронная точка входа для обработчиков событий: запускает асинхронное завершение и не
    /// блокирует вызывающий поток.
    /// </summary>
    public void RequestApplicationShutdown() => _ = RequestApplicationShutdownAsync();

    /// <summary>
    /// Сохраняет незаписанные правки хостлистов и инициирует завершение приложения.
    /// Все обращения к UI-потоку асинхронные и ограниченные по времени (AGENTS 02-ASYNC, ревью 8).
    /// </summary>
    public async Task<HostlistPendingEditsResult> RequestApplicationShutdownAsync()
    {
        var outcome = await SaveHostlistEditsBeforeShutdownAsync().ConfigureAwait(true);

        switch (outcome)
        {
            case HostlistPendingEditsResult.PreservedToRecovery:
                AddToRecentLogs("⚠️ Правки хостлистов не записаны — копия в каталоге восстановления (см. журнал)");
                break;
            case HostlistPendingEditsResult.NotPreserved:
                AddToRecentLogs("⚠️ Правки хостлистов сохранить не удалось — ни в файл, ни в копию");
                ShowPendingEditsLossWarning();
                break;
        }

        IsApplicationShutdownRequested = true;

        // ═══ Ревью 5–6: единственная точка входа для всех путей завершения (кнопка, трей, обновление
        // приложения). Завершение — ОДНА разделяемая операция: любой вызывающий ждёт её же,
        // поэтому «draining TG-прокси → остановка хоста → освобождение экземпляра» не может быть
        // обойдён параллельным вызовом. ═══
        _ = EnsureShutdownStartedAsync();
        return outcome;
    }

    /// <summary>
    /// Возвращает общую операцию завершения, создавая её при первом вызове. Повторные вызовы из
    /// любого потока и любого пути получают ту же задачу — гонки «второй путь увидел null и остановил
    /// хост раньше draining» больше нет (ревью 6).
    /// </summary>
    public Task EnsureShutdownStartedAsync()
    {
        lock (_shutdownSync)
        {
            return _shutdownTask ??= RunShutdownOnUiThreadAsync();
        }
    }

    /// <summary>Запускает завершение (совместимая точка входа для обработчиков событий).</summary>
    public void BeginShutdownSequence() => _ = EnsureShutdownStartedAsync();

    /// <summary>
    /// Выполняет последовательность завершения на UI-потоке: состояние ViewModel меняется там же,
    /// где и обычно, поэтому нет обновления привязанных свойств из чужого потока.
    /// </summary>
    private async Task RunShutdownOnUiThreadAsync()
    {
        // ═══ Ревью 8: тестовый шов — детерминированное завершение без чужого Application. ═══
        if (UiThreadOverride is not null)
        {
            await ShutdownApplicationAsync().ConfigureAwait(false);
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            await ShutdownApplicationAsync().ConfigureAwait(false);
            return;
        }

        // ═══ Ревью 8: ожидание UI-потока ограничено: если диспетчер не обслуживается (приложение
        // уже закрывается или поток занят), завершение продолжается вне UI-потока — но обязательно
        // выполняется целиком, иначе сервисы остались бы неостановленными. ═══
        var uiOperation = dispatcher.InvokeAsync(ShutdownApplicationAsync);

        await AwaitShutdownOperationOrFallbackAsync(
            uiOperation,
            UiThreadTimeout,
            () =>
            {
                Debug.WriteLine("Завершение приложения: UI-поток не ответил, продолжаем вне UI-потока.");
                return ShutdownApplicationAsync();
            }).ConfigureAwait(false);
    }

    /// <summary>
    /// При таймауте запускает запасное завершение только если callback диспетчера отменён до старта.
    /// Если callback уже вернул внутреннюю задачу, ждёт её вместо запуска второй последовательности.
    /// </summary>
    internal static async Task AwaitShutdownOperationOrFallbackAsync(
        DispatcherOperation<Task> uiOperation,
        TimeSpan timeout,
        Func<Task> fallback)
    {
        Task shutdownTask = uiOperation.Task.Unwrap();
        try
        {
            await shutdownTask.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Abort возвращает true, только если callback ещё не выполнялся и снят с очереди.
            // Если он уже стартовал, выполняется ровно его внутренняя задача завершения.
            bool wasAborted = uiOperation.Abort()
                || uiOperation.Status == DispatcherOperationStatus.Aborted;
            if (wasAborted)
                await fallback().ConfigureAwait(false);
            else
                await shutdownTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (uiOperation.Status == DispatcherOperationStatus.Aborted)
        {
            // При закрытии WPF очередь диспетчера может отменить callback без ожидания timeout.
            // В этом случае внутренняя последовательность вообще не стартовала — запускаем её
            // на foreground emergency runner вместо того, чтобы потерять cleanup.
            await fallback().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// ЕДИНАЯ последовательность завершения приложения (ревью 10). Используется всеми путями:
    /// закрытие окна, меню/трей, путь обновления и аварийный <c>OnExit</c>. Порядок:
    /// <list type="number">
    /// <item>запрет новых запусков защиты и отмена фоновых операций VM (оркестраторы, таймеры, трекер BAT);</item>
    /// <item>остановка собственных процессов защиты (<c>winws.exe</c>) — иначе новая копия могла бы
    /// запуститься, пока движок старой ещё работает;</item>
    /// <item>draining TG-прокси;</item>
    /// <item>остановка хоста (внутри отменяется восстановление DoH);</item>
    /// <item><b>освобождение единственного экземпляра — последним шагом</b>;</item>
    /// <item>закрытие приложения на UI-потоке.</item>
    /// </list>
    /// </summary>
    /// <summary>
    /// Фактический состав шагов завершения (в порядке выполнения). Используется координатором и
    /// проверяется тестами: тесты работают с ЭТИМ списком, а не с собственной копией (ревью 12).
    /// </summary>
    internal List<(string Name, Func<Task> Step)> BuildShutdownSteps() =>
    [
        ("остановка поиска winws.exe", StopWinwsTrackingAsync),
        ("остановка защиты", KillOwnedProtectionProcessesAsync),
        ("остановка zapret2", StopZapret2ForShutdownAsync),
        ("draining TG-прокси", StopTgProxyOnExitAsync),
        ("остановка хоста", App.PrepareShutdownAsync),
        ("ожидание завершения процессов движка", AwaitPendingExitWaitsAsync)
    ];

    /// <summary>
    /// Остались ли свои процессы защиты. Проверяется перед освобождением единственного экземпляра:
    /// пока процесс движка жив, блокировка не снимается (ревью 13).
    /// </summary>
    internal bool HasOwnedProtectionProcesses =>
        CollectOwnedProtectionProcesses().Count > 0 || IsZapret2Running;

    /// <summary>Имена шагов завершения в порядке выполнения — для тестов production-последовательности.</summary>
    internal IReadOnlyList<string> ShutdownStepNames => BuildShutdownSteps().Select(step => step.Name).ToList();

    private async Task ShutdownApplicationAsync()
    {
        Interlocked.Increment(ref _shutdownSequenceRuns);

        // 0. Больше не запускаем защиту и отменяем фоновые операции этой модели представления.
        try
        {
            Cleanup();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"Ошибка очистки ресурсов при выходе: {ex.Message}");
        }

        // ═══ Ревью 11: порядок шагов задаёт ApplicationShutdownCoordinator — тот же компонент, что
        // покрыт тестами. Освобождение единственного экземпляра выполняет координатор ПОСЛЕДНИМ. ═══
        var coordinator = new Core.Helpers.ApplicationShutdownCoordinator(
            BuildShutdownSteps(),
            App.ReleaseSingleInstanceForShutdown,
            ex => Debug.WriteLine($"Шаг завершения приложения: {ex.Message}"),
            releasePrecondition: () => !HasOwnedProtectionProcesses);

        await coordinator.RunAsync().ConfigureAwait(true);

        // ═══ Ревью 8: Shutdown() вправе вызывать только UI-поток приложения. Если последовательность
        // выполнялась вне его (UI-поток не ответил, хедлесс-режим), закрытие планируется на диспетчере
        // приложения, а ошибки не ломают завершение. ═══
        try
        {
            var app = Application.Current;
            if (app is null)
                return;

            if (app.Dispatcher.CheckAccess())
                app.Shutdown();
            else
                _ = app.Dispatcher.InvokeAsync(app.Shutdown);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"Закрытие приложения не выполнено: {ex.Message}");
        }
    }

    private readonly object _shutdownSync = new();
    private Task? _shutdownTask;
    private int _shutdownSequenceRuns;

    /// <summary>Сколько раз реально выполнялась последовательность завершения (для тестов).</summary>
    internal int ShutdownSequenceRuns => Volatile.Read(ref _shutdownSequenceRuns);

    /// <summary>
    /// Сохраняет незаписанные правки хостлистов перед программным завершением. Путь обновления может
    /// вызвать нас с пула потоков, а сохранение меняет привязанное к интерфейсу состояние
    /// (редактор, журнал), поэтому в этом случае сохраняем на диспетчере
    /// (Codex P2, ревью pullrequestreview-5191769205). Возвращает итог сохранения
    /// (Codex P2, ревью pullrequestreview-5191807645 и pullrequestreview-5191837234).
    /// </summary>
    private async Task<HostlistPendingEditsResult> SaveHostlistEditsBeforeShutdownAsync()
    {
        // ═══ Ревью 8: раньше здесь был БЛОКИРУЮЩИЙ dispatcher.Invoke — при неотвечающем UI-потоке
        // завершение приложения залипало навсегда. Теперь ожидание ограничено, а при недоступном
        // диспетчере (тесты, CLI, завершение) сохранение выполняется на текущем потоке. ═══
        if (UiThreadOverride is not null
            || Application.Current?.Dispatcher is not { } dispatcher
            || dispatcher.CheckAccess()
            || dispatcher.HasShutdownStarted
            || dispatcher.HasShutdownFinished)
        {
            return Hostlists.SavePendingEdits();
        }

        DispatcherOperation<HostlistPendingEditsResult> saveOperation =
            dispatcher.InvokeAsync(() => Hostlists.SavePendingEdits());
        try
        {
            return await saveOperation.Task
                .WaitAsync(UiThreadTimeout)
                .ConfigureAwait(true);
        }
        catch (TimeoutException)
        {
            // Если callback ещё в очереди, снимаем его. Если уже выполняется, не запускаем
            // параллельное сохранение из worker-потока: SavePendingEdits меняет WPF-bound state.
            bool wasAborted = saveOperation.Abort()
                || saveOperation.Status == DispatcherOperationStatus.Aborted;
            Debug.WriteLine(wasAborted
                ? "Сохранение правок хостлистов: UI-поток не ответил — queued save отменён."
                : "Сохранение правок хостлистов: UI-поток не ответил — save уже выполняется, fallback пропущен.");
            return HostlistPendingEditsResult.NotPreserved;
        }
    }

    /// <summary>
    /// Сообщает о потере буфера перед программным завершением, не блокируя вызывающий поток.
    /// Логи в память уже не успеют увидеть пользователь или редактор — приложение закрывается.
    /// </summary>
    private void ShowPendingEditsLossWarning()
    {
        const string title = "⚠️ Правки хостлистов потеряны";
        const string message =
            "Не удалось сохранить правки ни в исходный файл, ни в копию восстановления.\n\n" +
            "Содержимое редактора будет потеряно после закрытия приложения.";

        if (UiThreadOverride is not null)
            return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        void ShowDialog() => CustomDialog.Show(title, message, "Понятно", string.Empty, isDanger: true);

        if (dispatcher.CheckAccess())
            ShowDialog();
        else
            _ = dispatcher.InvokeAsync(ShowDialog);   // без блокировки вызывающего потока (ревью 8)
    }

    // ── Коллекции ──
    public ObservableCollection<string> Logs { get; } = new();
    public ObservableCollection<ProfileItem> Profiles { get; } = new();
    private FileSystemWatcher? _profileWatcher;
    private DispatcherTimer? _profileRefreshTimer;
    private bool _isCleaningUp;
    public ObservableCollection<string> OrchestratorLogs { get; } = new();
    public ObservableCollection<ProfileScore> ProfileScores { get; } = new();
    public ObservableCollection<AiStrategyRowVm> AiStrategyRows { get; } = new();
    public int AiStrategyRowCount => AiStrategyRows.Count;
    public ObservableCollection<string> RecentLogs { get; } = new();
    public ObservableCollection<string> UpdateLogs => Updates.UpdateLogs;
    public ObservableCollection<string> ServiceLogs => Service.ServiceLogs;

    /// <summary>
    /// Журнал движка zapret/winws и драйвера WinDivert (issue #101).
    /// Раньше эти строки попадали в общую коллекцию и подписывались категорией «ИИ».
    /// </summary>
    public ObservableCollection<string> ZapretLogs { get; } = new();

    /// <summary>
    /// Тестовый шов: подменяет переход в UI-поток. В тестах позволяет проверять журнал и состояние
    /// детерминированно, не завися от чужого <c>Application</c> (ревью 8).
    /// </summary>
    internal Func<Action, Task>? UiThreadOverride { get; set; }

    /// <summary>Пишет строку в журнал движка zapret (с переходом в UI-поток).</summary>
    private void AddZapretLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        if (UiThreadOverride is not null)
        {
            AddZapretLogCore(message);
            return;
        }

        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => AddZapretLogCore(message));
            return;
        }

        AddZapretLogCore(message);
    }

    private void AddZapretLogCore(string message)
    {
        ZapretLogs.Add(message);
        while (ZapretLogs.Count > MaxLogEntries)
            ZapretLogs.RemoveAt(0);
    }
    // Коллекции для менеджера доменов (UI)

    // ── Пресеты конфигурации ──
    public ObservableCollection<ConfigPreset> Presets { get; } = new();
    public ObservableCollection<string> RunningProcesses { get; } = new();

    // ── Менеджер доменов ──
    [ObservableProperty] private string selectedTabMode = "Domains";
    [ObservableProperty] private string newSiteInput = "";
    public ObservableCollection<string> CustomTargetDomains { get; } = new();
    public ObservableCollection<string> CustomExcludeDomains { get; } = new();

    /// <summary>
    /// Вклады пользовательских hostlist-файлов в общий набор исключений: <c>list-exclude-user.txt</c>
    /// (он же вкладка «Домены») и помеченные строки «!domain» в <c>list-general-user.txt</c>.
    /// Держим их раздельно, чтобы сохранение одного файла не затирало вклад другого
    /// (Codex P2, ревью #76).
    /// </summary>
    private readonly UserHostlistExclusionSet _hostlistExclusions = new();
    [ObservableProperty] private string newPresetName = "";
    [ObservableProperty] private string newPresetTrigger = "";

    private bool _processPickerOpen;
    public bool ProcessPickerOpen
    {
        get => _processPickerOpen;
        set => SetProperty(ref _processPickerOpen, value);
    }

    [RelayCommand]
    private void OpenProcessPicker()
    {
        RunningProcesses.Clear();
        var procs = System.Diagnostics.Process.GetProcesses()
            .Select(p => { try { return p.ProcessName + ".exe"; } catch { return null; } })
            .Where(n => n is not null)
            .Distinct()
            .OrderBy(n => n)
            .ToList();
        foreach (var p in procs!)
            RunningProcesses.Add(p!);
        ProcessPickerOpen = true;
    }

    [RelayCommand]
    private void PickProcess(string processName)
    {
        NewPresetTrigger = processName;
        ProcessPickerOpen = false;
    }

    [RelayCommand]
    private void SavePresetFromCurrent()
    {
        var name = NewPresetName.Trim();
        if (string.IsNullOrEmpty(name)) name = $"Пресет {Presets.Count + 1}";
        var preset = new ConfigPreset
        {
            Name = name,
            ProfileFileName = SelectedProfile?.FileName,
            GameFilterEnabled = Service.GameFilterEnabled,
            GameFilterProtocol = Service.GameFilterProtocol,
            IpSetMode = Service.IpSetMode,
            TriggerProcess = NewPresetTrigger.Trim()
        };
        Presets.Add(preset);
        NewPresetName = "";
        NewPresetTrigger = "";
        SaveSettings();
        AddToRecentLogs($"✅ Пресет «{preset.Name}» сохранён");
    }

    [RelayCommand]
    private async Task ApplyPreset(ConfigPreset preset)
    {
        AddToRecentLogs($"⚙️ Применяем пресет «{preset.Name}»...");

        // 1. Переключить стратегию
        if (!string.IsNullOrEmpty(preset.ProfileFileName))
        {
            var profile = Profiles.FirstOrDefault(p => p.FileName == preset.ProfileFileName);
            if (profile is not null && profile != SelectedProfile)
            {
                _suppressProfileWarning = true;
                SelectedProfile = profile;
                _suppressProfileWarning = false;
            }
        }

        // 2. Применить GameFilter + IPSet через сервис
        Service.ApplyPresetState(preset.GameFilterEnabled, preset.GameFilterProtocol, preset.IpSetMode);

        // 3. Перезапустить защиту
        if (IsRunning)
        {
            // ═══ v1.7.2 (ревью 2): пресет применяет пользователь, поэтому бюджет предохранителя
            // не расходуется, но барьер жизненного цикла проверяется внутри UI-callback:
            // если за время задержки нажат Stop, защита не поднимется.
            var presetGeneration = StopProtection(userInitiated: false);
            await Task.Delay(1200).ConfigureAwait(false);

            await StartProtectionAutomaticallyAsync(
                presetGeneration,
                ProtectionRestartKind.Interactive,
                "применение пресета",
                useLimiter: false).ConfigureAwait(true);
        }

        AddToRecentLogs($"✅ Пресет «{preset.Name}» применён");
    }

    [RelayCommand]
    private void RemovePreset(ConfigPreset preset)
    {
        Presets.Remove(preset);
        SaveSettings();
    }

    // ── Команды менеджера доменов ──

    /// <summary>
    /// Нормализует ввод домена: убирает пробелы, протоколы, www., завершающий слеш.
    /// </summary>
    private string NormalizeDomainInput(string input)
    {
        if (string.IsNullOrEmpty(input))
            return "";

        // Убираем пробелы в начале/конце
        input = input.Trim();

        // Удаляем протоколы (регистронезависимо)
        input = System.Text.RegularExpressions.Regex.Replace(input, @"^https?://", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // Удаляем www. (регистронезависимо)
        input = System.Text.RegularExpressions.Regex.Replace(input, @"^www\.", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // Оставляем только host-компонент, отбрасывая путь, query и fragment.
        var separatorIndex = input.IndexOfAny(new[] { '/', '?', '#' });
        if (separatorIndex >= 0)
            input = input[..separatorIndex];

        var portSeparatorIndex = input.IndexOf(':');
        if (portSeparatorIndex > 0)
            input = input[..portSeparatorIndex];

        // Удаляем оставшиеся пробелы (лишние, если были)
        input = input.Trim();

        return input;
    }

    [RelayCommand]
    private void AddCustomDomain()
    {
        var input = NewSiteInput.Trim();
        if (string.IsNullOrEmpty(input))
        {
            NewSiteInput = "";
            return;
        }

        // Нормализуем ввод
        input = NormalizeDomainInput(input);
        if (string.IsNullOrEmpty(input))
        {
            NewSiteInput = "";
            return;
        }

        var list = SelectedTabMode == "Exclusions" ? CustomExcludeDomains : CustomTargetDomains;
        var modeName = SelectedTabMode == "Exclusions" ? "исключение" : "проверка";

        // Проверяем на дубликаты (регистронезависимо)
        if (list.Any(d => string.Equals(d, input, StringComparison.OrdinalIgnoreCase)))
        {
            // Домен уже существует — показываем ошибку через CustomDialog
            CustomDialog.Show(
                "⚠️ Дубликат домена",
                $"Домен «{input}» уже добавлен в список {modeName}.",
                "OK", isDanger: false);
            NewSiteInput = "";
            return;
        }

        list.Add(input);
        // Правка вкладки «Исключения» меняет вклад list-exclude-user.txt: держим его отдельно,
        // иначе объединённый набор перезаписывал бы вклад (Codex P2, ревью #76).
        if (SelectedTabMode == "Exclusions")
            _hostlistExclusions.AddExcludeFileDomains([input]);
        NewSiteInput = "";
        SaveSettings();
        SyncCustomHostlist();
        AddToRecentLogs($"✅ Добавлен домен: {input} ({modeName})");
    }

    [RelayCommand]
    private void RemoveCustomDomain(string domain)
    {
        if (string.IsNullOrEmpty(domain)) return;
        var list = SelectedTabMode == "Exclusions" ? CustomExcludeDomains : CustomTargetDomains;
        if (list.Contains(domain))
        {
            list.Remove(domain);
            if (SelectedTabMode == "Exclusions")
                RemoveExclusionFromOwnerSource(domain);
            SaveSettings();
            SyncCustomHostlist();
            AddToRecentLogs($"🗑 Удалён домен: {domain}");
        }
    }

    [RelayCommand]
    private void SetDomainsMode()
    {
        SelectedTabMode = "Domains";
        NewSiteInput = "";
    }

    [RelayCommand]
    private void SetExclusionsMode()
    {
        SelectedTabMode = "Exclusions";
        NewSiteInput = "";
    }

    [RelayCommand]
    private void ClearDomainList()
    {
        var list = SelectedTabMode == "Exclusions" ? CustomExcludeDomains : CustomTargetDomains;
        if (list.Count == 0) return;
        var modeName = SelectedTabMode == "Exclusions" ? "исключений" : "доменов";
        if (CustomDialog.Show(
            "🗑 Очистить список",
            $"Удалить все {list.Count} записей из списка {modeName}?",
            "Очистить", "Отмена", isDanger: true))
        {
            list.Clear();
            if (SelectedTabMode == "Exclusions")
            {
                _hostlistExclusions.ClearExcludeFileDomains();
                // Пометки «!domain» принадлежат файлу доменов: очистка списка исключений убирает и их,
                // иначе синхронизация перечитает их из файла и вернёт исключения обратно
                // (Codex P2, ревью pullrequestreview-5191401080).
                _hostlistExclusions.SetGeneralFileExclusions([]);
                RewriteGeneralFileMarkers(_ => true);
            }
            SaveSettings();
            SyncCustomHostlist();
            AddToRecentLogs($"🗑 Список {modeName} очищен");
        }
    }

    // ═══ v1.6.0: Feature #53 — Массовый импорт доменов ═══

    /// <summary>
    /// Парсит сырой текст и нормализует домены. Разделители: пробел, запятая, точка с запятой, перенос строки.
    /// </summary>
    private List<string> ParseAndNormalizeDomains(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new List<string>();

        return System.Text.RegularExpressions.Regex.Split(raw, @"[\s,;]+")
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(NormalizeDomainInput)
            .Where(d => !string.IsNullOrEmpty(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Добавляет только те домены, которых ещё нет в списке (регистронезависимая дедупликация).
    /// </summary>
    private int AddDomainsBulk(List<string> domains)
    {
        var list = SelectedTabMode == "Exclusions" ? CustomExcludeDomains : CustomTargetDomains;
        var existing = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        var added = new List<string>();

        foreach (var domain in domains)
        {
            if (existing.Add(domain))
            {
                list.Add(domain);
                added.Add(domain);
            }
        }

        // Импорт во вкладке «Исключения» — правка вклада list-exclude-user.txt, поэтому домены
        // добавляются и в отдельно хранимый вклад (Codex P2, ревью #76).
        if (SelectedTabMode == "Exclusions")
            _hostlistExclusions.AddExcludeFileDomains(added);

        return added.Count;
    }

    [RelayCommand]
    private void ImportDomainsFromClipboard()
    {
        try
        {
            if (!System.Windows.Clipboard.ContainsText())
            {
                AddToRecentLogs("📋 Буфер обмена пуст или не содержит текст");
                return;
            }

            var raw = System.Windows.Clipboard.GetText();
            var domains = ParseAndNormalizeDomains(raw);

            if (domains.Count == 0)
            {
                AddToRecentLogs("❌ Не найдено доменов в буфере обмена");
                return;
            }

            var added = AddDomainsBulk(domains);
            SaveSettings();
            SyncCustomHostlist();
            AddToRecentLogs($"✅ Импортировано {added} домен(ов) из буфера обмена (пропущено дубликатов: {domains.Count - added})");
        }
        catch (Exception ex)
        {
            AddToRecentLogs($"❌ Ошибка импорта из буфера обмена: {ex.Message}");
        }
    }

    [RelayCommand]
    private void ImportDomainsFromFile()
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Текстовые файлы (*.txt)|*.txt|Все файлы (*.*)|*.*",
                Title = "Выберите файл со списком доменов"
            };

            if (dialog.ShowDialog() != true)
                return;

            var raw = File.ReadAllText(dialog.FileName);
            var domains = ParseAndNormalizeDomains(raw);

            if (domains.Count == 0)
            {
                AddToRecentLogs($"❌ Не найдено доменов в файле: {dialog.FileName}");
                return;
            }

            var added = AddDomainsBulk(domains);
            SaveSettings();
            SyncCustomHostlist();
            AddToRecentLogs($"✅ Импортировано {added} домен(ов) из файла (пропущено дубликатов: {domains.Count - added})");
        }
        catch (Exception ex)
        {
            AddToRecentLogs($"❌ Ошибка импорта из файла: {ex.Message}");
        }
    }

    // ═══ v1.6.0: Feature #53 — Сброс рейтинга стратегий ═══

    [RelayCommand]
    private void ResetProfileRatings()
    {
        if (!CustomDialog.Show(
                "🔄 Сбросить рейтинг стратегий",
                "Очистить историю оценок оркестратора и ИИ? Это заставит программу заново просканировать все стратегии.",
                "Очистить",
                "Отмена",
                isDanger: true))
            return;

        ProfileScores.Clear();
        OnPropertyChanged(nameof(NeedsInitialProfileScan));
        SaveSettings();
        _aiRegistry.ResetAll();
        AddToRecentLogs("🔄 Рейтинг стратегий и история ИИ сброшены.");
    }

    // ═══ v1.6.0: Feature #21 — Команда выхода из приложения ═══

    /// <summary>
    /// Принудительный выход из приложения (обход CloseToTray, всегда показывает подтверждение).
    /// </summary>
    [RelayCommand]
    private async Task ExitApplicationAsync()
    {
        if (CustomDialog.Show(
                "Завершить работу FluxRoute?",
                "Все активные службы и движки будут остановлены, обход DPI прекратит работу.",
                "Завершить",
                "Отмена",
                isDanger: true)
            && Hostlists.TryLeave())
        {
            // ═══ Ревью 2–5: асинхронно останавливаем TG-прокси и хост (без блокировки UI-потока),
            // и только затем завершаем приложение. ═══
            await RequestApplicationShutdownAsync().ConfigureAwait(true);

            await EnsureShutdownStartedAsync().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Внешний метод для MainWindow — устанавливает флаг подтверждённого закрытия.
    /// Вызывается из OnTrayExitRequested.
    ///
    /// ═══ Ревью 2: хост останавливается асинхронно (без <c>GetAwaiter().GetResult()</c> в OnExit),
    /// затем мьютекс единственного экземпляра отпускается последним. ═══
    /// </summary>
    public async Task ConfirmCloseAsync()
    {
        // Последовательность завершения общая для всех путей: TG-прокси (draining) → хост →
        // освобождение единственного экземпляра → закрытие приложения (ревью 4–6).
        await RequestApplicationShutdownAsync().ConfigureAwait(true);

        await EnsureShutdownStartedAsync().ConfigureAwait(true);
    }

    /// <summary>Признак того, что приложение завершается (запуск защиты после этого запрещён).</summary>
    internal bool IsShuttingDown => _protectionLifecycle.IsShuttingDown || _isCleaningUp;

    /// <summary>Совместимый синхронный вход для существующих вызовов (обработчики событий трея).</summary>
    public void ConfirmClose() => _ = ConfirmCloseAsync();

    // ── События ──
    public event EventHandler? OpenSettingsRequested;
    public event EventHandler? OpenAboutRequested;
    public event EventHandler<string>? ProfileSwitchNotification;

    // ── Стратегия ──
    public string SelectedScriptName => SelectedProfile?.FileName ?? "—";
    [ObservableProperty] private ProfileItem? selectedProfile;

    // ═══ v1.7.2: страж жизненного цикла защиты — поколения, явный Stop, предохранитель частоты ═══
    private readonly ProtectionLifecycleGuard _protectionLifecycle = new();

    partial void OnSelectedProfileChanged(ProfileItem? oldValue, ProfileItem? newValue)
    {
        // ═══ v1.7.2 (issue #99): смена считается настоящей только по содержимому профиля.
        // Обновление списка стратегий пересоздаёт объекты с тем же файлом — это не выбор пользователя.
        var sameProfile = ProfileSwitchPolicy.IsSameProfile(oldValue, newValue);

        if (!_suppressProfileWarning && _settingsLoaded && ShowProfileSwitchWarning
            && !sameProfile && oldValue is not null && newValue is not null)
        {
            if (!CustomDialog.Show(
                "⚠️ Смена стратегии",
                "Изменение стратегии может повлиять на работу приложения и сетевые подключения. Продолжить?",
                "Продолжить", "Отмена", isDanger: true))
            {
                _suppressProfileWarning = true;
                Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    SelectedProfile = oldValue;
                    _suppressProfileWarning = false;
                }, DispatcherPriority.Background);
                return;
            }
        }
        OnPropertyChanged(nameof(SelectedScriptName));
        RunningScriptName = newValue?.FileName ?? "—";
        NotifyEngineSummaryProperties();
        SaveSettings();

        if (ProfileSwitchPolicy.ShouldRestartProtection(oldValue, newValue, IsRunning, _suppressProfileWarning))
            RestartProtectionForSelectionChange();
    }

    // ═══ v1.6.0: Дефолтный профиль для триггеров ═══
    /// <summary>
    /// Имя файла дефолтного профиля, на который возвращаться после триггера.
    /// Если не задан (пусто), используется профиль, активный до срабатывания триггера.
    /// </summary>
    [ObservableProperty] private string? defaultProfileFileName;

    partial void OnDefaultProfileFileNameChanged(string? value)
    {
        SaveSettings();
        if (!string.IsNullOrEmpty(value))
        {
            AddToRecentLogs($"📌 Дефолтный профиль установлен: {value}");
        }
        else
        {
            AddToRecentLogs($"📌 Дефолтный профиль очищен");
        }
    }

    /// <summary>
    /// Устанавливает профиль как дефолтный для триггеров.
    /// </summary>
    [RelayCommand]
    private void SetDefaultProfile(ProfileItem? profile)
    {
        if (profile is null)
        {
            DefaultProfileFileName = null;
            return;
        }

        DefaultProfileFileName = profile.FileName;
    }

    /// <summary>
    /// Очищает дефолтный профиль.
    /// </summary>
    [RelayCommand]
    private void ClearDefaultProfile()
    {
        DefaultProfileFileName = null;
    }
    // ═════════════════════════════════════════════════

    // ── Статус ──
    [ObservableProperty] private string statusText = "Не запущено";
    [ObservableProperty] private string updateText = "Обновления не проверялись";
    [ObservableProperty] private string runningScriptName = "—";
    [ObservableProperty] private string pidText = "—";
    [ObservableProperty] private string uptimeText = "—";
    public string AppVersion { get; } = GetAppVersion();
    public string AppBuildDate { get; } = GetBuildDate();
    public string AppRuntime { get; } = $".NET {Environment.Version} ({RuntimeInformation.ProcessArchitecture})";
    public string AppLogPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FluxRoute", "logs");
    public string AppLicense { get; } = "GNU General Public License v3.0";
    public string AppRepositoryUrl { get; } = "https://github.com/klondike0x/FluxRoute";

    // ── Навигация ──
    [ObservableProperty] private int selectedTabIndex = 0;
    public string SelectedTabName => MainNavigation.GetName(SelectedTabIndex);
    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedTabName));
        if (value == 1) OnTgProxyTabActivated();
        if (value == 2)
        {
        _aiOrchestrator.SyncRegistryFromEngine();
            RefreshAiDashboard();
        RebuildAiStrategyRows();
        }
        // ═══ v1.7.0: Активация вкладки Хостлисты ═══
        if (value == 3)
            Hostlists.LoadHostlistFiles();
    }

    // ── Боковая панель ──
    [ObservableProperty] private bool isSidebarExpanded = true;
    [RelayCommand]
    private void ToggleSidebar() => IsSidebarExpanded = !IsSidebarExpanded;

    // ── Компактный интерфейс ──
    [ObservableProperty] private bool isSettingsOpen = false;
    [ObservableProperty] private bool isRunning = false;
    [ObservableProperty] private bool isLogsVisible = false;
    [ObservableProperty] private string currentStrategy = "—";
    [ObservableProperty] private string uploadSpeed = "0 Б/с";
    [ObservableProperty] private string downloadSpeed = "0 Б/с";
    [ObservableProperty] private string lastStatusMessage = "Готово";

    // ═══ v1.7.0: UI-Redesign — простой/расширенный режим ═══
    [ObservableProperty] private bool simpleMode;
    partial void OnSimpleModeChanged(bool value)
    {
        // В простом режиме доступны только Главная и Настройки.
        // Если пользователь был на расширенной вкладке, возвращаем его на главный экран.
        if (value && SelectedTabIndex is > 0 and not 7)
            SelectedTabIndex = 0;

        SaveSettings();
        OnPropertyChanged(nameof(IsSimpleMode));
    }
    public bool IsSimpleMode => SimpleMode;
    [RelayCommand]
    private void ToggleSimpleMode() => SimpleMode = !SimpleMode;
    // ═══════════════════════════════════════════════════════

    public int ActiveServicesCount =>
        (OrchestratorEnabled ? 1 : 0)
        + (TgProxyRunning ? 1 : 0)
        + (GameFilterEnabled ? 1 : 0);

    public string ActiveServicesSummary => $"{ActiveServicesCount} из 3 активны";
    public string TgProxySummaryText => TgProxyRunning ? "Работает" : "Остановлен";
    public System.Windows.Media.Brush TgProxySummaryBrush => TgProxyRunning
        ? System.Windows.Media.Brushes.MediumSpringGreen
        : System.Windows.Media.Brushes.IndianRed;
    public string PingSummary => "Нет данных";
    public string CompactNetworkSummary =>
        $"Пинг: {PingSummary}\n↓ {DownloadSpeed}   ↑ {UploadSpeed}";
    public string TrafficSpeedSummary => $"↑ {UploadSpeed}\n↓ {DownloadSpeed}";
    public string MainStatusText => IsZapret2Selected
        ? Zapret2StatusText
        : _selectedComponent == "none"
            ? "Движок не выбран"
            : IsRunning ? "Обход DPI активен" : "Обход DPI неактивен";

    public System.Windows.Media.Brush MainStatusBrush => IsZapret2Selected
        ? Zapret2Status.Status switch
        {
            ProtectionStatus.Starting => System.Windows.Media.Brushes.DeepSkyBlue,
            ProtectionStatus.Stopping => System.Windows.Media.Brushes.DarkOrange,
            ProtectionStatus.Healthy => System.Windows.Media.Brushes.MediumSpringGreen,
            ProtectionStatus.Degraded => System.Windows.Media.Brushes.Gold,
            ProtectionStatus.Error => System.Windows.Media.Brushes.IndianRed,
            ProtectionStatus.Repairing => System.Windows.Media.Brushes.DarkOrange,
            _ => System.Windows.Media.Brushes.SlateGray
        }
        : _selectedComponent == "none"
            ? System.Windows.Media.Brushes.SlateGray
            : IsRunning ? System.Windows.Media.Brushes.MediumSpringGreen : System.Windows.Media.Brushes.IndianRed;

    public string EngineDisplayName => _selectedComponent switch
    {
        "zapret2" => "Zapret2 · winws2",
        "none" => "—",
        _ => "Zapret · winws"
    };

    public string EngineVersionText => _selectedComponent switch
    {
        "zapret2" => "v2.x",
        "none" => "—",
        _ => "legacy"
    };

    public string EngineSupportText => IsZapret2Selected
        ? (Zapret2Status.WinDivertAvailable ? "WinDivert: доступен" : "WinDivert: не найден")
        : _selectedComponent == "none"
            ? "Движок не выбран"
            : (Diagnostics is not null && Diagnostics.WinDivertDllOk && Diagnostics.WinDivertDriverOk
                ? "WinDivert: доступен"
                : "WinDivert: не найден");

    public string ActiveProfileSummaryText
    {
        get
        {
            if (_selectedComponent == "none")
                return "—";

            var profile = IsZapret2Selected
                ? Zapret2Status.ActiveProfile
                : SelectedProfile?.DisplayName;
            return string.IsNullOrWhiteSpace(profile) || profile == "—"
                ? "Не выбран"
                : Path.GetFileNameWithoutExtension(profile);
        }
    }

    public string TrafficSummaryText => IsAnyEngineRunning ? TrafficSpeedSummary : "—";
    public bool IsAnyEngineRunning => IsRunning || (IsZapret2Selected && Zapret2Status.Winws2Running);
    public string ProtectionModeText => IsManualProtectionMode ? "Режим: Вручную" : "Режим: Автовыбор";
    public string StrategyStatusText => IsZapret2Selected
        ? (Zapret2Status.StrategyActive ? "Стратегия: активна" : "Стратегия: не активна")
        : (IsRunning ? "Стратегия: активна" : "Стратегия: не запущена");

    private void NotifyEngineSummaryProperties()
    {
        OnPropertyChanged(nameof(MainStatusText));
        OnPropertyChanged(nameof(MainStatusBrush));
        OnPropertyChanged(nameof(EngineDisplayName));
        OnPropertyChanged(nameof(EngineVersionText));
        OnPropertyChanged(nameof(EngineSupportText));
        OnPropertyChanged(nameof(ActiveProfileSummaryText));
        OnPropertyChanged(nameof(TrafficSummaryText));
        OnPropertyChanged(nameof(IsAnyEngineRunning));
        OnPropertyChanged(nameof(ProtectionModeText));
        OnPropertyChanged(nameof(StrategyStatusText));
    }

    public string MainActionButtonText => IsRunning ? "⏹ Остановить" : "▶ Запустить";
    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(MainActionButtonText));
        NotifyEngineSummaryProperties();
        if (!value)
        {
            DownloadSpeed = "0 Б/с";
            UploadSpeed = "0 Б/с";
        }
    }
    partial void OnUploadSpeedChanged(string value)
    {
        OnPropertyChanged(nameof(TrafficSpeedSummary));
        OnPropertyChanged(nameof(TrafficSummaryText));
        OnPropertyChanged(nameof(CompactNetworkSummary));
    }
    partial void OnDownloadSpeedChanged(string value)
    {
        OnPropertyChanged(nameof(TrafficSpeedSummary));
        OnPropertyChanged(nameof(TrafficSummaryText));
        OnPropertyChanged(nameof(CompactNetworkSummary));
    }

    private void OnNetworkTrafficTimerTick(object? sender, EventArgs e)
    {
        if (_networkTrafficMonitor is null)
            return;

        var display = NetworkTrafficDisplay.Create(IsAnyEngineRunning, _networkTrafficMonitor.Sample());
        DownloadSpeed = display.Download;
        UploadSpeed = display.Upload;
    }

    // ── Feature ViewModels ──
    public UpdatesViewModel Updates { get; private set; } = null!;
    public ServiceViewModel Service { get; private set; } = null!;
    public DiagnosticsViewModel Diagnostics { get; private set; } = null!;
    public DohViewModel? Doh { get; private set; }
    public ModsViewModel? ModsViewModel { get; private set; }
    // ═══ v1.7.0: UI-Redesign ═══
    public HostlistsViewModel Hostlists { get; private set; } = null!;

    // ── Диагностика (wrappers → DiagnosticsViewModel) ──
    public bool IsAdmin => Diagnostics.IsAdmin;
    public string AdminText => Diagnostics.AdminText;
    public bool EngineOk => Diagnostics.EngineOk;
    public string EngineText => Diagnostics.EngineText;
    public bool WinwsOk => Diagnostics.WinwsOk;
    public string WinwsText => Diagnostics.WinwsText;
    public bool WinDivertDllOk => Diagnostics.WinDivertDllOk;
    public string WinDivertDllText => Diagnostics.WinDivertDllText;
    public bool WinDivertDriverOk => Diagnostics.WinDivertDriverOk;
    public string WinDivertDriverText => Diagnostics.WinDivertDriverText;

    // ── Оркестратор ──
    [ObservableProperty] private bool orchestratorRunning;
    [ObservableProperty] private bool orchestratorEnabled;
    partial void OnOrchestratorEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(ProtectionMode));
        OnPropertyChanged(nameof(IsAutomaticProtectionMode));
        OnPropertyChanged(nameof(IsManualProtectionMode));
        OnPropertyChanged(nameof(ActiveServicesCount));
        OnPropertyChanged(nameof(ActiveServicesSummary));
        SaveSettings();
        if (_settingsLoaded)
            _ = ApplyOrchestratorEnabledStateAsync();
    }
    [ObservableProperty] private string orchestratorStatus = "Не запущен";
    [ObservableProperty] private string orchestratorNextCheck = "—";
    [ObservableProperty] private string orchestratorInterval = "1";
    partial void OnOrchestratorIntervalChanged(string value) => SaveSettings();

    [ObservableProperty] private bool isScanning;
    [ObservableProperty] private string scanProgressText = "";
    [ObservableProperty] private double scanProgressValue;

    // ── Глобальный модальный оверлей ──
    [ObservableProperty] private bool globalOverlayVisible;
    [ObservableProperty] private string globalOverlayTitle = "";
    [ObservableProperty] private object? globalOverlayContent;
    [ObservableProperty] private ICommand? globalOverlayCloseCommand;

    public string OrchestratorToggleLabel => OrchestratorRunning ? "Остановить оркестратор" : "Запустить оркестратор";
    partial void OnOrchestratorRunningChanged(bool value) => OnPropertyChanged(nameof(OrchestratorToggleLabel));

    /// <summary>Текущий режим управления защитой на главном экране.</summary>
    public ProtectionMode ProtectionMode =>
        ProtectionModePolicy.FromOrchestratorEnabled(OrchestratorEnabled);

    public bool IsAutomaticProtectionMode => ProtectionMode == ProtectionMode.Automatic;
    public bool IsManualProtectionMode => ProtectionMode == ProtectionMode.Manual;

    [RelayCommand]
    private void SelectAutomaticProtectionMode()
    {
        if (!OrchestratorEnabled)
            OrchestratorEnabled = true;
    }

    [RelayCommand]
    private void SelectManualProtectionMode()
    {
        if (OrchestratorEnabled)
            OrchestratorEnabled = false;
    }

    // ── Настройки сайтов ──
    [ObservableProperty] private bool siteYouTube = true;
    partial void OnSiteYouTubeChanged(bool value) { SaveSettings(); SyncOrchestratorSites(); }
    [ObservableProperty] private bool siteDiscord = true;
    partial void OnSiteDiscordChanged(bool value) { SaveSettings(); SyncOrchestratorSites(); }
    [ObservableProperty] private bool siteGoogle = true;
    partial void OnSiteGoogleChanged(bool value) { SaveSettings(); SyncOrchestratorSites(); }
    [ObservableProperty] private bool siteTwitch = true;
    partial void OnSiteTwitchChanged(bool value) { SaveSettings(); SyncOrchestratorSites(); }
    [ObservableProperty] private bool siteInstagram = true;
    partial void OnSiteInstagramChanged(bool value) { SaveSettings(); SyncOrchestratorSites(); }
    [ObservableProperty] private bool siteTelegram = true;
    partial void OnSiteTelegramChanged(bool value) { SaveSettings(); SyncOrchestratorSites(); }
    [ObservableProperty] private bool siteTikTok = true;
    partial void OnSiteTikTokChanged(bool value) { SaveSettings(); SyncOrchestratorSites(); }

    // ── Свои сайты ──
    [ObservableProperty] private string userCustomSitesText = "";
    partial void OnUserCustomSitesTextChanged(string value) => SaveSettings();

    private readonly OrchestratorService _orchestrator;
    private readonly AiOrchestratorService _aiOrchestrator;
    private readonly AiStrategyRegistry _aiRegistry;
    private readonly AiHistoryStore _aiHistoryStore;
    private readonly NetworkFingerprintProvider _aiFingerprints;
    private readonly NetworkChangeWatcher _aiNetworkWatcher;
    /// <summary>
    /// UI-таймеры создаются только при наличии UI-диспетчера: без него (тесты, CLI) создание
    /// таймера заводило бы Dispatcher на рабочем потоке без обработки сообщений (ревью 3).
    /// </summary>
    private DispatcherTimer? _orchestratorUiTimer;

    // ── Сервис (wrappers → ServiceViewModel) ──
    public bool GameFilterEnabled => Service.GameFilterEnabled;
    public string GameFilterProtocol
    {
        get => Service.GameFilterProtocol;
        set { Service.GameFilterProtocol = value; SaveSettings(); }
    }
    public List<string> GameFilterProtocols => Service.GameFilterProtocols;
    public string IpSetMode => Service.IpSetMode;
    public string ZapretServiceStatus => Service.ZapretServiceStatus;
    public bool IsServiceBusy => Service.IsServiceBusy;

    private string GameFilterFlagPath => Path.Combine(EngineDir, "utils", "game_filter.enabled");
    private string IpSetFilePath => Path.Combine(EngineDir, "lists", "ipset-all.txt");
    private string IpSetBackupPath => Path.Combine(EngineDir, "lists", "ipset-all.txt.backup");

    // ── Runtime ──
    private DateTimeOffset? _runStartedAt;
    private DispatcherTimer? _uptimeTimer;
    private string EngineBinDir => Path.Combine(EngineDir, "bin");
    private string WinwsPath => Path.Combine(EngineBinDir, "winws.exe");
    private string WinDivertDllPath => Path.Combine(EngineBinDir, "WinDivert.dll");
    private string WinDivertSys64Path => Path.Combine(EngineBinDir, "WinDivert64.sys");
    private string WinDivertSysPath => Path.Combine(EngineBinDir, "WinDivert.sys");
    private string TargetsPath => Path.Combine(EngineDir, "utils", "targets.txt");
    private Process? _runningProcess;
    private CancellationTokenSource? _hideWindowsCts;
    private volatile HashSet<uint> _trackedPids = [];
    /// <summary>
    /// Тестовый шов: подмена каталога движка, чтобы интеграционные тесты работали в своём каталоге и
    /// не создавали профили рядом с тестовой сборкой (ревью 10).
    /// </summary>
    internal string? EngineDirOverride { get; set; }

    private string EngineDir => EngineDirOverride ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "engine");

    private readonly IUpdaterService _updater;
    private readonly IAppUpdaterService _appUpdater;
    private readonly ISettingsService _settingsService;
    private readonly IConnectivityChecker _connectivity;
    private bool _settingsLoaded = false;
    private bool _suppressOrchestratorStop = false;
    // Значения, которые выбираются в онбординге до создания MainViewModel.
    // Их нужно сохранять в каждом снимке настроек, иначе первый SaveSettings()
    // после запуска сбросит FirstRunComplete обратно в false.
    private bool _firstRunComplete;
    private string _selectedComponent = "zapret";

    public IReadOnlyList<string> ComponentOptions { get; } =
    ["Zapret"];

    public string SelectedComponentDisplayName
    {
        get => _selectedComponent switch
        {
            "zapret2" => "Zapret 2",
            "none" => "Без основного",
            _ => "Zapret"
        };
        set => SelectedComponent = value switch
        {
            "Zapret 2" => "zapret2",
            "Без основного" => "none",
            _ => "zapret"
        };
    }

    public string SelectedComponent
    {
        get => _selectedComponent;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "none" : value;
            if (string.Equals(_selectedComponent, normalized, StringComparison.OrdinalIgnoreCase))
                return;

            if (IsZapret2Selected && Zapret2Status.Winws2Running)
                _ = StopZapret2Async();
            else if (IsRunning)
                StopProtection(userInitiated: true);

            _selectedComponent = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveComponentName));
            OnPropertyChanged(nameof(SelectedComponentDisplayName));
            OnPropertyChanged(nameof(IsZapret2Selected));
            NotifyZapret2Properties();

            if (IsZapret2Selected)
                InitializeZapret2Status();
            else
                DisposeZapret2Status();

            SaveSettings();
        }
    }
    public string ActiveComponentName => _selectedComponent switch
    {
        "zapret2" => "Zapret 2",
        "none" => "Не выбран",
        _ => "Zapret"
    };

    // ── Обновления ──
    [ObservableProperty] private bool autoUpdateEnabled = false;
    partial void OnAutoUpdateEnabledChanged(bool value) => SaveSettings();

    // ── Предупреждение при смене стратегии ──
    [ObservableProperty] private bool showProfileSwitchWarning = true;
    partial void OnShowProfileSwitchWarningChanged(bool value) => SaveSettings();
    private bool _suppressProfileWarning;

    // ── Системные ──
    [ObservableProperty] private bool autoStartEnabled = false;
    partial void OnAutoStartEnabledChanged(bool value)
    {
        if (!_settingsLoaded) return;
        AutoStartService.SetEnabled(value);
        SaveSettings();
        ApplyAutostartPlan(allowCreateTask: false);
    }
    [ObservableProperty] private bool minimizeToTray = false;
    partial void OnMinimizeToTrayChanged(bool value) => SaveSettings();

    [ObservableProperty] private StartupWindowMode startupWindowMode = StartupWindowMode.Minimal;
    partial void OnStartupWindowModeChanged(StartupWindowMode value) => SaveSettings();

    public IReadOnlyList<StartupWindowMode> StartupWindowModes { get; } =
        [StartupWindowMode.Modern, StartupWindowMode.Minimal];

    // ═══ v1.6.0: Крестик сворачивает в трей ═══
    [ObservableProperty] private bool closeToTray = true;
    partial void OnCloseToTrayChanged(bool value) => SaveSettings();

    // Сохранённый выбор режима работы без прав администратора.
    [ObservableProperty] private bool rememberAdminChoice;
    partial void OnRememberAdminChoiceChanged(bool value)
    {
        if (value)
            _adminChoiceContinueWithout = !IsRunningAsAdmin();
        SaveSettings();
        // При запомненном «работать с правами» автозапуск переводим в Планировщик (issue #103):
        // иначе на каждый вход в систему вылезал запрос UAC.
        // ═══ Ревью 4: задачу создаём сразу (пользователь только что выбрал режим «с правами»),
        // иначе запись в Run оставалась и на следующем входе снова спрашивался UAC. ═══
        ApplyAutostartPlan(allowCreateTask: RememberAdminChoice && !_adminChoiceContinueWithout);
    }
    private bool _adminChoiceContinueWithout = true;

    private static bool IsRunningAsAdmin()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    // ═══ Ревью 3: режим доверия к обновлениям движка (без UI-тумблера: значение переносится
    // через настройки и описано в docs/updates.md). ═══
    [ObservableProperty] private bool engineUpdatesAllowUnlistedVersions;
    partial void OnEngineUpdatesAllowUnlistedVersionsChanged(bool value) => SaveSettings();

    // ═══ v1.6.0: Автозапуск через Планировщик задач ═══
    [ObservableProperty] private bool taskSchedulerAutoStart;
    partial void OnTaskSchedulerAutoStartChanged(bool value)
    {
        // При загрузке приоритет и задержка ещё не прочитаны. Задачу проверит ApplyAutostartPlan.
        if (!_settingsLoaded || _suppressTaskSchedulerChanged) return;
        var exePath = Core.Helpers.AppPathResolver.ExecutablePath;
        if (!string.IsNullOrEmpty(exePath))
        {
            if (value)
            {
                // ═══ v1.7.2: результат вместо исключений — сервис возвращает готовый текст ошибки,
                // в том числе когда сам Планировщик недоступен (NRE из библиотеки больше не улетает).
                var result = _taskScheduler.CreateTask(exePath, HighPriorityStartupEnabled, DelayedAutoStartSeconds);
                if (!result.Succeeded)
                {
                    var message = result.Error ?? "Не удалось создать задачу автозапуска в Планировщике.";
                    Logs.Add($"❌ {message}");
                    AddToRecentLogs("❌ Ошибка автозапуска");

                    CustomDialog.Show(
                        "❌ Ошибка автозапуска",
                        message,
                        "OK", isDanger: true);

                    // Откатываем чекбокс
                    _ = Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        _suppressTaskSchedulerChanged = true;
                        TaskSchedulerAutoStart = false;
                        _suppressTaskSchedulerChanged = false;
                    });
                    return;
                }

                AddToRecentLogs("✅ Задача автозапуска создана");
            }
            else
            {
                _taskScheduler.RemoveTask();
                AddToRecentLogs("🗑 Задача автозапуска удалена");
            }
        }
        SaveSettings();
        ApplyAutostartPlan(allowCreateTask: false);
    }
    private bool _suppressTaskSchedulerChanged;

    // ═══ v1.7.2: приведение автозапуска к виду «вход в систему без UAC» (issue #103) ═══
    private bool _applyingAutostartPlan;

    /// <summary>
    /// Сообщает в журнал о проблеме старта, которую раньше показывали модальным окном:
    /// запуск без прав из автозапуска (issue #103) или сбой восстановления DoH (issue #90, #105).
    /// </summary>
    public void ReportStartupNotice(string message, string recentLogMessage)
    {
        Logs.Add($"⚠️ {message}");
        AddToRecentLogs(recentLogMessage);
    }

    /// <summary>
    /// Приводит настройки автозапуска к состоянию, в котором вход в систему проходит без UAC:
    /// при запрошенных правах автозапуск переводится в задачу Планировщика с высшими правами,
    /// а дублирующая запись в ветке Run удаляется (она не умеет elevated-старт и даёт второй
    /// экземпляр — два значка в трее).
    /// </summary>
    /// <param name="allowCreateTask">
    /// true — нормализация при старте приложения (можно включить автозапуск через Планировщик);
    /// false — реакция на действия пользователя в интерфейсе: снятую галочку не возвращаем.
    /// </param>
    private void ApplyAutostartPlan(bool allowCreateTask)
    {
        if (_applyingAutostartPlan || !_settingsLoaded)
            return;

        _applyingAutostartPlan = true;
        try
        {
            var wantsElevation = RememberAdminChoice && !_adminChoiceContinueWithout;
            var taskState = _taskScheduler.GetState();
            var plan = AdminStartupPolicy.BuildAutostartPlan(
                registryEnabled: AutoStartEnabled,
                taskEnabled: TaskSchedulerAutoStart,
                taskRunsElevated: taskState.RunsWithHighestPrivileges,
                wantsElevation: wantsElevation,
                allowCreateTask: allowCreateTask);

            // Если задан автозапуск через Планировщик, восстановим отсутствующую задачу
            // даже без запомненного выбора прав, но не перезапишем исправную при каждом старте.
            var restoreMissingTask = allowCreateTask && TaskSchedulerAutoStart && !taskState.Exists;
            if (plan.IsEmpty && !restoreMissingTask)
                return;

            // ═══ Порядок важен: сначала создаём/чиним задачу Планировщика и только при успехе
            // убираем запись из ветки Run. Иначе при отсутствии прав (создание задачи с высшими
            // правами требует повышения) пользователь остался бы вообще без автозапуска.
            if (plan.CreateOrFixScheduledTask || restoreMissingTask)
            {
                var exePath = Core.Helpers.AppPathResolver.ExecutablePath;
                if (string.IsNullOrEmpty(exePath))
                    return;

                var createResult = _taskScheduler.CreateTask(exePath, HighPriorityStartupEnabled, DelayedAutoStartSeconds);
                if (!createResult.Succeeded)
                {
                    // Задачу создать не удалось (обычно нет прав) — запись в ветке Run оставляем,
                    // иначе пользователь остался бы вовсе без автозапуска.
                    Logs.Add($"❌ Не удалось настроить автозапуск с правами: {createResult.Error}");
                    AddToRecentLogs("⚠️ Автозапуск с правами не настроен");

                    // ═══ Ревью 5: не оставляем ситуацию «пользователь выбрал права, а на входе
                    // снова UAC». Сообщаем, что останется обычный автозапуск, и как это исправить. ═══
                    ReportStartupNotice(
                        "Автозапуск с правами администратора не настроен: не удалось создать задачу Планировщика "
                        + "(нужны права администратора). При входе в систему FluxRoute запустится без прав — "
                        + "включите «Использовать планировщик для автозапуска» или запустите приложение один раз "
                        + "от имени администратора.",
                        "⚠️ Автозапуск с правами не настроен — нужны права администратора");
                    return;
                }

                Logs.Add("🛡 Автозапуск настроен через Планировщик задач — вход в систему без запроса прав.");
                AddToRecentLogs("🛡 Автозапуск с правами администратора настроен");
            }

            if (plan.EnableScheduledTaskSetting && !TaskSchedulerAutoStart)
            {
                _suppressTaskSchedulerChanged = true;
                TaskSchedulerAutoStart = true;
                _suppressTaskSchedulerChanged = false;
            }

            if (plan.RemoveRegistryEntry && _taskScheduler.GetState().Exists)
            {
                AutoStartEnabled = false;
                Logs.Add("🧹 Автозапуск из ветки Run отключён: запись не умеет запускать приложение с правами.");
            }

            SaveSettings();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Автозапуск — необязательная настройка: ошибка доступа к Планировщику не должна
            // ломать запуск приложения.
            Logs.Add($"❌ Не удалось настроить автозапуск с правами: {ex.Message}");
        }
        finally
        {
            _applyingAutostartPlan = false;
        }
    }

    // ═══ v1.6.0: Высокий приоритет автозагрузки ═══
    [ObservableProperty] private bool highPriorityStartupEnabled;
    partial void OnHighPriorityStartupEnabledChanged(bool value)
    {
        SaveSettings();
        // Пересоздаём задачу с новым приоритетом, если она существует
        if (_settingsLoaded && TaskSchedulerAutoStart)
        {
            var exePath = Core.Helpers.AppPathResolver.ExecutablePath;
            if (!string.IsNullOrEmpty(exePath))
            {
                var priorityResult = _taskScheduler.CreateTask(exePath, value, DelayedAutoStartSeconds);
                if (priorityResult.Succeeded)
                {
                    AddToRecentLogs(value
                        ? "⚡ Приоритет автозагрузки: высокий"
                        : "🔹 Приоритет автозагрузки: нормальный");
                }
                else
                {
                    Logs.Add($"❌ Ошибка изменения приоритета: {priorityResult.Error}");
                }
            }
        }
    }

    // ═══ v1.6.0: Отложенный автозапуск ═══
    [ObservableProperty] private int delayedAutoStartSeconds = 30;
    partial void OnDelayedAutoStartSecondsChanged(int value)
    {
        // Валидация: не меньше 0 и не больше 300 (5 минут)
        if (value < 0) DelayedAutoStartSeconds = 0;
        if (value > 300) DelayedAutoStartSeconds = 300;
        SaveSettings();
        // Пересоздаём задачу с новой задержкой
        if (_settingsLoaded && TaskSchedulerAutoStart)
        {
            var exePath = Core.Helpers.AppPathResolver.ExecutablePath;
            if (!string.IsNullOrEmpty(exePath))
            {
                var delayResult = _taskScheduler.CreateTask(exePath, HighPriorityStartupEnabled, DelayedAutoStartSeconds);
                if (delayResult.Succeeded)
                {
                    AddToRecentLogs($"⏱ Задержка автозапуска: {DelayedAutoStartSeconds} сек");
                }
                else
                {
                    Logs.Add($"❌ Ошибка изменения задержки: {delayResult.Error}");
                }
            }
        }
    }

    // ═══ v1.6.0: Автоматический запуск последнего профиля ═══
    [ObservableProperty] private bool autoLaunchProfile;
    partial void OnAutoLaunchProfileChanged(bool value) => SaveSettings();

    // ═══ v1.6.0: Синхронизация доменов с UI ═══
    [ObservableProperty] private bool syncDomainsWithUI = true;
    partial void OnSyncDomainsWithUIChanged(bool value) => SaveSettings();

    // ═══ v1.6.0: Поле ввода для подбора стратегии по домену/IP ═══
    [ObservableProperty] private string findBestStrategyTarget = "";

    // ── Обновления (wrappers → UpdatesViewModel) ──
    public string UpdateStatus => Updates.UpdateStatus;
    public string CurrentEngineVersion => Updates.CurrentEngineVersion;
    public bool IsUpdating => Updates.IsUpdating;
    public bool IsDownloadingEngine => Updates.IsDownloadingEngine;
    public string EngineDownloadStatus => Updates.EngineDownloadStatus;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ITaskSchedulerService _taskScheduler;
    private readonly TrayIconService? _trayIcon;
    private readonly StrategyEvolver _evolver;
    private readonly INetworkTrafficMonitor? _networkTrafficMonitor;
    private readonly DispatcherTimer? _networkTrafficTimer;
    // ═══ v1.7.0: НОВОЕ — сервис исключений антивируса ═══
    private readonly IAntivirusExclusionService? _antivirusExclusion;

    // ═══ v1.7.2: разбор причины мгновенного выхода winws.exe (issue #100) ═══
    private readonly IWinDivertStateInspector _winDivertInspector;

    public MainViewModel(
        ISettingsService settingsService,
        IUpdaterService updaterService,
        IAppUpdaterService appUpdaterService,
        IConnectivityChecker connectivity,
        NetworkFingerprintProvider aiFingerprints,
        NetworkChangeWatcher aiNetworkWatcher,
        AiStrategyRegistry aiRegistry,
        AiHistoryStore aiHistoryStore,
        BanditSelector aiBandit,
        StrategyEvolver aiEvolver,
        BatMaterializer aiMaterializer,
        IHttpClientFactory httpClientFactory,
        ModsViewModel? modsViewModel = null,
        // ═══ Ревью 3: сервисы приходят из DI, а не создаются внутри ViewModel. ═══
        ITaskSchedulerService taskScheduler = null!,
        TrayIconService? trayIcon = null,
        DohViewModel? doh = null,
        INetworkTrafficMonitor? networkTrafficMonitor = null,
        // ═══ v1.7.0: НОВОЕ ═══
        IAntivirusExclusionService? antivirusExclusionService = null,
        IZapret2StatusService? zapret2StatusService = null,
        IZapret2DiagnosticsService? zapret2DiagnosticsService = null,
        IZapret2RecoveryService? zapret2RecoveryService = null,
        IWinDivertStateInspector winDivertStateInspector = null!)
    {
        // ═══ Ревью 3: обе зависимости обязательны и приходят из DI (см. App.ConfigureApplicationServices). ═══
        _winDivertInspector = winDivertStateInspector;

        _settingsService = settingsService;

        // ═══ Ревью 5: аварийный путь (App.OnExit без предварительной остановки) тоже должен
        // останавливать TG-прокси с draining, но у App нет доступа к ViewModel. ═══
        App.ShutdownPreparationHook = StopTgProxyOnExitAsync;
        _updater = updaterService;
        _connectivity = connectivity;
        _appUpdater = appUpdaterService;
        _aiRegistry = aiRegistry;
        _aiHistoryStore = aiHistoryStore;
        _aiFingerprints = aiFingerprints;
        _aiNetworkWatcher = aiNetworkWatcher;
        _httpClientFactory = httpClientFactory;
        _taskScheduler = taskScheduler;
        _trayIcon = trayIcon;
        Doh = doh;
        _evolver = aiEvolver;
        ModsViewModel = modsViewModel;
                _networkTrafficMonitor = networkTrafficMonitor;
        _antivirusExclusion = antivirusExclusionService;
        _zapret2StatusService = zapret2StatusService;
        _zapret2DiagnosticsService = zapret2DiagnosticsService;
        _zapret2RecoveryService = zapret2RecoveryService;

        if (_antivirusExclusion is not null)
            _ = InitializeAntivirusExclusionAsync();

        if (_networkTrafficMonitor is not null)
        {
            _networkTrafficTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _networkTrafficTimer.Tick += OnNetworkTrafficTimerTick;
            _ = _networkTrafficMonitor.Sample();
            _networkTrafficTimer.Start();
        }

        // ── Инициализация feature ViewModels ──
        Diagnostics = new DiagnosticsViewModel(
            getEngineDir: () => EngineDir,
            getWinwsPath: () => WinwsPath,
            getWinDivertDllPath: () => WinDivertDllPath,
            getWinDivertSys64Path: () => WinDivertSys64Path,
            getWinDivertSysPath: () => WinDivertSysPath,
            addAppLog: msg => Logs.Add(msg));

        // ═══ ИСПРАВЛЕНО: передаём httpClientFactory + connectivityChecker в ServiceViewModel ═══
        Service = new ServiceViewModel(
            getEngineDir: () => EngineDir,
            getSelectedProfileDisplayName: () => SelectedProfile?.DisplayName,
            addAppLog: msg => Logs.Add(msg),
            httpClientFactory: _httpClientFactory,
            connectivityChecker: _connectivity);
        // ════════════════════════════════════════════════════════════════════════════════════════

        // Показ/скрытие глобального оверлея из ServiceViewModel
        Service.RequestShowOverlay = (title, content, closeCmd) =>
        {
            GlobalOverlayTitle = title;
            GlobalOverlayContent = content;
            GlobalOverlayCloseCommand = closeCmd;
            GlobalOverlayVisible = true;
        };
        Service.RequestHideOverlay = () => GlobalOverlayVisible = false;
        Service.RequestShowAutoTuneWindow = ShowAutoTuneWindow;
        Service.RequestHideAutoTuneWindow = HideAutoTuneWindow;

        Service.GetAutoTuneTargets = () =>
        {
            var sites = new List<string>();
            if (SiteYouTube) sites.Add("YouTube");
            if (SiteDiscord) sites.Add("Discord");
            if (SiteGoogle) sites.Add("Google");
            if (SiteTwitch) sites.Add("Twitch");
            if (SiteInstagram) sites.Add("Instagram");
            if (SiteTelegram) sites.Add("Telegram");
            if (SiteTikTok) sites.Add("TikTok");
            return sites
                .SelectMany(s => FluxRoute.Core.Services.ConnectivityChecker.BuiltinSites.TryGetValue(s, out var e) ? e : Enumerable.Empty<FluxRoute.Core.Models.TargetEntry>())
                .ToList();
        };

        Updates = new UpdatesViewModel(
            updater: _updater,
            appUpdater: _appUpdater,
            getEngineDir: () => EngineDir,
            getAutoUpdateEnabled: () => AutoUpdateEnabled,
            getCurrentEngineVersion: () => Updates.CurrentEngineVersion,
            setCurrentEngineVersion: v => Updates.CurrentEngineVersion = v,
            stopEngine: Stop,
            loadProfiles: LoadProfiles,
            refreshDiagnostics: RefreshDiagnostics,
            addAppLog: msg => Logs.Add(msg),
            addRecentLog: AddToRecentLogs,
            requestApplicationShutdown: RequestApplicationShutdownAsync,
            completeShutdownAsync: EnsureShutdownStartedAsync);

        Diagnostics.PropertyChanged += (_, e) => OnPropertyChanged(e.PropertyName);
        Service.PropertyChanged += (_, e) =>
        {
            OnPropertyChanged(e.PropertyName);
            if (e.PropertyName == nameof(ServiceViewModel.GameFilterEnabled))
            {
                OnPropertyChanged(nameof(ActiveServicesCount));
                OnPropertyChanged(nameof(ActiveServicesSummary));
            }
        };
        Updates.PropertyChanged += (_, e) => OnPropertyChanged(e.PropertyName);

        // ═══ v1.7.0: UI-Redesign — инициализация HostlistsViewModel ═══
        Hostlists = new HostlistsViewModel(
            getEngineDir: () => EngineDir,
            addLog: msg => Logs.Add(msg),
            onSaved: OnHostlistSaved);
        // ════════════════════════════════════════════════════════════

        Logs.Add("Приложение запущено.");
        AddToRecentLogs("🚀 Приложение запущено");
        var settings = _settingsService.Load();
        ApplySettings(settings);
        LoadProfiles();
        InitializeProfileWatcher();

        if (settings.LastProfileFileName is not null)
        {
            var last = Profiles.FirstOrDefault(p => p.FileName == settings.LastProfileFileName);
            if (last is not null) SelectedProfile = last;
        }

        if (settings.ProfileRatings.Count > 0)
        {
            RebuildProfileScores();
            foreach (var rating in settings.ProfileRatings)
            {
                var entry = ProfileScores.FirstOrDefault(s => s.FileName == rating.FileName);
                if (entry is not null && rating.Score > 0)
                    entry.SetScore(rating.Score / 100.0);
            }
            var sorted = ProfileScores.OrderByDescending(s => s.Score).ToList();
            ProfileScores.Clear();
            foreach (var s in sorted) ProfileScores.Add(s);
            Logs.Add("📊 Рейтинг стратегий восстановлен.");
        }
        _settingsLoaded = true;
        // Автозапуск приводим к виду «вход в систему без UAC» после загрузки настроек (issue #103):
        // до этого момента сеттеры настроек не должны трогать Планировщик и реестр.
        ApplyAutostartPlan(allowCreateTask: true);
        InitializeZapret2Status();

        if (!Directory.Exists(EngineDir) || Directory.GetFiles(EngineDir, "*.bat").Length == 0)
        {
            Logs.Add("⚠️ Папка engine/ не найдена. Скачиваем Flowseal...");
            AddToRecentLogs("⬇️ Скачивание Flowseal...");
            _ = Updates.AutoDownloadEngineAsync().ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    var ex = t.Exception?.InnerException ?? t.Exception;
                    Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        Logs.Add($"❌ Ошибка автоскачивания: {ex?.Message}");
                        AddToRecentLogs($"❌ Flowseal: {ex?.Message}");
                    });
                }
            }, TaskScheduler.Default);
        }
        DisableNativeUpdateCheck();
        Updates.CurrentEngineVersion = _updater.GetLocalVersion(EngineDir);
        _ = Updates.CheckOnStartupAsync();
        RefreshDiagnostics();
        Service.Refresh();

        if (HasUiDispatcher)
        {
            _uptimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _uptimeTimer.Tick += (_, _) => UpdateRuntimeInfo();
            _uptimeTimer.Start();
        }
        UpdateRuntimeInfo();
        _orchestrator = new OrchestratorService(
            getProfiles: () => Profiles,
            getActiveProfile: () => SelectedProfile,
            switchProfile: SwitchProfileAsync,
            getTargetsPath: () => TargetsPath,
            notifyScoreUpdate: UpdateProfileScoreAsync,
            connectivity: _connectivity
        );
        _orchestrator.StatusChanged += OnOrchestratorStatus;

        if (settings.ProfileRatings.Count > 0)
        {
            var saved = settings.ProfileRatings
                .Select(r => (profile: Profiles.FirstOrDefault(p => p.FileName == r.FileName), r.Score))
                .Where(x => x.profile is not null)
                .Select(x => (x.profile!, x.Score));
            _orchestrator.RestoreRankedProfiles(saved, settings.LastProfileFileName);
        }
        _aiOrchestrator = new AiOrchestratorService(
            () => Profiles,
            () => SelectedProfile,
            SwitchProfileAsync,
            RestoreProbeSelectionAsync,
            () => TargetsPath,
            UpdateProfileScoreAsync,
            () => EngineDir,
            BuildAiSettingsSnapshot,
            RefreshProfilesInternalAsync,
            IsTrackedProcessRunning,
            EnsureProtectionRunningAsync,
            connectivity,
            aiFingerprints,
            aiNetworkWatcher,
            aiRegistry,
            aiHistoryStore,
            aiBandit,
            aiEvolver,
            aiMaterializer);
        _aiOrchestrator.StatusChanged += OnOrchestratorStatus;

        if (HasUiDispatcher)
        {
            _orchestratorUiTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromSeconds(1) };
            _orchestratorUiTimer.Tick += (_, _) => UpdateOrchestratorNextCheck();
            _orchestratorUiTimer.Start();
        }
        _aiOrchestrator.SyncRegistryFromEngine();
        RebuildAiStrategyRows();
        InitializeTgProxyOnStartup();

        // ═══ v1.6.0: Автозапуск последнего профиля через 2.5 сек ═══
        if (AutoLaunchProfile && SelectedProfile is not null)
        {
            // ═══ v1.7.2 (ревью 2): автозапуск последнего профиля тоже идёт через общий барьер —
            // в том числе на случай, если пользователь успел остановить защиту за время задержки.
            var autoLaunchGeneration = _protectionLifecycle.Generation;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(2500).ConfigureAwait(false);
                    var started = await StartProtectionAutomaticallyAsync(
                            autoLaunchGeneration,
                            ProtectionRestartKind.Interactive,
                            "автозапуск последнего профиля",
                            precondition: () => SelectedProfile is not null && !IsRunning)
                        .ConfigureAwait(false);

                    if (started)
                        AddToRecentLogs($"🚀 Автозапуск профиля: {CurrentStrategy}");
                }
                catch (Exception ex)
                {
                    // Автозапуск не должен ломать основной запуск приложения
                    Trace.TraceError($"⚠ Ошибка автозапуска профиля: {ex.Message}");
                }
            });
        }
    }

    // ── Настройки ──
    private void ApplySettings(AppSettings settings)
    {
        _firstRunComplete = settings.FirstRunComplete;
        _selectedComponent = settings.SelectedComponent;
        OnPropertyChanged(nameof(ActiveComponentName));
        OnPropertyChanged(nameof(SelectedComponentDisplayName));
        NotifyEngineSummaryProperties();
        OrchestratorInterval = settings.OrchestratorInterval;
        OrchestratorEnabled = settings.OrchestratorEnabled;
        SiteYouTube = settings.SiteYouTube;
        SiteDiscord = settings.SiteDiscord;
        SiteGoogle = settings.SiteGoogle;
        SiteTwitch = settings.SiteTwitch;
        SiteInstagram = settings.SiteInstagram;
        SiteTelegram = settings.SiteTelegram;
        SiteTikTok = settings.SiteTikTok;
        UserCustomSitesText = string.Join("\n", settings.UserSites ?? new());

        // Миграция старых данных в новые списки менеджера доменов
        CustomTargetDomains.Clear();
        CustomExcludeDomains.Clear();

        if (settings.CustomTargetDomains?.Count > 0)
        {
            foreach (var s in settings.CustomTargetDomains) CustomTargetDomains.Add(s);
        }
        else if (settings.UserSites?.Count > 0)
        {
            foreach (var s in settings.UserSites.Where(x => !x.StartsWith("!"))) CustomTargetDomains.Add(s);
        }

        if (settings.CustomExcludeDomains?.Count > 0)
        {
            foreach (var s in settings.CustomExcludeDomains) CustomExcludeDomains.Add(s);
        }
        else if (settings.UserSites?.Count > 0)
        {
            foreach (var s in settings.UserSites.Where(x => x.StartsWith("!"))) CustomExcludeDomains.Add(s.TrimStart('!'));
        }

        // Вклад list-exclude-user.txt переносим отдельным полем. У настроек прежних версий такого
        // поля нет (null), и тогда объединённый набор разделяем, вычитая помеченные строки файла
        // доменов: они вклад другого файла. Пустой сохранённый список — настоящий вклад, поэтому
        // повторно его не разбираем: иначе домен из пометки, снятой пока приложение было закрыто,
        // вернулся бы в набор исключений и переехал бы в list-exclude-user.txt
        // (Codex P2, ревью #76 и pullrequestreview-5191366024).
        _hostlistExclusions.SetExcludeFileDomains(UserHostlistImporter.ResolveExcludeFileDomains(
            settings.CustomExcludeFileDomains,
            CustomExcludeDomains,
            UserHostlistImporter.ReadExclusionsFromFile(
                Path.Combine(EngineDir, "lists", UserHostlistImporter.TargetFileName),
                NormalizeDomainInput)));

        AutoUpdateEnabled = settings.AutoUpdateEnabled;
        AutoStartEnabled = settings.AutoStartEnabled;
        MinimizeToTray = settings.MinimizeToTray;
        StartupWindowMode = settings.StartupWindowMode;
        // ═══ v1.7.0: UI-Redesign ═══
        SimpleMode = settings.SimpleMode;
        // ═══ v1.6.0: Крестик сворачивает в трей ═══
        CloseToTray = settings.CloseToTray;
        RememberAdminChoice = settings.RememberAdminChoice;
        _adminChoiceContinueWithout = settings.AdminChoiceContinueWithout;
        // ═══════════════════════════════════════
        GameFilterProtocol = settings.GameFilterProtocol;
        ShowProfileSwitchWarning = settings.ShowProfileSwitchWarning;

        // ═══ v1.6.0 ═══
        EngineUpdatesAllowUnlistedVersions = settings.EngineUpdatesAllowUnlistedVersions;
        TaskSchedulerAutoStart = settings.TaskSchedulerAutoStart;
        HighPriorityStartupEnabled = settings.HighPriorityStartupEnabled;
        DelayedAutoStartSeconds = Math.Clamp(settings.DelayedAutoStartSeconds, 0, 300);
        AutoLaunchProfile = settings.AutoLaunchProfile;
        SyncDomainsWithUI = settings.SyncDomainsWithUI;
        DefaultProfileFileName = settings.DefaultProfileFileName; // Дефолтный профиль для триггеров

        settings.Ai ??= new AiSettings();
        AiEnabled = settings.Ai.Enabled;
        AiExplorationPermil = settings.Ai.ExplorationRatePermil;
        AiAutoDeleteBelowScore = settings.Ai.AutoDeleteBelowScore;

        // TG Proxy: нормализуем только отсутствующие/недопустимые значения, пользовательские
        // настройки сохраняем без миграций по совпадению с прежними значениями по умолчанию.
        TgProxyHost = string.IsNullOrWhiteSpace(settings.TgProxy.Host) || settings.TgProxy.Host == "0.0.0.0" ? "127.0.0.1" : settings.TgProxy.Host;
        // Любой допустимый порт может быть выбран пользователем. Не мигрируем 1080/3128/2080:
        // они валидны для встроенного listener, и такая миграция теряла пользовательский порт
        // при каждом перезапуске (issue #108).
        TgProxyPort = settings.TgProxy.Port is >= 1 and <= 65535
            ? settings.TgProxy.Port.ToString()
            : "1443";
        TgProxySecret = settings.TgProxy.Secret;
        TgProxyDomain = settings.TgProxy.Domain;
        TgProxyVerbose = settings.TgProxy.Verbose;
        TgProxyPreferIPv4 = settings.TgProxy.PreferIPv4;
        const string defaultTgProxyDcIps = "4:149.154.167.220";
        string savedTgProxyDcIps = (settings.TgProxy.DcIps ?? string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        // Пустое значение заменяем настройкой по умолчанию, пользовательское сохраняем.
        TgProxyDcIps = string.IsNullOrWhiteSpace(savedTgProxyDcIps)
            ? defaultTgProxyDcIps
            : savedTgProxyDcIps;
        TgProxyCfEnabled = settings.TgProxy.CfProxyEnabled;
        // Migrate the previous defaults: direct Telegram routes are faster for media,
        // while Cloudflare remains available as a fallback.
        bool legacyTgProxyDefaults = settings.TgProxy.PoolSize == 4
            && settings.TgProxy.BufKb == 256
            && settings.TgProxy.CfProxyPriority;
        TgProxyCfPriority = legacyTgProxyDefaults ? false : settings.TgProxy.CfProxyPriority;
        TgProxyCfDomainEnabled = settings.TgProxy.CfDomainEnabled;
        TgProxyCfDomain = settings.TgProxy.CfDomain;
        TgProxyCfWorkerDomains = settings.TgProxy.CfWorkerDomains;
        TgProxyAutoStartOnAppLaunch = settings.TgProxy.AutoStartOnAppLaunch;
        TgProxyBufKb = settings.TgProxy.BufKb == 0 ? "256" : settings.TgProxy.BufKb.ToString();
        TgProxyPoolSize = settings.TgProxy.PoolSize == 0 || legacyTgProxyDefaults ? "16" : settings.TgProxy.PoolSize.ToString();
        TgProxyLogMaxMb = settings.TgProxy.LogMaxMb == 0 ? "5.0" : settings.TgProxy.LogMaxMb.ToString();

        Presets.Clear();
        foreach (var p in settings.Presets ?? new())
            Presets.Add(p);
    }

    public void SaveSettings()
    {
        if (!_settingsLoaded) return;
        // Держим устаревшее поле UserCustomSitesText в синхроне с актуальными UI-списками:
        // иначе удалённые/очищенные домены мигрировали бы обратно при следующем запуске
        // (правка по Codex P1, одиннадцатый раунд).
        RefreshUserCustomSitesText();
        var settings = new AppSettings
        {
            LastProfileFileName = SelectedProfile?.FileName,
            SelectedComponent = _selectedComponent,
            FirstRunComplete = _firstRunComplete,
            DefaultProfileFileName = DefaultProfileFileName, // Дефолтный профиль для триггеров
            OrchestratorInterval = OrchestratorInterval,
            OrchestratorEnabled = OrchestratorEnabled,
            SiteYouTube = SiteYouTube,
            SiteDiscord = SiteDiscord,
            SiteGoogle = SiteGoogle,
            SiteTwitch = SiteTwitch,
            SiteInstagram = SiteInstagram,
            SiteTelegram = SiteTelegram,
            SiteTikTok = SiteTikTok,
            UserSites = UserCustomSitesText
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList(),
            CustomTargetDomains = CustomTargetDomains.ToList(),
            CustomExcludeDomains = CustomExcludeDomains.ToList(),
            // Вклад list-exclude-user.txt сохраняем отдельно от объединённого набора: из объединения
            // его не восстановить без потери снятых пометок «!domain» (Codex P2, ревью #76).
            CustomExcludeFileDomains = _hostlistExclusions.ExcludeFileDomains.ToList(),
            AutoUpdateEnabled = AutoUpdateEnabled,
            AutoStartEnabled = AutoStartEnabled,
            EngineUpdatesAllowUnlistedVersions = EngineUpdatesAllowUnlistedVersions,
            MinimizeToTray = MinimizeToTray,
            StartupWindowMode = StartupWindowMode,
            // ═══ v1.7.0: UI-Redesign ═══
            SimpleMode = SimpleMode,
            // ═══ v1.6.0: Крестик сворачивает в трей ═══
            CloseToTray = CloseToTray,
            RememberAdminChoice = RememberAdminChoice,
            AdminChoiceContinueWithout = _adminChoiceContinueWithout,
            // ═══════════════════════════════════════
            GameFilterProtocol = GameFilterProtocol,
            ShowProfileSwitchWarning = ShowProfileSwitchWarning,
            TaskSchedulerAutoStart = TaskSchedulerAutoStart,
            HighPriorityStartupEnabled = HighPriorityStartupEnabled,
            DelayedAutoStartSeconds = DelayedAutoStartSeconds,
            AutoLaunchProfile = AutoLaunchProfile,
            SyncDomainsWithUI = SyncDomainsWithUI,
            Ai = BuildAiSettingsSnapshot(),
            ProfileRatings = ProfileScores.Select(s => new ProfileRatingEntry
            {
                FileName = s.FileName,
                DisplayName = s.DisplayName,
                Score = s.Score
            }).ToList(),
            Doh = _settingsService.Load().Doh,
            TgProxy = new FluxRoute.Core.Services.TgProxySettings
            {
                Host = TgProxyHost,
                Port = int.TryParse(TgProxyPort, out var tgPort) ? tgPort : 1443,
                Secret = TgProxySecret,
                Domain = TgProxyDomain,
                Verbose = TgProxyVerbose,
                PreferIPv4 = TgProxyPreferIPv4,
                DcIps = TgProxyDcIps,
                CfProxyEnabled = TgProxyCfEnabled,
                CfProxyPriority = TgProxyCfPriority,
                CfDomainEnabled = TgProxyCfDomainEnabled,
                CfDomain = TgProxyCfDomain,
                CfWorkerDomains = TgProxyCfWorkerDomains,
                AutoStartOnAppLaunch = TgProxyAutoStartOnAppLaunch,
                BufKb = int.TryParse(TgProxyBufKb, out var bufKb) ? bufKb : 256,
                PoolSize = int.TryParse(TgProxyPoolSize, out var poolSize) ? poolSize : 16,
                LogMaxMb = double.TryParse(TgProxyLogMaxMb, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var logMb) ? logMb : 5.0
            },
            Presets = Presets.ToList()
        };
        _settingsService.Save(settings);
    }

    // ── UI-команды ──
    [RelayCommand]
    private void SelectTab(string index)
    {
        var selectedIndex = int.Parse(index);
        if (SimpleMode && selectedIndex is > 0 and not 7)
            return;

        if (SelectedTabIndex == 3
            && selectedIndex != 3
            && !Hostlists.TryLeave())
            return;

        SelectedTabIndex = selectedIndex;
    }

    [RelayCommand]
    private void OpenEngineFolder()
    {
        try
        {
            if (Directory.Exists(EngineDir))
                Process.Start(new ProcessStartInfo("explorer.exe", EngineDir) { UseShellExecute = true });
            else
                AddToRecentLogs("❌ Папка engine не найдена");
        }
        catch (Exception ex) { AddToRecentLogs($"❌ {ex.Message}"); }
    }

    [RelayCommand]
    private void ShowLogs() => SelectedTabIndex = 6;

    [RelayCommand]
    private void ToggleSettings() => OpenSettingsRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenAbout() => OpenAboutRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void ToggleLogs() => IsLogsVisible = !IsLogsVisible;

    // ═══ v1.7.0: UI-Redesign — открыть редактор стратегии ═══
    [RelayCommand]
    private void EditStrategy(ProfileItem? profile)
    {
        if (profile is null) return;
        var filePath = profile.FullPath;
        if (!File.Exists(filePath))
        {
            AddToRecentLogs($"❌ Файл не найден: {filePath}");
            return;
        }

        var editorVm = new StrategyEditorViewModel(filePath, onSaved: name =>
        {
            AddToRecentLogs($"✅ Стратегия сохранена: {name}");
        LoadProfiles();
        });

        var editorWindow = new StrategyEditorWindow { DataContext = editorVm, Owner = Application.Current.MainWindow };
        editorWindow.ShowDialog();
    }

    [RelayCommand]
    private void DeleteStrategy(ProfileItem? profile)
    {
        if (profile is null)
            return;

        if (!profile.IsUserCopy)
        {
            AddToRecentLogs($"⛔ Встроенную стратегию нельзя удалить: {profile.DisplayName}");
            return;
        }

        if (!CustomDialog.Show(
                "Удалить копию стратегии",
                $"Удалить «{profile.DisplayName}»?\nФайл будет удалён из engine.",
                "Удалить",
                "Отмена",
                isDanger: true))
            return;

        try
        {
            var wasSelected = SelectedProfile == profile;
            if (wasSelected && IsRunning)
                Stop();

            if (File.Exists(profile.FullPath))
                File.Delete(profile.FullPath);

            var backupPath = profile.FullPath + ".bak";
            if (File.Exists(backupPath))
                File.Delete(backupPath);
        LoadProfiles();
            AddToRecentLogs($"🗑 Копия стратегии удалена: {profile.DisplayName}");
        }
        catch (Exception ex)
        {
            AddToRecentLogs($"❌ Не удалось удалить копию стратегии: {ex.Message}");
        }
    }
    // ═════════════════════════════════════════════════════════

    [RelayCommand]
    private void OpenDiagnostics()
    {
        SelectedTabIndex = 5;
    }

    [RelayCommand]
    private void OpenLogs()
    {
        SelectedTabIndex = 6;
    }
    [RelayCommand]
    private async Task MainActionAsync()
    {
        if (!IsZapret2Selected)
        {
            if (IsRunning) Stop();
            else Start();
            return;
        }

        if (Zapret2Status.Status is ProtectionStatus.Starting or ProtectionStatus.Repairing)
            return;

        if (Zapret2Status.Winws2Running && !_zapret2UserStopped)
            await StopZapret2Async().ConfigureAwait(true);
        else
            await StartZapret2Async().ConfigureAwait(true);
    }

    private void AddToRecentLogs(string message)
    {
        RecentLogs.Add(message);
        while (RecentLogs.Count > 10)
            RecentLogs.RemoveAt(0);
        LastStatusMessage = message;
    }

    // ── Синхронизация пользовательских доменов с движком (winws.exe) ──
    private void OnHostlistSaved(string fileName, string content)
    {
        var target = fileName switch
        {
            UserHostlistImporter.TargetFileName => CustomTargetDomains,
            UserHostlistImporter.ExclusionFileName => CustomExcludeDomains,
            _ => null
        };

        if (target is null)
            return;

        var imported = UserHostlistImporter.Classify(fileName, content, NormalizeDomainInput);
        var isExclusionFile = fileName == UserHostlistImporter.ExclusionFileName;

        if (isExclusionFile)
        {
            // Содержимое этого файла — источник истины для своего набора (вкладка «Домены» пишет туда
            // же), а вклад файла доменов сохраняется: иначе помеченные в нём строки перестанут
            // попадать в --hostlist-exclude (Codex P2, ревью #76).
            //
            // Но синхронизация хранит в файле исключений и «зеркало» помеченных строк файла доменов
            // (движок читает исключения только отсюда). Такие строки принадлежат другому файлу,
            // поэтому при сохранении файла в редакторе они не становятся его собственным набором:
            // иначе снятая в файле доменов пометка «!domain» осталась бы в силе уже через файл
            // исключений (Codex P2, ревью pullrequestreview-5191366024).
            var generalFileMarkers = _hostlistExclusions.GeneralFileExclusions.Concat(
                UserHostlistImporter.ReadExclusionsFromFile(
                    Path.Combine(EngineDir, "lists", UserHostlistImporter.TargetFileName),
                    NormalizeDomainInput));

            ApplyHostlistExclusions(
                UserHostlistImporter.DeriveExcludeFileDomains(imported.Excludes, generalFileMarkers));
        }
        else
        {
            CustomTargetDomains.Clear();
            foreach (var domain in imported.Targets)
                CustomTargetDomains.Add(domain);

            // Помеченные строки («!domain») — исключения: раньше префикс просто отбрасывался и домен
            // попадал в целевые, а следующая синхронизация переписывала его в файл без пометки.
            _hostlistExclusions.SetGeneralFileExclusions(imported.Excludes);
            ApplyHostlistExclusions();
        }

        // Убираем устаревшие значения legacy-поля, иначе они снова попадут
        // в hostlist при следующей синхронизации или перезапуске приложения.
        UserCustomSitesText = string.Join(
            "\n",
            CustomTargetDomains.Concat(CustomExcludeDomains.Select(domain => $"!{domain}")));

        SaveSettings();
    }

    /// <summary>
    /// Приводит устаревшее поле <see cref="UserCustomSitesText"/> к актуальному набору
    /// UI-доменов (CustomTargetDomains + CustomExcludeDomains с префиксом «!»), чтобы legacy
    /// миграционный источник не возвращал удалённые/очищенные домены после перезапуска.
    /// </summary>
    private void RefreshUserCustomSitesText()
    {
        UserCustomSitesText = string.Join(
            "\n",
            CustomTargetDomains
                .Concat(CustomExcludeDomains.Select(domain => $"!{domain}")));
    }

    /// <summary>
    /// Пересобирает <see cref="CustomExcludeDomains"/> как объединение двух вкладов: набора вкладки
    /// «Домены» (он же вклад <c>list-exclude-user.txt</c>) и помеченных строк файла доменов
    /// (см. <see cref="UserHostlistExclusionSet"/>).
    /// <paramref name="excludeFileDomains"/> передаётся, когда вклад файла исключений только что
    /// заменён содержимым этого файла (сохранение в редакторе). Без аргумента вклад НЕ пересобирается
    /// из <see cref="CustomExcludeDomains"/>: объединение уже содержит помеченные строки файла
    /// доменов, поэтому снятая пометка «!domain» оставалась бы в силе и следующая синхронизация
    /// переносила бы домен в <c>list-exclude-user.txt</c> (Codex P2, ревью #76).
    /// </summary>
    private void ApplyHostlistExclusions(IReadOnlyList<string>? excludeFileDomains = null)
    {
        var effective = _hostlistExclusions.UpdateExclusions(excludeFileDomains);
        if (CustomExcludeDomains.Count == effective.Count
            && CustomExcludeDomains.SequenceEqual(effective, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        CustomExcludeDomains.Clear();
        foreach (var domain in effective)
            CustomExcludeDomains.Add(domain);
    }

    /// <summary>
    /// Убирает исключение из того источника, который им владеет: набора файла
    /// <c>list-exclude-user.txt</c> или пометки «!domain» файла доменов. Вкладка «Домены» показывает
    /// объединение вкладов, поэтому удаление только из UI-коллекции ничего не даёт: синхронизация
    /// перечитывает пометки файла доменов с диска и возвращает домен обратно, хотя в журнале уже
    /// написано, что он удалён (Codex P2, ревью pullrequestreview-5191401080).
    /// </summary>
    private void RemoveExclusionFromOwnerSource(string domain)
    {
        var target = NormalizeDomainInput(domain);
        if (target.Length == 0)
            return;

        // Домен может быть в обоих вкладах сразу: и в наборе list-exclude-user.txt, и в пометке
        // «!domain» файла доменов. Ранний выход после первого совпадения оставлял пометку, и
        // синхронизация, перечитав её с диска, возвращала домен обратно — хотя в журнале уже
        // написано об удалении (Codex P2, ревью pullrequestreview-5191575589).
        var (_, generalFileChanged) = _hostlistExclusions.RemoveDomainFromAllSources(target);

        if (generalFileChanged)
            RewriteGeneralFileMarkers(marker => string.Equals(marker, target, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Переписывает файл доменов, убирая из него помеченные строки, подходящие под условие.
    /// Файл правится точечно: комментарии, пустые строки, порядок и переводы строк остальных строк
    /// сохраняются. Без правки файла синхронизация перечитала бы пометки с диска и вернула исключения
    /// (Codex P2, ревью pullrequestreview-5191401080).
    /// </summary>
    private void RewriteGeneralFileMarkers(Func<string, bool> shouldRemove)
    {
        var path = Path.Combine(EngineDir, "lists", UserHostlistImporter.TargetFileName);
        try
        {
            if (!File.Exists(path))
                return;

            var rewritten = UserHostlistImporter.RemoveMarkerLines(
                File.ReadAllText(path),
                NormalizeDomainInput,
                shouldRemove);

            if (rewritten is null)
                return;

            try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
            File.WriteAllText(path, rewritten, new UTF8Encoding(false));
            AddToRecentLogs($"🗑 Пометки исключений обновлены в {UserHostlistImporter.TargetFileName}");
        }
        catch (Exception ex)
        {
            Logs.Add($"❌ Не удалось обновить {UserHostlistImporter.TargetFileName}: {ex.Message}");
        }
    }

    private void SyncCustomHostlist()
    {
        // v1.6.0: Пропускаем синхронизацию, если пользователь её отключил
        if (!SyncDomainsWithUI)
            return;

        try
        {
            var listsDir = Path.Combine(EngineDir, "lists");
            Directory.CreateDirectory(listsDir);
            var userHostlistPath = Path.Combine(listsDir, "list-general-user.txt");
            var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // UI-набор (вкладка "Домены") — единственный источник истины при синхронизации.
            // Устаревшее поле UserCustomSitesText сознательно НЕ подмешиваем: при удалении/очистке
            // доменов в интерфейсе обновляется только CustomTargetDomains, поэтому legacy-значение
            // возвращало бы удалённые домены обратно в файл (issue #89, правка по Codex).
            foreach (var d in CustomTargetDomains)
            {
                if (!string.IsNullOrWhiteSpace(d))
                    domains.Add(d.Trim());
            }

            // Записываем list-general-user.txt.
            // ═══ v1.7.1: идемпотентная синхронизация — не перезаписываем файл, если набор
            // доменов уже совпадает (меньше лишних перезаписей и кэш-проблем). UI-набор при
            // включённой синхронизации является источником истины, поэтому удаление домена
            // через интерфейс корректно убирает его и из файла.
            var orderedDomains = domains.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

            // Исключения собираются из двух файлов, поэтому вклад файла доменов перечитываем перед
            // записью: помеченные строки — из файла доменов, а набор вкладки «Исключения» — из
            // отдельно хранимого вклада list-exclude-user.txt (Codex P2, ревью #76: иначе после
            // перезапуска исключение выпадало из --hostlist-exclude, а домен из снятой пометки
            // возвращался в набор исключений).
            _hostlistExclusions.SetGeneralFileExclusions(
                UserHostlistImporter.ReadExclusionsFromFile(userHostlistPath, NormalizeDomainInput));
            var generalFileExclusions = _hostlistExclusions.GeneralFileExclusions
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (HostlistSyncPolicy.NeedsWrite(userHostlistPath, orderedDomains, domains.Count == 0))
            {
                if (orderedDomains.Count > 0 || generalFileExclusions.Count > 0)
                {
                    // Используем явное удаление + запись, чтобы избежать кэширования
                    if (File.Exists(userHostlistPath))
                    {
                        try { File.SetAttributes(userHostlistPath, FileAttributes.Normal); } catch { }
                    }
                    // Помеченные строки возвращаем в файл как есть: в набор целевых доменов они не
                    // входят, но именно из них собирается исключение для --hostlist-exclude.
                    File.WriteAllLines(
                        userHostlistPath,
                        orderedDomains.Concat(generalFileExclusions.Select(domain => $"!{domain}")),
                        new UTF8Encoding(false));
                    Logs.Add($"[Sync] Записано {orderedDomains.Count} доменов в list-general-user.txt");
                }
                else
                {
                    // Пустой список — удаляем файл или пишем комментарий
                    if (File.Exists(userHostlistPath))
                        File.Delete(userHostlistPath);
                    else
                        File.WriteAllText(userHostlistPath, "# custom domains empty\n", new UTF8Encoding(false));
                    Logs.Add("[Sync] list-general-user.txt очищен");
                }
            }
            else
            {
                Logs.Add("[Sync] list-general-user.txt без изменений");
            }

            // ═══ v1.6.0: Синхронизация list-exclude-user.txt ═══
            var excludeHostlistPath = Path.Combine(listsDir, UserHostlistImporter.ExclusionFileName);
            // Действующий набор исключений = вклад вкладки «Домены» (он же список файла) + помеченные
            // строки файла доменов. В list-exclude-user.txt пишем именно объединение: движок получает
            // исключения из самого файла (--hostlist-exclude), а помеченные строки файла доменов winws
            // не разбирает. Объединение считается заново из актуальных вкладов, поэтому домен из
            // снятой в файле доменов пометки в файл исключений не переезжает (Codex P2, ревью #76).
            ApplyHostlistExclusions();
            var excludeDomains = new HashSet<string>(_hostlistExclusions.Build(), StringComparer.OrdinalIgnoreCase);

            // ═══ v1.7.1: та же идемпотентность, что и для list-general-user.txt. Без неё старт
            // защиты переписывал файл из UI-коллекции и стирал комментарии и пустые строки,
            // которые пользователь только что сохранил в редакторе (Codex P2, ревью PR #76).
            var orderedExcludeDomains = excludeDomains.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            // Строка «!domain» здесь тоже исключение (list-exclude-user.txt читается целиком), поэтому
            // при сравнении префикс снимается, а не отбрасывается вместе со строкой: иначе файл
            // считался бы разошедшимся и переписывался бы с потерей комментариев
            // (Codex P2, ревью pullrequestreview-5191401080).
            if (HostlistSyncPolicy.NeedsWrite(
                excludeHostlistPath,
                orderedExcludeDomains,
                excludeDomains.Count == 0,
                markedLinesAreExclusions: true))
            {
                if (orderedExcludeDomains.Count > 0)
                {
                    if (File.Exists(excludeHostlistPath))
                    {
                        try { File.SetAttributes(excludeHostlistPath, FileAttributes.Normal); } catch { }
                    }
                    File.WriteAllLines(excludeHostlistPath, orderedExcludeDomains, new UTF8Encoding(false));
                    Logs.Add($"[Sync] Записано {excludeDomains.Count} исключений в list-exclude-user.txt");
                }
                else if (File.Exists(excludeHostlistPath))
                {
                    File.Delete(excludeHostlistPath);
                    Logs.Add("[Sync] list-exclude-user.txt очищен");
                }
            }
            else
            {
                Logs.Add("[Sync] list-exclude-user.txt без изменений");
            }
        }
        catch (Exception ex)
        {
            Logs.Add($"❌ Ошибка синхронизации hostlist-файлов: {ex.Message}");
            Logs.Add($"   Stack: {ex.StackTrace?.Split('\n')[0]}");
        }
    }

    // ═══ v1.7.0: НОВОЕ — исключения антивируса ═══
    [ObservableProperty]
    private string _antivirusExclusionStatus = string.Empty;

    [ObservableProperty]
    private bool _antivirusExclusionInProgress;

    [ObservableProperty]
    private bool _antivirusExclusionAvailable;

    public bool CanAddAntivirusExclusion => AntivirusExclusionAvailable && !AntivirusExclusionInProgress;

    partial void OnAntivirusExclusionAvailableChanged(bool value) => OnPropertyChanged(nameof(CanAddAntivirusExclusion));
    partial void OnAntivirusExclusionInProgressChanged(bool value) => OnPropertyChanged(nameof(CanAddAntivirusExclusion));

    private async Task InitializeAntivirusExclusionAsync()
    {
        try
        {
            AntivirusExclusionAvailable = await _antivirusExclusion!.IsAvailableAsync();
            if (!AntivirusExclusionAvailable)
                AntivirusExclusionStatus = "Microsoft Defender не найден. Добавление исключения недоступно.";
        }
        catch (Exception ex)
        {
            AntivirusExclusionAvailable = false;
            AntivirusExclusionStatus = $"Проверка Microsoft Defender не выполнена: {ex.Message}";
        }
    }

    /// <summary>
    /// Добавляет папку программы в исключения Защитника Windows.
    /// </summary>
    [RelayCommand]
    private async Task AddAntivirusExclusion()
    {
        if (_antivirusExclusion is null) return;
        if (!CanAddAntivirusExclusion) return;

        AntivirusExclusionInProgress = true;
        AntivirusExclusionStatus = "Добавление папки в исключения...";

        try
        {
            var appDir = AppContext.BaseDirectory;
            var result = await _antivirusExclusion.AddExclusionAsync(appDir);

            AntivirusExclusionStatus = result.Message;

            if (result.RequiresElevation)
            {
                AntivirusExclusionStatus = "⚠️ Требуются права администратора. Перезапустите программу от имени администратора.";
            }
            else if (!result.Success)
            {
                AntivirusExclusionStatus = $"❌ {result.Message}";
            }

            Logs.Add($"[Антивирус] {result.Message}");
        }
        catch (Exception ex)
        {
            AntivirusExclusionStatus = $"❌ Ошибка: {ex.Message}";
            Logs.Add($"[Антивирус] Ошибка: {ex.Message}");
        }
        finally
        {
            AntivirusExclusionInProgress = false;
        }
    }


    /// <summary>Есть ли UI-поток (в тестах и CLI приложения нет).</summary>
    private static bool HasUiDispatcher => Application.Current?.Dispatcher is not null;

    // ── Cleanup ──
    public void Cleanup()
    {
        // ═══ Ревью 10: последовательность завершения вызывает очистку сама, а тот же метод вызывается
        // ещё и при закрытии окна — повторный вызов не должен трогать уже освобождённые ресурсы. ═══
        if (_isCleaningUp)
            return;

        _isCleaningUp = true;
        // ═══ v1.7.2 (ревью): приложение завершается — автоматические перезапуски защиты запрещены,
        // иначе отложенный callback мог поднять winws.exe уже после закрытия окна.
        _protectionLifecycle.MarkShutdown();
        DisposeProfileWatcher();
        if (_orchestrator.IsRunning)
            _orchestrator.Stop();
        if (_aiOrchestrator.IsRunning)
            _aiOrchestrator.Stop();
        _uptimeTimer?.Stop();
        _orchestratorUiTimer?.Stop();
        if (_networkTrafficTimer is not null)
        {
            _networkTrafficTimer.Stop();
            _networkTrafficTimer.Tick -= OnNetworkTrafficTimerTick;
        }
        _hideWindowsCts?.Cancel();
        _hideWindowsCts?.Dispose();
        DisposeZapret2Status();
    }
}
