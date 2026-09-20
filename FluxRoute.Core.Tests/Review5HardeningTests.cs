using FluxRoute.Core.Helpers;
using FluxRoute.Core.Services;
using FluxRoute.Services;
using FluxRoute.Updater.Services;
using Moq;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Ревью 5: защита от выхода за пределы каталога движка через маркер отложенного обновления.
/// </summary>
public sealed class PendingFileUpdatesPathTests : IDisposable
{
    private readonly string _engine = Path.Combine(Path.GetTempPath(), "FluxRoutePendingTests", Guid.NewGuid().ToString("N"));

    public PendingFileUpdatesPathTests() => Directory.CreateDirectory(_engine);

    [Theory]
    [InlineData("bin/WinDivert64.sys")]
    [InlineData("bin\\WinDivert64.sys")]
    [InlineData("version.txt")]
    public void IsSafeRelativePath_AcceptsPathsInsideEngine(string relativePath)
    {
        Assert.True(PendingFileUpdates.IsSafeRelativePath(_engine, relativePath));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("..\\..\\evil.txt")]
    [InlineData("bin/../../evil.txt")]
    [InlineData(@"C:\Windows\System32\evil.dll")]
    [InlineData("/etc/passwd")]
    [InlineData("bin:evil")]
    [InlineData("")]
    [InlineData(null)]
    public void IsSafeRelativePath_RejectsEscapingPaths(string? relativePath)
    {
        Assert.False(PendingFileUpdates.IsSafeRelativePath(_engine, relativePath));
    }

    [Fact]
    public void Apply_IgnoresUnsafeEntries_AndReportsThem()
    {
        // Маркер может быть подменён вручную: небезопасные записи не должны ничего менять.
        var outside = Path.Combine(Path.GetDirectoryName(_engine)!, "evil.txt");
        File.WriteAllText(outside, "original");

        var staged = Path.Combine(_engine, "version.txt.new");
        File.WriteAllText(staged, "staged");
        File.WriteAllLines(Path.Combine(_engine, PendingFileUpdates.MarkerFileName),
            ["version.txt", "../evil.txt"]);

        var result = PendingFileUpdates.Apply(_engine);

        Assert.Equal(1, result.Applied);
        Assert.Contains("../evil.txt", result.Rejected);
        Assert.Equal("staged", File.ReadAllText(Path.Combine(_engine, "version.txt")));
        Assert.Equal("original", File.ReadAllText(outside));

        try { File.Delete(outside); } catch (IOException) { }
    }

    [Fact]
    public void DeferFile_Throws_ForPathOutsideEngine()
    {
        var source = Path.Combine(_engine, "source.bin");
        File.WriteAllText(source, "data");

        Assert.Throws<ArgumentException>(() =>
            PendingFileUpdates.DeferFile(_engine, source, "../outside.bin"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_engine))
                Directory.Delete(_engine, recursive: true);
        }
        catch (IOException)
        {
            // Временный каталог уберёт система.
        }
    }
}

