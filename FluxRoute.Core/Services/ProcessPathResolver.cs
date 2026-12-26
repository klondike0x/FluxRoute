using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FluxRoute.Core.Services;

/// <summary>
/// Определяет путь к исполняемому файлу процесса через <c>QueryFullProcessImageName</c>.
///
/// В отличие от <see cref="Process.MainModule"/>, этот вызов не перечисляет модули процесса,
/// поэтому не может «зависнуть» на чужом или защищённом процессе (ревью 4). Для процессов без
/// прав чтения возвращает null.
/// </summary>
public static class ProcessPathResolver
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    /// <summary>Путь к исполняемому файлу процесса или null, если его нельзя получить.</summary>
    public static string? Resolve(int pid)
    {
        if (pid <= 0)
            return null;

        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessQueryLimitedInformation, bInheritHandle: false, (uint)pid);
            if (handle == IntPtr.Zero)
                return null;

            var buffer = new char[1024];
            var size = (uint)buffer.Length;
            return QueryFullProcessImageName(handle, 0, buffer, ref size)
                ? new string(buffer, 0, (int)size)
                : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                try { CloseHandle(handle); } catch (Win32Exception) { }
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
