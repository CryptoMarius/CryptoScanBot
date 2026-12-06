using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

namespace CryptoScanner.Commands;

public class CommandPositionCalculate : CommandBase
{
    public override void Execute(object? parameter)
    {
        // Fire-and-forget
        _ = ExecuteAsync(parameter);
    }

    public async Task ExecuteAsync(object? parameter)
    {
        System.Diagnostics.Debug.WriteLine($"CommandPositionCalculate");
        if (GetObjectInformation(parameter, out ParameterObjects dto) && dto.symbol != null && dto.position != null)
        {
            // Every selected position (the clicked one alone when the selection does not contain it)
            List<CryptoPosition> positions = GetSelectedPositions(dto);

            using CryptoDatabase databaseThread = new();
            databaseThread.Connection.Open();
            foreach (CryptoPosition position in positions)
            {
                try
                {

                    // Implement your external program logic here
                    System.Diagnostics.Debug.WriteLine($"Opening {position.Symbol.Name} in internal program");

                    // Controleer de orders, en herbereken het geheel
                    PositionTools.LoadPosition(databaseThread, position);
                    await TradeTools.CalculatePositionResultsViaOrders(databaseThread, position, forceCalculation: true);

                    //Grid.InvalidateRow(rowIndex);
                    GlobalData.AddTextToLogTab($"{position.Symbol.Name} handmatig positie {position.Id} herberekend");

                    // i'm afraid the view wil not be updated ...
                    // We need a reference to the view model to update the binding (still there, but need to parse the damned parameter again)
                }
                catch (Exception error)
                {
                    ScannerLog.Logger.Error(error, "");
                    GlobalData.AddTextToLogTab($"error calculating position {position.Symbol.Name} {error.Message}");
                }
            }
        }
    }
}