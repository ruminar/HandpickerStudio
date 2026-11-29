using System.Windows;

namespace HandpickerStudio;

public partial class AppearanceSettingsWindow : Window
{
    internal AppearanceSettingsWindow(AppearanceTheme appearance, bool createImageCache, bool checkUpdatesOnStartup, string language)
    {
        InitializeComponent();
        AppearancePicker.SelectedIndex = (int)appearance;
        CacheOption.IsChecked = createImageCache;
        UpdateOption.IsChecked = checkUpdatesOnStartup;
        LanguagePicker.SelectedValue = language;
    }

    internal AppearanceTheme Appearance => (AppearanceTheme)AppearancePicker.SelectedIndex;
    internal bool CreateImageCache => CacheOption.IsChecked == true;
    internal bool CheckUpdatesOnStartup => UpdateOption.IsChecked == true;
    internal string DisplayLanguage => UiText.NormalizePreference(LanguagePicker.SelectedValue as string);

    private void Apply(object sender, RoutedEventArgs e) => DialogResult = true;
}
