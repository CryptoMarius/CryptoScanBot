namespace CryptoScanner.Core.Enums;

/// <summary>
/// What just happened to a position, reported through GlobalData.PositionChanged and sent to the
/// SignalR clients (CryptoPositionDto.Event). The names go over the wire, do not rename them.
/// </summary>
public enum CryptoPositionEvent
{
    /// <summary>The position was created, its entry order is not filled yet</summary>
    New,
    /// <summary>The entry order filled</summary>
    EntryFilled,
    /// <summary>A DCA order filled</summary>
    DcaFilled,
    /// <summary>A take profit filled and the position is still open</summary>
    TakeProfitFilled,
    /// <summary>A stop loss filled and the position is still open (a DCA filled in the same minute)</summary>
    StopLossFilled,
    /// <summary>The position is finished, CryptoPositionDto.CloseReason tells why</summary>
    Closed,
    /// <summary>The user deleted the open position from the administration</summary>
    Deleted,
}
