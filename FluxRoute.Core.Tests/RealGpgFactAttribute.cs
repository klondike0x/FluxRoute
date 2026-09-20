using FluxRoute.Core.Helpers;
using FluxRoute.Core.Services;
using FluxRoute.Services;
using FluxRoute.Updater.Services;
using Moq;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Ревью 6: проверка реальной криптографической подписи выполняется только там, где это возможно,
/// но невозможность должна быть ЯВНЫМ пропуском, а не «тихо пройденным» тестом.
///
/// Логика:
/// * если задан <c>GPG_REQUIRE_REAL_CRYPTO=1</c> (отдельный CI-job) — тест всегда выполняется и
///   падает, если настоящая проверка подписи невозможна;
/// * иначе тест один раз пробует создать ключ во временном keyring'е: если окружение не даёт
///   (нет gpg, MSYS-сборка без агента, отказ в доступе) — тест помечается пропущенным с причиной.
/// </summary>
public sealed class RealGpgFactAttribute : FactAttribute
{
    /// <summary>Переменная окружения для CI: требовать реальную криптографию.</summary>
    public const string RequireEnvironmentVariable = "GPG_REQUIRE_REAL_CRYPTO";

    private static readonly Lazy<string?> UnavailabilityReason = new(ProbeEnvironment);

    public RealGpgFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(RequireEnvironmentVariable) == "1")
            return;

        var reason = UnavailabilityReason.Value;
        if (reason is not null)
            Skip = reason;
    }

    private static string? ProbeEnvironment()
    {
        var gpgPath = GpgSignatureVerifier.FindGpgPath();
        if (gpgPath is null)
            return "gpg.exe не найден: реальная проверка подписи пропущена (в CI задайте " + RequireEnvironmentVariable + "=1).";

        var directory = Path.Combine(Path.GetTempPath(), "FluxRouteGpgProbe", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var batchFile = Path.Combine(directory, "keyparams.txt");
            File.WriteAllText(batchFile, """
                %no-protection
                Key-Type: RSA
                Key-Length: 2048
                Name-Real: FluxRoute Probe
                Name-Email: fluxroute-probe@example.invalid
                Expire-Date: 1d
                %commit
                """);

            var home = Path.Combine(directory, "gnupg");
            Directory.CreateDirectory(home);

            // ═══ Ревью 8: проба синхронная, но без async-примитивов (AGENTS 02-ASYNC): запускаем
            // процесс, ограниченно ждём завершения и читаем уже закрытые потоки. ═══
            var startInfo = new System.Diagnostics.ProcessStartInfo(gpgPath)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in new[]
                     {
                         "--homedir", GpgSignatureVerifier.ToGpgPath(home, gpgPath), "--batch", "--generate-key",
                         GpgSignatureVerifier.ToGpgPath(batchFile, gpgPath)
                     })
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var probe = System.Diagnostics.Process.Start(startInfo);
            if (probe is null)
                return $"не удалось запустить gpg ({gpgPath}); для обязательной проверки задайте {RequireEnvironmentVariable}=1.";

            // Синхронное ожидание здесь осознанное: атрибут решает «пропустить/выполнять» ДО старта
            // теста, поэтому async-контекста нет. Ожидание ограничено по времени (ревью 9).
            var exited = probe.WaitForExit(30_000);
            if (!exited)
            {
                try { probe.Kill(entireProcessTree: true); } catch { }
                return $"gpg не завершил генерацию ключа за 30 с; для обязательной проверки задайте {RequireEnvironmentVariable}=1.";
            }

            var output = probe.StandardOutput.ReadToEnd();
            _ = output;
            var standardError = probe.StandardError.ReadToEnd();

            if (probe.ExitCode != 0)
            {
                var details = string.IsNullOrWhiteSpace(standardError) ? "без подробностей" : standardError.Trim();
                return $"окружение не позволяет выполнить реальную криптографию gpg (exit {probe.ExitCode}: {details}); "
                    + $"для обязательной проверки задайте {RequireEnvironmentVariable}=1.";
            }

            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return $"gpg недоступен для реальной криптографии ({ex.GetType().Name}: {ex.Message}); "
                + $"для обязательной проверки задайте {RequireEnvironmentVariable}=1.";
        }
        finally
        {
            try
            {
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
