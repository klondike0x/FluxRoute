using System.Diagnostics;
using FluxRoute.Updater.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Проверяет решение о повышении прав для portable updater: UAC нужен только если собственные
/// процессы движка не удалось остановить без повышения.
/// </summary>
public sealed class UpdateElevationPolicyTests
{
    [Theory]
    // Защита осталась запущенной, прав нет — только повышение спасёт замену файлов.
    [InlineData(false, true, true)]
    // Обычный случай: приложение уже сняло защиту — обновление идёт без UAC.
    [InlineData(false, false, false)]
    // Процесс уже повышен — повторный запрос прав не нужен.
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    public void NeedsElevation_OnlyWhenProtectionSurvivedWithoutRights(
        bool alreadyElevated, bool protectionStillRunning, bool expected)
    {
        Assert.Equal(expected, UpdateElevationPolicy.NeedsElevation(alreadyElevated, protectionStillRunning));
    }

    [Fact]
    public void PreparePortableLaunch_RequestsElevation_WhenEnginesSurvivedWithoutRights()
    {
        var psi = UpdateElevationPolicy.PreparePortableLaunch(
            @"C:\Temp\fluxroute-update.bat",
            isElevatedProbe: () => false,
            protectionRunningProbe: () => true);

        Assert.Equal("runas", psi.Verb);
    }

    [Fact]
    public void PreparePortableLaunch_KeepsUacOut_WhenEnginesAreAlreadyStopped()
    {
        var psi = UpdateElevationPolicy.PreparePortableLaunch(
            @"C:\Temp\fluxroute-update.bat",
            isElevatedProbe: () => false,
            protectionRunningProbe: () => false);

        Assert.True(string.IsNullOrEmpty(psi.Verb));
    }

    [Fact]
    public void PreparePortableLaunch_KeepsUacOut_WhenProcessIsAlreadyElevated()
    {
        var psi = UpdateElevationPolicy.PreparePortableLaunch(
            @"C:\Temp\fluxroute-update.bat",
            isElevatedProbe: () => true,
            protectionRunningProbe: () => true);

        Assert.True(string.IsNullOrEmpty(psi.Verb));
    }

    [Fact]
    public void CreateBatLaunch_RequestsElevation_WhenCleanupNeedsIt()
    {
        var psi = UpdateElevationPolicy.CreateBatLaunch(@"C:\Temp\fluxroute-update.bat", needsElevation: true);

        Assert.Equal("runas", psi.Verb);
        Assert.True(psi.UseShellExecute);
        Assert.Equal(ProcessWindowStyle.Hidden, psi.WindowStyle);
    }

    [Fact]
    public void CreateBatLaunch_RunsWithoutUac_WhenEnginesAreAlreadyStopped()
    {
        var psi = UpdateElevationPolicy.CreateBatLaunch(@"C:\Temp\fluxroute-update.bat", needsElevation: false);

        Assert.True(string.IsNullOrEmpty(psi.Verb));
        Assert.True(psi.UseShellExecute);
    }
}
