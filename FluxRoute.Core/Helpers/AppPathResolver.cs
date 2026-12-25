namespace FluxRoute.Core.Helpers;

/// <summary>
/// Пути, связанные с текущим приложением.
///
/// ═══ Ревью 2: <c>Assembly.Location</c> в single-file публикации всегда возвращает пустую строку
/// (предупреждение IL3000), поэтому путь к исполняемому файлу берётся из
/// <see cref="Environment.ProcessPath"/> или из каталога приложения.
/// </summary>
public static class AppPathResolver
{
    /// <summary>Имя исполняемого файла приложения.</summary>
    public const string ExecutableName = "FluxRoute.exe";

    /// <summary>Полный путь к исполняемому файлу приложения.</summary>
    public static string ExecutablePath { get; } = ResolveExecutablePath();

    /// <summary>Путь к исполняемому файлу приложения или null, если определить не удалось.</summary>
    public static string? TryGetExecutablePath()
    {
        var path = ExecutablePath;
        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    private static string ResolveExecutablePath()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath))
            return processPath!;

        try
        {
            var candidate = Path.Combine(AppContext.BaseDirectory, ExecutableName);
            if (File.Exists(candidate))
                return candidate;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Ниже вернём пустую строку — вызывающая сторона обработает отсутствие пути.
        }

        return string.Empty;
    }
}