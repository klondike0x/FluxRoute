using System.ComponentModel;
using System.Runtime.InteropServices;

namespace FluxRoute.Core.Services;

/// <summary>
/// Проверка ссылок файловой системы (ревью 6): символические ссылки, junction-точки и жёсткие ссылки.
///
/// Жёсткая ссылка не помечена <see cref="FileAttributes.ReparsePoint"/>, поэтому одной проверки
/// атрибутов недостаточно: для неё читается число ссылок на файл через <c>GetFileInformationByHandle</c>.
/// </summary>
public static class FileLinkInspector
{
    /// <summary>Есть ли в пути (включая сам путь) компонент-ссылка (symlink/junction).</summary>
    public static bool HasReparsePointInPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root))
                return false;

            var current = root;
            foreach (var segment in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);

                if (!File.Exists(current) && !Directory.Exists(current))
                    continue;

                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Не удалось прочитать атрибуты — считаем путь подозрительным.
            return true;
        }
    }

    /// <summary>
    /// Число жёстких ссылок на файл (1 — обычный файл). false, если узнать не удалось.
    /// </summary>
    public static bool TryGetHardLinkCount(string path, out uint linkCount)
    {
        linkCount = 0;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = CreateFile(
                path,
                0,
                FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero,
                FileMode.Open,
                0,
                IntPtr.Zero);

            if (handle == new IntPtr(-1))
                return false;

            if (!GetFileInformationByHandle(handle, out var info))
                return false;

            linkCount = info.NumberOfLinks;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
        finally
        {
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            {
                try { CloseHandle(handle); } catch (Win32Exception) { }
            }
        }
    }

    /// <summary>Файл имеет более одной жёсткой ссылки (значит, на него смотрят из другого места).</summary>
    public static bool HasExtraHardLinks(string path) =>
        TryGetHardLinkCount(path, out var count) && count > 1;

    /// <summary>Создаёт жёсткую ссылку (используется в тестах и диагностике).</summary>
    public static bool TryCreateHardLink(string linkPath, string targetPath)
    {
        try
        {
            return CreateHardLinkNative(linkPath, targetPath, IntPtr.Zero);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private const uint FileFlagBackupSemantics = 0x02000000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        FileShare dwShareMode,
        IntPtr lpSecurityAttributes,
        FileMode dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(IntPtr hFile, out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateHardLinkW")]
    private static extern bool CreateHardLinkNative(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
