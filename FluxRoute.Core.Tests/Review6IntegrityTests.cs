using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluxRoute.Core.Helpers;
using FluxRoute.Core.Services;
using FluxRoute.Updater.Services;
using Moq;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Ревью 6: перезапуск с правами выполняется тем же компонентом, что использует App
/// (<see cref="ElevationRelaunchCoordinator"/>).
/// </summary>
public sealed class ElevationRelaunchCoordinatorTests
{
    [Fact]
    public async Task ElevationRelaunch_StopsServicesBeforeStartingElevatedCopy()
    {
        var events = new List<string>();

        var coordinator = new ElevationRelaunchCoordinator(
            () =>
            {
                events.Add("elevated:start");
                return true;
            },
            () =>
            {
                events.Add("services:stop");
                return Task.CompletedTask;
            },
            () => events.Add("shutdown"));

        await coordinator.RunAsync();

        Assert.Equal(["services:stop", "elevated:start", "shutdown"], events);
        Assert.True(coordinator.ElevatedCopyStarted);
    }

    [Fact]
    public async Task ElevationRelaunch_Cancelled_StillStopsServicesAndExits()
    {
        var events = new List<string>();

        var coordinator = new ElevationRelaunchCoordinator(
            () =>
            {
                events.Add("elevated:cancelled");
                return false;
            },
            () =>
            {
                events.Add("services:stop");
                return Task.CompletedTask;
            },
            () => events.Add("shutdown"));

        await coordinator.RunAsync();

        Assert.Equal(["services:stop", "elevated:cancelled", "shutdown"], events);
        Assert.False(coordinator.ElevatedCopyStarted);
    }

    [Fact]
    public async Task ElevationRelaunch_StopsServicesEvenWhenRestartThrows()
    {
        var events = new List<string>();
        Exception? reported = null;

        var coordinator = new ElevationRelaunchCoordinator(
            () => throw new InvalidOperationException("UAC"),
            () =>
            {
                events.Add("services:stop");
                return Task.CompletedTask;
            },
            () => events.Add("shutdown"),
            ex => reported = ex);

        await coordinator.RunAsync();

        Assert.Equal(["services:stop", "shutdown"], events);
        Assert.IsType<InvalidOperationException>(reported);
        Assert.False(coordinator.ElevatedCopyStarted);
    }
}

/// <summary>
/// Тесты ссылок выполняются только там, где окружение умеет создавать junction и жёсткие ссылки.
/// Невозможность — явный пропуск с причиной, а не тихо «пройденный» тест (ревью 8). В CI
/// (windows-latest) такие ссылки создаются, поэтому проверка там реально выполняется.
/// </summary>
public sealed class RequireFileLinksFactAttribute : FactAttribute
{
    /// <summary>Переменная окружения для CI: требовать проверки ссылок.</summary>
    public const string RequireEnvironmentVariable = "REQUIRE_FILE_LINK_TESTS";

    private static readonly Lazy<string?> UnavailabilityReason = new(ProbeEnvironment);

    public RequireFileLinksFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(RequireEnvironmentVariable) == "1")
            return;

        var reason = UnavailabilityReason.Value;
        if (reason is not null)
            Skip = reason;
    }

    private static string? ProbeEnvironment()
    {
        var directory = Path.Combine(Path.GetTempPath(), "FluxRouteLinkProbe", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var target = Path.Combine(directory, "target");
            Directory.CreateDirectory(target);
            var source = Path.Combine(directory, "source.bin");
            File.WriteAllText(source, "probe");

            var link = Path.Combine(target, "link.bin");
            if (!FileLinkInspector.TryCreateHardLink(link, source))
                return $"окружение не позволяет создать жёсткую ссылку; для обязательной проверки задайте {RequireEnvironmentVariable}=1.";

            var junction = Path.Combine(directory, "junction");
            var startInfo = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{target}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = System.Diagnostics.Process.Start(startInfo);
            if (process is null)
                return $"не удалось запустить cmd.exe для проверки junction; для обязательной проверки задайте {RequireEnvironmentVariable}=1.";

            // Синхронное ожидание осознанное: пробу вызывает атрибут (REQUIRE_FILE_LINK_TESTS) до
            // старта теста, то есть вне async-контекста. Ожидание ограничено по времени (ревью 9).
            process.WaitForExit(10_000);
            if (process.ExitCode != 0 || !Directory.Exists(junction))
                return $"окружение не позволяет создать junction; для обязательной проверки задайте {RequireEnvironmentVariable}=1.";

            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return $"проверка ссылок невозможна ({ex.GetType().Name}: {ex.Message}); для обязательной проверки задайте {RequireEnvironmentVariable}=1.";
        }
        finally
        {
            try
            {
                foreach (var entry in Directory.EnumerateDirectories(directory))
                {
                    if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                        Directory.Delete(entry);
                }

                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // Временный каталог уберёт система.
            }
        }
    }
}

