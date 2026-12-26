using System.Security.Cryptography;

namespace FluxRoute.Updater.Services;

/// <summary>
/// Манифест целостности релиза (SHA256SUMS.txt).
///
/// Обновление приложения скачивается из интернета, поэтому недостаточно выводить его хеш в журнал:
/// скачанный пакет нужно сверить с опубликованным манифестом релиза. Несовпадение или отсутствие
/// манифеста означает отказ от установки — пользователю предлагается скачать релиз вручную
/// (ревью 1.7.2, пункт о безопасности обновлений).
/// </summary>
public sealed class UpdateManifest
{
    private readonly Dictionary<string, string> _hashes;

    private UpdateManifest(Dictionary<string, string> hashes)
    {
        _hashes = hashes;
    }

    /// <summary>Сколько записей содержит манифест.</summary>
    public int Count => _hashes.Count;

    /// <summary>
    /// Разбирает содержимое манифеста. Ожидается формат <c>sha256sum</c>: «хеш  имя файла».
    /// Возвращает null, если валидных записей нет — тогда проверять целостность нечем.
    /// </summary>
    public static UpdateManifest? Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            // sha256sum печатает два пробела, но встречаются и один, и режим «*имя».
            var separatorIndex = line.IndexOfAny([' ', '\t']);
            if (separatorIndex <= 0)
                continue;

            var hash = UpdateIntegrityPolicy.NormalizeSha256(line[..separatorIndex]);
            var fileName = line[separatorIndex..].Trim().TrimStart('*').Trim();
            if (!UpdateIntegrityPolicy.IsSha256Hex(hash) || fileName.Length == 0)
                continue;

            hashes[fileName] = hash;
        }

        return hashes.Count == 0 ? null : new UpdateManifest(hashes);
    }

    /// <summary>Хеш указанного файла или null, если файла нет в манифесте.</summary>
    public string? FindHash(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return null;

        return _hashes.TryGetValue(fileName.Trim(), out var hash) ? hash : null;
    }

    /// <summary>
    /// Сверяет фактический хеш артефакта с манифестом.
    /// </summary>
    /// <param name="fileName">Имя файла из релиза (например, FluxRoute-v1.7.2-portable.zip).</param>
    /// <param name="actualSha256">Фактический хеш скачанного артефакта.</param>
    /// <param name="error">Причина отказа — для журнала обновления.</param>
    public bool Verify(string fileName, string actualSha256, out string? error)
    {
        var expected = FindHash(fileName);
        if (expected is null)
        {
            error = $"в манифесте релиза нет файла «{fileName}»";
            return false;
        }

        var actual = UpdateIntegrityPolicy.NormalizeSha256(actualSha256);
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
        {
            error = $"ожидался SHA-256 {expected}, получен {actual}";
            return false;
        }

        error = null;
        return true;
    }
}

/// <summary>Правила адресации и формата проверки целостности обновлений.</summary>
public static class UpdateIntegrityPolicy
{
    /// <summary>Имя манифеста в релизе.</summary>
    public const string ManifestFileName = "SHA256SUMS.txt";

    private const string ManifestUrlTemplate =
        "https://github.com/klondike0x/FluxRoute/releases/download/{0}/" + ManifestFileName;

    /// <summary>Адрес манифеста для тега релиза.</summary>
    public static string BuildManifestUrl(string tagName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tagName);
        return string.Format(ManifestUrlTemplate, tagName.Trim());
    }

    /// <summary>Приводит хеш к нижнему регистру без пробелов и дефисов.</summary>
    public static string NormalizeSha256(string? hash) =>
        (hash ?? string.Empty).Replace("-", string.Empty, StringComparison.Ordinal).Trim().ToLowerInvariant();

    /// <summary>Похоже ли значение на шестнадцатеричный SHA-256.</summary>
    public static bool IsSha256Hex(string? value)
    {
        var normalized = NormalizeSha256(value);
        if (normalized.Length != 64)
            return false;

        foreach (var character in normalized)
        {
            var isHex = character is >= '0' and <= '9' or >= 'a' and <= 'f';
            if (!isHex)
                return false;
        }

        return true;
    }

    /// <summary>Считает SHA-256 файла.</summary>
    public static string ComputeFileHash(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}