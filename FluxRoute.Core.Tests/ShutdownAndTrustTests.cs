using FluxRoute.Core.Helpers;
using FluxRoute.Core.Services;
using FluxRoute.Services;
using FluxRoute.Updater.Services;
using Moq;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Ревью 4: завершение приложения должно быть последовательным — фоновые операции отменяются,
/// хост и сервисы останавливаются, и только затем освобождается единственный экземпляр.
/// Тесты работают с тем же компонентом, который использует приложение
/// (<see cref="ApplicationShutdownCoordinator"/>), и с настоящим <see cref="SingleInstanceCoordinator"/>.
/// </summary>
public sealed class ApplicationShutdownCoordinatorTests
{
    [Fact]
    public async Task RunAsync_CancelsBackgroundWork_ThenStopsHost_ThenReleasesInstance()
    {
        var events = new List<string>();
        var hostStopStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostStopFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var coordinator = new ApplicationShutdownCoordinator(
            () =>
            {
                events.Add("background:stop");
                return Task.CompletedTask;
            },
            async () =>
            {
                events.Add("host:start");
                hostStopStarted.TrySetResult(true);
                await hostStopFinished.Task;
                events.Add("host:end");
            },
            () => events.Add("instance:release"));

        var run = coordinator.RunAsync();
        await hostStopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Пока хост не остановлен, единственный экземпляр не освобождён.
        Assert.Equal(["background:stop", "host:start"], events);

        hostStopFinished.TrySetResult(true);
        await run;

        Assert.Equal(["background:stop", "host:start", "host:end", "instance:release"], events);
    }

    [Fact]
    public async Task RunAsync_ReleasesInstance_EvenWhenHostStopFails()
    {
        var events = new List<string>();
        Exception? reported = null;

        var coordinator = new ApplicationShutdownCoordinator(
            () => throw new InvalidOperationException("сбой фоновых операций"),
            () =>
            {
                events.Add("host:fail");
                throw new InvalidOperationException("сбой остановки хоста");
            },
            () => events.Add("instance:release"),
            ex => reported = ex);

        await coordinator.RunAsync();

        Assert.Equal(["host:fail", "instance:release"], events);
        Assert.IsType<InvalidOperationException>(reported);
    }

    [Fact]
    public async Task RunAsync_IsIdempotent()
    {
        var releases = 0;

        var coordinator = new ApplicationShutdownCoordinator(
            () => Task.CompletedTask,
            () => Task.CompletedTask,
            () => Interlocked.Increment(ref releases));

        await coordinator.RunAsync();
        await coordinator.RunAsync();

        Assert.Equal(1, releases);
        Assert.True(coordinator.IsCompleted);
    }

    [Fact]
    public async Task RunAsync_WithRealSingleInstance_KeepsInstanceUntilHostStopped()
    {
        var lockPath = NewLockPath();
        var activationName = NewActivationName();
        using var first = new SingleInstanceCoordinator(lockPath, activationName, acquireTimeoutMs: 300);
        Assert.True(first.TryAcquire());

        var hostStopped = false;
        var hostStopStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowHostStopToFinish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new ApplicationShutdownCoordinator(
            () => Task.CompletedTask,
            async () =>
            {
                hostStopStarted.SetResult(true);
                await allowHostStopToFinish.Task;
                hostStopped = true;
            },
            first.Release);

        var run = coordinator.RunAsync();
        try
        {
            await hostStopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var duringShutdown = new SingleInstanceCoordinator(lockPath, activationName);
            Assert.False(duringShutdown.TryAcquire(timeoutMs: 0));
        }
        finally
        {
            allowHostStopToFinish.SetResult(true);
            await run;
        }

        using var afterShutdown = new SingleInstanceCoordinator(lockPath, activationName, acquireTimeoutMs: 300);
        Assert.True(hostStopped);
        Assert.True(afterShutdown.TryAcquire());
    }

