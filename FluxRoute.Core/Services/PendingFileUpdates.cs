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

        // ═══ Ревью 6: проверяем и сам каталог движка (junction/symlink в пути), и целевой файл —
        // символические ссылки, junction-точки и жёсткие ссылки (последние не помечены ReparsePoint). ═══
        if (FileLinkInspector.HasReparsePointInPath(engineRoot))
            return false;

        if (FileLinkInspector.HasReparsePointInPath(full))
            return false;

        if (FileLinkInspector.HasExtraHardLinks(full))
            return false;

        return true;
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

            // ═══ Ревью 8: и сам отложенный файл проверяем на ссылки — иначе подмена .new на
            // символическую/жёсткую ссылку увела бы запись за пределы каталога движка. ═══
            if (FileLinkInspector.HasReparsePointInPath(staged) || FileLinkInspector.HasExtraHardLinks(staged))
            {
                rejected.Add(relative);
                continue;
            }

            try
            {
                if (TryReplaceFromStaged(staged, target))
                {
                    applied++;
                }
                else
                {
                    // Файл уже заменён кем-то другим — считаем запись выполненной, чтобы не зацикливаться.
                    if (!File.Exists(staged))
                        applied++;
                    else
                        rejected.Add(relative);
                }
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

    /// <summary>
    /// Заменяет целевой файл содержимым отложенного (ревью 9).
    ///
    /// Отложенный файл открывается с <see cref="FileShare.Read"/>: пока он удерживается, подменить его
    /// по пути нельзя, поэтому проверка ссылок и копирование относятся к одному и тому же файлу.
    /// Запись выполняется во временный файл рядом с целью и затем атомарно переименовывается, поэтому
    /// целевой файл никогда не бывает частично записанным.
    /// </summary>
    private static bool TryReplaceFromStaged(string staged, string target)
    {
        // ═══ Ревью 10: поток освобождается на ВСЕХ путях выхода (раньше при обнаружении ссылки
        // дескриптор оставался открытым до сборки мусора). ═══
        var source = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read);

        var temporary = target + ".replacement";
        try
        {
            // Проверка по уже открытому дескриптору: число жёстких ссылок и обычность файла.
            if (FileLinkInspector.HasExtraHardLinks(staged) || FileLinkInspector.HasReparsePointInPath(staged))
                return false;

            // Копирование выполняется, пока исходный файл удерживается открытым.
            using (var destination = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(destination);
                destination.Flush(flushToDisk: true);
            }
        }
        finally
        {
            // ═══ Удерживающий дескриптор закрывается до переименования: иначе удалить отложенный файл
            // нельзя (он открыт без FileShare.Delete), а замена осталась бы неприменённой. ═══
            source.Dispose();
        }

        try
        {
            File.Move(temporary, target, overwrite: true);
            File.Delete(staged);
            return true;
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            catch (IOException)
            {
                // Временный файл останется до следующего запуска — это не влияет на результат замены.
            }
        }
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

    /// <summary>
    /// Снимает отложенную замену файла, если актуальная версия уже записана в каталог движка.
    /// Сначала удаляется устаревший <c>.new</c>, затем путь убирается из маркера. При ошибке
    /// обновление откатывается, а прежняя очередь восстанавливается из backup.
    /// </summary>
    public static void RemovePending(string engineDirectory, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        var normalized = relativePath.Trim();
        if (!IsSafeRelativePath(engineDirectory, normalized))
            throw new ArgumentException($"Путь выходит за пределы каталога движка: {normalized}", nameof(relativePath));

        var markerPath = Path.Combine(engineDirectory, MarkerFileName);
        var markerExists = File.Exists(markerPath);
        List<string> pending = [];
        if (markerExists)
        {
            pending = File.ReadAllLines(markerPath)
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
                .ToList();
        }

        var staged = Path.Combine(engineDirectory, normalized) + PendingSuffix;

        // Сначала убираем .new: если процесс прервётся до переписывания маркера, при следующем
        // запуске запись без .new будет просто отброшена. Обратный порядок оставил бы осиротевший файл.
        File.Delete(staged);

        // Осиротевшую копию без записи в маркере всё равно убираем: актуальный файл уже записан.
        if (!markerExists || !pending.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            return;

        var remaining = pending
            .Where(path => !string.Equals(path, normalized, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (remaining.Count == 0)
            File.Delete(markerPath);
        else
            File.WriteAllLines(markerPath, remaining, Encoding.UTF8);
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
