using System.Text.Json;
using FluxRoute.Updater.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Ревью 2, блокер 3: обновление движка во время работы приложения должно проверять доверенный
/// хеш — пин из сборки релиза или ранее сохранённый хеш версии (TOFU), а не только печатать SHA-256.
/// </summary>
public sealed class EngineUpdateIntegrityTests
{
    private static readonly string HashA = new('a', 64);
    private static readonly string HashB = new('b', 64);

    [Fact]
    public void Decide_AcceptsMatchingBundledPin()
    {
        var result = EngineUpdateIntegrityPolicy.Decide(
            "1.10.2", HashA, new EnginePin("1.10.2", HashA), knownPinSha256: null);

        Assert.True(result.Accepted);
        Assert.False(result.ShouldRecordPin);
        Assert.Contains("пин сборки", result.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void Decide_RejectsMismatchWithBundledPin()
    {
        var result = EngineUpdateIntegrityPolicy.Decide(
            "1.10.2", HashB, new EnginePin("1.10.2", HashA), knownPinSha256: null);

        Assert.False(result.Accepted);
        Assert.Contains("не совпал с зафиксированным при сборке", result.Reason!, StringComparison.Ordinal);
    }

    [Fact]
    public void Decide_IgnoresBundledPin_ForAnotherVersion_AndUsesKnownPin()
    {
        var result = EngineUpdateIntegrityPolicy.Decide(
            "1.11.0", HashA, new EnginePin("1.10.2", HashB), knownPinSha256: HashA);

        Assert.True(result.Accepted);
        Assert.Contains("ранее сохранённый пин", result.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void Decide_Rejects_WhenKnownPinDiffers()
    {
        var result = EngineUpdateIntegrityPolicy.Decide(
            "1.11.0", HashB, bundledPin: null, knownPinSha256: HashA);

        Assert.False(result.Accepted);
        Assert.Contains("отличается от ранее сохранённого", result.Reason!, StringComparison.Ordinal);
    }

    [Fact]
    public void Decide_AcceptsFirstDownload_WithExplicitOptIn_AndRequestsPin()
    {
        // ═══ Ревью 3: TOFU доступен только с явным согласием; по умолчанию версия вне
        // доверенного списка отклоняется (см. EngineTrustModelTests). ═══
        var strict = EngineUpdateIntegrityPolicy.Decide(
            "1.11.0", HashA, bundledPin: null, knownPinSha256: null);
        Assert.False(strict.Accepted);

        var result = EngineUpdateIntegrityPolicy.Decide(
            "1.11.0", HashA, bundledPin: null, knownPinSha256: null, allowUnlistedVersion: true);

        Assert.True(result.Accepted);
        Assert.True(result.ShouldRecordPin);
        Assert.Contains("первая загрузка", result.Source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("не-хеш")]
    [InlineData("0123")]
    public void Decide_RejectsInvalidHash(string? hash)
    {
        var result = EngineUpdateIntegrityPolicy.Decide("1.11.0", hash, bundledPin: null, knownPinSha256: null);

        Assert.False(result.Accepted);
        Assert.Contains("SHA-256", result.Reason!, StringComparison.Ordinal);
    }

    [Fact]
    public void Decide_RejectsEmptyVersion()
    {
        var result = EngineUpdateIntegrityPolicy.Decide(" ", HashA, bundledPin: null, knownPinSha256: null);

        Assert.False(result.Accepted);
        Assert.Contains("версию", result.Reason!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1.10.2", "1.10.2", true)]
    [InlineData("v1.10.2", "1.10.2", true)]
    [InlineData("1.10.2", "1.10.3", false)]
    public void VersionsMatch_IgnoresPrefix(string left, string right, bool expected)
    {
        Assert.Equal(expected, EngineUpdateIntegrityPolicy.VersionsMatch(left, right));
    }

    [Fact]
    public void EnginePinFile_ReadsVersionAndHash()
    {
        var directory = CreateTempDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(directory, EnginePinFile.FileName),
                "version=1.10.2\nsha256=" + HashA.ToUpperInvariant() + "\nsource=https://example.test/engine.zip\n");

            var pin = EnginePinFile.TryRead(directory);

            Assert.NotNull(pin);
            Assert.Equal("1.10.2", pin!.Version);
            Assert.Equal(HashA, pin.Sha256);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("version=1.10.2\nsha256=не-хеш")]
    [InlineData("version=\nsha256=" + "a")]
    [InlineData("мусор")]
    public void EnginePinFile_ReturnsNull_ForInvalidContent(string content)
    {
        var directory = CreateTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, EnginePinFile.FileName), content);

            Assert.Null(EnginePinFile.TryRead(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void EnginePinFile_ReturnsNull_WhenFileMissing()
    {
        var directory = CreateTempDirectory();
        try
        {
            Assert.Null(EnginePinFile.TryRead(directory));
            Assert.Null(EnginePinFile.TryRead(null));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void EnginePinStore_RoundTripsPins_AndNormalizesVersion()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "engine-pins.json");
            var store = new EnginePinStore(path);

            Assert.Null(store.GetPin("1.10.2"));

            store.SavePin("v1.10.2", HashA.ToUpperInvariant());

            Assert.Equal(HashA, store.GetPin("1.10.2"));
            Assert.Equal(HashA, store.GetPin("V1.10.2"));
            Assert.True(File.Exists(path));

            // Чтение отдельным экземпляром: данные переживают перезапуск приложения.
            var reopened = new EnginePinStore(path);
            Assert.Equal(HashA, reopened.GetPin("1.10.2"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void EnginePinStore_IgnoresCorruptedFile()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "engine-pins.json");
            File.WriteAllText(path, "{ это не json");
            var store = new EnginePinStore(path);

            Assert.Null(store.GetPin("1.10.2"));

            // Повреждённый файл не мешает сохранить новый пин.
            store.SavePin("1.10.2", HashA);
            Assert.Equal(HashA, store.GetPin("1.10.2"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void DiscoveredPins_AreUsableByTheUpdateDecision()
    {
        // Сквозной сценарий: первая загрузка версии фиксируется, повторная загрузка с другим
        // содержимым той же версии отклоняется.
        var directory = CreateTempDirectory();
        try
        {
            var store = new EnginePinStore(Path.Combine(directory, "engine-pins.json"));

            // Без явного согласия новая версия не принимается (строгий список).
            var withoutOptIn = EngineUpdateIntegrityPolicy.Decide("1.11.0", HashA, null, store.GetPin("1.11.0"));
            Assert.False(withoutOptIn.Accepted);

            var first = EngineUpdateIntegrityPolicy.Decide(
                "1.11.0", HashA, null, store.GetPin("1.11.0"), allowUnlistedVersion: true);
            Assert.True(first.Accepted);
            Assert.True(first.ShouldRecordPin);
            store.SavePin("1.11.0", HashA);

            var repeat = EngineUpdateIntegrityPolicy.Decide("1.11.0", HashA, null, store.GetPin("1.11.0"));
            Assert.True(repeat.Accepted);
            Assert.False(repeat.ShouldRecordPin);

            var tampered = EngineUpdateIntegrityPolicy.Decide("1.11.0", HashB, null, store.GetPin("1.11.0"));
            Assert.False(tampered.Accepted);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RepositoryPinFile_IsUsableByTheDecision()
    {
        // Пин, который сборка релиза кладёт в пакет, должен читаться и приниматься политикой.
        var root = FindRepositoryRoot();
        var pinPath = Path.Combine(root, "installer", "flowseal-pin.json");
        using var document = JsonDocument.Parse(File.ReadAllText(pinPath));
        var version = document.RootElement.GetProperty("version").GetString()!;
        var hash = document.RootElement.GetProperty("sha256").GetString()!;

        var result = EngineUpdateIntegrityPolicy.Decide(
            version, hash, new EnginePin(version, hash), knownPinSha256: null);

        Assert.True(result.Accepted);
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "FluxRouteEnginePins", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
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
