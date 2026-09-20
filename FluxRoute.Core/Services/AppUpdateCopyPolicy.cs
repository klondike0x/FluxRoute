namespace FluxRoute.Core.Services;

/// <summary>
/// Правила копирования файлов при обновлении FluxRoute (десктоп-приложения).
///
/// Движок Flowseal (<c>engine/</c>) и моды (<c>mods/</c>) принадлежат пользователю: движок
/// обновляется отдельным блоком, моды ставит сам пользователь. Обновление приложения не должно их
/// перезаписывать — иначе подменяется <c>engine\bin\WinDivert64.sys</c> у ещё загруженного драйвера
/// (issue #100) и теряются установленные моды. Правила используют и portable-обновление
/// (robocopy в BAT), и installer (installer/FluxRoute.iss), поэтому поведение обязано совпадать.
/// </summary>
public static class AppUpdateCopyPolicy
{
    /// <summary>Каталоги, которые обновление приложения никогда не перезаписывает.</summary>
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
            .Select(argument => argument.Contains(' ', StringComparison.Ordinal) && !argument.StartsWith('/')
                ? $"\"{argument}\""
                : argument);

        return string.Join(' ', quoted);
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
        var escaped = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory)).Replace("'", "''");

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
