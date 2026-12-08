using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace SimpleSSH.Converters;

/// <summary>
/// Converts a hex color string (e.g., "#6CCB5F") into a cached <see cref="ISolidColorBrush"/>.
/// AOT-safe and allocation-light.
/// </summary>
public sealed class HexBrushConverter : IValueConverter
{
    public static readonly HexBrushConverter Instance = new();

    private static readonly SolidColorBrush FallbackBrush = new(Color.Parse("#8A8A8A"));
    private readonly Dictionary<string, ISolidColorBrush> _cache = new(StringComparer.OrdinalIgnoreCase);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string hex || string.IsNullOrWhiteSpace(hex))
        {
            return FallbackBrush;
        }

        if (_cache.TryGetValue(hex, out var cached))
        {
            return cached;
        }

        if (Color.TryParse(hex, out var color))
        {
            var brush = new SolidColorBrush(color);
            _cache[hex] = brush;
            return brush;
        }

        return FallbackBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
