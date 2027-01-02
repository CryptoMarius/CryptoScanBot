using CryptoScanner.Core.Model;

namespace CryptoScanner.Core.Enums;

public enum CryptoStructureEvent
{
    None,
    Bos,    // Break of Structure - trend continuation confirmed
    ChoCh   // Change of Character - trend reversal signal
}

/// <summary>
/// One BOS/CHoCH event: the swing that broke the protected level, and that level itself.
/// <para>
/// <paramref name="Level"/> is the protected high (or low) the swing went beyond, 0 when it is not known:
/// the stored state of an emulator run from before 30-12-2026 does not have it.
/// </para>
/// </summary>
public record StructureEvent(CandleTime Time, CryptoStructureEvent Type, decimal Price, CryptoTrendIndicator TrendAfter, decimal Level = 0)
{
    /// <summary>How far the swing went beyond the broken level, in percent of that level (0..100). 0 without a level.</summary>
    public decimal BreakPercentage => Level > 0 ? 100 * Math.Abs(Price - Level) / Level : 0;
}

/// <summary>
/// What a turn of the trend has to break: <paramref name="Level"/> is the protected high (for a turn up) or
/// low (for a turn down), <paramref name="Origin"/> the extreme of the trend up to then, on the candle of
/// <paramref name="OriginTime"/>. The move that breaks the level started there.
/// </summary>
public record StructureTurn(decimal Level, decimal Origin, CandleTime OriginTime);
