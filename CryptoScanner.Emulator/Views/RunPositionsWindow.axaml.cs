using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

using CryptoScanner.Core.Core;
using CryptoScanner.Emulator.ViewModels;
using CryptoScanner.Views;

namespace CryptoScanner.Emulator.Views;

public partial class RunPositionsWindow : Window
{
    public RunPositionsWindow() : this(new RunRow())
    {
        // Designer-only path: empty constructor for the XAML preview.
    }

    public RunPositionsWindow(RunRow run)
    {
        InitializeComponent();
        DataContext = new RunPositionsViewModel(run);
        Helpers.ColumnHints.Apply(PositionsGrid, Helpers.ColumnHints.Positions);

        // Select the row under the cursor on right-click BEFORE the context menu opens, so
        // "Open Symbol Chart" always acts on the row the user actually clicked.
        PositionsGrid.AddHandler(PointerPressedEvent, OnGridPointerPressed, RoutingStrategies.Tunnel);

        // Double-click a position row to open its chart (same action as the context menu) — quicker
        // than right-click → menu.
        PositionsGrid.DoubleTapped += OnPositionDoubleTapped;

        // The chart's previous/next buttons step through this grid; they go once the grid closes
        Closed += (_, _) => ChartWindowLauncher.DetachNavigator(StepPosition);
    }

    /// <summary>
    /// The chart's previous (-1) / next (+1) button: select the neighbouring row in the order the grid
    /// shows (its sorting included) and open that position in the chart. Nothing at either end.
    /// </summary>
    private void StepPosition(int step)
    {
        if (PositionsGrid.CollectionView is not System.Collections.IEnumerable view)
            return;

        List<PositionRow> rows = view.OfType<PositionRow>().ToList();
        int index = PositionsGrid.SelectedItem is PositionRow current ? rows.IndexOf(current) : -1;
        int next = index + step;
        if (next < 0 || next >= rows.Count)
            return;

        PositionsGrid.SelectedItem = rows[next];
        PositionsGrid.ScrollIntoView(rows[next], null);
        OpenChartForSelectedRow();
    }

    private void OnPositionDoubleTapped(object? sender, TappedEventArgs e) => OpenChartForSelectedRow();

    private void OnGridPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(PositionsGrid).Properties.IsRightButtonPressed)
            return;

        if (e.Source is Visual source && source.FindAncestorOfType<DataGridRow>() is DataGridRow gridRow
            && gridRow.DataContext is PositionRow row)
        {
            PositionsGrid.SelectedItem = row;
        }
    }

    private void OnOpenChartClick(object? sender, RoutedEventArgs e) => OpenChartForSelectedRow();

    private void OpenChartForSelectedRow()
    {
        if (PositionsGrid.SelectedItem is not PositionRow row || string.IsNullOrEmpty(row.Symbol))
            return;
        if (DataContext is not RunPositionsViewModel viewModel)
            return;

        // Resolve the symbol (base/quote) from the run's exchange, loaded in memory. Rows written
        // by a pre-migration run hold the bare pair, so resolve via the pair lookup.
        var exchange = GlobalData.ActiveExchange;
        if (exchange == null || !exchange.TryGetSymbolByPair(row.Symbol, out var symbol))
        {
            viewModel.Status = $"Symbol {row.Symbol} not found in the active exchange.";
            return;
        }

        try
        {
            // Shared launcher: reuses one window, restores/activates if already open. Show the position's
            // lifetime (CreateTime..CloseTime) ± a candle margin, so the chart opens a bounded window
            // around the trade instead of the whole multi-month run (tens of thousands of candles).
            // Pass the run id so the chart only draws THIS run's signals/positions (not every run's).
            //ChartWindowLauncher.Show(symbol.Base, symbol.Quote, row.Interval, row.CreateTime, row.CloseTime, viewModel.RunId);
            //ChartWindowLauncher.Show(symbol.Base, symbol.Quote, row.ChartInterval ?? row.Interval, row.CreateTime, row.CloseTime, viewModel.RunId);
            // With the previous/next step through this grid (07-12-2026)
            ChartWindowLauncher.Show(symbol.Base, symbol.Quote, row.ChartInterval ?? row.Interval, row.CreateTime, row.CloseTime, viewModel.RunId,
                StepPosition);
        }
        catch (Exception ex)
        {
            viewModel.Status = $"Failed to open chart: {ex.Message}";
        }
    }
}
