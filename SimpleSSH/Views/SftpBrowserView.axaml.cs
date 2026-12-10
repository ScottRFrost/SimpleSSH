using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.ViewModels;

namespace SimpleSSH.Views;

/// <summary>
/// Dual-pane local and remote SFTP file browser view with drag/double-click transfer and context menus.
/// </summary>
public partial class SftpBrowserView : UserControl
{
    public SftpBrowserView()
    {
        InitializeComponent();
        LocalListBox.AddHandler(PointerPressedEvent, OnListPointerPressed, RoutingStrategies.Tunnel);
        RemoteListBox.AddHandler(PointerPressedEvent, OnListPointerPressed, RoutingStrategies.Tunnel);
    }

    private void OnLocalPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is SftpSessionViewModel vm)
        {
            e.Handled = true;
            vm.NavigateLocalToPathCommand.Execute(null);
        }
    }

    private void OnRemotePathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is SftpSessionViewModel vm)
        {
            e.Handled = true;
            vm.RefreshRemoteCommand.Execute(null);
        }
    }

    private void OnLocalListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is SftpSessionViewModel vm && LocalListBox.SelectedItem is FileBrowserEntry entry)
        {
            vm.OpenLocalEntryCommand.Execute(entry);
        }
    }

    private void OnRemoteListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is SftpSessionViewModel vm && RemoteListBox.SelectedItem is FileBrowserEntry entry)
        {
            vm.OpenRemoteEntryCommand.Execute(entry);
        }
    }

    private void OnListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not ListBox listBox || !e.GetCurrentPoint(listBox).Properties.IsRightButtonPressed)
        {
            return;
        }

        // Select right-clicked item before ContextMenu opens (or clear stale selection on blank space)
        FileBrowserEntry? hitEntry = null;
        for (var current = e.Source as Visual; current is not null && !ReferenceEquals(current, listBox); current = current.GetVisualParent())
        {
            if (current is ListBoxItem { DataContext: FileBrowserEntry entry })
            {
                hitEntry = entry;
                break;
            }
        }

        listBox.SelectedItem = hitEntry;
    }
}
