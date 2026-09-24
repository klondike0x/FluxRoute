using System.IO;
using System.Text;

namespace FluxRoute.Core.Services;

/// <summary>Результат переписывания BAT-профиля под перехват вывода движка.</summary>
/// <param name="Rewritten">Создана ли пригодная к перехвату копия профиля.</param>
/// <param name="BatPath">Путь к копии (или исходный профиль, если переписать не удалось).</param>
/// <param name="RewrittenStartCommands">Сколько команд запуска переведено на <c>start /B</c>.</param>
/// <param name="Reason">Причина, по которой перехват недоступен (для журнала).</param>
public sealed record BatCaptureRewriteResult(
    bool Rewritten,
    string BatPath,
    int RewrittenStartCommands,
    string? Reason);

/// <summary>
/// Профили Flowseal запускают движок как <c>start "zapret: %~n0" /min "%BIN%winws.exe" …</c>, то есть
/// в отдельном окне консоли. Вывод такого дочернего процесса не попадает в потоки cmd.exe, поэтому
/// в BAT-режиме сообщения winws.exe об ошибке терялись (ревью 2, блокер 2).
///
/// Приём: BAT копируется во временный файл, в копии команды запуска переводятся на <c>start /B</c>
/// (процесс наследует консоль и наши перенаправленные потоки), а <c>%~dp0</c> и родственные
/// подстановки заменяются путями исходного профиля — копия остаётся самодостаточной и работает
/// даже если каталог движка доступен только на чтение.
/// </summary>
public static class BatLaunchDiagnostics
{
    /// <summary>Переменные вида %~dp0/%~n0/%~nx0/%~f0, которые использует BAT-профиль.</summary>
    private static readonly string[] ScriptPathVariables = ["%~dp0", "%~nx0", "%~n0", "%~f0"];

    /// <summary>
    /// Пытается создать копию профиля, пригодную для перехвата stdout/stderr движка.
    /// </summary>
    /// <param name="profileBatPath">Исходный BAT-профиль.</param>
    /// <param name="result">Результат переписывания.</param>
    /// <param name="targetDirectory">Каталог для копии (по умолчанию — временный каталог).</param>
    public static bool TryCreateCaptureFriendlyBat(
        string profileBatPath,
        out BatCaptureRewriteResult result,
        string? targetDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileBatPath);

