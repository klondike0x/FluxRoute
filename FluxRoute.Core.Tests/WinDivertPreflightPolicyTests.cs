using FluxRoute.Core.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Issue #100: winws.exe запускался и завершался через две секунды, в журнале оставалось
/// «код выхода: неизвестен», а защита не поднималась до перезагрузки ПК. Здесь фиксируется разбор
/// состояния драйвера WinDivert и решения, что делать после мгновенного выхода.
/// </summary>
public sealed class WinDivertPreflightPolicyTests
{
    [Theory]
    // Драйвер загружен: winws.exe с ним не запустится, нужно освободить службу.
    [InlineData("SERVICE_NAME: WinDivert\r\nSTATE : 4 RUNNING\r\n", 0, WinDivertServiceState.Running)]
    // Выгружается — типичное состояние сразу после неудачного обновления/падения.
    [InlineData("STATE : 3 STOP_PENDING\r\n", 0, WinDivertServiceState.StopPending)]
    [InlineData("STATE : 2 START_PENDING\r\n", 0, WinDivertServiceState.StartPending)]
    // Свободен — драйвер не мешает запуску winws.exe.
    [InlineData("STATE : 1 STOPPED\r\n", 0, WinDivertServiceState.Stopped)]
    // Службы нет: драйвер ещё не создавался (sc query возвращает 1060).
    [InlineData("", 1060, WinDivertServiceState.NotInstalled)]
    // Помечена на удаление — снимается только перезагрузкой.
    [InlineData("[SC] OpenService FAILED 1072:\r\nThe specified service has been marked for deletion.\r\n", 1072, WinDivertServiceState.StopPending)]
    // Непонятный вывод или ошибка доступа: утверждать, что драйвер свободен, нельзя.
    [InlineData("[SC] OpenService FAILED 5:\r\nAccess is denied.\r\n", 5, WinDivertServiceState.Unknown)]
    [InlineData("", 0, WinDivertServiceState.Unknown)]
    [InlineData(null, 0, WinDivertServiceState.Unknown)]
    public void ClassifyScQuery_ReadsServiceState(string? output, int exitCode, WinDivertServiceState expected)
    {
        Assert.Equal(expected, WinDivertPreflightPolicy.ClassifyScQuery(output, exitCode));
    }

    [Theory]
    [InlineData("The specified service has been marked for deletion.", true)]
    [InlineData("[SC] DeleteService FAILED 1072", false)]
    [InlineData("STATE : 1 STOPPED", false)]
    [InlineData(null, false)]
    public void IsMarkedForDeletion_DetectsWindowsMessage(string? text, bool expected)
    {
        Assert.Equal(expected, WinDivertPreflightPolicy.IsMarkedForDeletion(text));
    }

    [Fact]
    public void AdviseAfterImmediateExit_AsksForReboot_WhenServiceIsMarkedForDeletion()
    {
        var advice = WinDivertPreflightPolicy.AdviseAfterImmediateExit(
            WinDivertServiceState.StopPending, markedForDeletion: true, driverFileMissing: false, alreadyRetried: false);

        Assert.True(advice.RebootRequired);
        Assert.False(advice.RetryAfterDriverReset);
        Assert.Contains("перезагрузка", advice.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AdviseAfterImmediateExit_ResetsDriver_WhenItIsStillLoaded()
    {
        var advice = WinDivertPreflightPolicy.AdviseAfterImmediateExit(
            WinDivertServiceState.Running, markedForDeletion: false, driverFileMissing: false, alreadyRetried: false);

        Assert.True(advice.RetryAfterDriverReset);
        Assert.False(advice.RebootRequired);
    }

    [Fact]
    public void AdviseAfterImmediateExit_DoesNotRetryTwice()
    {
        var advice = WinDivertPreflightPolicy.AdviseAfterImmediateExit(
            WinDivertServiceState.Running, markedForDeletion: false, driverFileMissing: false, alreadyRetried: true);

        Assert.False(advice.RetryAfterDriverReset);
        Assert.Contains("Повторный запуск", advice.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AdviseAfterImmediateExit_PointsToEngineFiles_WhenDriverFileIsMissing()
    {
        var advice = WinDivertPreflightPolicy.AdviseAfterImmediateExit(
            WinDivertServiceState.NotInstalled, markedForDeletion: false, driverFileMissing: true, alreadyRetried: false);

        Assert.False(advice.RetryAfterDriverReset);
        Assert.False(advice.RebootRequired);
        Assert.Contains("engine/bin", advice.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AdviseAfterImmediateExit_MentionsRights_WhenStateIsUnknown()
    {
        var advice = WinDivertPreflightPolicy.AdviseAfterImmediateExit(
            WinDivertServiceState.Unknown, markedForDeletion: false, driverFileMissing: false, alreadyRetried: false);

        Assert.False(advice.RetryAfterDriverReset);
        Assert.Contains("администратора", advice.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AdviseAfterImmediateExit_KeepsQuiet_WhenDriverIsAlreadyFree()
    {
        // Если драйвер свободен, проблема не в нём: сообщение должно указывать на журнал winws.
        var advice = WinDivertPreflightPolicy.AdviseAfterImmediateExit(
            WinDivertServiceState.Stopped, markedForDeletion: false, driverFileMissing: false, alreadyRetried: false);

        Assert.False(advice.RetryAfterDriverReset);
        Assert.False(advice.RebootRequired);
        Assert.Contains("журнал", advice.Message, StringComparison.OrdinalIgnoreCase);
    }
}
