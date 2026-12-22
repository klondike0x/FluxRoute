using System.Diagnostics;
using System.IO;
using FluxRoute.Core.Services;

namespace FluxRoute.Updater.Services;

/// <summary>Результат проверки подписи манифеста релиза.</summary>
/// <param name="Verified">Подпись проверена и верна.</param>
/// <param name="Skipped">Проверка невозможна (нет gpg, нет ключа или нет файла подписи).</param>
/// <param name="Reason">Пояснение для журнала.</param>
public sealed record SignatureVerificationResult(bool Verified, bool Skipped, string? Reason)
{
    public static SignatureVerificationResult Success() => new(true, false, null);

    public static SignatureVerificationResult NotVerified(string reason) => new(false, true, reason);

    public static SignatureVerificationResult Failed(string reason) => new(false, false, reason);

    /// <summary>Можно ли продолжать установку: подпись верна либо проверка недоступна.</summary>
    public bool AllowsInstallation => Verified || Skipped;
}

/// <summary>
/// Политика проверки подписи манифеста релиза (ревью 3).
///
/// Манифест <c>SHA256SUMS.txt</c> подписывается GPG-ключом релизов, и приложение проверяет подпись,
/// когда это возможно: есть <c>gpg.exe</c>, файл подписи <c>SHA256SUMS.txt.asc</c> и публичный ключ
/// рядом с приложением. Если проверка недоступна, установка продолжается с проверкой хеша и
/// предупреждением в журнале — такое ограничение явно описано в docs/updates.md.
/// </summary>
public static class UpdateSignaturePolicy
{
    /// <summary>Имя файла подписи манифеста в релизе.</summary>
    public const string SignatureFileName = "SHA256SUMS.txt.asc";

    /// <summary>Имя публичного ключа, поставляемого с приложением.</summary>
    public const string PublicKeyFileName = "GPG-by-klondike0x.asc";

    private const string ReleasesUrlTemplate =
        "https://github.com/klondike0x/FluxRoute/releases/download/{0}/" + SignatureFileName;

    /// <summary>Адрес подписи манифеста для тега релиза.</summary>
    public static string BuildSignatureUrl(string tagName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tagName);
        return string.Format(ReleasesUrlTemplate, tagName.Trim());
    }

    /// <summary>
    /// Доступна ли проверка подписи в принципе: есть <c>gpg</c> и публичный ключ релизов.
    /// Если да — подпись обязательна, и её отсутствие останавливает установку (ревью 4).
    /// </summary>
    public static bool IsVerificationAvailable(string? gpgPath, string? publicKeyPath) =>
        !string.IsNullOrWhiteSpace(gpgPath)
        && File.Exists(gpgPath)
        && !string.IsNullOrWhiteSpace(publicKeyPath)
        && File.Exists(publicKeyPath);

    /// <summary>Решение, когда подпись получить не удалось (файл подписи недоступен).</summary>
    public static SignatureVerificationResult DecideSignatureUnavailable(bool verificationAvailable, string? details)
    {
        var suffix = string.IsNullOrWhiteSpace(details) ? string.Empty : $": {details}";

        return verificationAvailable
            ? SignatureVerificationResult.Failed(
                $"Подпись манифеста релиза не получена{suffix}. Обновление не применено — "
                + "скачайте релиз вручную со страницы Releases.")
            : SignatureVerificationResult.NotVerified(
                "GPG-проверка подписи манифеста недоступна (нет gpg или публичного ключа релизов) — "
                + "установка продолжается с проверкой SHA-256 по манифесту.");
    }

    /// <summary>Нужно ли вообще проверять подпись в текущем окружении.</summary>
    public static bool IsVerificationPossible(string? gpgPath, string? publicKeyPath, string? signaturePath) =>
        !string.IsNullOrWhiteSpace(gpgPath)
        && File.Exists(gpgPath)
        && !string.IsNullOrWhiteSpace(publicKeyPath)
        && File.Exists(publicKeyPath)
        && !string.IsNullOrWhiteSpace(signaturePath)
        && File.Exists(signaturePath);

    /// <summary>Решение по результату проверки подписи.</summary>
    public static SignatureVerificationResult Decide(bool verificationPossible, bool signatureVerified, string? details)
    {
        if (!verificationPossible)
        {
            return SignatureVerificationResult.NotVerified(
                "GPG-проверка подписи манифеста недоступна (нет gpg, ключа или файла подписи) — "
                + "установка продолжается с проверкой SHA-256 по манифесту.");
        }

        return signatureVerified
            ? SignatureVerificationResult.Success()
            : SignatureVerificationResult.Failed(
                $"Подпись манифеста релиза не подтверждена{(string.IsNullOrWhiteSpace(details) ? string.Empty : $": {details}")}. "
                + "Обновление не применено — скачайте релиз вручную со страницы Releases.");
    }
}

/// <summary>
/// Проверка подписи манифеста релиза. Интерфейс позволяет подменить реализацию в тестах
/// (например, чтобы проверить, что подпись проверяется по тому же файлу, что и хеш пакета).
/// </summary>
public interface ISignatureVerifier
{
    /// <summary>Путь к gpg.exe в текущем окружении (null, если его нет).</summary>
    string? GpgPath { get; }

    /// <summary>Отвечает ли найденный gpg на <c>--version</c>.</summary>
    Task<bool> IsUsableAsync(CancellationToken ct = default);

    /// <summary>Проверяет подпись указанного манифеста.</summary>
    Task<SignatureVerificationResult> VerifyAsync(
        string manifestPath,
        string signaturePath,
        string publicKeyPath,
        CancellationToken ct = default);
}

