using Avalonia.Threading;

using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;
using CryptoScanner.ViewModels;

using Dapper.Contrib.Extensions;

namespace CryptoScanner.Commands;

public class CommandPositionRemoveAdditionalDca : CommandBase
{
    public override bool CanExecute(object? parameter)
    {
        if (GetObjectInformation(parameter, out ParameterObjects dto) && dto.symbol != null && dto.position != null)
        {
            // Enabled as long as at least one selected position is still open
            return GetSelectedPositions(dto).Any(p => p.CloseTime == null);
        }
        return false;
    }

    public override void Execute(object? parameter)
    {
        // Fire-and-forget
        _ = ExecuteAsync(parameter);
    }

    public async Task ExecuteAsync(object? parameter)
    {
        System.Diagnostics.Debug.WriteLine($"CommandShowGraph");
        if (GetObjectInformation(parameter, out ParameterObjects dto) && dto.symbol != null && dto.position != null)
        {
            // Every selected open position (the clicked one alone when the selection does not contain
            // it); the rows are taken now, on the UI thread, before the first await moves the work off it
            List<PositionViewModel> rows = GetSelectedPositionRows(dto).Where(row => row.Object.CloseTime == null).ToList();

            using CryptoDatabase databaseThread = new();
            databaseThread.Connection.Open();
            foreach (PositionViewModel row in rows)
            {
                var position = row.Object;
                try
                {
                    // Controleer de orders, en herbereken het geheel
                    PositionTools.LoadPosition(databaseThread, position);
                    await TradeTools.CalculatePositionResultsViaOrders(databaseThread, position, forceCalculation: true);

                    // Er is een 1m candle gearriveerd, acties adhv deze candle..
                    var symbolPeriod = position.Symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m);
                    if (symbolPeriod.CandleList.Count > 0)
                    {
                        var lastCandle1m = symbolPeriod.CandleList.Values.Last();
                        CandleTime lastCandle1mCloseTime = lastCandle1m.OpenTime + 1;
                        DateTime lastCandle1mCloseTimeDate = lastCandle1mCloseTime.ToDateTime();

                        using PositionMonitor positionMonitor = new(position.Symbol, lastCandle1m);
                        await positionMonitor.HandlePosition(position);


                        var entryOrderSide = position.GetEntryOrderSide();
                        foreach (CryptoPositionPart part in position.PartList.Values.ToList())
                        {
                            if (!part.CloseTime.HasValue && part.Purpose == CryptoPartPurpose.Dca)
                            {
                                foreach (CryptoPositionStep step in part.StepList.Values.ToList())
                                {
                                    if (!step.CloseTime.HasValue && step.Side == entryOrderSide)
                                    {
                                        string cancelReason = $"cancelling because the user removed the DCA of position {position.Id}";
                                        var (success, _) = await TradeTools.CancelOrder(databaseThread, position, part, step,
                                            lastCandle1mCloseTimeDate, CryptoOrderStatus.ManuallyByUser, cancelReason);
                                        if (success)
                                        {
                                            part.CloseTime = DateTime.UtcNow;
                                            databaseThread.Connection.Update<CryptoPositionPart>(part);

                                            position.ActiveDca = false;
                                            databaseThread.Connection.Update<CryptoPosition>(position);

                                            GlobalData.AddTextToLogTab($"{position.Symbol.Name} position {position.Id} manually cancelling the open DCA {part.PartNumber}");
                                        }
                                    }
                                }
                            }
                        }

                        // Refresh() raises INotifyPropertyChanged, which Avalonia's bindings must receive on the UI thread.
                        // This command runs fire-and-forget on a background thread, so the call needs to be dispatched explicitly.
                        //Grid.InvalidateRow(rowIndex);
                        await Dispatcher.UIThread.InvokeAsync(row.Refresh);
                    }
                }
                catch (Exception error)
                {
                    ScannerLog.Logger.Error(error, "");
                    GlobalData.AddTextToLogTab($"error adding dca {position.Symbol.Name} {error.Message}");
                }
            }
        }
    }
}
