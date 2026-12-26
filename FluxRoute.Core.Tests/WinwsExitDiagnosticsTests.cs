using System.Diagnostics;
using FluxRoute.Core.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Ревью 1.7.2, issue #100: диагностика раннего выхода winws.exe должна быть одинаковой для обоих
/// вариантов запуска — прямого (дочерний winws.exe) и совместимого через BAT (cmd.exe).
/// </summary>
public sealed class WinwsExitDiagnosticsTests
{
    [Fact]
    public void Describe_MarksExitWithinWindowAsEarly()
    {
        var report = WinwsExitDiagnostics.Describe(exitCode: -1, error: null, uptime: TimeSpan.FromSeconds(2));

        Assert.True(report.IsEarlyExit);
        Assert.Contains("сразу после запуска", WinwsExitDiagnostics.ToLogMessage(report), StringComparison.Ordinal);
        Assert.Contains("код выхода: -1", WinwsExitDiagnostics.ToLogMessage(report), StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_DoesNotMarkLongRunAsEarly()
    {
        var report = WinwsExitDiagnostics.Describe(exitCode: 0, error: null, uptime: TimeSpan.FromMinutes(5));

        Assert.False(report.IsEarlyExit);
        Assert.DoesNotContain("сразу после запуска", WinwsExitDiagnostics.ToLogMessage(report), StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_ReportsReason_WhenExitCodeIsUnavailable()
    {
        var report = WinwsExitDiagnostics.Describe(
            exitCode: null,
            error: "Process has exited",
            uptime: TimeSpan.FromSeconds(1));

        var message = WinwsExitDiagnostics.ToLogMessage(report);

        Assert.Contains("код выхода: неизвестен", message, StringComparison.Ordinal);
        Assert.Contains("Process has exited", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_UsesFallbackReason_WhenErrorIsMissing()
    {
        var report = WinwsExitDiagnostics.Describe(exitCode: null, error: null, uptime: TimeSpan.FromSeconds(1));

        Assert.Contains("процесс недоступен", WinwsExitDiagnostics.ToLogMessage(report), StringComparison.Ordinal);
    }

    [Fact]
    public void EarlyExitWindow_MatchesDocumentedThreshold()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), WinwsExitDiagnostics.EarlyExitWindow);
    }
}

/// <summary>
/// Ревью 1.7.2, issue #100: оба варианта запуска обязаны перенаправлять вывод движка —
/// иначе причина отказа winws.exe (например, недоступный WinDivert) не попадает в журнал.
/// </summary>
public sealed class ProfileBatLauncherLaunchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "FluxRouteLaunchTests", Guid.NewGuid().ToString("N"));

    public ProfileBatLauncherLaunchTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void CreateWinwsStartInfo_RedirectsOutput_SoEngineErrorsReachTheJournal()
    {
        CreateEngineWithProfile(out var plan);

        var startInfo = ProfileBatLauncher.CreateWinwsStartInfo(plan);

        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.CreateNoWindow);
        Assert.Equal(plan.ExecutablePath, startInfo.FileName);
        Assert.Equal(plan.WorkingDirectory, startInfo.WorkingDirectory);
        Assert.Contains("--wf-tcp=443", startInfo.ArgumentList, StringComparer.Ordinal);
    }

    [Fact]
    public void CreateFallbackStartInfo_RunsBatThroughCmd_AndRedirectsOutput()
    {
        var batPath = Path.Combine(_root, "engine", "general.bat");
        var engineDir = Path.Combine(_root, "engine");

        var startInfo = ProfileBatLauncher.CreateFallbackStartInfo(batPath, engineDir);

        Assert.Equal("cmd.exe", startInfo.FileName);
        Assert.Contains("/c", startInfo.Arguments, StringComparison.Ordinal);
        Assert.Contains("general.bat", startInfo.Arguments, StringComparison.Ordinal);
        Assert.Equal(engineDir, startInfo.WorkingDirectory);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.CreateNoWindow);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
    }

    [Fact]
    public void TryCreateLaunchPlan_BuildsArgumentsFromProfileBat()
    {
        CreateEngineWithProfile(out var plan);

        Assert.Contains("--wf-tcp=443", plan.Arguments, StringComparer.Ordinal);
        Assert.True(File.Exists(plan.ExecutablePath));
    }

    private string CreateEngineWithProfile(out WinwsLaunchPlan plan)
    {
        var engineDir = Path.Combine(_root, "engine");
        var binDir = Path.Combine(engineDir, "bin");
        Directory.CreateDirectory(binDir);
        var winwsPath = Path.Combine(binDir, "winws.exe");
        File.WriteAllText(winwsPath, string.Empty);

        var batPath = Path.Combine(engineDir, "general.bat");
        File.WriteAllText(batPath, "@echo off\n\"%~dp0bin\\winws.exe\" --wf-tcp=443 --filter-tcp=443\n");

        Assert.True(ProfileBatLauncher.TryCreateLaunchPlan(batPath, engineDir, out var created, out var error), error);
        plan = created!;
        return engineDir;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Процесс-заглушка мог завершиться сам — на проверку StartInfo это не влияет.
        }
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
            // Временный каталог мог остаться занятым.
        }
    }
}