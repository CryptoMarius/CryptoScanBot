using CryptoScanner.Core.Core;
using CryptoScanner.Core.Model;

namespace CryptoScanner.Commands;

public class CommandCalculateDlzForSymbol : CommandBase
{
    public override void Execute(object? parameter)
    {
        // Fire-and-forget
        _ = ExecuteAsync(parameter);
    }

    public async Task ExecuteAsync(object? parameter)
    {
        if (GetObjectInformation(parameter, out ParameterObjects dto) && dto.symbol != null)
        {
            // Every selected row's symbol (the clicked one alone when the selection does not contain it)
            foreach (CryptoSymbol symbol in GetSelectedSymbols(dto))
            {
                System.Diagnostics.Debug.WriteLine($"Calculate dlz for {symbol.Name}");
                foreach (string intervalName in GlobalData.Settings.Signal.ZonesDlz.IntervalList)
                {
                    if (GlobalData.IntervalListPeriodName.TryGetValue(intervalName, out CryptoInterval? intervalX))
                    {
                        GlobalData.ThreadZoneCalculate?.AddToQueue(symbol, intervalX);
                    }
                }
            }
        }
    }
}
