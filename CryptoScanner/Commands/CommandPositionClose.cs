using Avalonia.Controls;
using Avalonia.Threading;

using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;
using CryptoScanner.ViewModels;
using CryptoScanner.Views;

namespace CryptoScanner.Commands;

/// <summary>
/// "Position close": take the profit or the loss of the selected position right now. The work
/// itself is in <see cref="ManualExit"/>, shared with the Blazor grid; this command only adds the
/// confirmation and the row refresh.
/// </summary>
public class CommandPositionClose : CommandBase
{
    public override bool CanExecute(object? parameter)
    {
        if (GetObjectInformation(parameter, out ParameterObjects dto) && dto.symbol != null && dto.position != null)
            return GetSelectedPositions(dto).Any(ManualExit.CanExit);
        return false;
    }

    public override void Execute(object? parameter)
    {
        // Fire-and-forget
        _ = ExecuteAsync(parameter);
    }

    public async Task ExecuteAsync(object? parameter)
    {
        System.Diagnostics.Debug.WriteLine($"CommandPositionClose");
        if (!GetObjectInformation(parameter, out ParameterObjects dto) || dto.symbol == null || dto.position == null || dto.parentWindow == null)
            return;

        // Every selected position that can be closed (the clicked one alone when the selection does
        // not contain it); the rows are taken now, on the UI thread, before the first await
        List<PositionViewModel> rows = GetSelectedPositionRows(dto).Where(row => ManualExit.CanExit(row.Object)).ToList();
        if (rows.Count == 0)
            return;
        List<CryptoPosition> positions = rows.Select(row => row.Object).ToList();

        // Money moves on this one, so ask first (the delete-all does the same)
        var dialog = new ConfirmDialog(ManualExit.ConfirmationText(positions), positions.Count == 1 ? "Close position" : "Close positions")
        {
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var confirmed = await dialog.ShowDialog<bool?>(dto.parentWindow);
        if (confirmed != true)
            return;

        using CryptoDatabase databaseThread = new();
        databaseThread.Connection.Open();
        foreach (PositionViewModel row in rows)
        {
            CryptoPosition position = row.Object;
            try
            {
                await ManualExit.RequestExitAsync(databaseThread, position);

                // Refresh() raises INotifyPropertyChanged, which Avalonia's bindings must receive on the UI thread.
                await Dispatcher.UIThread.InvokeAsync(row.Refresh);
            }
            catch (Exception error)
            {
                ScannerLog.Logger.Error(error, "");
                GlobalData.AddTextToLogTab($"error closing position {position.Id} {position.Symbol.Name} {error.Message}");
            }
        }
    }
}
