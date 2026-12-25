using System.IO;
namespace FluxRoute.Updater.Services;

/// <summary>
/// Приватный рабочий каталог для проверки манифеста релиза (ревью 5).
///
/// Раньше манифест и подпись писались в <c>%TEMP%</c> под общими именами
/// (<c>SHA256SUMS.txt</c>, <c>SHA256SUMS.txt.asc</c>): содержимое файла между проверкой хеша и
/// GPG-проверкой мог заменить любой процесс, и подпись относилась бы уже к другому манифесту.
/// Теперь под каждый запуск создаётся уникальный каталог, а после проверки подписи содержимое
/// манифеста перепроверяется по хешу — подмена в промежутке обнаруживается.
/// </summary>
public sealed class UpdateManifestWorkspace : IDisposable
{
    private bool _disposed;

    public UpdateManifestWorkspace(string? rootDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(Path.GetTempPath(), "FluxRoute")
            : rootDirectory;

        DirectoryPath = Path.Combine(root, "update-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(DirectoryPath);
    }

    /// <summary>Уникальный каталог этого запуска проверки.</summary>
    // Имя свойства не совпадает с типом Directory, чтобы не конфликтовать с System.IO.Directory.
    public string DirectoryPath { get; }

    /// <summary>Путь к манифесту внутри приватного каталога.</summary>
    public string ManifestPath => Path.Combine(DirectoryPath, UpdateIntegrityPolicy.ManifestFileName);

    /// <summary>Путь к файлу подписи внутри приватного каталога.</summary>
    public string SignaturePath => Path.Combine(DirectoryPath, UpdateSignaturePolicy.SignatureFileName);

    /// <summary>
    /// Проверяет, что каталог и файлы принадлежат этому рабочему каталогу
    /// (защита от подмены через переданный извне путь).
    /// </summary>
    public bool Contains(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var full = Path.GetFullPath(path);
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(DirectoryPath)) + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        try
        {
            if (System.IO.Directory.Exists(DirectoryPath))
                System.IO.Directory.Delete(DirectoryPath, recursive: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Каталог во временной папке; если удалить не удалось, его уберёт система.
        }
    }
}
