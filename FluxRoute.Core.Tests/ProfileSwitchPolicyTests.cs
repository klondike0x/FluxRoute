using FluxRoute.Core.Models;
using FluxRoute.Core.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Issue #99: приложение перезапускало одну и ту же стратегию около 100 раз за 14 секунд.
/// Причина — решение о перезапуске принималось по ссылке на объект, а обновление списка стратегий
/// пересоздаёт элементы. Здесь фиксируется, что решения принимаются по содержимому профиля.
/// </summary>
public sealed class ProfileSwitchPolicyTests
{
    [Fact]
    public void IsSameProfile_TrueForDifferentInstancesOfSameFile()
    {
        // Именно этот случай возникал при каждом LoadProfiles(): тот же BAT, но новый объект.
        var oldProfile = new ProfileItem { FileName = "general (ALT).bat", FullPath = @"C:\app\engine\general (ALT).bat" };
        var newProfile = new ProfileItem { FileName = "general (ALT).bat", FullPath = @"C:\app\engine\general (ALT).bat" };

        Assert.False(ReferenceEquals(oldProfile, newProfile));
        Assert.True(ProfileSwitchPolicy.IsSameProfile(oldProfile, newProfile));
    }

    [Fact]
    public void IsSameProfile_IsCaseInsensitiveForFileNames()
    {
        var oldProfile = new ProfileItem { FileName = "General (ALT).bat" };
        var newProfile = new ProfileItem { FileName = "general (alt).BAT" };

        Assert.True(ProfileSwitchPolicy.IsSameProfile(oldProfile, newProfile));
    }

    [Fact]
    public void IsSameProfile_FalseForDifferentFiles()
    {
        var oldProfile = new ProfileItem { FileName = "general (ALT).bat" };
        var newProfile = new ProfileItem { FileName = "general (ALT2).bat" };

        Assert.False(ProfileSwitchPolicy.IsSameProfile(oldProfile, newProfile));
    }

    [Fact]
    public void IsSameProfile_UsesFullPathWhenFileNamesAreEmpty()
    {
        var oldProfile = new ProfileItem { FullPath = @"C:\app\engine\ai-evolved\x.bat" };
        var newProfile = new ProfileItem { FullPath = @"C:\app\engine\ai-evolved\x.bat" };

        Assert.True(ProfileSwitchPolicy.IsSameProfile(oldProfile, newProfile));
    }

    [Theory]
    // Перезагрузка списка с тем же профилем при работающей защите — НЕ повод перезапускать winws.
    [InlineData(true, false, false)]
    // Пользователь выбрал другую стратегию — защиту перезапускаем.
    [InlineData(true, false, true)]
    // Служебная смена (проба, инициализация) — перезапуска нет.
    [InlineData(true, true, true)]
    // Защита не запущена — перезапускать нечего.
    [InlineData(false, false, true)]
    public void ShouldRestartProtection_OnlyForRealUserSwitch(bool isRunning, bool suppressRestart, bool otherProfile)
    {
        var oldProfile = new ProfileItem { FileName = "general (ALT).bat" };
        var newProfile = otherProfile
            ? new ProfileItem { FileName = "general (ALT2).bat" }
            : new ProfileItem { FileName = "general (ALT).bat" };

        var expected = isRunning && !suppressRestart && otherProfile;

        Assert.Equal(expected, ProfileSwitchPolicy.ShouldRestartProtection(
            oldProfile, newProfile, isRunning, suppressRestart));
    }

    [Fact]
    public void ShouldRestartProtection_DoesNotRestartWhenSelectionCleared()
    {
        var oldProfile = new ProfileItem { FileName = "general (ALT).bat" };

        Assert.False(ProfileSwitchPolicy.ShouldRestartProtection(oldProfile, null, isRunning: true, suppressRestart: false));
    }
}

/// <summary>
/// Issue #99: дополнительный предохранитель от серии автоматических перезапусков защиты.
/// </summary>
public sealed class ProtectionRestartLimiterTests
{
    [Fact]
    public void TryBeginRestart_AllowsRestartsWithinWindow_ThenBlocks()
    {
        var limiter = new ProtectionRestartLimiter(maxRestartsInWindow: 3, window: TimeSpan.FromSeconds(10));

        Assert.True(limiter.TryBeginRestart(1_000, out var firstReason));
        Assert.Null(firstReason);
        Assert.True(limiter.TryBeginRestart(1_100, out _));
        Assert.True(limiter.TryBeginRestart(1_200, out _));

        Assert.False(limiter.TryBeginRestart(1_300, out var reason));
        Assert.NotNull(reason);
        Assert.Contains("слишком часто", reason!, StringComparison.Ordinal);
    }

    [Fact]
    public void TryBeginRestart_AllowsAgainAfterWindowExpires()
    {
        var limiter = new ProtectionRestartLimiter(maxRestartsInWindow: 2, window: TimeSpan.FromSeconds(10));

        Assert.True(limiter.TryBeginRestart(0, out _));
        Assert.True(limiter.TryBeginRestart(1_000, out _));
        Assert.False(limiter.TryBeginRestart(2_000, out _));

        // Окно прошло — старые перезапуски больше не учитываются.
        Assert.True(limiter.TryBeginRestart(20_000, out _));
    }

    [Fact]
    public void Reset_ClearsHistory()
    {
        var limiter = new ProtectionRestartLimiter(maxRestartsInWindow: 1, window: TimeSpan.FromMinutes(1));
        Assert.True(limiter.TryBeginRestart(0, out _));
        Assert.False(limiter.TryBeginRestart(10, out _));

        limiter.Reset();

        Assert.Equal(0, limiter.CountInWindow(20));
        Assert.True(limiter.TryBeginRestart(20, out _));
    }

    [Fact]
    public void Constructor_RejectsNonPositiveLimit()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProtectionRestartLimiter(maxRestartsInWindow: 0));
    }
}
