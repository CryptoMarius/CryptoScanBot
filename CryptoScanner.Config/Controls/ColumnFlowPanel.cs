using Avalonia;
using Avalonia.Controls;

namespace CryptoScanner.Config.Controls;

/// <summary>
/// Lays out group boxes of different sizes in columns instead of rows. A WrapPanel makes every row
/// as high as its highest box, which leaves an empty area under the small boxes next to a tall one.
/// This panel puts every child, in the order of the children, under the shortest column it fits in,
/// and tries every number of columns the available width allows; the layout with the lowest height
/// wins. A column is as wide as its widest child, children keep their own width and sit on the left.
/// At most <see cref="MaxColumns"/> columns are used (2 by default): more columns on a wide screen
/// scatter the boxes of one tab over the whole width.
/// The same rules are used by column-flow.js for the Photino settings dialog.
/// </summary>
public class ColumnFlowPanel : Panel
{
    public static readonly StyledProperty<double> ColumnSpacingProperty =
        AvaloniaProperty.Register<ColumnFlowPanel, double>(nameof(ColumnSpacing));

    public static readonly StyledProperty<double> RowSpacingProperty =
        AvaloniaProperty.Register<ColumnFlowPanel, double>(nameof(RowSpacing));

    public static readonly StyledProperty<int> MaxColumnsProperty =
        AvaloniaProperty.Register<ColumnFlowPanel, int>(nameof(MaxColumns), 2);

    static ColumnFlowPanel()
    {
        AffectsMeasure<ColumnFlowPanel>(ColumnSpacingProperty, RowSpacingProperty, MaxColumnsProperty);
    }

    /// <summary>The highest number of columns that may be used.</summary>
    public int MaxColumns
    {
        get => GetValue(MaxColumnsProperty);
        set => SetValue(MaxColumnsProperty, value);
    }

    /// <summary>Horizontal space between two columns.</summary>
    public double ColumnSpacing
    {
        get => GetValue(ColumnSpacingProperty);
        set => SetValue(ColumnSpacingProperty, value);
    }

    /// <summary>Vertical space between two children in the same column.</summary>
    public double RowSpacing
    {
        get => GetValue(RowSpacingProperty);
        set => SetValue(RowSpacingProperty, value);
    }

    // The positions found by the last measure pass, reused by the arrange pass.
    private readonly List<(Control Child, Point Position)> _positions = [];

    protected override Size MeasureOverride(Size availableSize)
    {
        List<Control> children = [];
        List<Size> sizes = [];
        foreach (Control child in Children)
        {
            if (!child.IsVisible)
                continue;
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            children.Add(child);
            sizes.Add(child.DesiredSize);
        }

        ColumnFlowLayout layout = ColumnFlowLayout.Calculate(sizes, availableSize.Width, ColumnSpacing, RowSpacing, MaxColumns);

        _positions.Clear();
        for (int i = 0; i < children.Count; i++)
            _positions.Add((children[i], layout.Positions[i]));

        return layout.Size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var (child, position) in _positions)
            child.Arrange(new Rect(position, child.DesiredSize));
        return finalSize;
    }
}


/// <summary>
/// The column choice of <see cref="ColumnFlowPanel"/>, apart from Avalonia so it can be tested.
/// </summary>
public sealed class ColumnFlowLayout
{
    /// <summary>The top left corner of every child, in the order of the sizes given.</summary>
    public required Point[] Positions { get; init; }

    /// <summary>The size of the whole layout.</summary>
    public required Size Size { get; init; }

    /// <summary>The number of columns that are used.</summary>
    public required int ColumnCount { get; init; }