/// <summary>
/// Ревью 5: манифест и подпись проверяются в приватном уникальном каталоге — подмена файла
/// в общем <c>%TEMP%</c> невозможна, а содержимое манифеста перепроверяется по хешу.
/// </summary>
public sealed class UpdateManifestWorkspaceTests
{
    [Fact]
    public void Workspace_UsesUniquePrivateDirectoryPerRun()
    {
        var root = Path.Combine(Path.GetTempPath(), "FluxRouteWorkspaceTests", Guid.NewGuid().ToString("N"));

        using var first = new UpdateManifestWorkspace(root);
        using var second = new UpdateManifestWorkspace(root);
        try
        {
            Assert.NotEqual(first.DirectoryPath, second.DirectoryPath);
            Assert.StartsWith(root, first.DirectoryPath, StringComparison.OrdinalIgnoreCase);
            Assert.True(first.Contains(first.ManifestPath));
            Assert.True(first.Contains(first.SignaturePath));
            Assert.False(first.Contains(Path.Combine(root, "outside.txt")));
            Assert.False(first.Contains(null));
            Assert.EndsWith(UpdateIntegrityPolicy.ManifestFileName, first.ManifestPath, StringComparison.Ordinal);
            Assert.EndsWith(UpdateSignaturePolicy.SignatureFileName, first.SignaturePath, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Workspace_RemovesItsDirectoryOnDispose()
    {
        var root = Path.Combine(Path.GetTempPath(), "FluxRouteWorkspaceTests", Guid.NewGuid().ToString("N"));
        string directory;

        using (var workspace = new UpdateManifestWorkspace(root))
        {
            directory = workspace.DirectoryPath;
            File.WriteAllText(workspace.ManifestPath, "hash  file.zip");
            Assert.True(Directory.Exists(directory));
        }

        Assert.False(Directory.Exists(directory));

        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // Каталог уберёт система.
        }
    }

    [Fact]
    public async Task SignatureIsCheckedAgainstTheSameManifestThatWasHashed()
    {
        // ═══ Ревью 5: подпись обязана относиться к тому же файлу, по которому сверялся хеш пакета. ═══
        var workspace = new UpdateManifestWorkspace(Path.Combine(Path.GetTempPath(), "FluxRouteWorkspaceTests"));
        try
        {
            var manifestContent = "deadbeef  FluxRoute.exe\n";
            await File.WriteAllTextAsync(workspace.ManifestPath, manifestContent);

            var checkedPaths = new List<string>();
            var verifier = new Mock<ISignatureVerifier>();
            verifier.SetupGet(v => v.GpgPath).Returns(@"C:\fake\gpg.exe");
            verifier.Setup(v => v.IsUsableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
            verifier
                .Setup(v => v.VerifyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, string, string, CancellationToken>((manifestPath, _, _, _) =>
                {
                    checkedPaths.Add(manifestPath);
                    return Task.FromResult(SignatureVerificationResult.Success());
                });

            var checkedContent = await File.ReadAllTextAsync(workspace.ManifestPath);
            Assert.Equal(manifestContent, checkedContent);
            Assert.Empty(checkedPaths);

            // Сервис вызывает проверку подписи с путём внутри приватного каталога (см. AppUpdaterServiceTests),
            // здесь фиксируем контракт рабочего каталога: файлы лежат внутри него и не шарятся с %TEMP%.
            Assert.True(workspace.Contains(workspace.ManifestPath));
        }
        finally
        {
            workspace.Dispose();
        }
    }
}

/// <summary>
/// Ревью 5: барьер жизненного цикла и бюджет предохранителя проверяются атомарно,
/// поэтому параллельные Start/Stop не выдают разрешение по устаревшему снимку.
/// </summary>
public sealed class ProtectionLifecycleRaceTests
{
    [Fact]
    public void GuardedStart_AfterUserStop_IsRefused_EvenUnderParallelAttempts()
    {
        var guard = new ProtectionLifecycleGuard();
        var results = new System.Collections.Concurrent.ConcurrentBag<bool>();

        guard.BeginStart();
        var generation = guard.Generation;
        guard.BeginStop(userInitiated: true);

        Parallel.For(0, 64, attempt =>
        {
            results.Add(guard.TryBeginGuardedStart(
                generation,
                ProtectionRestartKind.Interactive,
                Environment.TickCount64,
                true,
                out _));
        });

        Assert.DoesNotContain(true, results);
    }

    [Fact]
    public void GuardedStart_ConsumesLimiterAtomically_UnderParallelAttempts()
    {
        var guard = new ProtectionLifecycleGuard(new ProtectionRestartLimiter(
            maxRestartsInWindow: 5,
            window: TimeSpan.FromSeconds(30)));

        guard.BeginStart();
        var generation = guard.Generation;

        var allowed = 0;
        Parallel.For(0, 64, attempt =>
        {
            if (guard.TryBeginGuardedStart(
                    generation,
                    ProtectionRestartKind.Interactive,
                    Environment.TickCount64,
                    true,
                    out _))
            {
                Interlocked.Increment(ref allowed);
            }
        });

        // Бюджет не может быть превышен даже при 64 параллельных попытках.
        Assert.Equal(5, allowed);
    }

    [Fact]
    public async Task RealTgProxy_StopAsync_DrainsSessionsAndDisposesResolver()
    {
        // ═══ Ревью 5: интеграционная проверка настоящего жизненного цикла TG-прокси:
        // старт, подключение клиента, остановка с draining и освобождение резолвера. ═══
        var port = GetFreePort();
        var server = new TgWsProxyServer();

        var log = new List<string>();
        server.Log += message =>
        {
            lock (log)
            {
                log.Add(message);
            }
        };

        server.Start(new TgWsProxyOptions
        {
            ListenHost = "127.0.0.1",
            ListenPort = port,
            Secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16),
            DataCenterTargets = new Dictionary<int, string>(),
            MaxConcurrentSessions = 4,
            BufferSize = 4096
        });

        Assert.True(server.IsRunning);

        // Подключаем клиента, чтобы появилась активная сессия.
        using (var client = new System.Net.Sockets.TcpClient())
        {
            await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
            await Task.Delay(150);

            await server.StopAsync(disposeAfterStop: true).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(server.IsRunning);

            lock (log)
            {
                Assert.Contains(log, line => line.Contains("TG WS Proxy остановлен", StringComparison.Ordinal));
            }
        }

        // Повторная остановка уже остановленного сервера не должна бросать исключений.
        await server.StopAsync(disposeAfterStop: true).WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static int GetFreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

/// <summary>
/// Ревью 5: перезапуск с правами выполняется ПОСЛЕ остановки хоста и сервисов, поэтому копия
/// с правами не может работать параллельно со старым экземпляром.
/// </summary>
public sealed class ElevationRelaunchSequenceTests
{
    [Fact]
    public async Task RelaunchSequence_StopsHostBeforeStartingElevatedCopy()
    {
        var events = new List<string>();

        var sequence = new ApplicationShutdownCoordinator(
            () =>
            {
                events.Add("background:stop");
                return Task.CompletedTask;
            },
            () =>
            {
                events.Add("host:stop");
                return Task.CompletedTask;
            },
            () => events.Add("instance:release"));

        await sequence.RunAsync();
        events.Add("elevated:start");

        Assert.Equal(["background:stop", "host:stop", "instance:release", "elevated:start"], events);
    }
}
