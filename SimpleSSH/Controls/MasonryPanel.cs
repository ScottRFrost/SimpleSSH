using Avalonia;
using Avalonia.Controls;

namespace SimpleSSH.Controls;

/// <summary>
/// Responsive multi-column masonry layout panel that automatically reflows children
/// into columns based on available horizontal width and places each child into the shortest column.
/// </summary>
public sealed class MasonryPanel : Panel
{
    public static readonly StyledProperty<double> MinColumnWidthProperty =
        AvaloniaProperty.Register<MasonryPanel, double>(nameof(MinColumnWidth), 440.0);

    public static readonly StyledProperty<int> MaxColumnsProperty =
        AvaloniaProperty.Register<MasonryPanel, int>(nameof(MaxColumns), 3);

    public static readonly StyledProperty<double> ColumnSpacingProperty =
        AvaloniaProperty.Register<MasonryPanel, double>(nameof(ColumnSpacing), 18.0);

    public static readonly StyledProperty<double> RowSpacingProperty =
        AvaloniaProperty.Register<MasonryPanel, double>(nameof(RowSpacing), 18.0);

    static MasonryPanel()
    {
        AffectsMeasure<MasonryPanel>(MinColumnWidthProperty, MaxColumnsProperty, ColumnSpacingProperty, RowSpacingProperty);
        AffectsArrange<MasonryPanel>(MinColumnWidthProperty, MaxColumnsProperty, ColumnSpacingProperty, RowSpacingProperty);
    }

    public double MinColumnWidth
    {
        get => GetValue(MinColumnWidthProperty);
        set => SetValue(MinColumnWidthProperty, value);
    }

    public int MaxColumns
    {
        get => GetValue(MaxColumnsProperty);
        set => SetValue(MaxColumnsProperty, value);
    }

    public double ColumnSpacing
    {
        get => GetValue(ColumnSpacingProperty);
        set => SetValue(ColumnSpacingProperty, value);
    }

    public double RowSpacing
    {
        get => GetValue(RowSpacingProperty);
        set => SetValue(RowSpacingProperty, value);
    }

    private (int Columns, double ColumnWidth) ComputeColumns(double availableWidth)
    {
        var minColWidth = Math.Max(160.0, MinColumnWidth);
        var maxCols = Math.Max(1, MaxColumns);
        var colSpacing = Math.Max(0.0, ColumnSpacing);

        if (double.IsNaN(availableWidth) || double.IsInfinity(availableWidth) || availableWidth <= 0)
        {
            return (1, minColWidth);
        }

        var count = (int)Math.Floor((availableWidth + colSpacing) / (minColWidth + colSpacing));
        count = Math.Clamp(count, 1, maxCols);

        var colWidth = Math.Max(1.0, (availableWidth - colSpacing * (count - 1)) / count);
        return (count, colWidth);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var (columns, colWidth) = ComputeColumns(availableSize.Width);
        var colSpacing = Math.Max(0.0, ColumnSpacing);
        var rowSpacing = Math.Max(0.0, RowSpacing);
        Span<double> colHeights = columns <= 32 ? stackalloc double[columns] : new double[columns];
        colHeights.Clear();

        foreach (var child in Children)
        {
            if (!child.IsVisible)
            {
                child.Measure(default);
                continue;
            }

            child.Measure(new Size(colWidth, double.PositiveInfinity));

            var shortestCol = FindShortestColumn(colHeights);
            if (colHeights[shortestCol] > 0)
            {
                colHeights[shortestCol] += rowSpacing;
            }

            colHeights[shortestCol] += child.DesiredSize.Height;
        }

        var maxHeight = 0.0;
        for (var i = 0; i < columns; i++)
        {
            if (colHeights[i] > maxHeight)
            {
                maxHeight = colHeights[i];
            }
        }

        var desiredWidth = double.IsInfinity(availableSize.Width)
            ? columns * colWidth + Math.Max(0, columns - 1) * colSpacing
            : availableSize.Width;

        return new Size(desiredWidth, maxHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (columns, colWidth) = ComputeColumns(finalSize.Width);
        var colSpacing = Math.Max(0.0, ColumnSpacing);
        var rowSpacing = Math.Max(0.0, RowSpacing);
        Span<double> colHeights = columns <= 32 ? stackalloc double[columns] : new double[columns];
        colHeights.Clear();

        foreach (var child in Children)
        {
            if (!child.IsVisible)
            {
                child.Arrange(default);
                continue;
            }

            var shortestCol = FindShortestColumn(colHeights);
            var y = colHeights[shortestCol] > 0 ? colHeights[shortestCol] + rowSpacing : 0.0;
            var x = shortestCol * (colWidth + colSpacing);
            var height = child.DesiredSize.Height;

            child.Arrange(new Rect(x, y, colWidth, height));
            colHeights[shortestCol] = y + height;
        }

        var maxHeight = 0.0;
        for (var i = 0; i < columns; i++)
        {
            if (colHeights[i] > maxHeight)
            {
                maxHeight = colHeights[i];
            }
        }

        return new Size(finalSize.Width, Math.Max(finalSize.Height, maxHeight));
    }

    private static int FindShortestColumn(ReadOnlySpan<double> heights)
    {
        var bestIdx = 0;
        var bestHeight = heights[0];
        for (var i = 1; i < heights.Length; i++)
        {
            if (heights[i] < bestHeight)
            {
                bestHeight = heights[i];
                bestIdx = i;
            }
        }

        return bestIdx;
    }
}
