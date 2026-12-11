namespace CryptoScanner.Core.Enums;

public enum CryptoPositionStatus
{
    Waiting, // 0
    Trading, // 1
    Ready, // 2
    Timeout, // 3
    TakeOver, // 4
    Altrady, // 5
    Cancelled, // 6 new ignal invalidates the waiting position
    Expired, // 7 closed like Ready, but because Trading.MaxPositionDurationDays ran out (the exit at market after the deadline)
}


public static class CryptoPositionStatusExtensions
{
    /// <summary>
    /// A position that traded and is finished: Ready, or its special form Expired (closed because its
    /// maximum duration ran out). Everything that treats a finished trade as Ready has to accept both.
    /// </summary>
    public static bool IsReady(this CryptoPositionStatus status)
        => status == CryptoPositionStatus.Ready || status == CryptoPositionStatus.Expired;
}
