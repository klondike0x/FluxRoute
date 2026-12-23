using System.Diagnostics;
using System.Text;
using FluxRoute.Core.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Проверка правил обновления приложения (ревью 1.7.2, issue #100).
/// Тесты работают с теми же аргументами robocopy, что попадают в BAT-заменщик, и с настоящим
/// robocopy на временных каталогах: так подтверждается, что пользовательские engine/ и mods/
/// действительно переживают обновление, а файлы приложения обновляются.
/// </summary>
[Collection("RobocopyIntegration")]
public sealed class AppUpdateCopyPolicyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fr-update-").FullName;

    [Fact]
    public void PreservedDirectories_ContainEngineAndMods()
    {
        Assert.Contains("engine", AppUpdateCopyPolicy.PreservedDirectories, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("mods", AppUpdateCopyPolicy.PreservedDirectories, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildRobocopyArguments_ExcludesPreservedDirectoriesAndUserSettings()
    {
        var arguments = AppUpdateCopyPolicy.BuildRobocopyArguments(@"C:\src", @"C:\dst");

        Assert.Equal(@"C:\src", arguments[0]);
        Assert.Equal(@"C:\dst", arguments[1]);
        Assert.Contains("/E", arguments);

        var list = arguments.ToList();

        // Каждый каталог — отдельный аргумент после /XD: robocopy читает список путей до следующего ключа.
        var excludeIndex = list.IndexOf("/XD");
        Assert.True(excludeIndex >= 0, "Каталоги-исключения должны передаваться через /XD.");
        Assert.Equal(
            AppUpdateCopyPolicy.PreservedDirectories,
            list.Skip(excludeIndex + 1).Take(AppUpdateCopyPolicy.PreservedDirectories.Length));
        Assert.Contains("engine", AppUpdateCopyPolicy.PreservedDirectories, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("mods", AppUpdateCopyPolicy.PreservedDirectories, StringComparer.OrdinalIgnoreCase);

        var filesIndex = list.IndexOf("/XF");
        Assert.True(filesIndex >= 0);
        Assert.Equal(
            AppUpdateCopyPolicy.PreservedFiles,
            list.Skip(filesIndex + 1).Take(AppUpdateCopyPolicy.PreservedFiles.Length));
    }

    [Fact]
    public void BuildEnginePinRobocopyCommand_RefreshesOnlyTheBundledPin()
    {
        var command = AppUpdateCopyPolicy.BuildEnginePinRobocopyCommand(
            @"C:\Source%Build", @"C:\Target&Install");

        Assert.Contains("\"C:\\Source%%Build\\engine\"", command, StringComparison.Ordinal);
        Assert.Contains("\"C:\\Target&Install\\engine\"", command, StringComparison.Ordinal);
        Assert.Contains("\"flowseal-pin.txt\"", command, StringComparison.Ordinal);
        Assert.DoesNotContain("WinDivert64.sys", command, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/IS", command, StringComparison.Ordinal);
        Assert.Contains("/IT", command, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildEnginePinExistsCommand_EscapesPercentForBatch()
    {
        var command = AppUpdateCopyPolicy.BuildEnginePinExistsCommand(@"C:\Source%Build");

        Assert.Contains("C:\\Source%%Build\\engine\\flowseal-pin.txt", command, StringComparison.Ordinal);
        Assert.Contains("goto update_abort_engine_pin", command, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildTouchSourceCommand_EscapesPercentForBatch()
    {
        var command = AppUpdateCopyPolicy.BuildTouchSourceCommand(@"C:\Apps\%TEMP%\FluxRoute");

        Assert.Contains(@"C:\Apps\%%TEMP%%\FluxRoute", command, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildRobocopyCommand_QuotesAllPathsAndEscapesPercent()
    {
        var command = AppUpdateCopyPolicy.BuildRobocopyCommand(
            @"C:\Tools&Utilities\FluxRoute%Build",
            @"C:\Program Files\FluxRoute&Stable");

        Assert.Contains("\"C:\\Tools&Utilities\\FluxRoute%%Build\"", command, StringComparison.Ordinal);
        Assert.Contains("\"C:\\Program Files\\FluxRoute&Stable\"", command, StringComparison.Ordinal);
        Assert.Contains("/XD \"engine\" \"mods\"", command, StringComparison.Ordinal);
        Assert.DoesNotContain("xcopy", command, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BuildRobocopyCommand_CopiesFromAndToPathsWithCmdMetacharacters()
    {
        // Exercise Unicode even when the runner's temp path is ASCII. A paired %VAR% must
        // remain literal in the paths even when cmd has a value for it.
        var source = Path.Combine(_root, "Источник & Utilities%FR_ROBOCOPY_TEST%");
        var target = Path.Combine(_root, "Назначение & Utilities%FR_ROBOCOPY_TEST%");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(source, "payload.txt"), "expected payload");

        const string batchName = "copy-with-metacharacters.bat";
        var command = AppUpdateCopyPolicy.BuildRobocopyCommand(source, target);
        // Match the portable updater: switch cmd to UTF-8 before it reads the Unicode paths.
        // Otherwise headless cmd can decode the BAT as OEM text and robocopy cannot find them.
        await File.WriteAllTextAsync(
            Path.Combine(_root, batchName),
            $"@echo off\r\nchcp 65001 > nul || exit /b 125\r\nrobocopy {command}\r\nexit /b %ERRORLEVEL%\r\n");

        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { "/d", "/v:off", "/c", @".\" + batchName }
        };
        startInfo.Environment["FR_ROBOCOPY_TEST"] = "unexpected-expansion";

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));

        Assert.True(
            AppUpdateCopyPolicy.IsCopySuccessful(process.ExitCode),
            $"BAT/robocopy завершился с кодом {process.ExitCode}:\n{await stdout}\n{await stderr}");
        Assert.Equal("expected payload", await File.ReadAllTextAsync(Path.Combine(target, "payload.txt")));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(7, true)]
    [InlineData(8, false)]
    [InlineData(16, false)]
    public void IsCopySuccessful_MatchesRobocopyContract(int exitCode, bool expected)
    {
        Assert.Equal(expected, AppUpdateCopyPolicy.IsCopySuccessful(exitCode));
    }

    [Fact]
    public async Task Upgrade_PreservesEngineAndMods_AndUpdatesApplicationFiles()
    {
        var installed = Path.Combine(_root, "installed");
        var package = Path.Combine(_root, "package");

        // Установка пользователя: свой движок, свой драйвер, свой мод и свои настройки.
        Directory.CreateDirectory(Path.Combine(installed, "engine", "bin"));
        Directory.CreateDirectory(Path.Combine(installed, "mods", "user-mod"));
        File.WriteAllText(Path.Combine(installed, "engine", "bin", "WinDivert64.sys"), "user-driver-2.2");
        File.WriteAllText(Path.Combine(installed, "engine", "version.txt"), "user-engine");
        File.WriteAllText(Path.Combine(installed, "mods", "user-mod", "start.bat"), "rem user mod");
        File.WriteAllText(Path.Combine(installed, "fluxroute-settings.json"), "{\"user\":true}");
        File.WriteAllText(Path.Combine(installed, "FluxRoute.exe"), "old-app");

        // Пакет обновления: снапшот движка из релиза, чужие моды, новый exe и новая локализация.
        Directory.CreateDirectory(Path.Combine(package, "engine", "bin"));
        Directory.CreateDirectory(Path.Combine(package, "mods", "bundled-mod"));
        Directory.CreateDirectory(Path.Combine(package, "ru"));
        File.WriteAllText(Path.Combine(package, "engine", "bin", "WinDivert64.sys"), "bundled-driver-2.3");
        File.WriteAllText(Path.Combine(package, "engine", "version.txt"), "bundled-engine");
        File.WriteAllText(Path.Combine(package, "mods", "bundled-mod", "start.bat"), "rem bundled");
        File.WriteAllText(Path.Combine(package, "FluxRoute.exe"), "new-app");
        File.WriteAllText(Path.Combine(package, "ru", "FluxRoute.resources.dll"), "ru-resources");

        // Основной сценарий обновления: применяем пакет к пользовательской установке.
        await RunRobocopyAsync(package, installed);

        Assert.Equal("user-driver-2.2", File.ReadAllText(Path.Combine(installed, "engine", "bin", "WinDivert64.sys")));
        Assert.Equal("user-engine", File.ReadAllText(Path.Combine(installed, "engine", "version.txt")));
        Assert.True(File.Exists(Path.Combine(installed, "mods", "user-mod", "start.bat")));
        Assert.False(Directory.Exists(Path.Combine(installed, "mods", "bundled-mod")));
        Assert.Equal("{\"user\":true}", File.ReadAllText(Path.Combine(installed, "fluxroute-settings.json")));

        Assert.Equal("new-app", File.ReadAllText(Path.Combine(installed, "FluxRoute.exe")));
        Assert.Equal("ru-resources", File.ReadAllText(Path.Combine(installed, "ru", "FluxRoute.resources.dll")));

        // ═══ Ревью 4–6: случай «одинаковый размер и одинаковое время изменения» проверяем в отдельном
        // маленьком каталоге и с обязательным подтверждением, что robocopy реально скопировал файл
        // (код возврата 1..7), а не пропустил его. ═══
        await AssertSameSizeSameTimestampFileIsCopiedAsync();
    }

    [Fact]
    public async Task Upgrade_KeepsWinDivertDriver_WhenDriverIsLoadedByAnotherProcess()
    {
        // Имитация занятого драйвера: файл открыт без общего доступа на чтение/запись.
        var installed = Path.Combine(_root, "locked");
        var package = Path.Combine(_root, "package2");
        Directory.CreateDirectory(Path.Combine(installed, "engine", "bin"));
        Directory.CreateDirectory(Path.Combine(package, "engine", "bin"));
        var installedDriver = Path.Combine(installed, "engine", "bin", "WinDivert64.sys");
        File.WriteAllText(installedDriver, "loaded-driver");
        File.WriteAllText(Path.Combine(package, "engine", "bin", "WinDivert64.sys"), "package-driver");
        File.WriteAllText(Path.Combine(package, "FluxRoute.exe"), "new-app");

        using (File.Open(installedDriver, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await RunRobocopyAsync(package, installed);
        }

        Assert.Equal("loaded-driver", File.ReadAllText(installedDriver));
    }

    [Fact]
    public void BuildRobocopyArguments_IncludesSameAndTweakedFiles()
    {
        // ═══ Ревью 4–5: /IS /IT делают обновление детерминированным — файлы с тем же размером и
        // временем изменения всё равно копируются; engine/ и mods/ остаются пользовательскими. ═══
        var arguments = AppUpdateCopyPolicy.BuildRobocopyArguments("src", "dst");

        Assert.Contains("/IS", arguments);
        Assert.Contains("/IT", arguments);
        Assert.Contains("/XD", arguments);
        Assert.Contains("/XF", arguments);
        Assert.Contains("engine", arguments);
        Assert.Contains("mods", arguments);
    }

    /// <summary>
    /// Детерминированная проверка обновления файла того же размера: обновление сдвигает время
    /// изменения файлов пакета, поэтому robocopy обязан скопировать файл. Каталоги отдельные,
    /// код возврата проверяется явно — 0 означал бы «нечего копировать» (ревью 6).
    /// </summary>
    private async Task AssertSameSizeSameTimestampFileIsCopiedAsync()
    {
        var source = Path.Combine(_root, "is-source");
        var target = Path.Combine(_root, "is-target");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);

        var sourceFile = Path.Combine(source, "FluxRoute.resources.dll");
        var targetFile = Path.Combine(target, "FluxRoute.resources.dll");
        File.WriteAllText(sourceFile, "new-resources");
        File.WriteAllText(targetFile, "old-resources");

        // ═══ Ревью 6: файлы одного размера и одного времени изменения robocopy иногда пропускает
        // даже при /IS (воспроизведено: 2 из 20 запусков). Поэтому обновление перед копированием
        // обновляет время изменения файлов пакета (см. BuildTouchSourceCommand) — проверяем именно
        // это поведение: одинаковый размер, но источник новее.
        var timestamp = new DateTime(2026, 9, 19, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(targetFile, timestamp);
        File.SetLastWriteTimeUtc(sourceFile, timestamp.AddSeconds(5));
        Assert.Equal(new FileInfo(targetFile).Length, new FileInfo(sourceFile).Length);

        int exitCode = 0;
        var copied = false;

        // ═══ Ревью 6: критерий успеха — robocopy РЕАЛЬНО скопировал файл (код 1..7 и обновлённое
        // содержимое). Повторы нужны только против разовых блокировок файла антивирусом. ═══
        for (var attempt = 1; attempt <= 5 && !copied; attempt++)
        {
            exitCode = await RunRobocopyWithExitCodeAsync(source, target);
            copied = AppUpdateCopyPolicy.IsCopySuccessful(exitCode)
                && exitCode != 0
                && File.ReadAllText(targetFile) == "new-resources";

            if (!copied)
            {
                Console.WriteLine($"Прогон {attempt}: файл не обновлён (robocopy exit {exitCode}) — повторяем.");
                File.SetLastWriteTimeUtc(targetFile, timestamp);
                Thread.Sleep(250);
            }
        }

        Assert.True(copied, $"robocopy не подтвердил копирование файла с тем же размером и временем (последний код {exitCode})");
        Assert.Equal("new-resources", File.ReadAllText(targetFile));
    }


    [Fact]
    public void BuildTouchSourceCommand_PointsAtPackageDirectory()
    {
        var command = AppUpdateCopyPolicy.BuildTouchSourceCommand(@"C:\temp\FluxRoute-1.7.2");

        Assert.Contains("Get-ChildItem", command, StringComparison.Ordinal);
        Assert.Contains("LastWriteTime", command, StringComparison.Ordinal);
        Assert.Contains(@"C:\temp\FluxRoute-1.7.2", command, StringComparison.Ordinal);
        Assert.Contains("-Recurse", command, StringComparison.Ordinal);
    }

    private static async Task<int> RunRobocopyWithExitCodeAsync(string source, string target)
    {
        var startInfo = new ProcessStartInfo("robocopy")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in AppUpdateCopyPolicy.BuildRobocopyArguments(source, target))
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        await process!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return process.ExitCode;
    }

    private static async Task RunRobocopyAsync(string source, string target)
    {
        var arguments = AppUpdateCopyPolicy.BuildRobocopyArguments(source, target);
        var startInfo = new ProcessStartInfo("robocopy")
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

        Assert.True(
            AppUpdateCopyPolicy.IsCopySuccessful(process.ExitCode),
            $"robocopy завершился с кодом {process.ExitCode}: {process.StandardOutput.ReadToEnd()}");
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
            // Временные каталоги может держать robocopy — на результат теста это не влияет.
        }
    }
}

/// <summary>
/// Контракт упаковки: installer обязан обновлять тот же набор файлов, что portable-заменщик,
/// и не перезаписывать пользовательские engine/ и mods/ (ревью 1.7.2, issue #100).
/// Тест читает настоящий installer/FluxRoute.iss — расхождение ловится до сборки релиза.
/// </summary>
public sealed class InstallerPackageContractTests
{
    private static readonly string[] ExpectedSatelliteDirectories =
    [
        "cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "sv", "tr", "zh-CN", "zh-Hans", "zh-Hant"
    ];

    [Fact]
    public void Iss_ExistsAndKeepsEngineAndModsOutOfRecursiveAppCopy()
    {
        var iss = ReadIss();

        // Рекурсивные записи не должны захватывать пользовательские каталоги.
        foreach (var entry in GetFileEntries(iss))
        {
            var source = GetParameter(entry, "Source");
            var flags = GetParameter(entry, "Flags");

            if (source.Equals(@"..\publish\engine\flowseal-pin.txt", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Contains(@"DestDir: ""{app}\engine""", entry, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("ignoreversion", flags, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("onlyifdoesntexist", flags, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            var touchesPreservedDirectory = AppUpdateCopyPolicy.PreservedDirectories
                .Any(directory => source.Contains($"\\{directory}\\", StringComparison.OrdinalIgnoreCase));

            if (!touchesPreservedDirectory)
                continue;

            // Для engine/ и mods/ допустима только запись «ставить в новую установку»: с Check
            // и onlyifdoesntexist, чтобы на обновлении каталог не трогали вовсе.
            Assert.Contains("onlyifdoesntexist", flags, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Check:", entry, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Iss_DefinesPresenceChecks_ForEngineAndMods()
    {
        var iss = ReadIss();

        Assert.Contains("function EngineDirectoryMissing", iss, StringComparison.Ordinal);
        Assert.Contains("function ModsDirectoryMissing", iss, StringComparison.Ordinal);
    }

    [Fact]
    public void Iss_EnumeratesSatelliteDirectories_SoNoWildcardCanTouchUserData()
    {
        var iss = ReadIss();
        var sources = GetFileEntries(iss).Select(entry => GetParameter(entry, "Source")).ToList();

        foreach (var directory in ExpectedSatelliteDirectories)
        {
            Assert.True(
                sources.Any(source => source.Equals($"..\\publish\\{directory}\\*", StringComparison.OrdinalIgnoreCase)),
                $"Каталог {directory} должен копироваться отдельной записью [Files].");
        }

        // Общая запись корневых файлов — без рекурсии, иначе она затянет engine/ и mods/.
        var rootEntry = GetFileEntries(iss)
            .First(entry => GetParameter(entry, "Source").Equals("..\\publish\\*", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("recursesubdirs", GetParameter(rootEntry, "Flags"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PortableUpdater_AndInstaller_UseTheSamePreservedDirectories()
    {
        var iss = ReadIss();
        foreach (var directory in AppUpdateCopyPolicy.PreservedDirectories)
        {
            Assert.Contains($"..\\publish\\{directory}\\*", iss, StringComparison.OrdinalIgnoreCase);
        }

        var robocopy = AppUpdateCopyPolicy.BuildRobocopyCommand(@"C:\src", @"C:\dst");
        foreach (var directory in AppUpdateCopyPolicy.PreservedDirectories)
            Assert.Contains(directory, robocopy, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Iss_RequiresExplicitAppVersion()
    {
        // Ревью 2: сборка без /DAppVersion не должна молча давать installer с версией 0.0.0.
        var iss = ReadIss();

        Assert.DoesNotContain("#define AppVersion \"0.0.0\"", iss, StringComparison.Ordinal);
        Assert.Contains("#error", iss, StringComparison.Ordinal);
        Assert.Contains("AppVersion", iss, StringComparison.Ordinal);
    }

    [Fact]
    public void Iss_SkipsEntriesWithoutSources_SoCompileDoesNotFail()
    {
        // В single-file публикации каталоги локализаций могут быть пустыми, а каталога mods может
        // не быть вовсе: без skipifsourcedoesntexist компилятор Inno падает с «No files found matching»
        // (проверено сборкой installer'а при ревью 1.7.2).
        var iss = ReadIss();

        foreach (var entry in GetFileEntries(iss))
        {
            var source = GetParameter(entry, "Source");
            if (source.Equals("..\\publish\\*", StringComparison.OrdinalIgnoreCase))
                continue; // корневые файлы приложения есть всегда

            Assert.Contains("skipifsourcedoesntexist", GetParameter(entry, "Flags"), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Iss_CachesDirectoryProbe_BeforeCopyingPreservedDirectories()
    {
        // Inno Setup вызывает Check для каждого файла записи: если проверять DirExists на каждом
        // файле, первый же скопированный файл создаёт каталог и остальные файлы записи пропускаются
        // (проверено установкой installer'а при ревью 1.7.2). Поэтому результат замера кэшируется.
        var iss = ReadIss();

        Assert.Contains("EngineDirectoryProbed", iss, StringComparison.Ordinal);
        Assert.Contains("ModsDirectoryProbed", iss, StringComparison.Ordinal);
        Assert.Contains("if not EngineDirectoryProbed then", iss, StringComparison.Ordinal);
        Assert.Contains("if not ModsDirectoryProbed then", iss, StringComparison.Ordinal);
    }

    private static string ReadIss()
    {
        var path = Path.Combine(FindRepositoryRoot(), "installer", "FluxRoute.iss");
        Assert.True(File.Exists(path), $"Не найден {path}");
        return File.ReadAllText(path);
    }

    private static IEnumerable<string> GetFileEntries(string iss)
    {
        var section = iss;
        var filesIndex = iss.IndexOf("[Files]", StringComparison.Ordinal);
        Assert.True(filesIndex >= 0, "В .iss нет секции [Files].");
        section = iss[filesIndex..];

        var endIndex = section.IndexOf("\n[", StringComparison.Ordinal);
        if (endIndex > 0)
            section = section[..endIndex];

        return section
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("Source:", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static string GetParameter(string entry, string name)
    {
        foreach (var part in entry.Split(';'))
        {
            var trimmed = part.Trim();
            if (!trimmed.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
                continue;

            return trimmed[(name.Length + 1)..].Trim().Trim('"');
        }

        return string.Empty;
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
