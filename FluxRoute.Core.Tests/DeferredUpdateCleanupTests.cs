using FluxRoute.Core.Services;
using FluxRoute.Updater.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Регрессия P2 ревью PR #110: успешная запись файла должна снимать его старую отложенную
/// замену, иначе следующее обновление получит смесь версий после следующего запуска.
/// </summary>
public sealed class DeferredUpdateCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "FluxRouteDeferredCleanupTests", Guid.NewGuid().ToString("N"));

    public DeferredUpdateCleanupTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void RemovePending_RemovesOnlyTargetEntryAndStagedCopy()
    {
        var engine = Path.Combine(_root, "engine");
        Directory.CreateDirectory(engine);
        var first = Path.Combine(engine, "a.bin");
        var second = Path.Combine(engine, "b.bin");
        File.WriteAllText(first, "installed a");
        File.WriteAllText(first + PendingFileUpdates.PendingSuffix, "stale a");
        File.WriteAllText(second, "installed b");
        File.WriteAllText(second + PendingFileUpdates.PendingSuffix, "stale b");
        var marker = Path.Combine(engine, PendingFileUpdates.MarkerFileName);
        File.WriteAllLines(marker, ["a.bin", "b.bin"]);

        PendingFileUpdates.RemovePending(engine, "A.BIN");

        Assert.False(File.Exists(first + PendingFileUpdates.PendingSuffix));
        Assert.True(File.Exists(second + PendingFileUpdates.PendingSuffix));
        Assert.Equal(["b.bin"], PendingFileUpdates.Read(engine));
        Assert.Equal("installed a", File.ReadAllText(first));
        Assert.Equal("installed b", File.ReadAllText(second));

        PendingFileUpdates.RemovePending(engine, "b.bin");
        PendingFileUpdates.RemovePending(engine, "b.bin");

        Assert.False(File.Exists(second + PendingFileUpdates.PendingSuffix));
        Assert.False(File.Exists(marker));
        Assert.Empty(PendingFileUpdates.Read(engine));
    }

    [Fact]
    public void ApplyStaging_SuccessfulReplacementDiscardsOlderDeferredCopy()
    {
        var engine = Path.Combine(_root, "engine");
        var relativePath = Path.Combine("bin", "WinDivert64.sys");
        var target = Path.Combine(engine, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "engine v1");

        var stagingV2 = CreateStaging("staging-v2", relativePath, "engine v2");
        PendingFileUpdates.DeferFile(engine, Path.Combine(stagingV2, relativePath), relativePath);
        Assert.Equal("engine v1", File.ReadAllText(target));
        var deferred = target + PendingFileUpdates.PendingSuffix;
        Assert.Equal("engine v2", File.ReadAllText(deferred));
        Assert.Equal([relativePath], PendingFileUpdates.Read(engine));

        // Более новое обновление записывает тот же файл уже без блокировки: v3 должна остаться.
        var stagingV3 = CreateStaging("staging-v3", relativePath, "engine v3");
        var secondMessages = new List<string>();
        var second = UpdaterService.ApplyStaging(stagingV3, engine, secondMessages.Add);

        Assert.True(second.Failed.Count == 0, string.Join(Environment.NewLine, secondMessages));
        Assert.Empty(second.Deferred);
        Assert.Equal("engine v3", File.ReadAllText(target));
        Assert.False(File.Exists(deferred));
        Assert.Empty(PendingFileUpdates.Read(engine));

        // Имитация следующего запуска приложения: применять больше нечего, v3 не откатывается.
        var replay = PendingFileUpdates.Apply(engine);
        Assert.Equal(0, replay.Applied);
        Assert.Equal("engine v3", File.ReadAllText(target));
    }

    [Fact]
    public void RemovePending_CleansOrphanedStagedCopyWithoutTouchingOtherQueueEntries()
    {
        var engine = Path.Combine(_root, "engine");
        Directory.CreateDirectory(engine);
        var target = Path.Combine(engine, "bin", "driver.sys");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, "newer engine");
        var staged = target + PendingFileUpdates.PendingSuffix;
        File.WriteAllText(staged, "older deferred copy");

        // Маркер потерян, но актуальная запись уже состоялась: осиротевшую копию убираем.
        PendingFileUpdates.RemovePending(engine, Path.Combine("bin", "driver.sys"));
        Assert.False(File.Exists(staged));
        Assert.Equal("newer engine", File.ReadAllText(target));

        // Маркер есть, но не содержит этот путь: чужую очередь не трогаем.
        File.WriteAllText(staged, "older deferred copy");
        var marker = Path.Combine(engine, PendingFileUpdates.MarkerFileName);
        File.WriteAllLines(marker, ["other.bin"]);

        PendingFileUpdates.RemovePending(engine, Path.Combine("bin", "driver.sys"));

        Assert.False(File.Exists(staged));
        Assert.Equal(["other.bin"], PendingFileUpdates.Read(engine));
    }

    [Fact]
    public void RemovePending_RejectsPathOutsideEngineWithoutDeletingIt()
    {
        var engine = Path.Combine(_root, "engine");
        Directory.CreateDirectory(engine);
        var outside = Path.Combine(_root, "outside.bin");
        var outsideStaged = outside + PendingFileUpdates.PendingSuffix;
        File.WriteAllText(outsideStaged, "must stay");

        Assert.Throws<ArgumentException>(() =>
            PendingFileUpdates.RemovePending(engine, Path.Combine("..", "outside.bin")));

        Assert.True(File.Exists(outsideStaged));
    }

    private string CreateStaging(string name, string relativePath, string content)
    {
        var staging = Path.Combine(_root, name);
        var file = Path.Combine(staging, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        return staging;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
