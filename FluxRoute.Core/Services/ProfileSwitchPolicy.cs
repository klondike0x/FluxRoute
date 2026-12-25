using FluxRoute.Core.Models;

namespace FluxRoute.Core.Services;

/// <summary>
/// Решает, нужно ли перезапускать защиту при смене выбранной стратегии (issue #99).
///
/// Раньше решение принималось по ссылке на объект: <c>LoadProfiles()</c> пересоздаёт элементы
/// <c>Profiles</c>, и присваивание того же самого файла давало «другой» объект, из-за чего
/// срабатывал <c>Stop(); Start();</c>. В связке с циклом ИИ-оркестратора, который в начале каждой
/// итерации обновляет список стратегий, это давало непрерывный перезапуск winws.exe
/// (в логе пользователя — около 100 запусков за 14 секунд).
///
/// Теперь решения принимаются по содержимому (имя файла и путь), а не по ссылке.
/// </summary>
public static class ProfileSwitchPolicy
{
    /// <summary>
    /// Тот же ли это профиль: сравниваем канонические имена файлов, при пустом имени — путь.
    /// </summary>
    public static bool IsSameProfile(ProfileItem? oldProfile, ProfileItem? newProfile)
    {
        if (ReferenceEquals(oldProfile, newProfile))
            return true;

        if (oldProfile is null || newProfile is null)
            return false;

        if (!string.IsNullOrEmpty(oldProfile.FileName) && !string.IsNullOrEmpty(newProfile.FileName))
        {
            return string.Equals(oldProfile.FileName, newProfile.FileName, StringComparison.OrdinalIgnoreCase);
        }

        return !string.IsNullOrEmpty(oldProfile.FullPath)
            && string.Equals(oldProfile.FullPath, newProfile.FullPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Нужно ли перезапустить защиту из-за смены выбранной стратегии.
    /// </summary>
    /// <param name="oldProfile">Выбор до изменения.</param>
    /// <param name="newProfile">Новый выбор.</param>
    /// <param name="isRunning">Защита сейчас запущена.</param>
    /// <param name="suppressRestart">Смена инициирована служебным кодом (перезагрузка списка, проба).</param>
    public static bool ShouldRestartProtection(
        ProfileItem? oldProfile,
        ProfileItem? newProfile,
        bool isRunning,
        bool suppressRestart)
    {
        if (suppressRestart || !isRunning || newProfile is null)
            return false;

        // Перезагрузка списка стратегий создаёт новые объекты с тем же файлом — это не смена
        // стратегии пользователем, перезапускать защиту нельзя.
        return !IsSameProfile(oldProfile, newProfile);
    }
}
