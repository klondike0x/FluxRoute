using FluxRoute.Core.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Issue #103: приложение запрашивало права администратора при каждом запуске, а автозапуск
/// не мог подняться с правами. Здесь фиксируются решения о запросе прав и о приведении
/// автозапуска к виду «без UAC».
/// </summary>
public sealed class AdminStartupPolicyTests
{
    [Theory]
    // Процесс уже повышен — ничего не спрашиваем и не перезапускаем.
    [InlineData(true, false, false, false, AdminStartupAction.Continue)]
    [InlineData(true, true, true, false, AdminStartupAction.Continue)]
    // Автозапуск при входе: UAC и модальный диалог недопустимы даже при запомненном «с правами».
    [InlineData(false, true, true, false, AdminStartupAction.ContinueWithNotice)]
    [InlineData(false, true, false, true, AdminStartupAction.ContinueWithNotice)]
    // Ручной запуск с запомненным выбором «продолжать без прав» — молча продолжаем.
    [InlineData(false, false, true, true, AdminStartupAction.Continue)]
    // Ручной запуск с запомненным выбором «с правами» — перезапуск через runas (один запрос UAC).
    [InlineData(false, false, true, false, AdminStartupAction.RelaunchElevated)]
    // Выбор не запомнен — показываем диалог.
    [InlineData(false, false, false, true, AdminStartupAction.PromptUser)]
    public void Decide_ReturnsExpectedAction(
        bool isElevated,
        bool isAutostartLaunch,
        bool rememberChoice,
        bool continueWithoutAdmin,
        AdminStartupAction expected)
    {
        var actual = AdminStartupPolicy.Decide(isElevated, isAutostartLaunch, rememberChoice, continueWithoutAdmin);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BuildAutostartPlan_DoesNothing_WhenAutostartIsDisabled()
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: false, taskEnabled: false, taskRunsElevated: false, wantsElevation: true);

        Assert.True(plan.IsEmpty);
        Assert.Equal(AutostartPlan.None, plan);
    }

    [Fact]
    public void BuildAutostartPlan_DoesNothing_WhenTaskAlreadyElevated()
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: false, taskEnabled: true, taskRunsElevated: true, wantsElevation: true);

        Assert.True(plan.IsEmpty);
    }

    [Fact]
    public void BuildAutostartPlan_MovesAutostartToElevatedTask_WhenRightsAreRequired()
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: true, taskEnabled: false, taskRunsElevated: false, wantsElevation: true);

        Assert.True(plan.CreateOrFixScheduledTask);
        Assert.True(plan.EnableScheduledTaskSetting);
        Assert.True(plan.RemoveRegistryEntry);
    }

    [Fact]
    public void BuildAutostartPlan_KeepsUserChoice_WhenTaskAutostartWasTurnedOffManually()
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: true, taskEnabled: false, taskRunsElevated: false, wantsElevation: true,
            allowCreateTask: false);

        Assert.True(plan.IsEmpty);
    }

    [Fact]
    public void BuildAutostartPlan_RepairsTaskWithoutElevation_WhenRightsAreRequired()
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: false, taskEnabled: true, taskRunsElevated: false, wantsElevation: true);

        Assert.True(plan.CreateOrFixScheduledTask);
        Assert.False(plan.EnableScheduledTaskSetting);
        Assert.False(plan.RemoveRegistryEntry);
    }

    [Fact]
    public void BuildAutostartPlan_RemovesRegistryEntry_WhenElevatedTaskAlreadyExists()
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: true, taskEnabled: true, taskRunsElevated: true, wantsElevation: true);

        Assert.True(plan.RemoveRegistryEntry);
        Assert.False(plan.CreateOrFixScheduledTask);
        Assert.False(plan.EnableScheduledTaskSetting);
    }

    [Fact]
    public void BuildAutostartPlan_RemovesRegistryDuplicate_WhenBothAutostartsAreEnabled()
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: true, taskEnabled: true, taskRunsElevated: true, wantsElevation: false);

        Assert.True(plan.RemoveRegistryEntry);
        Assert.False(plan.CreateOrFixScheduledTask);
        Assert.False(plan.EnableScheduledTaskSetting);
    }

    [Fact]
    public void BuildAutostartPlan_KeepsRegistryOnly_WhenElevationIsNotRequired()
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: true, taskEnabled: false, taskRunsElevated: false, wantsElevation: false);

        Assert.True(plan.IsEmpty);
    }
}