/// <summary>
/// Ревью 6: ссылки в каталоге движка. Отклоняются junction/symlink в самом пути и жёсткие ссылки
/// на целевой файл (они не помечены <see cref="FileAttributes.ReparsePoint"/>).
/// </summary>
public sealed class FileLinkHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "FluxRouteLinkTests", Guid.NewGuid().ToString("N"));
    private readonly string _engine;

    public FileLinkHardeningTests()
    {
        _engine = Path.Combine(_root, "engine");
        Directory.CreateDirectory(Path.Combine(_engine, "bin"));
    }

    [Fact]
    public void RegularFileAndDirectory_AreSafe()
    {
        var file = Path.Combine(_engine, "bin", "winws.exe");
        File.WriteAllText(file, "binary");

        Assert.True(PendingFileUpdates.IsSafeRelativePath(_engine, "bin/winws.exe"));
        Assert.False(FileLinkInspector.HasReparsePointInPath(_engine));
        Assert.False(FileLinkInspector.HasExtraHardLinks(file));
    }

    [RequireFileLinksFact]
    public async Task JunctionInsideEngine_MakesPathUnsafe()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "evil.exe"), "evil");

        var junction = Path.Combine(_engine, "link");
        Assert.True(await CreateJunctionAsync(junction, outside), "окружение не позволило создать junction — тест должен быть пропущен (см. RequireFileLinksFactAttribute)");

        Assert.True(PendingFileUpdates.IsSafeRelativePath(_engine, "link/evil.exe") == false);
        Assert.True(FileLinkInspector.HasReparsePointInPath(junction));
    }

    [RequireFileLinksFact]
    public void HardLinkToFileOutsideEngine_IsRejected()
    {
        var outsideFile = Path.Combine(_root, "outside.bin");
        File.WriteAllText(outsideFile, "outside");

        var insideLink = Path.Combine(_engine, "bin", "winws.exe");
        Assert.True(FileLinkInspector.TryCreateHardLink(insideLink, outsideFile), "окружение не позволило создать жёсткую ссылку — тест должен быть пропущен (см. RequireFileLinksFactAttribute)");

        Assert.True(FileLinkInspector.HasExtraHardLinks(insideLink));
        Assert.False(PendingFileUpdates.IsSafeRelativePath(_engine, "bin/winws.exe"));
    }

    [RequireFileLinksFact]
    public async Task EngineDirectoryThatIsItselfAJunction_IsRejected()
    {
        var realEngine = Path.Combine(_root, "real-engine");
        Directory.CreateDirectory(Path.Combine(realEngine, "bin"));
        File.WriteAllText(Path.Combine(realEngine, "bin", "winws.exe"), "binary");

        var junctionEngine = Path.Combine(_root, "engine-junction");
        Assert.True(await CreateJunctionAsync(junctionEngine, realEngine), "окружение не позволило создать junction — тест должен быть пропущен (см. RequireFileLinksFactAttribute)");

        Assert.False(PendingFileUpdates.IsSafeRelativePath(junctionEngine, "bin/winws.exe"));
    }

    private static async Task<bool> CreateJunctionAsync(string linkPath, string targetPath)
    {
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = System.Diagnostics.Process.Start(startInfo);
            if (process is null)
                return false;

            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            return process.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                // Сначала убираем junction-точки, иначе рекурсивное удаление пойдёт по ссылке.
                foreach (var directory in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                            Directory.Delete(directory);
                    }
                    catch (IOException)
                    {
                        // Ссылку уберёт система.
                    }
                }

                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Временный каталог уберёт система.
        }
    }
}

/// <summary>
/// Ревью 6: проверка целостности манифеста вызывается у реального <see cref="AppUpdaterService"/>
/// с подменённой проверкой подписи. Подпись обязана относиться к тому же файлу, что и хеш пакета,
/// а подмена манифеста между проверками должна приводить к отказу (TOCTOU).
/// </summary>
public sealed class UpdateManifestIntegrityTests
{
    private const string ArtifactName = "FluxRoute-1.7.2-win-x64.zip";

