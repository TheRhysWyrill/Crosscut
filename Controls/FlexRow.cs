using System.Windows;
using System.Windows.Controls;

namespace CrossCut.Controls;

/// <summary>
/// Lays its children out the way the Electron build's `flex: 1 1 auto` row
/// does: each child starts at its content width and then takes an equal share
/// of whatever room is left, with a fixed gap between them. A Grid of equal
/// columns would make "Keep" as wide as "Add marker"; this keeps the widths
/// proportional to the labels, as the browser does.
/// </summary>
public sealed class FlexRow : Panel
{
    public static readonly DependencyProperty GapProperty = DependencyProperty.Register(
        nameof(Gap),
        typeof(double),
        typeof(FlexRow),
        new FrameworkPropertyMetadata(5.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    private double[] _widths = Array.Empty<double>();

    public double Gap
    {
        get => (double)GetValue(GapProperty);
        set => SetValue(GapProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = InternalChildren.Count;
        if (count == 0) return new Size(0, 0);

        var gap = Gap * (count - 1);
        var bounded = !double.IsInfinity(availableSize.Width);
        var width = bounded ? Math.Max(0, availableSize.Width - gap) : 0;
        var content = new double[count];
        var total = 0.0;
        var height = 0.0;

        for (var index = 0; index < count; index++)
        {
            var child = InternalChildren[index];
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            content[index] = child.DesiredSize.Width;
            total += content[index];
            height = Math.Max(height, child.DesiredSize.Height);
        }

        var extra = bounded && total < width ? (width - total) / count : 0;
        _widths = new double[count];

        for (var index = 0; index < count; index++)
        {
            var child = InternalChildren[index];
            _widths[index] = content[index] + extra;
            child.Measure(new Size(_widths[index], availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }

        return new Size(total + extra * count + gap, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var count = InternalChildren.Count;
        if (count == 0) return finalSize;

        var x = 0.0;
        for (var index = 0; index < count; index++)
        {
            var width = index < _widths.Length ? _widths[index] : 0;
            InternalChildren[index].Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width + Gap;
        }

        return finalSize;
    }
}
