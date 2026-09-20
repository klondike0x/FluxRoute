using System.Diagnostics;
using System.Text.Json;
using FluxRoute.Updater.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Ревью 1.7.2: обновление приложения должно проверять целостность скачанного пакета по
/// опубликованному манифесту релиза (SHA256SUMS.txt), а не только печатать хеш в журнал.
/// </summary>
public sealed class UpdateManifestTests
{
    [Fact]
    public void Parse_ReadsSha256SumOutput()
    {
        const string content = """
            0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  FluxRoute-v1.7.2-portable.zip
            fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210  FluxRoute-v1.7.2-installer.exe
            """;

        var manifest = UpdateManifest.Parse(content);

        Assert.NotNull(manifest);
        Assert.Equal(2, manifest!.Count);
        Assert.Equal(
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            manifest.FindHash("FluxRoute-v1.7.2-portable.zip"));
    }

    [Fact]
    public void Parse_AcceptsSingleSpaceBinaryMarkerAndComments()
    {
        const string content = """
            # это комментарий
            0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF *FluxRoute-v1.7.2-portable.zip
            """;

        var manifest = UpdateManifest.Parse(content);

        Assert.NotNull(manifest);
        Assert.Equal(
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            manifest.FindHash("fluxroute-v1.7.2-portable.zip"));
    }

    [Fact]
    public void Parse_ReturnsNull_ForEmptyOrGarbageContent()
    {
        Assert.Null(UpdateManifest.Parse(null));
        Assert.Null(UpdateManifest.Parse("   "));
        Assert.Null(UpdateManifest.Parse("это не манифест"));
        Assert.Null(UpdateManifest.Parse("0123456789abcdef  файл.zip"));
    }

