using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SimpleSSH.Core.Models;

namespace SimpleSSH.Controls;

/// <summary>
/// Selectable, drag-and-drop and button-reorderable SSH algorithm priority list.
/// </summary>
public partial class ReorderableChecklistControl : UserControl
{
    private static readonly DataFormat<string> AlgorithmItemFormat =
        DataFormat.CreateStringApplicationFormat("com.simplessh.algorithm-item");

    public static readonly StyledProperty<string> TitleProperty =
        AvaloniaProperty.Register<ReorderableChecklistControl, string>(nameof(Title), string.Empty);

    public static readonly StyledProperty<ObservableCollection<SelectableAlgorithmItem>?> ItemsSourceProperty =
        AvaloniaProperty.Register<ReorderableChecklistControl, ObservableCollection<SelectableAlgorithmItem>?>(nameof(ItemsSource));

    public ReorderableChecklistControl()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    public string Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public ObservableCollection<SelectableAlgorithmItem>? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    private void OnSelectAllClicked(object? sender, RoutedEventArgs e)
    {
        if (ItemsSource is null)
        {
            return;
        }

        foreach (var item in ItemsSource)
        {
            item.IsSelected = true;
        }
    }

    private void OnSelectNoneClicked(object? sender, RoutedEventArgs e)
    {
        if (ItemsSource is null)
        {
            return;
        }

        foreach (var item in ItemsSource)
        {
            item.IsSelected = false;
        }
    }

    private void OnItemLabelPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: SelectableAlgorithmItem item } &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            item.IsSelected = !item.IsSelected;
        }
    }

    private void OnMoveUpClicked(object? sender, RoutedEventArgs e)
    {
        if (ItemsSource is null || sender is not Control { Tag: SelectableAlgorithmItem item })
        {
            return;
        }

        var index = ItemsSource.IndexOf(item);
        if (index > 0)
        {
            ItemsSource.Move(index, index - 1);
        }
    }

    private void OnMoveDownClicked(object? sender, RoutedEventArgs e)
    {
        if (ItemsSource is null || sender is not Control { Tag: SelectableAlgorithmItem item })
        {
            return;
        }

        var index = ItemsSource.IndexOf(item);
        if (index >= 0 && index < ItemsSource.Count - 1)
        {
            ItemsSource.Move(index, index + 1);
        }
    }

    private async void OnRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { DataContext: SelectableAlgorithmItem item })
        {
            return;
        }

        // Only initiate drag when grabbing outside buttons/checkboxes with primary button
        if (e.Source is Button or CheckBox)
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var dataTransfer = new DataTransfer();
        dataTransfer.Add(DataTransferItem.Create(AlgorithmItemFormat, item.Name));

        try
        {
            await DragDrop.DoDragDropAsync(e, dataTransfer, DragDropEffects.Move);
        }
        catch
        {
            // Ignore platform drag cancelation exceptions.
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(AlgorithmItemFormat))
        {
            e.DragEffects = DragDropEffects.Move;
            e.Handled = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (ItemsSource is null || !e.DataTransfer.Contains(AlgorithmItemFormat))
        {
            return;
        }

        var draggedName = e.DataTransfer.TryGetValue(AlgorithmItemFormat);
        if (string.IsNullOrWhiteSpace(draggedName))
        {
            return;
        }

        SelectableAlgorithmItem? targetItem = null;
        for (var current = e.Source as Visual; current is not null && !ReferenceEquals(current, this); current = current.GetVisualParent())
        {
            if (current is Border { DataContext: SelectableAlgorithmItem candidate })
            {
                targetItem = candidate;
                break;
            }
        }

        if (targetItem is null)
        {
            return;
        }

        var draggedItem = ItemsSource.FirstOrDefault(x => x.Name == draggedName);
        if (draggedItem is null || ReferenceEquals(draggedItem, targetItem))
        {
            return;
        }

        var oldIndex = ItemsSource.IndexOf(draggedItem);
        var newIndex = ItemsSource.IndexOf(targetItem);
        if (oldIndex >= 0 && newIndex >= 0)
        {
            ItemsSource.Move(oldIndex, newIndex);
            e.Handled = true;
        }
    }
}
