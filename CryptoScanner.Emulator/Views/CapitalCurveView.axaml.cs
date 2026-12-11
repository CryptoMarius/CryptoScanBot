using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

using CryptoScanner.Emulator.ViewModels;

namespace CryptoScanner.Emulator.Views;

public partial class CapitalCurveView : UserControl
{
    public CapitalCurveView()
    {
        InitializeComponent();

        // The left and right arrow keys step to the previous / next run of the Results grid.
        // Tunnelling, so the keys are taken before the plot uses them to pan.
        Focusable = true;
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        // A click in the chart gives this view the focus (the plot handles its own pointer events).
        AddHandler(PointerPressedEvent, (_, _) => Focus(), RoutingStrategies.Tunnel, handledEventsToo: true);
        // The * key asks for a run Id and goes there, as in the Results grid (09-12-2026)
        RunResultsView.HookGoToRunKey(this, () => (DataContext as CapitalCurveViewModel)?.GoToRun);
    }


    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || DataContext is not CapitalCurveViewModel viewModel)
            return;
        // The arrows of a combo box (figure, interval) stay its own
        if (e.Source is Control source && source.FindAncestorOfType<ComboBox>(includeSelf: true) != null)
            return;

        // Up and Down as well since 09-12-2026, matching the Up / Down buttons
        //if (e.Key == Key.Left)
        if (e.Key == Key.Left || e.Key == Key.Up)
        {
            viewModel.PreviousRun();
            e.Handled = true;
        }
        //else if (e.Key == Key.Right)
        else if (e.Key == Key.Right || e.Key == Key.Down)
        {
            viewModel.NextRun();
            e.Handled = true;
        }
    }
}