    [Fact]
    public void Verify_AcceptsMatchingHash()
    {
        var manifest = UpdateManifest.Parse(
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  FluxRoute-v1.7.2-portable.zip")!;

        var ok = manifest.Verify(
            "FluxRoute-v1.7.2-portable.zip",
            "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF",
            out var error);

        Assert.True(ok);
        Assert.Null(error);
    }

    [Fact]
    public void Verify_RejectsMismatchedHash()
    {
        var manifest = UpdateManifest.Parse(
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  FluxRoute-v1.7.2-portable.zip")!;

        var ok = manifest.Verify("FluxRoute-v1.7.2-portable.zip", new string('f', 64), out var error);

        Assert.False(ok);
        Assert.Contains("ожидался SHA-256", error!, StringComparison.Ordinal);
    }

    [Fact]
    public void Verify_RejectsArtifactMissingFromManifest()
    {
        var manifest = UpdateManifest.Parse(
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  FluxRoute-v1.7.2-portable.zip")!;

        var ok = manifest.Verify("FluxRoute-v9.9.9-portable.zip", new string('a', 64), out var error);

        Assert.False(ok);
        Assert.Contains("нет файла", error!, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildManifestUrl_PointsAtReleaseAsset()
    {
        var url = UpdateIntegrityPolicy.BuildManifestUrl("v1.7.2");

        Assert.Equal(
            "https://github.com/klondike0x/FluxRoute/releases/download/v1.7.2/SHA256SUMS.txt",
            url);
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [InlineData("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF", true)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde", false)]
    [InlineData("zzzz456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsSha256Hex_ValidatesFormat(string? value, bool expected)
    {
        Assert.Equal(expected, UpdateIntegrityPolicy.IsSha256Hex(value));
    }

    [Fact]
    public void ComputeFileHash_MatchesKnownDigest()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fluxroute-hash-{Guid.NewGuid():N}.bin");
        File.WriteAllText(path, "fluxroute");
        try
        {
            // Контрольное значение: sha256 строки "fluxroute" (UTF-8 без BOM), посчитано независимо.
            const string expected = "df3e9ff5b5826fd1808371eb593bba3447202385127d8f0f0f2488dcbc1a01c6";

            var hash = UpdateIntegrityPolicy.ComputeFileHash(path);

            Assert.Equal(expected, hash);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ComputeFileHash_ChangesWithContent()
    {
        var first = Path.Combine(Path.GetTempPath(), $"fluxroute-hash-a-{Guid.NewGuid():N}.bin");
        var second = Path.Combine(Path.GetTempPath(), $"fluxroute-hash-b-{Guid.NewGuid():N}.bin");
        File.WriteAllText(first, "fluxroute");
        File.WriteAllText(second, "fluxroute2");
        try
        {
            Assert.NotEqual(
                UpdateIntegrityPolicy.ComputeFileHash(first),
                UpdateIntegrityPolicy.ComputeFileHash(second));
        }
        finally
        {
            File.Delete(first);
            File.Delete(second);
        }
    }
}

/// <summary>
/// Ревью 1.7.2: движок Flowseal обязан быть зафиксирован по версии и SHA-256, а сборка релиза —
/// падать при несовпадении хеша скачанного архива.
/// </summary>
public sealed class FlowsealEnginePinningTests
{
    [Fact]
    public void PinFile_ContainsVersionAndValidHash()
    {
        var path = Path.Combine(FindRepositoryRoot(), "installer", "flowseal-pin.json");
        Assert.True(File.Exists(path), $"Не найден файл фиксации движка: {path}");

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;

        var version = root.GetProperty("version").GetString();
        var hash = root.GetProperty("sha256").GetString();
        var assetName = root.GetProperty("assetName").GetString();
        var source = root.GetProperty("source").GetString();

        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.True(UpdateIntegrityPolicy.IsSha256Hex(hash), "В файле фиксации должен быть корректный SHA-256.");
        Assert.Equal($"zapret-discord-youtube-{version}.zip", assetName);
        Assert.Contains(version!, source!, StringComparison.Ordinal);
        Assert.True(root.GetProperty("sizeBytes").GetInt64() > 0);
    }

    [Fact]
    public void PrepareScript_VerifiesPinnedHash()
    {
        var script = Path.Combine(FindRepositoryRoot(), "installer", "prepare-flowseal.ps1");
        var content = File.ReadAllText(script);

        Assert.Contains("Get-FileHash", content, StringComparison.Ordinal);
        Assert.Contains("SHA256", content, StringComparison.Ordinal);
        Assert.Contains("flowseal-pin.json", content, StringComparison.Ordinal);
        Assert.Contains("-AllowUnpinned", content, StringComparison.Ordinal);
        Assert.Contains("throw", content, StringComparison.Ordinal);
    }

    [Theory]
    // Соответствие хеша — сборка продолжается; расхождение и отсутствие фиксации — падение.
    [InlineData(true, false, 0)]
    [InlineData(false, false, 1)]
    [InlineData(false, true, 1)]
    public async Task VerifyOnlyMode_EnforcesPinnedHash(bool matchingHash, bool unpinned, int expectedExitCode)
    {
        var shell = FindPowerShell();
        Assert.NotNull(shell);

        var tempFile = Path.Combine(Path.GetTempPath(), $"flowseal-hash-{Guid.NewGuid():N}.bin");
        File.WriteAllText(tempFile, "flowseal-archive");

        try
        {
            var actualHash = UpdateIntegrityPolicy.ComputeFileHash(tempFile);
            var script = Path.Combine(FindRepositoryRoot(), "installer", "prepare-flowseal.ps1");

            var arguments = new List<string>
            {
                "-NoProfile", "-File", script, "-VerifyOnly",
                "-ZipPath", tempFile,
                "-Version", "test"
            };

            if (!unpinned)
            {
                arguments.Add("-ExpectedSha256");
                arguments.Add(matchingHash ? actualHash : new string('0', 64));
            }

            var exitCode = await RunProcessAsync(shell!, arguments);
            Assert.Equal(expectedExitCode, exitCode);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    private static string? FindPowerShell()
    {
        foreach (var candidate in new[] { "pwsh", "pwsh.exe" })
        {
            var resolved = ResolveOnPath(candidate);
            if (resolved is not null)
                return resolved;
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pwsh7 = Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe");
        if (File.Exists(pwsh7))
            return pwsh7;

        var system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var windowsPowerShell = Path.Combine(system32, "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(windowsPowerShell) ? windowsPowerShell : null;
    }

    private static string? ResolveOnPath(string executable)
    {
        var pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVariable))
            return null;

        foreach (var directory in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim(), executable);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static async Task<int> RunProcessAsync(string fileName, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        await process!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return process.ExitCode;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "FluxRoute.slnx")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Не удалось найти корень репозитория (FluxRoute.slnx).");
    }
}
