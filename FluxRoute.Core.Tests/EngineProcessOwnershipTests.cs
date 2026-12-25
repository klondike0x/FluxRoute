using FluxRoute.Core.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Ревью 16: проверка принадлежности процессов движка (в том числе <c>winws2</c>).
///
/// Принадлежность определяется по пути исполняемого файла со строгой границей каталога
/// (<c>engine-other</c> не принадлежит <c>engine</c>), чужой процесс не удерживает единственный
/// экземпляр, а процесс с недоступным путём помечается как «возможно свой» — иначе свой неостановленный
/// движок мог бы остаться незамеченным при освобождении блокировки.
/// </summary>
public sealed class EngineProcessOwnershipTests
{
    private static readonly string[] Zapret2Roots =
    [
        @"C:\Apps\FluxRoute\engine2",
        @"C:\Apps\FluxRoute\engine\zapret2",
        @"C:\Apps\FluxRoute\engine"
    ];

    [Fact]
    public void OwnProcess_InsideEngineDirectory_IsOwned()
    {
        var ownership = OwnedProcessPolicy.ClassifyOwnership(
            [new EngineProcessInfo(101, "winws2", @"C:\Apps\FluxRoute\engine2\bin\winws2.exe")],
            Zapret2Roots,
            "winws2");

        Assert.Equal(1, ownership.Owned);
        Assert.Equal(0, ownership.Unknown);
        Assert.True(ownership.MayBeOwned);
    }

    [Fact]
    public void ForeignProcess_OutsideEngineDirectories_IsNotOwned()
    {
        var ownership = OwnedProcessPolicy.ClassifyOwnership(
            [new EngineProcessInfo(202, "winws2", @"C:\Other\zapret\winws2.exe")],
            Zapret2Roots,
            "winws2");

        Assert.Equal(0, ownership.Owned);
        Assert.Equal(0, ownership.Unknown);
        Assert.False(ownership.MayBeOwned);   // чужой winws2 не удерживает единственный экземпляр
    }

    [Fact]
    public void SimilarDirectoryName_IsNotTreatedAsOwned()
    {
        // Граница каталога: engine-other НЕ внутри engine (раньше StartsWith считал его своим).
        var ownership = OwnedProcessPolicy.ClassifyOwnership(
            [
                new EngineProcessInfo(303, "winws2", @"C:\Apps\FluxRoute\engine-other\bin\winws2.exe"),
                new EngineProcessInfo(304, "winws2", @"C:\Apps\FluxRoute\engine2-copy\winws2.exe")
            ],
            Zapret2Roots,
            "winws2");

        Assert.Equal(0, ownership.Owned);
        Assert.False(ownership.MayBeOwned);
    }

    [Fact]
    public void UnreadablePath_CountsAsPossiblyOwned()
    {
        var ownership = OwnedProcessPolicy.ClassifyOwnership(
            [new EngineProcessInfo(404, "winws2", null)],
            Zapret2Roots,
            "winws2");

        Assert.Equal(0, ownership.Owned);
        Assert.Equal(1, ownership.Unknown);
        Assert.True(ownership.MayBeOwned);   // путь недоступен — считаем, что свой процесс может работать
    }

    [Fact]
    public void OtherEngineProcessNames_AreIgnored()
    {
        var ownership = OwnedProcessPolicy.ClassifyOwnership(
            [new EngineProcessInfo(505, "winws", @"C:\Apps\FluxRoute\engine\bin\winws.exe")],
            Zapret2Roots,
            "winws2");

        Assert.False(ownership.MayBeOwned);
    }

    [Fact]
    public void UpdaterOwnedProcessCommands_EscapePercentForBatch()
    {
        var engineDirectory = Path.Combine(Path.GetTempPath(), "FluxRoute%TEMP%", "engine");

        var kill = OwnedProcessPolicy.BuildOwnedKillPowerShellCommand(engineDirectory);
        var check = OwnedProcessPolicy.BuildOwnedRunningCheckPowerShellCommand(engineDirectory);

        Assert.Contains("FluxRoute%%TEMP%%", kill, StringComparison.Ordinal);
        Assert.Contains("FluxRoute%%TEMP%%", check, StringComparison.Ordinal);
    }

    [Fact]
    public void RealMachine_OwnershipCheck_DoesNotThrow()
    {
        // Проверка реальной системы: путь получается без MainModule, поэтому чужие процессы с правами
        // выше не приводят к исключению (ревью 16).
        var ownership = OwnedProcessPolicy.CheckOwnership(Zapret2Roots, "winws2");

        Assert.True(ownership.Owned >= 0);
        Assert.True(ownership.Unknown >= 0);
    }
}
