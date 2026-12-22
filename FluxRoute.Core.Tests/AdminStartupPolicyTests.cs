using FluxRoute.Core.Services;

namespace FluxRoute.Core.Tests;

/// <summary>
/// Версия 1.7.2: приложение всегда запускается с правами администратора (манифест
/// requireAdministrator), собственного диалога прав и перезапуска через runas нет.
/// Автозапуск при входе в систему должен оставаться только через Планировщик с Highest,
/// а устаревшая запись Run заменяется задачей.
/// </summary>
public sealed class AdminStartupPolicyTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildAutostartPlan_DoesNothing_WhenAutostartIsDisabled(bool allowCreateTask)
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: false, taskEnabled: false, taskRunsElevated: false, allowCreateTask);

        Assert.True(plan.IsEmpty);
        Assert.Equal(AutostartPlan.None, plan);
    }

    [Fact]
    public void BuildAutostartPlan_DoesNothing_WhenTaskIsAlreadyElevated()
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: false, taskEnabled: true, taskRunsElevated: true);

        Assert.True(plan.IsEmpty);
    }

    [Fact]
    public void BuildAutostartPlan_MovesRegistryAutostartToElevatedTask_OnStartup()
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: true, taskEnabled: false, taskRunsElevated: false, allowCreateTask: true);

        Assert.True(plan.CreateOrFixScheduledTask);
        Assert.True(plan.EnableScheduledTaskSetting);
        Assert.True(plan.RemoveRegistryEntry);
    }

    [Fact]
    public void BuildAutostartPlan_KeepsAutostartDisabled_WhenUserTurnedSchedulerTaskOff()
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: true, taskEnabled: false, taskRunsElevated: false, allowCreateTask: false);

        Assert.True(plan.IsEmpty);
    }

    [Fact]
    public void BuildAutostartPlan_RepairsExistingTaskWithoutElevation()
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: false, taskEnabled: true, taskRunsElevated: false);

        Assert.True(plan.CreateOrFixScheduledTask);
        Assert.False(plan.EnableScheduledTaskSetting);
        Assert.False(plan.RemoveRegistryEntry);
    }

    [Fact]
    public void BuildAutostartPlan_RemovesRegistryEntry_WhenElevatedTaskAlreadyExists()
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: true, taskEnabled: true, taskRunsElevated: true);

        Assert.True(plan.RemoveRegistryEntry);
        Assert.False(plan.CreateOrFixScheduledTask);
        Assert.False(plan.EnableScheduledTaskSetting);
    }

    [Fact]
    public void BuildAutostartPlan_RemovesRegistryDuplicate_AndFixesTask_WhenBothAreEnabledWithoutElevation()
    {
        var plan = AdminStartupPolicy.BuildAutostartPlan(
            registryEnabled: true, taskEnabled: true, taskRunsElevated: false);

        Assert.True(plan.CreateOrFixScheduledTask);
        Assert.True(plan.RemoveRegistryEntry);
        Assert.False(plan.EnableScheduledTaskSetting);
    }
}
