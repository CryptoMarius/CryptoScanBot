using CryptoScanner.Core.Model;

namespace CryptoScanner.Core.Context;

/// <summary>
/// What the candle store holds of one coin for a period, see <see cref="CandleDatabase.ReadCoverage"/>.
/// </summary>
/// <param name="FirstCandle">The first 1m candle in the store, also when it lies before the period.</param>
/// <param name="VolumeLimit">
/// A value the rolling 24 hour quote volume cannot have exceeded anywhere in the period. An upper limit,
/// not the highest volume itself: good for ruling a coin out, not for saying that it was liquid.
/// </param>
public readonly record struct CandleCoverage(CandleTime FirstCandle, double VolumeLimit);
