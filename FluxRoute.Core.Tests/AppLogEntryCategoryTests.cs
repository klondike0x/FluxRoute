using FluxRoute.Core.Models;
using FluxRoute.ViewModels;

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

    [Theory]
    [InlineData(AppLogCategory.Zapret, "❌ Ошибка при сканировании")]
    [InlineData(AppLogCategory.Zapret, "❌ Ошибка запуска: отказано в доступе")]
    [InlineData(AppLogCategory.App, "❌ После полного восстановления winws.exe не запустился.")]
    public void EngineError_IsVisibleInBothZapretAndErrorFilters(AppLogCategory source, string message)
    {
        var entry = LogsViewModel.CreateEntry(source, message);

        Assert.Equal(AppLogCategory.Zapret, entry.Category);
        Assert.Equal(AppLogLevel.Error, entry.Level);
        Assert.True(LogsViewModel.MatchesCategory(entry, "Zapret", errorsOnly: true));
        Assert.True(LogsViewModel.MatchesCategory(entry, "Ошибки", errorsOnly: false));
        Assert.False(LogsViewModel.MatchesCategory(entry, "ИИ", errorsOnly: true));
    }

    [Fact]
    public void ErrorFilter_ExcludesInfoAndKeepsExplicitErrors()
    {
        var info = LogsViewModel.CreateEntry(AppLogCategory.Zapret, "Прямой запуск winws.exe");
        var error = LogsViewModel.CreateEntry(AppLogCategory.Error, "Не удалось сохранить логи");
        Assert.False(LogsViewModel.MatchesCategory(info, "Zapret", errorsOnly: true));
        Assert.False(LogsViewModel.MatchesCategory(info, "Ошибки", errorsOnly: false));
        Assert.True(LogsViewModel.MatchesCategory(error, "Ошибки", errorsOnly: true));
        Assert.False(LogsViewModel.MatchesCategory(error, "Zapret", errorsOnly: false));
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
