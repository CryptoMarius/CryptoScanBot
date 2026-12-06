using CryptoScanner.Core.Exchange.Altrady;

namespace CryptoScanner.Commands;

/// <summary>
/// Hand the selected signal to Altrady as a prefilled trade setup; the user confirms it in Altrady.
/// </summary>
public class CommandAltradyTradeSetup : CommandBase
{
    public override void Execute(object? parameter)
    {
        // Every selected signal, sent one after the other (the clicked one alone when the selection does not contain it)
        if (GetObjectInformation(parameter, out ParameterObjects dto) && dto.signal != null)
            AltradyTradeSetup.Send(GetSelectedSignals(dto));
    }
}
