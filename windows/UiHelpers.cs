using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Vesper;

/// <summary>Высота постера 2:3 по фактической ширине ячейки.</summary>
public sealed class PosterHeightConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is double width && !double.IsNaN(width) && width > 0)
            return Math.Round(width * 1.5);
        return 0d;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>true → Collapsed, false → Visible.</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility.Collapsed;
}

/// <summary>Прикрепляемое скругление содержимого контейнера (Clip по фактическому размеру).</summary>
public static class ViewHelpers
{
    public static readonly DependencyProperty RoundedClipProperty = DependencyProperty.RegisterAttached(
        "RoundedClip",
        typeof(double),
        typeof(ViewHelpers),
        new PropertyMetadata(0d, OnRoundedClipChanged));

    public static void SetRoundedClip(DependencyObject element, double value) =>
        element.SetValue(RoundedClipProperty, value);

    public static double GetRoundedClip(DependencyObject element) =>
        (double)element.GetValue(RoundedClipProperty);

    private static void OnRoundedClipChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;

        element.SizeChanged -= Element_SizeChanged;
        if (e.NewValue is double radius && radius > 0)
        {
            element.SizeChanged += Element_SizeChanged;
            Apply(element);
        }
        else
        {
            element.Clip = null;
        }
    }

    private static void Element_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement element)
            Apply(element);
    }

    private static void Apply(FrameworkElement element)
    {
        var radius = GetRoundedClip(element);
        var width = element.ActualWidth;
        var height = element.ActualHeight;
        if (radius <= 0 || width <= 0 || height <= 0 || double.IsInfinity(width) || double.IsInfinity(height))
        {
            element.Clip = null;
            return;
        }

        element.Clip = new System.Windows.Media.RectangleGeometry(new Rect(0, 0, width, height), radius, radius);
    }
}
