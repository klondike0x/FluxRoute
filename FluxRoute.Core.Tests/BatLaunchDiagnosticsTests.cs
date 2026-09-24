using System.Diagnostics;
using System.Text;
using FluxRoute.Core.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Ревью 2, блокер 2: профили Flowseal запускают winws.exe через `start "…" /min` в отдельном окне,
/// поэтому вывод движка в BAT-режиме терялся. Здесь проверяется и переписывание профиля, и —
/// на реальном дочернем процессе — что после переписывания stdout/stderr движка действительно
/// попадают в перенаправленные потоки, а без него нет.
/// </summary>
public sealed class BatLaunchDiagnosticsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "FluxRouteBatTests", Guid.NewGuid().ToString("N"));

    public BatLaunchDiagnosticsTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void RewriteStartCommand_ConvertsMinimizedStartToBackgroundStart()
    {
        const string line = "start \"zapret: %~n0\" /min \"%BIN%winws.exe\" --wf-tcp=443 ^";

        var (rewritten, changed) = BatLaunchDiagnostics.RewriteStartCommand(line);

        Assert.True(changed);
        Assert.StartsWith("start \"\" /B ", rewritten, StringComparison.Ordinal);
        Assert.Contains("\"%BIN%winws.exe\"", rewritten, StringComparison.Ordinal);
        Assert.Contains("--wf-tcp=443", rewritten, StringComparison.Ordinal);
        Assert.EndsWith("^", rewritten, StringComparison.Ordinal);
        Assert.False(rewritten.TrimEnd().EndsWith("^ ^", StringComparison.Ordinal));
        Assert.DoesNotContain("/min", rewritten, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("zapret:", rewritten, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("start /B \"%BIN%winws.exe\" --wf-tcp=443")]
    [InlineData("echo запуск профиля")]
    [InlineData("rem start \"t\" /min \"%BIN%winws.exe\"")]
    [InlineData("started")]
    public void RewriteStartCommand_LeavesOtherLinesUntouched(string line)
    {
        var (rewritten, changed) = BatLaunchDiagnostics.RewriteStartCommand(line);

        Assert.False(changed);
        Assert.Equal(line, rewritten);
    }

    [Fact]
    public void TryCreateCaptureFriendlyBat_SubstitutesScriptPathVariables()
    {
        var profilePath = WriteProfile(
            "@echo off",
            "set \"BIN=%~dp0bin\\\"",
            "start \"zapret: %~n0\" /min \"%BIN%winws.exe\" --wf-tcp=443 ^",
            "  --hostlist=\"%~dp0lists\\list.txt\"");

        var created = BatLaunchDiagnostics.TryCreateCaptureFriendlyBat(
            profilePath, out var result, Path.Combine(_root, "capture"));

        Assert.True(created);
        Assert.True(result.Rewritten);
        Assert.Equal(1, result.RewrittenStartCommands);

        var content = File.ReadAllText(result.BatPath, Encoding.UTF8);
        Assert.Contains("start \"\" /B ", content, StringComparison.Ordinal);
        Assert.DoesNotContain("%~dp0", content, StringComparison.Ordinal);
        Assert.DoesNotContain("%~n0", content, StringComparison.Ordinal);
        Assert.Contains(Path.GetDirectoryName(profilePath)!, content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("capture-test.bat", Path.GetFileName(profilePath), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CaptureFriendlyBat_PreservesPercentSignsInExpandedProfilePath()
    {
        var profileDirectory = Path.Combine(_root, "Profile%TEMP%", "FluxRoute");
        Directory.CreateDirectory(profileDirectory);
        var profilePath = Path.Combine(profileDirectory, "profile.bat");
        File.WriteAllLines(profilePath,
        [
            "@echo off",
            "echo %~dp0",
            "start \"title\" /min cmd /c exit"
        ], new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var created = BatLaunchDiagnostics.TryCreateCaptureFriendlyBat(
            profilePath, out var rewrite, Path.Combine(_root, "capture"));

        Assert.True(created);
        var output = await RunBatAndCaptureAsync(rewrite.BatPath);
        Assert.Contains("Profile%TEMP%\\FluxRoute", output.StdOut, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CaptureFriendlyBat_ContinuesMultilineCommandWithoutEscapingTheSpace()
    {
        var profilePath = WriteProfile(
            "@echo off",
            "start \"title\" /min cmd /c echo FIRST ^",
            "  SECOND");

        var created = BatLaunchDiagnostics.TryCreateCaptureFriendlyBat(
            profilePath, out var rewrite, Path.Combine(_root, "capture"));

        Assert.True(created);
        var rewritten = File.ReadAllText(rewrite.BatPath, Encoding.UTF8);
        Assert.Contains("echo FIRST ^\r\n  SECOND", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("^ ^", rewritten, StringComparison.Ordinal);

        var output = await RunBatAndCaptureAsync(rewrite.BatPath);
        var normalizedOutput = System.Text.RegularExpressions.Regex.Replace(output.StdOut, @"\s+", " ");
        Assert.Contains("FIRST SECOND", normalizedOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void TryCreateCaptureFriendlyBat_ReportsReason_WhenProfileHasNoStartCommand()
    {
        var profilePath = WriteProfile("@echo off", "\"%~dp0bin\\winws.exe\" --wf-tcp=443");

        var created = BatLaunchDiagnostics.TryCreateCaptureFriendlyBat(
            profilePath, out var result, Path.Combine(_root, "capture"));

        Assert.False(created);
        Assert.False(result.Rewritten);
        Assert.Equal(profilePath, result.BatPath);
        Assert.NotNull(result.Reason);
        Assert.Contains("нет команды запуска", result.Reason!, StringComparison.Ordinal);
    }

    [Fact]
    public void TryCreateCaptureFriendlyBat_ReportsReason_WhenProfileIsMissing()
    {
        var missing = Path.Combine(_root, "нет-такого-профиля.bat");

        var created = BatLaunchDiagnostics.TryCreateCaptureFriendlyBat(
            missing, out var result, Path.Combine(_root, "capture"));

        Assert.False(created);
        Assert.Contains("не найден", result.Reason!, StringComparison.Ordinal);
    }

    /// <summary>
    /// Реальная проверка механизма: копия профиля со <c>start "" /B</c> доносит stdout и stderr
    /// дочернего процесса до перенаправленных потоков родителя, а исходный профиль со
    /// <c>start "…" /min</c> — нет (именно это и было причиной потери диагностики winws.exe).
    /// </summary>
    [Fact]
    public async Task CaptureFriendlyBat_DeliversChildOutput_WhileDetachedStartDoesNot()
    {
        // Форма строки повторяет реальные профили Flowseal: start "заголовок" /min <процесс> args
        var profilePath = WriteProfile(
            "@echo off",
            "start \"zapret: %~n0\" /min cmd /c \"echo CHILD-STDOUT & echo CHILD-STDERR 1>&2\"");

        var created = BatLaunchDiagnostics.TryCreateCaptureFriendlyBat(
            profilePath, out var rewrite, Path.Combine(_root, "capture"));
        Assert.True(created);

        var capturedWithRewrite = await RunBatAndCaptureAsync(rewrite.BatPath);
        var capturedOriginal = await RunBatAndCaptureAsync(profilePath);

        Assert.Contains("CHILD-STDOUT", capturedWithRewrite.StdOut, StringComparison.Ordinal);
        Assert.Contains("CHILD-STDERR", capturedWithRewrite.StdErr, StringComparison.Ordinal);

        // Исходная форма уводит процесс в отдельное окно: в наших потоках его вывод не появляется.
        Assert.DoesNotContain("CHILD-STDOUT", capturedOriginal.StdOut, StringComparison.Ordinal);
        Assert.DoesNotContain("CHILD-STDERR", capturedOriginal.StdErr, StringComparison.Ordinal);
    }

    private string WriteProfile(params string[] lines)
    {
        var path = Path.Combine(_root, "capture-test.bat");
        File.WriteAllLines(path, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    private static async Task<(string StdOut, string StdErr)> RunBatAndCaptureAsync(string batPath)
    {
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(batPath)!
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add(batPath);

        using var process = Process.Start(startInfo)!;
        var stdOutTask = process.StandardOutput.ReadToEndAsync();
        var stdErrTask = process.StandardError.ReadToEndAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
        }

        return (await stdOutTask.ConfigureAwait(false), await stdErrTask.ConfigureAwait(false));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Временный каталог может держать cmd.exe — на результат теста это не влияет.
        }
    }
}
