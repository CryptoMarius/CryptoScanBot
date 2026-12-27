using Avalonia;
using Avalonia.Controls;

namespace CryptoScanner.Config.Controls;

/// <summary>
/// Places group boxes of different sizes neatly next to and under each other. A child goes next to
/// the previous box when there is room, or under the boxes of the line the previous box is
/// on, never left of where that line starts; or at the left side under every box of that line, which
/// starts a new line. When it fits nowhere, it starts a new line at the left side under everything.
/// Free room higher up, right of the line, may be used too (a box there does not start a new line):
/// the boxes are offered in their order, the exact height on the right does not matter. Of all the
/// ways to place the boxes like that, the one with the lowest total height is used (of equally high
/// ones the one that places the first boxes highest and most to the left).
/// A WrapPanel makes every row as high as its highest box and leaves the area under the small boxes
/// empty; here a box fills that area when it fits.
/// Children keep their own size. Consecutive children with the same
/// <see cref="FlowGroupProperty">FlowGroup</see> form one block that stays together, under each other
/// (a StackPanel does the same).
/// A screen only puts its group boxes in their logical order; the panel does the rest.
/// The same rules are used by column-flow.js for the Photino settings dialog.
/// </summary>
public class ColumnFlowPanel : Panel
{
    public static readonly StyledProperty<double> ColumnSpacingProperty =
        AvaloniaProperty.Register<ColumnFlowPanel, double>(nameof(ColumnSpacing));

    public static readonly StyledProperty<double> RowSpacingProperty =
        AvaloniaProperty.Register<ColumnFlowPanel, double>(nameof(RowSpacing));

    /// <summary>
    /// Attached to a child: consecutive children with the same non-empty value stay together, under
    /// each other, in their order.
    /// </summary>
    public static readonly AttachedProperty<string?> FlowGroupProperty =
        AvaloniaProperty.RegisterAttached<ColumnFlowPanel, Control, string?>("FlowGroup");

    public static string? GetFlowGroup(Control control) => control.GetValue(FlowGroupProperty);

    public static void SetFlowGroup(Control control, string? value) => control.SetValue(FlowGroupProperty, value);

    static ColumnFlowPanel()
    {
        AffectsParentMeasure<ColumnFlowPanel>(FlowGroupProperty);
        AffectsMeasure<ColumnFlowPanel>(ColumnSpacingProperty, RowSpacingProperty);
    }

    /// <summary>Horizontal space between two boxes next to each other.</summary>
    public double ColumnSpacing
    {
        get => GetValue(ColumnSpacingProperty);
        set => SetValue(ColumnSpacingProperty, value);
    }

    /// <summary>Vertical space between two boxes under each other.</summary>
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
            // A view whose group box is hidden (TraderFuturesView) takes no place of its own.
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

        ColumnFlowLayout layout = ColumnFlowLayout.Calculate(sizes, availableSize.Width, ColumnSpacing, RowSpacing);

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
/// The placement of <see cref="ColumnFlowPanel"/>, apart from Avalonia so it can be tested.
/// </summary>
public sealed class ColumnFlowLayout
{
    /// <summary>The top left corner of every child, in the order of the sizes given.</summary>
    public required Point[] Positions { get; init; }

    /// <summary>The size of the whole layout.</summary>
    public required Size Size { get; init; }


    // Number of partial layouts kept per step of the search; plenty for the tens of boxes on a tab.
    private const int BeamWidth = 128;

    // A partial layout: the boxes placed so far and the line the last one is on.
    private sealed record State(Rect[] Placed, double LineLeft, int LineStart, double Height, double Score);


    public static ColumnFlowLayout Calculate(IReadOnlyList<Size> sizes, double availableWidth, double columnSpacing, double rowSpacing)
    {
        List<State> states = [new State([], 0, 0, 0, 0)];
        foreach (Size size in sizes)
        {
            List<State> next = [];
            foreach (State state in states)
            {
                foreach (Point position in Candidates(state, size, availableWidth, columnSpacing, rowSpacing))
                    next.Add(Extend(state, size, position));
            }

            // The lowest layouts first; of equally high ones the one with its boxes highest and most
            // to the left. Identical layouts reached in different ways are kept once.
            states = next
                .OrderBy(st => Math.Round(st.Height))
                .ThenBy(st => st.Score)
                .DistinctBy(st => string.Join(";", st.Placed.Select(r => $"{Math.Round(r.X)},{Math.Round(r.Y)}")))
                .Take(BeamWidth)
                .ToList();
        }

        State best = states[0];
        double width = best.Placed.Length == 0 ? 0 : best.Placed.Max(r => r.Right);
        return new ColumnFlowLayout
        {
            Positions = best.Placed.Select(r => r.Position).ToArray(),
            Size = new Size(width, best.Height),
        };
    }


    private static List<Point> Candidates(State state, Size size, double availableWidth, double columnSpacing, double rowSpacing)
    {
        Rect[] placed = state.Placed;
        List<Point> result = [];
        if (placed.Length == 0)
        {
            result.Add(default);
            return result;
        }

        double previousTop = placed[^1].Y;

        // On the current line: at its start, or right next to a box that is not left of it.
        foreach (double x in placed.Select(r => r.Right + columnSpacing).Where(x => x >= state.LineLeft).Prepend(state.LineLeft).Distinct())
        {
            if (x + size.Width > availableWidth + 0.5)
                continue;

            // Under every box that overlaps this horizontal range; free room higher up may be used.
            double y = 0;
            foreach (Rect r in placed)
            {
                if (r.X < x + size.Width && x < r.Right)
                    y = Math.Max(y, r.Bottom + rowSpacing);
            }
            result.Add(new Point(x, y));
        }

        // A new line at the left side, under every box of the current line.
        if (state.LineLeft > 0 && size.Width <= availableWidth + 0.5)
        {
            double y = previousTop;
            for (int j = 0; j < placed.Length; j++)
            {
                Rect r = placed[j];
                if (j >= state.LineStart || r.X < size.Width)
                    y = Math.Max(y, r.Bottom + rowSpacing);
            }
            result.Add(new Point(0, y));
        }

        // Nowhere else: a new line at the left side, under everything (a box wider than the available
        // width lands here too, and is clipped as it would be in a WrapPanel).
        if (result.Count == 0)
            result.Add(new Point(0, state.Height + rowSpacing));

        return result;
    }


    private static State Extend(State state, Size size, Point position)
    {
        Rect[] placed = [.. state.Placed, new Rect(position, size)];
        double lineLeft = state.LineLeft;
        int lineStart = state.LineStart;

        // A box that is not right next to the previous one starts a new line.
        // A box that goes up into free room on the right fills a gap and keeps the line.
        if (state.Placed.Length == 0 || (position.Y > state.Placed[^1].Y + 0.5 || position.X < state.Placed[^1].Right) && position.Y >= state.Placed[^1].Y - 0.5)
        {
            lineLeft = position.X;
            lineStart = placed.Length - 1;
        }

        // Earlier boxes weigh more, so the first boxes get the highest and leftmost places.
        double score = state.Score + (position.Y * 4 + position.X) / placed.Length;
        return new State(placed, lineLeft, lineStart, Math.Max(state.Height, position.Y + size.Height), score);
    }
}
