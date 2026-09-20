using System.Diagnostics;
using System.Windows;
using Application = System.Windows.Application;

namespace FluxRoute.Views;

public partial class AdminPromptWindow : Window
{
    /// <summary>
    /// true — пользователь выбрал «Продолжить без прав»,
    /// false (или закрыл окно) — приложение не запускается.
    /// При перезапуске окно закрывается и процесс перезапускается от имени администратора.
    /// </summary>
    public bool ContinueWithoutAdmin { get; private set; }
    public bool ChoiceMade { get; private set; }

    /// <summary>
    /// true — пользователь выбрал «Перезапустить с правами». Сам процесс перезапускает приложение
    /// (App): сначала останавливаются хост и сервисы, и только затем освобождается единственный
    /// экземпляр и стартует копия с правами (ревью 5) — иначе elevated-процесс работал бы
    /// параллельно со старым.
    /// </summary>
    public bool RestartRequested { get; private set; }

    public bool RememberChoice => RememberCheckBox.IsChecked == true;

    public AdminPromptWindow()
    {
        InitializeComponent();
    }

    private void RestartAsAdminButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // ═══ Ревью 5: окно только фиксирует выбор. Перезапуск выполняет App после остановки
            // хоста и сервисов, чтобы копия с правами не стартовала раньше (issue #103, single-instance). ═══
            RestartRequested = true;
            ChoiceMade = true;
            ContinueWithoutAdmin = false;
            Close();
        }
        catch
        {
            // Пользователь отменил UAC — остаёмся
            return;
        }

        // Закрываем диалог — App.OnStartup() вызовет Shutdown()
        ChoiceMade = true;
        ContinueWithoutAdmin = false;
        Close();
    }

    private void ContinueButton_Click(object sender, RoutedEventArgs e)
    {
        ChoiceMade = true;
        ContinueWithoutAdmin = true;
        Close();
    }
}
