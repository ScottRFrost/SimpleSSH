using Avalonia.Controls;
using Avalonia.Input;
using SimpleSSH.Core.ViewModels;

namespace SimpleSSH.Views;

/// <summary>
/// Application settings view for themes, profile storage encryption, SFTP sync, local shell, and transfer preferences.
/// </summary>
public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    private void OnThemeCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: ThemeSwatchItem swatch } &&
            DataContext is SettingsViewModel vm &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            vm.SelectThemeCommand.Execute(swatch);
        }
    }
}