/// <summary>
/// Проверяет detached-подпись манифеста через <c>gpg.exe</c> в изолированном временном keyring'е.
/// Внешний процесс запускается через <see cref="IProcessRunner"/> (DI), поэтому логика тестируема.
/// </summary>
public sealed class GpgSignatureVerifier : ISignatureVerifier
{
    private readonly IProcessRunner _processRunner;
    private readonly Func<string?> _gpgPathProvider;

    public GpgSignatureVerifier(IProcessRunner? processRunner = null, Func<string?>? gpgPathProvider = null)
    {
        _processRunner = processRunner ?? new ProcessRunner();
        _gpgPathProvider = gpgPathProvider ?? FindGpgPath;
    }

    /// <summary>Путь к gpg.exe в текущем окружении (null, если его нет).</summary>
    public string? GpgPath => _gpgPathProvider();

    /// <summary>
    /// Отвечает ли найденный gpg на <c>--version</c>. Нужен, чтобы «сломанный» бинарник не превращал
    /// fail-closed проверку подписи в блокировку всех обновлений (ревью 4).
    /// </summary>
    public async Task<bool> IsUsableAsync(CancellationToken ct = default)
    {
        var gpgPath = _gpgPathProvider();
        if (string.IsNullOrWhiteSpace(gpgPath) || !File.Exists(gpgPath))
            return false;

        try
        {
            var version = await _processRunner.RunAsync(gpgPath, ["--version"], ct).ConfigureAwait(false);
            return version.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// Переводит путь в формат, понятный выбранной сборке gpg: MSYS-версия (Git for Windows)
    /// ожидает <c>/c/Users/…</c>, нативная GnuPG — <c>C:\Users\…</c>.
    /// </summary>
    public static string ToGpgPath(string path, string gpgPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(gpgPath);

        if (!IsMsysGpg(gpgPath))
            return path;

        var full = Path.GetFullPath(path).Replace('\\', '/');
        if (full.Length >= 2 && full[1] == ':')
        {
            var drive = char.ToLowerInvariant(full[0]);
            full = $"/{drive}{full[2..]}";
        }

        return full;
    }

    /// <summary>Сборка gpg из MSYS/Git for Windows (работает с POSIX-путями).</summary>
    public static bool IsMsysGpg(string gpgPath) =>
        gpgPath.Contains(@"\usr\bin\", StringComparison.OrdinalIgnoreCase)
        || gpgPath.Contains(@"\mingw", StringComparison.OrdinalIgnoreCase)
        || gpgPath.Contains("/usr/bin/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Путь к gpg.exe, если он установлен.</summary>
    public static string? FindGpgPath()
    {
        foreach (var candidate in new[]
                 {
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GnuPG", "bin", "gpg.exe"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "GnuPG", "bin", "gpg.exe")
                 })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return candidate;
        }

        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim(), "gpg.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException)
            {
                // Некорректный элемент PATH — пропускаем.
            }
        }

        return null;
    }

    /// <summary>
    /// Проверяет подпись манифеста. Возвращает «пропущено», если gpg или файлы недоступны.
    /// </summary>
    /// <param name="manifestPath">Путь к скачанному манифесту.</param>
    /// <param name="signaturePath">Путь к файлу подписи (.asc).</param>
    /// <param name="publicKeyPath">Путь к публичному ключу релизов.</param>
    /// <param name="ct">Токен отмены.</param>
    public async Task<SignatureVerificationResult> VerifyAsync(
        string manifestPath,
        string signaturePath,
        string publicKeyPath,
        CancellationToken ct = default)
    {
        var gpgPath = _gpgPathProvider();
        if (!UpdateSignaturePolicy.IsVerificationPossible(gpgPath, publicKeyPath, signaturePath))
        {
            return UpdateSignaturePolicy.Decide(verificationPossible: false, signatureVerified: false, details: null);
        }

        // Длинный путь к сокету gpg-agent в MSYS срывает даже импорт открытого ключа.
        var keyringDirectory = Directory.CreateTempSubdirectory("fr-gpg-").FullName;

        // ═══ Ревью 4: gpg из Git for Windows (MSYS) не понимает пути вида C:\… — их нужно
        // переводить в /c/…. Иначе проверка подписи всегда падала бы, а с fail-closed это
        // заблокировало бы все обновления. ═══
        var homedir = ToGpgPath(keyringDirectory, gpgPath!);
        var keyPath = ToGpgPath(publicKeyPath, gpgPath!);
        var signatureGpgPath = ToGpgPath(signaturePath, gpgPath!);
        var manifestGpgPath = ToGpgPath(manifestPath, gpgPath!);

        try
        {
            var import = await _processRunner
                .RunAsync(gpgPath!, ["--homedir", homedir, "--batch", "--import", keyPath], ct)
                .ConfigureAwait(false);
            if (import.ExitCode != 0)
            {
                return UpdateSignaturePolicy.Decide(
                    verificationPossible: true,
                    signatureVerified: false,
                    details: $"не удалось импортировать публичный ключ: {import.StandardError.Trim()}");
            }

            var verify = await _processRunner
                .RunAsync(gpgPath!, ["--homedir", homedir, "--batch", "--verify", signatureGpgPath, manifestGpgPath], ct)
                .ConfigureAwait(false);

            return UpdateSignaturePolicy.Decide(
                verificationPossible: true,
                signatureVerified: verify.ExitCode == 0,
                details: verify.ExitCode == 0 ? null : verify.StandardError.Trim());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return UpdateSignaturePolicy.Decide(
                verificationPossible: true,
                signatureVerified: false,
                details: ex.Message);
        }
        finally
        {
            try
            {
                if (Directory.Exists(keyringDirectory))
                    Directory.Delete(keyringDirectory, recursive: true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"Не удалось удалить временный keyring: {ex.Message}");
            }
        }
    }
}
