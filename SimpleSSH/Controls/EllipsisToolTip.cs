using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;

namespace SimpleSSH.Controls;

/// <summary>
/// Attached behavior for <see cref="TextBlock"/> controls that displays the full text in a tooltip
/// on pointer hover only when the text is truncated with an ellipsis.
/// </summary>
public static class EllipsisToolTip
{
    /// <summary>
    /// Attached property enabling automatic full-text tooltip display whenever a <see cref="TextBlock"/> is ellipsized.
    /// </summary>
    public static readonly AttachedProperty<bool> ShowWhenTruncatedProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, bool>("ShowWhenTruncated", typeof(EllipsisToolTip));

    static EllipsisToolTip()
    {
        ShowWhenTruncatedProperty.Changed.AddClassHandler<TextBlock>(OnShowWhenTruncatedChanged);
    }

    /// <summary>Gets whether truncation-only tooltips are enabled on <paramref name="element"/>.</summary>
    public static bool GetShowWhenTruncated(TextBlock element) => element.GetValue(ShowWhenTruncatedProperty);

    /// <summary>Sets whether truncation-only tooltips are enabled on <paramref name="element"/>.</summary>
    public static void SetShowWhenTruncated(TextBlock element, bool value) => element.SetValue(ShowWhenTruncatedProperty, value);

    private static void OnShowWhenTruncatedChanged(TextBlock textBlock, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.GetNewValue<bool>())
        {
            textBlock.PropertyChanged += OnTextBlockPropertyChanged;
            textBlock.AttachedToVisualTree += OnTextBlockAttachedToVisualTree;
            textBlock.PointerEntered += OnTextBlockPointerEntered;
            Dispatcher.UIThread.Post(() => UpdateToolTip(textBlock), DispatcherPriority.Loaded);
        }
        else
        {
            textBlock.PropertyChanged -= OnTextBlockPropertyChanged;
            textBlock.AttachedToVisualTree -= OnTextBlockAttachedToVisualTree;
            textBlock.PointerEntered -= OnTextBlockPointerEntered;
            ToolTip.SetTip(textBlock, null);
        }
    }

    private static void OnTextBlockAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is TextBlock tb)
        {
            Dispatcher.UIThread.Post(() => UpdateToolTip(tb), DispatcherPriority.Loaded);
        }
    }

    private static void OnTextBlockPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (sender is TextBlock tb &&
            (e.Property == TextBlock.TextProperty || e.Property == Visual.BoundsProperty))
        {
            Dispatcher.UIThread.Post(() => UpdateToolTip(tb), DispatcherPriority.Loaded);
        }
    }

    private static void OnTextBlockPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is TextBlock tb)
        {
            UpdateToolTip(tb);
        }
    }

    private static void UpdateToolTip(TextBlock textBlock)
    {
        var text = textBlock.Text;
        var isTruncated = false;

        if (!string.IsNullOrEmpty(text))
        {
            var lines = textBlock.TextLayout?.TextLines;
            if (lines is not null)
            {
                for (var i = 0; i < lines.Count; i++)
                {
                    if (lines[i].HasCollapsed)
                    {
                        isTruncated = true;
                        break;
                    }
                }
            }
        }

        var desiredTip = isTruncated ? text : null;
        var currentTip = ToolTip.GetTip(textBlock) as string;
        if (!string.Equals(currentTip, desiredTip, StringComparison.Ordinal))
        {
            ToolTip.SetTip(textBlock, desiredTip);
        }
    }
}
