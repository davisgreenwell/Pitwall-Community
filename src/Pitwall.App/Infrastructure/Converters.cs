using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Pitwall.Core.Models;

namespace Pitwall.App.Infrastructure;

/// <summary>Converts a ScottPlot.Color to a WPF SolidColorBrush for binding.</summary>
public sealed class ScottPlotColorToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is ScottPlot.Color c)
            return new SolidColorBrush(System.Windows.Media.Color.FromRgb(c.R, c.G, c.B));
        return Brushes.Gray;
    }
    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Bool to Visibility converter for collapsible panels.</summary>
public sealed class BoolToVisConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b && b ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Inverse bool to Visibility — visible when false.</summary>
public sealed class InverseBoolToVisConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b && b ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Formats a lap time (seconds) as M:SS.mmm.</summary>
public sealed class LapTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is float f) return FormatLapTime(f);
        if (value is double d) return FormatLapTime((float)d);
        return "--:--.---";
    }

    public static string FormatLapTime(float seconds)
    {
        if (seconds <= 0 || !float.IsFinite(seconds) || seconds >= long.MaxValue / 1000.0) return "--:--.---";
        var milliseconds = (long)Math.Round((double)seconds * 1000, MidpointRounding.AwayFromZero);
        return $"{milliseconds / 60000}:{milliseconds / 1000 % 60:00}.{milliseconds % 1000:000}";
    }

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Formats a delta (seconds) with a sign.</summary>
public sealed class DeltaConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is float f) return FormatDelta(f);
        if (value is double d) return FormatDelta((float)d);
        return "+0.000";
    }

    public static string FormatDelta(float seconds)
    {
        if (!float.IsFinite(seconds)) return "--.---";
        var sign = seconds >= 0 ? "+" : "-";
        return $"{sign}{Math.Abs(seconds):0.000}";
    }

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Returns "slower", "faster", or "equal" based on delta sign (for DataTrigger color styling).</summary>
public sealed class DeltaSignConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
    {
        float v = value switch
        {
            float f => f,
            double d => (float)d,
            _ => 0f
        };
        if (float.IsNaN(v) || Math.Abs(v) < 0.001f) return "equal";
        return v > 0 ? "slower" : "faster";
    }
    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>"Start capture" / "Stop capture" toggle based on a bool.</summary>
public sealed class CaptureButtonConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b && b ? "STOP CAPTURE" : "START CAPTURE";
    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Maps validity enum to a short display badge string.</summary>
public sealed class ValidityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is LapValidity v)
        {
            return v switch
            {
                LapValidity.Valid => "VALID",
                LapValidity.InLap => "IN",
                LapValidity.OutLap => "OUT",
                LapValidity.OffTrack => "OFF",
                LapValidity.Incident => "INC",
                LapValidity.Spin => "SPIN",
                LapValidity.InProgress => "LIVE",
                LapValidity.Incomplete => "PARTIAL",
                LapValidity.Invalid => "INVALID",
                _ => "---"
            };
        }
        return "";
    }

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Shows a zero-based index as a one-based number (slot 0 → "1").</summary>
public sealed class OneBasedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
        => value is int i ? (i + 1).ToString(culture) : "";

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Binds a RadioButton to one enum value: checked when the bound value equals ConverterParameter.</summary>
public sealed class EnumMatchConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
        => value?.ToString() == parameter?.ToString();

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => value is true && parameter is string name ? Enum.Parse(targetType, name) : Binding.DoNothing;
}

/// <summary>Colors a lap status: green for valid, amber for driving issues, dim for laps that don't count.</summary>
public sealed class ValidityBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = value switch
        {
            LapValidity.Valid => "Accent",
            LapValidity.OffTrack or LapValidity.Incident or LapValidity.Spin => "Warn",
            LapValidity.Invalid => "Danger",
            _ => "TextDim"
        };
        return Application.Current.FindResource(key);
    }

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