    public static ColumnFlowLayout Calculate(IReadOnlyList<Size> sizes, double availableWidth, double columnSpacing, double rowSpacing, int maxColumns = int.MaxValue)
    {
        int count = sizes.Count;
        if (count == 0)
            return new ColumnFlowLayout { Positions = [], Size = default, ColumnCount = 0 };

        // One column always works, even when a child is wider than the available width (it is
        // clipped then, as it would be in a WrapPanel).
        int[] bestColumnOf = Assign(sizes, 1, double.PositiveInfinity, columnSpacing, rowSpacing, out double bestHeight)!;
        int bestColumnCount = 1;

        for (int columnCount = 2; columnCount <= Math.Min(count, maxColumns); columnCount++)
        {
            int[]? columnOf = Assign(sizes, columnCount, availableWidth, columnSpacing, rowSpacing, out double height);
            // Only a strictly lower layout wins: with equal heights the narrower one is kept.
            if (columnOf != null && height < bestHeight - 0.5)
            {
                bestColumnOf = columnOf;
                bestHeight = height;
                bestColumnCount = columnCount;
            }
        }

        return Place(sizes, bestColumnOf, bestColumnCount, columnSpacing, rowSpacing);
    }


    /// <summary>
    /// Puts every child under the shortest column it fits in (the leftmost of equally short ones).
    /// A child that is wider than its column widens it, as long as all columns together still fit
    /// in the available width. Returns null when a child fits nowhere.
    /// </summary>
    private static int[]? Assign(IReadOnlyList<Size> sizes, int columnCount, double availableWidth, double columnSpacing, double rowSpacing, out double height)
    {
        double[] widths = new double[columnCount];
        double[] heights = new double[columnCount];
        int[] filled = new int[columnCount];
        int[] columnOf = new int[sizes.Count];
        height = 0;

        for (int i = 0; i < sizes.Count; i++)
        {
            Size size = sizes[i];
            int chosen = -1;
            foreach (int column in Enumerable.Range(0, columnCount).OrderBy(c => heights[c]).ThenBy(c => c))
            {
                if (TotalWidth(widths, filled, column, size.Width, columnSpacing) <= availableWidth + 0.5)
                {
                    chosen = column;
                    break;
                }
            }
            if (chosen < 0)
                return null;

            columnOf[i] = chosen;
            widths[chosen] = Math.Max(widths[chosen], size.Width);
            heights[chosen] += (filled[chosen] > 0 ? rowSpacing : 0) + size.Height;
            filled[chosen]++;
        }

        // A column that stayed empty means a lower column count does the same job.
        if (filled.Any(f => f == 0))
            return null;

        height = heights.Max();
        return columnOf;
    }


    /// <summary>The width of all used columns together when the child of the given width joins the given column.</summary>
    private static double TotalWidth(double[] widths, int[] filled, int column, double childWidth, double columnSpacing)
    {
        double total = 0;
        int used = 0;
        for (int c = 0; c < widths.Length; c++)
        {
            bool isUsed = filled[c] > 0 || c == column;
            if (!isUsed)
                continue;
            total += c == column ? Math.Max(widths[c], childWidth) : widths[c];
            used++;
        }
        return total + Math.Max(0, used - 1) * columnSpacing;
    }


    private static ColumnFlowLayout Place(IReadOnlyList<Size> sizes, int[] columnOf, int columnCount, double columnSpacing, double rowSpacing)
    {
        double[] widths = new double[columnCount];
        for (int i = 0; i < sizes.Count; i++)
            widths[columnOf[i]] = Math.Max(widths[columnOf[i]], sizes[i].Width);

        double[] lefts = new double[columnCount];
        for (int c = 1; c < columnCount; c++)
            lefts[c] = lefts[c - 1] + widths[c - 1] + columnSpacing;

        double[] tops = new double[columnCount];
        Point[] positions = new Point[sizes.Count];
        for (int i = 0; i < sizes.Count; i++)
        {
            int column = columnOf[i];
            positions[i] = new Point(lefts[column], tops[column]);
            tops[column] += sizes[i].Height + rowSpacing;
        }

        double width = lefts[columnCount - 1] + widths[columnCount - 1];
        double height = tops.Max() - rowSpacing;
        return new ColumnFlowLayout { Positions = positions, Size = new Size(width, Math.Max(0, height)), ColumnCount = columnCount };
    }
}
