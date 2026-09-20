using System.Text;

namespace FluxRoute.Core.Services;

/// <summary>Итог применения отложенных файлов обновления.</summary>
/// <param name="Applied">Сколько файлов удалось заменить.</param>
/// <param name="Remaining">Файлы, которые всё ещё заняты и остаются отложенными.</param>
/// <param name="Rejected">Записи, отклонённые проверкой пути (выход за пределы каталога движка и т.п.).</param>
public sealed record PendingFilesResult(
    int Applied,
    IReadOnlyList<string> Remaining,
    IReadOnlyList<string> Rejected = null!);

/// <summary>
/// Отложенная замена файлов движка (ревью 4).
///
/// Раньше обновление останавливало общую службу драйвера <c>WinDivert</c> и завершало чужие
/// <c>winws.exe</c>, чтобы освободить <c>engine\bin\WinDivert64.sys</c>. Это затрагивало другие
/// программы обхода DPI. Теперь занятый файл сохраняется рядом как <c>&lt;файл&gt;.new</c> и
/// записывается в маркер <c>engine\pending-update.txt</c>; при следующем запуске приложения
/// (до старта защиты) файл заменяется, когда его уже никто не держит.
/// </summary>
public static class PendingFileUpdates
{
    /// <summary>Имя файла-маркера в каталоге движка.</summary>
    public const string MarkerFileName = "pending-update.txt";

    /// <summary>Суффикс отложенного файла.</summary>
    public const string PendingSuffix = ".new";

    /// <summary>Записывает относительные пути файлов, замену которых нужно повторить.</summary>
    public static void Record(string engineDirectory, IEnumerable<string> relativePaths)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineDirectory);
        ArgumentNullException.ThrowIfNull(relativePaths);

        var paths = relativePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (paths.Count == 0)
            return;

        Directory.CreateDirectory(engineDirectory);
        var markerPath = Path.Combine(engineDirectory, MarkerFileName);

        var known = new HashSet<string>(Read(engineDirectory), StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
            known.Add(path);

        File.WriteAllLines(markerPath, known.OrderBy(p => p, StringComparer.OrdinalIgnoreCase), Encoding.UTF8);
    }

    /// <summary>Читает список отложенных файлов (пусто, если маркера нет).</summary>
    public static IReadOnlyList<string> Read(string engineDirectory)
    {
        if (string.IsNullOrWhiteSpace(engineDirectory))
            return [];

        var markerPath = Path.Combine(engineDirectory, MarkerFileName);
        if (!File.Exists(markerPath))
            return [];

        try
        {
            return File.ReadAllLines(markerPath)
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
                .ToList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [];
        }
    }

    /// <summary>
    /// Проверяет относительный путь из маркера: он должен оставаться внутри каталога движка.
    /// Отклоняются абсолютные и корневые пути, переходы через <c>..</c>, буквы диска,
    /// недопустимые символы, символические ссылки и жёсткие ссылки (ревью 5).
    /// </summary>
    public static bool IsSafeRelativePath(string engineDirectory, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(engineDirectory) || string.IsNullOrWhiteSpace(relativePath))
            return false;

        var candidate = relativePath.Trim();

        if (Path.IsPathRooted(candidate) || candidate.Contains(':', StringComparison.Ordinal))
            return false;

        if (candidate.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return false;

        var engineRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(engineDirectory));
        string full;

        try
        {
            full = Path.GetFullPath(Path.Combine(engineRoot, candidate));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }

        var prefix = engineRoot + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        // Символические и жёсткие ссылки: замена файла по такой ссылке увела бы запись за пределы engine/.
        if (HasReparsePoint(engineRoot, full))
            return false;

        return true;
    }

    private static bool HasReparsePoint(string engineRoot, string fullPath)
    {
        try
        {
            var current = engineRoot;

            foreach (var segment in Path.GetRelativePath(engineRoot, fullPath).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, segment);

                if (!File.Exists(current) && !Directory.Exists(current))
                    continue;

                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return true;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Не удалось прочитать атрибуты — считаем путь небезопасным.
            return true;
        }

        return false;
    }

    /// <summary>
    /// Применяет отложенные файлы: заменяет занятые ранее файлы, если они уже свободны.
    /// Возвращает число применённых файлов и список оставшихся.
    /// </summary>
    public static PendingFilesResult Apply(string engineDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineDirectory);

        var pending = Read(engineDirectory);
        if (pending.Count == 0)
            return new PendingFilesResult(0, []);

        var applied = 0;
        List<string> remaining = [];
        List<string> rejected = [];

        foreach (var relative in pending)
        {
            // ═══ Ревью 5: путь из маркера не должен выходить за пределы каталога движка. ═══
            if (!IsSafeRelativePath(engineDirectory, relative))
            {
                rejected.Add(relative);
                continue;
            }

            var target = Path.Combine(engineDirectory, relative);
            var staged = target + PendingSuffix;

            if (!File.Exists(staged))
            {
                // Отложенного файла больше нет — запись неактуальна.
                applied++;
                continue;
            }

            try
            {
                if (File.Exists(target))
                    File.Replace(staged, target, destinationBackupFileName: null, ignoreMetadataErrors: true);
                else
                    File.Move(staged, target);

                applied++;
            }
            catch (IOException)
            {
                remaining.Add(relative);
            }
            catch (UnauthorizedAccessException)
            {
                remaining.Add(relative);
            }
        }

        WriteMarker(engineDirectory, remaining);
        return new PendingFilesResult(applied, remaining, rejected);
    }

    /// <summary>Сохраняет отложенную версию файла и отмечает его в маркере.</summary>
    public static void DeferFile(string engineDirectory, string sourceFile, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFile);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        if (!IsSafeRelativePath(engineDirectory, relativePath))
            throw new ArgumentException($"Путь выходит за пределы каталога движка: {relativePath}", nameof(relativePath));

        var target = Path.Combine(engineDirectory, relativePath);
        var targetDirectory = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(targetDirectory))
            Directory.CreateDirectory(targetDirectory);

        File.Copy(sourceFile, target + PendingSuffix, overwrite: true);
        Record(engineDirectory, [relativePath]);
    }

    /// <summary>Удаляет маркер отложенных обновлений.</summary>
    public static void Clear(string engineDirectory)
    {
        if (string.IsNullOrWhiteSpace(engineDirectory))
            return;

        var markerPath = Path.Combine(engineDirectory, MarkerFileName);
        try
        {
            if (File.Exists(markerPath))
                File.Delete(markerPath);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Маркер не критичен: при следующем запуске попробуем снова.
        }
    }

    private static void WriteMarker(string engineDirectory, IReadOnlyList<string> remaining)
    {
        var markerPath = Path.Combine(engineDirectory, MarkerFileName);

        if (remaining.Count == 0)
        {
            try
            {
                if (File.Exists(markerPath))
                    File.Delete(markerPath);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Не критично.
            }

            return;
        }

        File.WriteAllLines(markerPath, remaining, Encoding.UTF8);
    }
}
