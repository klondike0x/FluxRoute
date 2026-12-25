namespace FluxRoute.Core.Services;

/// <summary>
/// Правила копирования файлов при обновлении FluxRoute (десктоп-приложения).
///
/// Движок Flowseal (<c>engine/</c>) и моды (<c>mods/</c>) принадлежат пользователю: обновление
/// приложения сохраняет файлы движка и моды. Bundled <c>engine\flowseal-pin.txt</c> обновляется
/// отдельно как метаданные доверия релиза. Это не подменяет <c>engine\bin\WinDivert64.sys</c> у ещё
/// загруженного драйвера (issue #100) и не удаляет установленные моды. Правила используют portable-обновление
/// (robocopy в BAT), и installer (installer/FluxRoute.iss), поэтому поведение обязано совпадать.
/// </summary>
public static class AppUpdateCopyPolicy
{
    /// <summary>Каталоги, исключённые из рекурсивной копии приложения.</summary>
    public static readonly string[] PreservedDirectories = ["engine", "mods"];

    /// <summary>Пользовательские файлы в каталоге приложения, которые тоже не перезаписываем.</summary>
    public static readonly string[] PreservedFiles =
    [
        "fluxroute-settings.json",
        "fluxroute-settings.json.bak"
    ];

    /// <summary>
    /// Аргументы robocopy для портативного обновления: копируем всё, кроме пользовательских
    /// каталогов и настроек. Возвращает именно те аргументы, которые попадают в BAT-заменщик,
    /// чтобы тест проверял тот же набор, что выполняется у пользователя.
    /// </summary>
    public static IReadOnlyList<string> BuildRobocopyArguments(string sourceDirectory, string targetDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);

        var arguments = new List<string>
        {
            sourceDirectory,
            targetDirectory,
            "/E",      // каталоги с вложениями, включая пустые
            "/XD"      // engine/ и mods/ остаются как есть: это пользовательские данные
        };

        // Каждый каталог передаём отдельным аргументом: robocopy принимает список путей после /XD
        // до следующего ключа, а склейка через пробел превратила бы «engine mods» в одно имя.
        arguments.AddRange(PreservedDirectories);
        arguments.Add("/XF"); // настройки пользователя тоже не затираем
        arguments.AddRange(PreservedFiles);
        arguments.AddRange(
        [
            // ═══ Ревью 4: /IS /IT — копировать одинаковые по размеру и времени файлы.
            // Без них обновление могло «пропустить» файл, совпавший по размеру и timestamp,
            // из-за чего тест обновления был недетерминированным. ═══
            "/IS", "/IT",
            "/R:2", "/W:1",                      // короткие повторы: файлы могут быть заняты
            "/NFL", "/NDL", "/NJH", "/NJS", "/NP" // тихий вывод: BAT показывает своё
        ]);

        return arguments;
    }

    /// <summary>Готовая команда robocopy (без <c>robocopy.exe</c>) для BAT-заменщика.</summary>
    public static string BuildRobocopyCommand(string sourceDirectory, string targetDirectory)
    {
        var quoted = BuildRobocopyArguments(sourceDirectory, targetDirectory)
            .Select(argument => !argument.StartsWith('/')
                ? $"\"{argument.Replace("%", "%%", StringComparison.Ordinal)}\""
                : argument);

        return string.Join(' ', quoted);
    }

    /// <summary>
    /// Копирует только bundled pin движка при обновлении приложения: остальные файлы engine/ остаются
    /// пользовательскими и не перезаписываются, но старая или отсутствующая трассировка доверия
    /// не должна блокировать новую версию движка.
    /// </summary>
    public static string BuildEnginePinRobocopyCommand(string sourceRoot, string targetRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetRoot);

        var sourceEngine = Path.Combine(sourceRoot, "engine");
        var targetEngine = Path.Combine(targetRoot, "engine");
        var arguments = new[]
        {
            sourceEngine, targetEngine, "flowseal-pin.txt",
            "/IS", "/IT", "/R:2", "/W:1", "/NFL", "/NDL", "/NJH", "/NJS", "/NP"
        };
        return string.Join(' ', arguments.Select(argument => argument.StartsWith('/')
            ? argument
            : $"\"{argument.Replace("%", "%%", StringComparison.Ordinal)}\""));
    }

    /// <summary>BAT-проверка bundled engine pin с экранированием процента для cmd.exe.</summary>
    public static string BuildEnginePinExistsCommand(string sourceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRoot);
        var pinPath = Path.Combine(sourceRoot, "engine", "flowseal-pin.txt")
            .Replace("%", "%%", StringComparison.Ordinal);
        return $"if not exist \"{pinPath}\" goto update_abort_engine_pin";
    }

    /// <summary>
    /// Команда, обновляющая время изменения всех файлов пакета перед копированием.
    ///
    /// ═══ Ревью 6: robocopy иногда пропускает файл с тем же размером и тем же временем изменения
    /// даже при /IS (проверено воспроизведением: 2 из 20 запусков). Чтобы обновление файлов
    /// приложения было предсказуемым, перед robocopy время изменения файлов пакета сдвигается на
    /// текущее — тогда источник гарантированно новее установленных файлов. ═══
    /// </summary>
    public static string BuildTouchSourceCommand(string sourceDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        var escaped = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory))
            .Replace("%", "%%", StringComparison.Ordinal)
            .Replace("'", "''", StringComparison.Ordinal);

        return "powershell -NoProfile -ExecutionPolicy Bypass -Command \"Get-ChildItem -LiteralPath '"
            + escaped
            + "' -Recurse -File -ErrorAction SilentlyContinue | ForEach-Object { $_.LastWriteTime = Get-Date }\"";
    }

    /// <summary>
    /// Успешен ли код возврата robocopy. У robocopy 0..7 — успешные исходы (в том числе
    /// «файлы скопированы с заменами»), 8 и выше — ошибка.
    /// </summary>
    public static bool IsCopySuccessful(int robocopyExitCode) => robocopyExitCode is >= 0 and < 8;

    /// <summary>Расшифровка кода возврата robocopy для журнала обновления.</summary>
    public static string DescribeExitCode(int robocopyExitCode) => robocopyExitCode switch
    {
        0 => "файлы уже актуальны",
        1 => "файлы скопированы",
        2 => "есть лишние файлы в целевом каталоге",
        3 => "файлы скопированы, в целевом каталоге есть лишние файлы",
        4 => "обнаружены несовпадающие файлы",
        5 => "файлы скопированы, часть несовпадающих осталась",
        6 => "есть лишние и несовпадающие файлы",
        7 => "файлы скопированы, есть лишние и несовпадающие файлы",
        _ => $"ошибка копирования (код {robocopyExitCode})"
    };

    /// <summary>Файл движка, потеря которого ломает запуск защиты (issue #100).</summary>
    public const string WinDivertDriverRelativePath = @"engine\bin\WinDivert64.sys";
}