    [Fact]
    public async Task Release_FromAnotherThread_ReleasesInstance()
    {
        // Ревью 4: блокировку файла можно снять из любого потока — мьютекс так не умел.
        var lockPath = NewLockPath();
        var activationName = NewActivationName();
        var first = new SingleInstanceCoordinator(lockPath, activationName, acquireTimeoutMs: 300);
        Assert.True(first.TryAcquire());

        await Task.Run(first.Release);

        using var second = new SingleInstanceCoordinator(lockPath, activationName, acquireTimeoutMs: 300);
        Assert.True(second.TryAcquire());
    }

    [Fact]
    public async Task TryAcquire_Fails_WhenAnotherProcessHoldsTheLock()
    {
        var lockPath = NewLockPath();
        var activationName = NewActivationName();
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);

        // Другой процесс держит блокировку до появления файла-флага.
        var stopFlag = lockPath + ".stop";
        var script =
            $"$s = [System.IO.File]::Open('{lockPath}', 'OpenOrCreate', 'ReadWrite', 'None'); "
            + $"while (-not (Test-Path -LiteralPath '{stopFlag}')) {{ Start-Sleep -Milliseconds 50 }}; "
            + "$s.Dispose()";

        var holder = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "pwsh",
            Arguments = $"-NoProfile -NonInteractive -Command \"{script}\"",
            CreateNoWindow = true,
            UseShellExecute = false
        });

        Assert.NotNull(holder);

        try
        {
            // Даём процессу время открыть файл.
            await Task.Delay(1500);

            using var contender = new SingleInstanceCoordinator(lockPath, activationName, acquireTimeoutMs: 300);
            Assert.False(contender.TryAcquire());
        }
        finally
        {
            File.WriteAllText(stopFlag, "stop");
            await holder!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            holder.Dispose();
            TryDelete(stopFlag);
            TryDelete(lockPath);
        }
    }

    private static string NewLockPath() => Path.Combine(
        Path.GetTempPath(),
        "FluxRouteTests",
        Guid.NewGuid().ToString("N"),
        "fluxroute.lock");

    private static string NewActivationName() => $@"Local\FluxRoute.Tests.Activate.{Guid.NewGuid():N}";

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Файл ещё занят — временный каталог очистит система.
        }
    }
}

/// <summary>
/// Ревью 4: модель доверия к обновлениям — строгий список версий движка, fail-closed при ошибке
/// фиксации пина и обязательная проверка подписи манифеста, когда GPG доступен.
/// </summary>
public sealed class EngineTrustModelTests
{
    private static readonly string HashA = new('a', 64);
    private static readonly string HashB = new('b', 64);

    [Fact]
    public void Decide_RejectsUnlistedVersion_ByDefault()
    {
        var result = EngineUpdateIntegrityPolicy.Decide("1.11.0", HashA, bundledPin: null, knownPinSha256: null);

        Assert.False(result.Accepted);
        Assert.Contains("доверенном списке", result.Reason!, StringComparison.Ordinal);
    }

    [Fact]
    public void Decide_AcceptsUnlistedVersion_OnlyWithExplicitOptIn_AndRequestsPin()
    {
        var result = EngineUpdateIntegrityPolicy.Decide(
            "1.11.0", HashA, bundledPin: null, knownPinSha256: null, allowUnlistedVersion: true);

        Assert.True(result.Accepted);
        Assert.True(result.ShouldRecordPin);
    }

    [Fact]
    public void Decide_RejectsVersionWhoseRecordedPinChanged_EvenWithOptIn()
    {
        var result = EngineUpdateIntegrityPolicy.Decide(
            "1.11.0", HashB, bundledPin: null, knownPinSha256: HashA, allowUnlistedVersion: true);

        Assert.False(result.Accepted);
    }