        string fallback = profileBatPath;
        try
        {
            if (!File.Exists(profileBatPath))
            {
                result = new BatCaptureRewriteResult(false, fallback, 0, $"профиль не найден: {profileBatPath}");
                return false;
            }

            var lines = File.ReadAllLines(profileBatPath, Encoding.UTF8);
            var profileDirectory = Path.GetDirectoryName(Path.GetFullPath(profileBatPath)) ?? string.Empty;
            var profileName = Path.GetFileNameWithoutExtension(profileBatPath);
            var profileFileName = Path.GetFileName(profileBatPath);

            int rewrittenStartCommands = 0;
            var output = new List<string>(lines.Length);

            foreach (var line in lines)
            {
                var expanded = ExpandScriptPathVariables(line, profileDirectory, profileName, profileFileName, profileBatPath);

                var (rewrittenLine, rewrittenHere) = RewriteStartCommand(expanded);
                if (rewrittenHere)
                    rewrittenStartCommands++;

                output.Add(rewrittenLine);
            }

            if (rewrittenStartCommands == 0)
            {
                // Движок запускается не через `start` — переписывать нечего, но и вреда нет:
                // обычный процесс уже наследует наши перенаправленные потоки.
                result = new BatCaptureRewriteResult(false, fallback, 0,
                    "в профиле нет команды запуска через start (вывод движка и так идёт в перенаправленные потоки)");
                return false;
            }

            var directory = string.IsNullOrWhiteSpace(targetDirectory)
                ? Path.Combine(Path.GetTempPath(), "FluxRoute", "capture")
                : targetDirectory;
            Directory.CreateDirectory(directory);

            var capturePath = Path.Combine(
                directory,
                $"fluxroute-capture-{Guid.NewGuid():N}-{Path.GetFileNameWithoutExtension(profileBatPath)}.bat");

            // Кодировка без BOM: cmd.exe некорректно обрабатывает BOM в начале BAT-файла.
            File.WriteAllLines(capturePath, output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            result = new BatCaptureRewriteResult(
                Rewritten: true,
                BatPath: capturePath,
                RewrittenStartCommands: rewrittenStartCommands,
                Reason: null);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            result = new BatCaptureRewriteResult(false, fallback, 0, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Переводит <c>start "заголовок" [/min|/max|/wait]</c> на <c>start /B</c>, сохраняя остальную
    /// часть строки (включая продолжения через «^»).
    /// </summary>
    public static (string Line, bool Rewritten) RewriteStartCommand(string line)
    {
        ArgumentNullException.ThrowIfNull(line);

        var trimmed = line.TrimStart();
        if (!trimmed.StartsWith("start", StringComparison.OrdinalIgnoreCase))
            return (line, false);

        var afterStart = trimmed[5..];
        if (afterStart.Length == 0 || (afterStart[0] != ' ' && afterStart[0] != '\t'))
            return (line, false);

        afterStart = afterStart.TrimStart();
        if (afterStart.StartsWith("/B", StringComparison.OrdinalIgnoreCase))
            return (line, false); // уже наследует консоль

        var writer = new StringBuilder();

        // Заголовок окна: "..." или '...'
        var titleEnd = FindQuotedTitleEnd(afterStart);
        if (titleEnd > 0)
        {
            writer.Append(afterStart[titleEnd..].TrimStart());
        }
        else
        {
            writer.Append(afterStart);
        }

        var remainder = writer.ToString();
        bool hasContinuation = line.TrimEnd().EndsWith('^');
        if (hasContinuation && remainder.TrimEnd().EndsWith('^'))
            remainder = remainder.TrimEnd()[..^1].TrimEnd();
        // Убираем ключи окна, несовместимые с /B (наследование консоли).
        foreach (var windowSwitch in new[] { "/min", "/max", "/wait", "/i", "/high", "/low", "/normal", "/realtime", "/abovenormal", "/belownormal" })
        {
            remainder = RemoveSwitch(remainder, windowSwitch);
        }

        if (remainder.Length == 0)
            return (line, false);

        var indentation = line[..(line.Length - trimmed.Length)];
        // Пустой заголовок обязателен: иначе первый аргумент в кавычках cmd.exe считает заголовком,
        // а не путём к exe (Codex P1, ревью 1.7.2).
        var rewritten = $"{indentation}start \"\" /B {remainder}".TrimEnd();

        // Сохраняем «^» в конце строки как признак продолжения команды.
        if (hasContinuation)
            rewritten += " ^";

        return (rewritten, true);
    }

    private static int FindQuotedTitleEnd(string text)
    {
        if (text.Length == 0 || (text[0] != '"' && text[0] != '\''))
            return 0;

        var quote = text[0];
        var closing = text.IndexOf(quote, 1);
        return closing > 0 ? closing + 1 : 0;
    }

    private static string RemoveSwitch(string text, string switchName)
    {
        var index = text.IndexOf(switchName, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            var isSwitchBoundary = (index == 0 || char.IsWhiteSpace(text[index - 1]))
                && (index + switchName.Length == text.Length
                    || char.IsWhiteSpace(text[index + switchName.Length])
                    || text[index + switchName.Length] == '"');

            if (!isSwitchBoundary)
            {
                index = text.IndexOf(switchName, index + 1, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            var end = index + switchName.Length;
            while (end < text.Length && char.IsWhiteSpace(text[end]))
                end++;

            text = (text[..index] + text[end..]).TrimStart();
            index = text.IndexOf(switchName, StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }

    private static string ExpandScriptPathVariables(
        string line,
        string profileDirectory,
        string profileName,
        string profileFileName,
        string profileBatPath)
    {
        var directoryWithSlash = string.IsNullOrEmpty(profileDirectory)
            ? string.Empty
            : profileDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        return line
            .Replace("%~dp0", EscapeBatchPercent(directoryWithSlash), StringComparison.OrdinalIgnoreCase)
            .Replace("%~nx0", EscapeBatchPercent(profileFileName), StringComparison.OrdinalIgnoreCase)
            .Replace("%~f0", EscapeBatchPercent(profileBatPath), StringComparison.OrdinalIgnoreCase)
            .Replace("%~n0", EscapeBatchPercent(profileName), StringComparison.OrdinalIgnoreCase);
    }

    private static string EscapeBatchPercent(string value) => value.Replace("%", "%%", StringComparison.Ordinal);
}
