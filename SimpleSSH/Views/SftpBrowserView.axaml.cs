using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.ViewModels;

namespace SimpleSSH.Views;

/// <summary>
/// Dual-pane local and remote SFTP file browser view with multi-select, double-click transfer, sync, and context menus.
/// </summary>
public partial class SftpBrowserView : UserControl
{
    public SftpBrowserView()
    {
        InitializeComponent();
        LocalListBox.AddHandler(PointerPressedEvent, OnListPointerPressed, RoutingStrategies.Tunnel);
        RemoteListBox.AddHandler(PointerPressedEvent, OnListPointerPressed, RoutingStrategies.Tunnel);
        LocalListBox.SelectionChanged += OnLocalSelectionChanged;
        RemoteListBox.SelectionChanged += OnRemoteSelectionChanged;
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

    private void OnLocalSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        SyncSelectionToViewModel(LocalListBox, isLocal: true);
    }

    private void OnRemoteSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        SyncSelectionToViewModel(RemoteListBox, isLocal: false);
    }

    private void SyncSelectionToViewModel(ListBox listBox, bool isLocal)
    {
        if (DataContext is not SftpSessionViewModel vm)
        {
            return;
        }

        var selected = new List<FileBrowserEntry>();
        if (listBox.SelectedItems is { Count: > 0 } items)
        {
            foreach (var obj in items)
            {
                if (obj is FileBrowserEntry entry)
                {
                    selected.Add(entry);
                }
            }
        }

        if (isLocal)
        {
            vm.UpdateLocalSelection(selected);
        }
        else
        {
            vm.UpdateRemoteSelection(selected);
        }
    }

    private void OnLocalListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is SftpSessionViewModel vm &&
            (HitTestEntry(LocalListBox, e.Source as Visual) ?? LocalListBox.SelectedItem as FileBrowserEntry) is { } entry)
        {
            vm.OpenLocalEntryCommand.Execute(entry);
        }
    }

    private void OnRemoteListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is SftpSessionViewModel vm &&
            (HitTestEntry(RemoteListBox, e.Source as Visual) ?? RemoteListBox.SelectedItem as FileBrowserEntry) is { } entry)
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

        var hitEntry = HitTestEntry(listBox, e.Source as Visual);
        if (hitEntry is not null)
        {
            var alreadySelected = listBox.SelectedItems?.Contains(hitEntry) == true;
            if (!alreadySelected)
            {
                listBox.SelectedItems?.Clear();
                listBox.SelectedItem = hitEntry;
            }
        }
        else
        {
            listBox.SelectedItems?.Clear();
            listBox.SelectedItem = null;
        }

        SyncSelectionToViewModel(listBox, ReferenceEquals(listBox, LocalListBox));
    }

    private static FileBrowserEntry? HitTestEntry(ListBox listBox, Visual? source)
    {
        for (var current = source; current is not null && !ReferenceEquals(current, listBox); current = current.GetVisualParent())
        {
            if (current is ListBoxItem { DataContext: FileBrowserEntry entry })
            {
                return entry;
            }
        }

        return null;
    }
}