    [Fact]
    public async Task SignatureVerifiesTheSameManifestBytesThatWereHashed()
    {
        var artifact = CreateArtifact();
        var manifest = BuildManifest(artifact);

        string? verifiedManifestPath = null;
        string? verifiedContent = null;

        var verifier = new Mock<ISignatureVerifier>();
        verifier.SetupGet(v => v.GpgPath).Returns(StubGpgFile);
        verifier.Setup(v => v.IsUsableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        verifier
            .Setup(v => v.VerifyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, string, CancellationToken>((manifestPath, _, _, _) =>
            {
                verifiedManifestPath = manifestPath;
                verifiedContent = File.ReadAllText(manifestPath);
                return Task.FromResult(SignatureVerificationResult.Success());
            });

        var service = new AppUpdaterService(CreateHttpClientFactory(manifest), verifier.Object, () => PublicKeyFile);

        var (ok, error) = await service.VerifyArtifactIntegrityAsync(
            BuildUpdate(), ArtifactName, artifact.Hash, _ => { }, CancellationToken.None);

        Assert.True(ok, error);
        Assert.NotNull(verifiedManifestPath);
        Assert.Equal(manifest, verifiedContent);
        Assert.Contains("update-", verifiedManifestPath!, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.GetDirectoryName(verifiedManifestPath!)!));
    }

    [Fact]
    public async Task ManifestTamperedDuringSignatureCheck_IsRefused()
    {
        var artifact = CreateArtifact();
        var manifest = BuildManifest(artifact);

        var verifier = new Mock<ISignatureVerifier>();
        verifier.SetupGet(v => v.GpgPath).Returns(StubGpgFile);
        verifier.Setup(v => v.IsUsableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        verifier
            .Setup(v => v.VerifyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, string, CancellationToken>((manifestPath, _, _, _) =>
            {
                // Имитируем подмену файла манифеста в промежутке между проверкой хеша и подписью.
                File.WriteAllText(manifestPath, "# подменённый манифест\n");
                return Task.FromResult(SignatureVerificationResult.Success());
            });

        var service = new AppUpdaterService(CreateHttpClientFactory(manifest), verifier.Object, () => PublicKeyFile);

        var (ok, error) = await service.VerifyArtifactIntegrityAsync(
            BuildUpdate(), ArtifactName, artifact.Hash, _ => { }, CancellationToken.None);

        Assert.False(ok);
        Assert.Contains("изменился во время проверки подписи", error!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManifestWithoutArtifactEntry_IsRefused()
    {
        var artifact = CreateArtifact();
        var service = new AppUpdaterService(
            CreateHttpClientFactory("deadbeef  Other-1.0.0.zip\n"),
            new Mock<ISignatureVerifier>().Object,
            () => PublicKeyFile);

        var (ok, error) = await service.VerifyArtifactIntegrityAsync(
            BuildUpdate(), ArtifactName, artifact.Hash, _ => { }, CancellationToken.None);

        Assert.False(ok);
        // Манифест без записи о нашем файле не разбирается как валидный — отказ в любом случае.
        Assert.True(
            error!.Contains("не пройдена", StringComparison.Ordinal)
            || error.Contains("не разобран", StringComparison.Ordinal),
            $"Ожидался отказ по целостности, получено: {error}");
    }

    /// <summary>Временный файл публичного ключа: проверка доступности подписи требует его наличия.</summary>
    private static string PublicKeyFile => EnsurePublicKeyFile();

    /// <summary>Заглушка gpg.exe: политика проверяет лишь наличие файла и ответ на --version.</summary>
    private static string StubGpgFile
    {
        get
        {
            var path = Path.Combine(Path.GetTempPath(), "FluxRouteManifestTests", "gpg.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path))
                File.WriteAllText(path, "stub");

            return path;
        }
    }

    private static string EnsurePublicKeyFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "FluxRouteManifestTests", "GPG-by-klondike0x.asc");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
            File.WriteAllText(path, "-----BEGIN PGP PUBLIC KEY BLOCK-----\nstub\n-----END PGP PUBLIC KEY BLOCK-----\n");

        return path;
    }

    private static (string Path, string Hash) CreateArtifact()
    {
        var path = Path.Combine(Path.GetTempPath(), "FluxRouteManifestTests", Guid.NewGuid().ToString("N"), ArtifactName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes("artifact-bytes"));

        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        return (path, hash);
    }

    private static string BuildManifest((string Path, string Hash) artifact) =>
        $"{artifact.Hash}  {ArtifactName}\n";

    private static AppUpdateInfo BuildUpdate() => new()
    {
        Version = "1.7.2",
        TagName = "v1.7.2",
        DownloadUrl = "https://example.invalid/FluxRoute-1.7.2-win-x64.zip"
    };

    private static IHttpClientFactory CreateHttpClientFactory(string manifestContent)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new StubHandler(manifestContent)));

        return factory.Object;
    }

    private sealed class StubHandler(string manifestContent) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isSignature = request.RequestUri?.AbsolutePath.EndsWith(".asc", StringComparison.OrdinalIgnoreCase) == true;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(isSignature ? "-----BEGIN PGP SIGNATURE-----\nstub\n" : manifestContent)
            };

            return Task.FromResult(response);
        }
    }
}
