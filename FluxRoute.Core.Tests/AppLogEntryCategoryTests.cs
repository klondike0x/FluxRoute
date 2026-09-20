using FluxRoute.Core.Models;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Issue #101: события движка zapret/winws подписывались категорией «ИИ», из-за чего в журнале
/// нельзя было отдельно посмотреть, что происходило с защитой.
/// </summary>
public sealed class AppLogEntryCategoryTests
{
    [Theory]
    [InlineData(AppLogCategory.Zapret, "Zapret")]
    [InlineData(AppLogCategory.Process, "Zapret")]
    [InlineData(AppLogCategory.ProfileScan, "ИИ")]
    [InlineData(AppLogCategory.App, "Приложение")]
    [InlineData(AppLogCategory.Orchestrator, "Оркестратор")]
    [InlineData(AppLogCategory.TgProxy, "TG Proxy")]
    [InlineData(AppLogCategory.Updater, "Обновления")]
    [InlineData(AppLogCategory.Service, "Сервис")]
    [InlineData(AppLogCategory.Error, "Ошибки")]
    public void GetCategoryText_MapsCategoryToReadableName(AppLogCategory category, string expected)
    {
        Assert.Equal(expected, AppLogEntry.GetCategoryText(category));
        Assert.Equal(expected, new AppLogEntry { Category = category }.CategoryText);
    }

    [Fact]
    public void DisplayText_ContainsCategoryTimeAndLevel()
    {
        var entry = new AppLogEntry
        {
            Category = AppLogCategory.Zapret,
            Message = "Прямой запуск winws.exe: general (ALT).bat"
        };

        Assert.Contains("[Zapret]", entry.DisplayText, StringComparison.Ordinal);
        Assert.Contains("[INFO]", entry.DisplayText, StringComparison.Ordinal);
        Assert.Contains("Прямой запуск winws.exe", entry.DisplayText, StringComparison.Ordinal);
    }
}