    [Fact]
    public void Store_Throws_WhenPinCannotBeWritten_SoUpdateIsRefused()
    {
        var directory = Path.Combine(Path.GetTempPath(), "FluxRoutePinFailure", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var blockingFile = Path.Combine(directory, "blocking");
            File.WriteAllText(blockingFile, "не каталог");
            var store = new EnginePinStore(Path.Combine(blockingFile, "engine-pins.json"));

            Assert.ThrowsAny<Exception>(() => store.SavePin("1.11.0", HashA));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void VersionMatchesForVersionFromBundle()
    {
        var version = "1.10.2";
        var result = EngineUpdateIntegrityPolicy.Decide(
            version, HashA, new EnginePin(version, HashA), knownPinSha256: null);

        Assert.True(result.Accepted);
        Assert.False(result.ShouldRecordPin);
    }
}

/// <summary>
/// Ревью 4: проверка подписи манифеста релиза — политика, поведение при отсутствии gpg и
/// обязательность подписи, когда GPG и ключ релизов есть.
/// </summary>
public sealed class UpdateSignaturePolicyTests
{
    [Fact]
    public void Decide_SkipsVerification_WhenItIsNotPossible()
    {
        var result = UpdateSignaturePolicy.Decide(verificationPossible: false, signatureVerified: false, details: null);

        Assert.True(result.Skipped);
        Assert.True(result.AllowsInstallation);
        Assert.Contains("недоступна", result.Reason!, StringComparison.Ordinal);
    }

    [Fact]
    public void Decide_AcceptsVerifiedSignature()
    {
        var result = UpdateSignaturePolicy.Decide(verificationPossible: true, signatureVerified: true, details: null);

        Assert.True(result.Verified);
        Assert.True(result.AllowsInstallation);
    }

    [Fact]
    public void Decide_RefusesInstallation_WhenSignatureIsInvalid()
    {
        var result = UpdateSignaturePolicy.Decide(verificationPossible: true, signatureVerified: false, details: "bad signature");

        Assert.False(result.AllowsInstallation);
        Assert.Contains("не подтверждена", result.Reason!, StringComparison.Ordinal);
        Assert.Contains("bad signature", result.Reason!, StringComparison.Ordinal);
    }

    [Fact]
    public void DecideSignatureUnavailable_RefusesInstallation_WhenGpgIsAvailable()
    {
        // ═══ Ревью 4: если gpg и ключ есть, недоступность подписи — отказ, а не «продолжаем». ═══
        var result = UpdateSignaturePolicy.DecideSignatureUnavailable(
            verificationAvailable: true,
            details: "нет доступа к .asc");

        Assert.False(result.AllowsInstallation);
        Assert.False(result.Skipped);
        Assert.Contains("не получена", result.Reason!, StringComparison.Ordinal);
    }

    [Fact]
    public void DecideSignatureUnavailable_Skips_WhenGpgIsMissing()
    {
        var result = UpdateSignaturePolicy.DecideSignatureUnavailable(verificationAvailable: false, details: null);

        Assert.True(result.Skipped);
        Assert.True(result.AllowsInstallation);
    }

    [Fact]
    public void IsVerificationAvailable_RequiresGpgAndPublicKey()
    {
        var directory = Path.Combine(Path.GetTempPath(), "FluxRouteGpgPolicy", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var gpgStub = Path.Combine(directory, "gpg.exe");
            File.WriteAllText(gpgStub, "stub");
            var key = Path.Combine(directory, "key.asc");
            File.WriteAllText(key, "key");

            Assert.False(UpdateSignaturePolicy.IsVerificationAvailable(null, key));
            Assert.False(UpdateSignaturePolicy.IsVerificationAvailable(gpgStub, null));
            Assert.False(UpdateSignaturePolicy.IsVerificationAvailable(gpgStub, key + ".missing"));
            Assert.True(UpdateSignaturePolicy.IsVerificationAvailable(gpgStub, key));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void IsVerificationPossible_RequiresGpgKeyAndSignature()
    {
        var file = Path.Combine(Path.GetTempPath(), $"fluxroute-gpg-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, "stub");
        try
        {
            Assert.False(UpdateSignaturePolicy.IsVerificationPossible(null, file, file));
            Assert.False(UpdateSignaturePolicy.IsVerificationPossible(file, null, file));
            Assert.False(UpdateSignaturePolicy.IsVerificationPossible(file, file, null));
            Assert.False(UpdateSignaturePolicy.IsVerificationPossible(file, file, file + ".missing"));
            Assert.True(UpdateSignaturePolicy.IsVerificationPossible(file, file, file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData(@"C:\Users\user\AppData\Local\Temp\x\gnupg", @"C:\Program Files\Git\usr\bin\gpg.exe", "/c/Users/user/AppData/Local/Temp/x/gnupg")]
    [InlineData(@"C:\keys\public.asc", @"C:\Program Files\Git\usr\bin\gpg.exe", "/c/keys/public.asc")]
    [InlineData(@"C:\keys\public.asc", @"C:\Program Files\GnuPG\bin\gpg.exe", @"C:\keys\public.asc")]
    public void ToGpgPath_ConvertsForMsysBuilds( string input, string gpgPath, string expected)
    {
        // ═══ Ревью 4: gpg из Git for Windows (MSYS) не понимает C:\… — без конвертации проверка
        // подписи падала бы всегда, а с fail-closed это блокировало бы все обновления. ═══
        Assert.Equal(expected, GpgSignatureVerifier.ToGpgPath(input, gpgPath));
    }

    [Fact]
    public void IsMsysGpg_DetectsGitBuild()
    {
        Assert.True(GpgSignatureVerifier.IsMsysGpg(@"C:\Program Files\Git\usr\bin\gpg.exe"));
        Assert.True(GpgSignatureVerifier.IsMsysGpg(@"C:\msys64\mingw64\bin\gpg.exe"));
        Assert.False(GpgSignatureVerifier.IsMsysGpg(@"C:\Program Files\GnuPG\bin\gpg.exe"));
    }

    [Fact]
    public void BuildSignatureUrl_PointsAtReleaseAsset()
    {
        Assert.Equal(
            "https://github.com/klondike0x/FluxRoute/releases/download/v1.7.2/SHA256SUMS.txt.asc",
            UpdateSignaturePolicy.BuildSignatureUrl("v1.7.2"));
    }

    [Fact]
    public async Task GpgVerifier_ReportsSkipped_WhenGpgIsMissing()
    {
        var runner = new Mock<IProcessRunner>();
        var verifier = new GpgSignatureVerifier(runner.Object, gpgPathProvider: () => null);

        var result = await verifier.VerifyAsync("manifest.txt", "signature.asc", "key.asc");

        Assert.True(result.Skipped);
        Assert.True(result.AllowsInstallation);
        runner.Verify(
            x => x.RunAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GpgVerifier_VerifiesSignature_WithTemporaryKeyring()
    {
        var calls = new List<IReadOnlyList<string>>();
        var runner = new Mock<IProcessRunner>();
        runner.Setup(x => x.RunAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Returns<string, IReadOnlyList<string>, CancellationToken>((_, arguments, _) =>
            {
                calls.Add(arguments);
                return Task.FromResult(new ProcessRunResult(0, "ok", string.Empty));
            });

        var directory = Path.Combine(Path.GetTempPath(), "FluxRouteGpg", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var gpgStub = Path.Combine(directory, "gpg.exe");
            File.WriteAllText(gpgStub, "stub");
            var key = Path.Combine(directory, "key.asc");
            File.WriteAllText(key, "key");
            var signature = Path.Combine(directory, "SHA256SUMS.txt.asc");
            File.WriteAllText(signature, "sig");
            var manifest = Path.Combine(directory, "SHA256SUMS.txt");
            File.WriteAllText(manifest, "hash  file.zip");

            var verifier = new GpgSignatureVerifier(runner.Object, gpgPathProvider: () => gpgStub);
            var result = await verifier.VerifyAsync(manifest, signature, key);

            Assert.True(result.Verified);
            Assert.Equal(2, calls.Count);
            Assert.Contains("--import", calls[0]);
            Assert.Contains("--verify", calls[1]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [RealGpgFact]
    public async Task GpgVerifier_VerifiesRealSignature_WhenGpgIsInstalled()
    {
        // ═══ Ревью 6: тест выполняется только там, где реальная криптография возможна, и тогда
        // окружение недоступности — явный пропуск (Skip), а не «тихо пройденный» тест.
        // В CI с GPG_REQUIRE_REAL_CRYPTO=1 тест обязан выполниться и упасть при неудаче. ═══
        var gpgPath = GpgSignatureVerifier.FindGpgPath();
        Assert.NotNull(gpgPath);
        var enforcing = Environment.GetEnvironmentVariable(RealGpgFactAttribute.RequireEnvironmentVariable) == "1";

        // У MSYS в Git for Windows ограничена длина пути к сокету S.gpg-agent.extra.
        var directory = Directory.CreateTempSubdirectory("fr-gpg-").FullName;
        var home = Path.Combine(directory, "gnupg");
        Directory.CreateDirectory(home);

        try
        {
            // ═══ Ревью 4: настоящая проверка подписи — создаём ключ, подписываем манифест и
            // проверяем подпись тем же путём, что и приложение. ═══
            var batchFile = Path.Combine(directory, "keyparams.txt");
            await File.WriteAllTextAsync(batchFile, """
                %no-protection
                Key-Type: RSA
                Key-Length: 2048
                Name-Real: FluxRoute Test
                Name-Email: fluxroute-test@example.invalid
                Expire-Date: 1d
                %commit
                """);

            // Пути переводим тем же помощником, что и приложение: MSYS-сборка gpg (Git for Windows)
            // работает с POSIX-путями (/c/…), нативная GnuPG — с Windows-путями.
            var runner = new ProcessRunner();
            var gpgHome = GpgSignatureVerifier.ToGpgPath(home, gpgPath!);
            ProcessRunResult generated;
            try
            {
                generated = await runner.RunAsync(
                    gpgPath!,
                    ["--homedir", gpgHome, "--batch", "--generate-key", GpgSignatureVerifier.ToGpgPath(batchFile, gpgPath!)],
                    CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Assert.Fail($"gpg недоступен для реальной криптографии ({ex.GetType().Name}: {ex.Message})"
                    + (enforcing ? " — проверка обязательна в этом окружении." : string.Empty));
                return;
            }

            if (generated.ExitCode != 0)
            {
                // ═══ Ревью 6: атрибут [RealGpgFact] уже проверил возможность криптографии, поэтому
                // здесь отказ — это ошибка окружения, о которой надо сообщить явно. ═══
                Assert.Fail($"gpg не смог создать ключ (exit {generated.ExitCode}): {generated.StandardError.Trim()}.");
                return;
            }

            var manifest = Path.Combine(directory, UpdateIntegrityPolicy.ManifestFileName);
            await File.WriteAllTextAsync(manifest, "deadbeef  FluxRoute.exe\n");

            var signed = await runner.RunAsync(
                gpgPath!,
                ["--homedir", gpgHome, "--batch", "--detach-sign", "--armor", GpgSignatureVerifier.ToGpgPath(manifest, gpgPath!)],
                CancellationToken.None);
            Assert.Equal(0, signed.ExitCode);

            var exported = await runner.RunAsync(
                gpgPath!,
                ["--homedir", gpgHome, "--batch", "--export", "--armor", "fluxroute-test@example.invalid"],
                CancellationToken.None);
            Assert.Equal(0, exported.ExitCode);

            var publicKey = Path.Combine(directory, "public.asc");
            await File.WriteAllTextAsync(publicKey, exported.StandardOutput);

            var verifier = new GpgSignatureVerifier(runner, gpgPathProvider: () => gpgPath);
            var result = await verifier.VerifyAsync(manifest, manifest + ".asc", publicKey);

            Assert.True(result.Verified, result.Reason);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }
}
