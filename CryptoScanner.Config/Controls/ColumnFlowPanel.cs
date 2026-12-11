using Avalonia;
using Avalonia.Controls;

namespace CryptoScanner.Config.Controls;

/// <summary>
/// Lays out group boxes of different sizes in columns instead of rows, filled like a newspaper page:
/// down the first column, then on to the next one. The reading order of the children never changes;
/// the available width only decides how many columns there are and where a column breaks. A WrapPanel
/// fills rows instead, and when the width shrinks the last box of a row jumps to the start of the
/// next row, which made the boxes land in illogical places.
/// The highest number of columns that fits in the width is used, and of that number the places to
/// break that give the lowest height. A column is as wide as its widest
/// child, children keep their own width and sit on the left. Consecutive children with the same
/// <see cref="FlowGroupProperty">FlowGroup</see> form one block that stays together, in its order, in
/// one column (a StackPanel does the same). At most <see cref="MaxColumns"/> columns are used (2 by default).
/// Inside a column, consecutive children that fit next to each other within the width of the column
/// (the width of its widest child) share a row, left to right: two small boxes above a wide one sit
/// side by side instead of under each other. The reading order stays the same.
/// A screen only puts its group boxes in their logical order; the panel does the rest.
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

    /// <summary>
    /// Attached to a child: consecutive children with the same non-empty value stay together, in their
    /// order, in one column.
    /// </summary>
    public static readonly AttachedProperty<string?> FlowGroupProperty =
        AvaloniaProperty.RegisterAttached<ColumnFlowPanel, Control, string?>("FlowGroup");

    public static string? GetFlowGroup(Control control) => control.GetValue(FlowGroupProperty);

    public static void SetFlowGroup(Control control, string? value) => control.SetValue(FlowGroupProperty, value);

    static ColumnFlowPanel()
    {
        AffectsParentMeasure<ColumnFlowPanel>(FlowGroupProperty);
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
        // Blocks of children: a child on its own, or consecutive children with the same FlowGroup.
        List<List<Control>> blocks = [];
        List<Size> sizes = [];
        string? previousGroup = null;
        _positions.Clear();
        foreach (Control child in Children)
        {
            if (!child.IsVisible)
                continue;
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            // A view whose group box is hidden (TraderFuturesView) takes no place of its own, otherwise
            // it could be the only child of a column.
            if (child.DesiredSize.Width <= 0 && child.DesiredSize.Height <= 0)
            {
                _positions.Add((child, default));
                continue;
            }

            string? group = GetFlowGroup(child);
            if (!string.IsNullOrEmpty(group) && group == previousGroup)
            {
                int last = blocks.Count - 1;
                blocks[last].Add(child);
                Size size = sizes[last];
                sizes[last] = new Size(Math.Max(size.Width, child.DesiredSize.Width), size.Height + RowSpacing + child.DesiredSize.Height);
            }
            else
            {
                blocks.Add([child]);
                sizes.Add(child.DesiredSize);
            }
            previousGroup = group;
        }

        ColumnFlowLayout layout = ColumnFlowLayout.Calculate(sizes, availableSize.Width, ColumnSpacing, RowSpacing, MaxColumns);

        for (int i = 0; i < blocks.Count; i++)
        {
            Point position = layout.Positions[i];
            foreach (Control child in blocks[i])
            {
                _positions.Add((child, position));
                position = new Point(position.X, position.Y + child.DesiredSize.Height + RowSpacing);
            }
        }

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

        // The most columns first: the first number of columns that fits wins.
        int[] columnOf = new int[count];
        for (int columnCount = Math.Min(count, maxColumns); columnCount >= 2; columnCount--)
        {
            int[] bestColumnOf = [];
            double bestHeight = double.PositiveInfinity;
            int bestColumnCount = 0;
            Split(sizes, columnCount, availableWidth, columnSpacing, rowSpacing, 0, 0, 0, 0, columnOf,
                ref bestColumnOf, ref bestHeight, ref bestColumnCount);
            if (bestColumnCount > 0)
                return Place(sizes, bestColumnOf, bestColumnCount, columnSpacing, rowSpacing);
        }

        // One column always works, even when a child is wider than the available width (it is
        // clipped then, as it would be in a WrapPanel).
        return Place(sizes, new int[count], 1, columnSpacing, rowSpacing);
    }


    /// <summary>
    /// Tries every way to cut the children, in their order, into the given number of columns (every
    /// column at least one child) and keeps the lowest one that fits in the available width (of equally
    /// low ones the first, which has the longest first column).
    /// </summary>
    private static void Split(IReadOnlyList<Size> sizes, int columnCount, double availableWidth, double columnSpacing, double rowSpacing,
        int column, int start, double widthSoFar, double heightSoFar, int[] columnOf,
        ref int[] bestColumnOf, ref double bestHeight, ref int bestColumnCount)
    {
        int count = sizes.Count;
        int columnsLeft = columnCount - column;
        // The last column takes the rest; the others leave at least one child for every column after them.
        int minEnd = columnsLeft == 1 ? count : start + 1;
        int maxEnd = columnsLeft == 1 ? count : count - (columnsLeft - 1);

        double width = 0;
        for (int end = start + 1; end <= maxEnd; end++)
        {
            width = Math.Max(width, sizes[end - 1].Width);
            if (end < minEnd)
                continue;

            double totalWidth = widthSoFar + (column > 0 ? columnSpacing : 0) + width;
            if (totalWidth > availableWidth + 0.5)
                break; // a wider column will not fit either

            double height = Math.Max(heightSoFar, Stack(sizes, start, end, columnSpacing, rowSpacing, 0, null));
            if (height >= bestHeight - 0.5)
                continue; // this column alone is already too high

            for (int i = start; i < end; i++)
                columnOf[i] = column;

            if (columnsLeft == 1)
            {
                bestColumnOf = (int[])columnOf.Clone();
                bestHeight = height;
                bestColumnCount = columnCount;
            }
            else
                Split(sizes, columnCount, availableWidth, columnSpacing, rowSpacing, column + 1, end, totalWidth, height, columnOf,
                    ref bestColumnOf, ref bestHeight, ref bestColumnCount);
        }
    }


    /// <summary>
    /// Stacks the children from start up to (not including) end in one column that is as wide as the
    /// widest of them. A child that still fits next to the previous one on its row goes there, otherwise
    /// it starts a new row. Returns the height; fills positions when given.
    /// </summary>
    private static double Stack(IReadOnlyList<Size> sizes, int start, int end, double columnSpacing, double rowSpacing, double left, Point[]? positions)
    {
        double columnWidth = 0;
        for (int i = start; i < end; i++)
            columnWidth = Math.Max(columnWidth, sizes[i].Width);

        double rowTop = 0, rowHeight = 0, rowRight = 0;
        for (int i = start; i < end; i++)
        {
            Size size = sizes[i];
            double x;
            if (i > start && rowRight + columnSpacing + size.Width <= columnWidth + 0.5)
            {
                x = rowRight + columnSpacing;
                rowHeight = Math.Max(rowHeight, size.Height);
            }
            else
            {
                if (i > start)
                    rowTop += rowHeight + rowSpacing;
                x = 0;
                rowHeight = size.Height;
            }
            rowRight = x + size.Width;
            if (positions != null)
                positions[i] = new Point(left + x, rowTop);
        }
        return rowTop + rowHeight;
    }


    private static ColumnFlowLayout Place(IReadOnlyList<Size> sizes, int[] columnOf, int columnCount, double columnSpacing, double rowSpacing)
    {
        double[] widths = new double[columnCount];
        for (int i = 0; i < sizes.Count; i++)
            widths[columnOf[i]] = Math.Max(widths[columnOf[i]], sizes[i].Width);

        double[] lefts = new double[columnCount];
        for (int c = 1; c < columnCount; c++)
            lefts[c] = lefts[c - 1] + widths[c - 1] + columnSpacing;

        // The children of a column are consecutive, so every column is one range.
        Point[] positions = new Point[sizes.Count];
        double height = 0;
        int start = 0;
        while (start < sizes.Count)
        {
            int end = start;
            while (end < sizes.Count && columnOf[end] == columnOf[start])
                end++;
            height = Math.Max(height, Stack(sizes, start, end, columnSpacing, rowSpacing, lefts[columnOf[start]], positions));
            start = end;
        }

        double width = lefts[columnCount - 1] + widths[columnCount - 1];
        return new ColumnFlowLayout { Positions = positions, Size = new Size(width, Math.Max(0, height)), ColumnCount = columnCount };
    }
}
