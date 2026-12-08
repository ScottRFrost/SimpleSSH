using Avalonia.Controls;
using Avalonia.Input;
using SimpleSSH.Core.ViewModels;

namespace SimpleSSH.Views;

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
