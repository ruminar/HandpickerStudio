using System.Windows;

namespace HandpickerStudio;

public partial class AppearanceSettingsWindow : Window
{
    private readonly Func<AppearanceSettingsWindow, Task> checkForUpdate;

    internal AppearanceSettingsWindow(AppearanceTheme appearance, bool createImageCache, bool checkUpdatesOnStartup, string language,
        Func<AppearanceSettingsWindow, Task> checkForUpdate)
    {
        InitializeComponent();
        this.checkForUpdate = checkForUpdate;
        AppearancePicker.SelectedIndex = (int)appearance;
        CacheOption.IsChecked = createImageCache;
        UpdateOption.IsChecked = checkUpdatesOnStartup;
        LanguagePicker.SelectedValue = language;
    }

    internal AppearanceTheme Appearance => (AppearanceTheme)AppearancePicker.SelectedIndex;
    internal bool CreateImageCache => CacheOption.IsChecked == true;
    internal bool CheckUpdatesOnStartup => UpdateOption.IsChecked == true;
    internal string DisplayLanguage => UiText.NormalizePreference(LanguagePicker.SelectedValue as string);

    internal void SetUpdateStatus(string? status)
    {
        AppUpdateButton.IsEnabled = status is null;
        AppUpdateStatus.Text = status ?? "";
        AppUpdateStatus.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void CheckForAppUpdate(object sender, RoutedEventArgs e) => await checkForUpdate(this);

    private void Apply(object sender, RoutedEventArgs e) => DialogResult = true;
}
