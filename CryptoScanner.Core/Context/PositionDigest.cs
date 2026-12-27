using CryptoScanner.Core.Model;

using Dapper;

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace CryptoScanner.Core.Context;

/// <summary>
/// Builds <see cref="CryptoEmulatorRun.PositionDigestJson"/>: one line per position of a run, so
/// the analyses that need INDIVIDUAL positions survive the deletion of the Position table.
/// <para>
/// It lives in Core rather than in the emulator because two callers need it - the emulator writes
/// a digest at the end of every run, and the database migration backfills the runs that already
/// existed. Keeping one builder keeps one format.
/// </para>
/// </summary>
public static class PositionDigest
{
    //private const string SelectColumns =
    //    "select SymbolId, Side, CreateTime, CloseTime, Profit, Invested, PartCount, Status, " +
    //    "       Strategy, IntervalId, TrendPercentagePrimary, TrendPercentageSecondary, " +
    //    "       StochOscillator, StochSignal, Rsi, BollingerBandsPercentage, MacdHistogram, " +
    //    "       Barometer1h, Trend1h, EventText, PriceMinPerc, PriceMaxPerc, Funding " +
    //    "from position where EmulatorRunId = @id order by Id";
    // Since 26-11-2026 also the signal price, the stop-loss distance and the value of a position still
    // open at the end. That value is the per-position form of EmulatorDb.OpenPositionValueSql (keep
    // the two the same): what was taken back plus the remaining quantity at the price of the run's
    // last snapshot day, minus the money put in and the costs, the other way round for a short,
    // plus the funding. Without a snapshot (a migration backfill, a run cleared of its snapshots) the
    // join finds no price and the value stays null. The prices of the last day are grouped per coin
    // first, so a second snapshot row for the same coin can never put a position in the digest twice
    // (a correlated subquery per position did the same but took 5 seconds on 3.800 positions, this 0.02).
    // Since 11-12-2026 the rows come from RunPosition (memory or the Position table), so the query
    // below is no longer used; RunStatisticsEquivalenceTests keeps it as the reference.
    //private const string SelectColumns =
    //    "select q.*, " +
    //    "       case when q.CloseTime is null and CAST(q.Invested as REAL) > 0 and q.EndPrice is not null then " +
    //    "         (case when q.Side = @longSide " +
    //    "            then CAST(q.Returned as REAL) + CAST(q.Quantity as REAL) * q.EndPrice - CAST(q.Invested as REAL) - CAST(q.Commission as REAL) " +
    //    "            else CAST(q.Invested as REAL) - CAST(q.Returned as REAL) - CAST(q.Commission as REAL) - CAST(q.Quantity as REAL) * q.EndPrice " +
    //    "          end) + coalesce(CAST(q.Funding as REAL), 0) " +
    //    "       end as OpenPnl " +
    //    "from (" +
    //    "  select p.Id, p.SymbolId, p.Side, p.CreateTime, p.CloseTime, p.Profit, p.Invested, p.PartCount, p.Status, " +
    //    "         p.Strategy, p.IntervalId, p.TrendPercentagePrimary, p.TrendPercentageSecondary, " +
    //    "         p.StochOscillator, p.StochSignal, p.Rsi, p.BollingerBandsPercentage, p.MacdHistogram, " +
    //    "         p.Barometer1h, p.Trend1h, p.EventText, p.PriceMinPerc, p.PriceMaxPerc, p.Funding, " +
    //    "         p.SignalPrice, p.SlPercentage, p.Returned, p.Quantity, p.Commission, a.Price as EndPrice " +
    //    "  from position p " +
    //    "  left join symbol s on s.Id = p.SymbolId " +
    //    "  left join (select Name, max(CAST(Price as REAL)) as Price from AssetSnapshot " +
    //    "             where EmulatorRunId = @id " +
    //    "               and SnapshotDate = (select max(SnapshotDate) from AssetSnapshot where EmulatorRunId = @id) " +
    //    "             group by Name) a on a.Name = s.Base " +
    //    "  where p.EmulatorRunId = @id" +
    //    ") q order by q.Id";


    /// <summary>
    /// The digest of one run, or null when the run has no positions left. Null means "nothing to
    /// say", never "no positions were traded" - a caller must not overwrite an existing digest
    /// with it, which is why the emulator only computes a summary for runs that still have their
    /// positions (EmulatorDb.CanRecalculate).
    /// <para>
    /// EVERY position is included, not only the traded ones: a cancelled or timed-out entry is
    /// what a filter did or did not let through, and the counters on the run row cannot say which
    /// symbol or which moment that was.
    /// </para>
    /// </summary>
    public static string? Build(CryptoDatabase database, int runId) => Build(RunPosition.Load(database, runId));


    /// <summary>
    /// The digest of the positions of one run, in Id order (see <see cref="Build(CryptoDatabase, int)"/>);
    /// null when there are none.
    /// </summary>
    public static string? Build(IReadOnlyList<RunPosition> positions)
    {
        //var rows = database.Connection.Query<DigestRow>(SelectColumns, new { id = runId }).AsList();
        //var rows = database.Connection.Query<DigestRow>(SelectColumns,
        //    new { id = runId, longSide = (int)Enums.CryptoTradeSide.Long }).AsList();
        if (positions.Count == 0)
            return null;

        List<object?[]> values = new(positions.Count);
        foreach (RunPosition r in positions.OrderBy(p => p.Id))
            values.Add(Row(r));

        return JsonSerializer.Serialize(new
        {
            v = CryptoPositionDigest.CurrentVersion,
            cols = CryptoPositionDigest.Columns,
            rows = values,
        });
    }


    /// <summary>
    /// The row of one position in the digest (the columns of CryptoPositionDigest.Columns). Since
    /// 12-12-2026 the emulator makes it the moment a position has closed (RunTally), not at the end.
    /// </summary>
    public static object?[] Row(RunPosition r)
    {
        return
        [
            r.SymbolId, r.Side, Minutes(r.CreateTime), Minutes(r.CloseTime),
            //Number(r.Profit, 4), Number(r.Invested, 2), r.PartCount, r.Status,
            // No profit for a position still open: the stored value is its cash flow so far
            // (Returned - Invested for a long, about minus the stake; the other way round for a
            // short, about plus the stake), not a result (23-11-2026)
            r.CloseTime == null ? null : Number(r.Profit, 4), Number(r.Invested, 2), r.PartCount, r.Status,
            r.Strategy, r.IntervalId,
            Number(r.TrendPercentagePrimary, 3), Number(r.TrendPercentageSecondary, 3),
            Number(r.StochOscillator, 3), Number(r.StochSignal, 3), Number(r.Rsi, 3),
            Number(r.BollingerBandsPercentage, 3), Number(r.MacdHistogram, 6),
            Number(r.Barometer1h, 3), Number(r.Trend1h, 3),
            string.IsNullOrEmpty(r.EventText) ? null : r.EventText,
            Adverse(r.Side, r.PriceMinPerc, r.PriceMaxPerc),
            Number(r.Funding, 4) is double funding && funding != 0 ? funding : null,
            // Full precision for the price: a coin of 0.0000123 would round to nothing on a fixed
            // number of decimals.
            Number(r.SignalPrice, 12),
            Number(r.SlPercentage, 2),
            Number(r.OpenPnl, 4),
            // Since 14-12-2026, for the chart of an emulator run (CryptoPositionDigest.Columns)
            Number(r.ExitPrice, 12),
            Number(r.TakeProfitPrice, 12),
            Number(r.StopPrice, 12),
            Fills(r.Fills),
        ];
    }


    /// <summary>
    /// The filled entry and DCA orders as [minutes, price, quote], in time order (the memory and the
    /// table may hand them in another order); null without any.
    /// </summary>
    private static List<object?[]>? Fills(List<RunPosition.RunFill> fills)
    {
        if (fills.Count == 0)
            return null;
        return fills.OrderBy(f => f.FilledAt).ThenBy(f => f.Price).ThenBy(f => f.Quote)
            .Select(f => new object?[] { Minutes(f.FilledAt), Number(f.Price, 12), Number(f.Quote, 2) })
            .ToList();
    }


    /// <summary>
    /// The value at the end of the run of every position still open, by position id - the "openPnl"
    /// of the digest, for the Run positions window of the latest run, whose positions are still in
    /// the Position table. Same query as <see cref="Build"/>, so the window and the digest of an older
    /// run can never disagree. Empty when the run has no snapshots to take an end price from.
    /// </summary>
    public static Dictionary<int, decimal> OpenPnlByPosition(CryptoDatabase database, int runId)
    {
        Dictionary<int, decimal> result = [];
        foreach (RunPosition r in RunPosition.Load(database, runId))
        {
            if (r.OpenPnl is decimal openPnl)
                result[r.Id] = openPnl;
        }
        return result;
    }


    /// <summary>
    /// How far the price went against the position at its worst, in percent of the signal price,
    /// negative when it went against it: the lowest low for a long, the highest high (sign flipped)
    /// for a short. Null when the extremes were never measured.
    /// </summary>
    internal static double? Adverse(int side, double? priceMinPerc, double? priceMaxPerc)
    {
        double? perc = Number(side == (int)Enums.CryptoTradeSide.Long ? priceMinPerc : priceMaxPerc, 2);
        if (perc == null)
            return null;
        return side == (int)Enums.CryptoTradeSide.Long ? perc : -perc;
    }


    /// <summary>
    /// The marker in front of a compressed digest. A stored digest is either plain JSON (it starts
    /// with "{") or this prefix followed by the base64 of the gzipped JSON.
    /// </summary>
    public const string CompressedPrefix = "gz1:";


    /// <summary>
    /// The digest as it is stored on the run row: gzipped and base64-encoded behind
    /// <see cref="CompressedPrefix"/>. Since 04-10-2026 (database version 104): the digests were
    /// 556 MB of the 718 MB Session1 database, and the JSON of numbers compresses well. A value that
    /// is empty or already compressed is returned as it is.
    /// </summary>
    public static string? Pack(string? json)
    {
        if (string.IsNullOrEmpty(json) || json.StartsWith(CompressedPrefix, StringComparison.Ordinal))
            return json;

        using MemoryStream buffer = new();
        using (GZipStream zip = new(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            zip.Write(bytes, 0, bytes.Length);
        }
        return CompressedPrefix + Convert.ToBase64String(buffer.ToArray());
    }


    /// <summary>The digest as JSON again, whether it was stored compressed or not.</summary>
    public static string? Unpack(string? stored)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith(CompressedPrefix, StringComparison.Ordinal))
            return stored;

        byte[] packed = Convert.FromBase64String(stored[CompressedPrefix.Length..]);
        using MemoryStream source = new(packed);
        using GZipStream zip = new(source, CompressionMode.Decompress);
        using StreamReader reader = new(zip, Encoding.UTF8);
        return reader.ReadToEnd();
    }


    /// <summary>Minutes since CandleTime.Epoch, the unit the candle database already speaks.</summary>
    private static long? Minutes(DateTime? moment) =>
        moment == null ? null : (long)(moment.Value - CandleTime.Epoch).TotalMinutes;


    /// <summary>
    /// A measured value rounded for the digest; an absent one stays absent (null), it is not a zero -
    /// rounding it to 0 would put a symbol at RSI 0 in every analysis that reads the digest.
    /// </summary>
    private static double? Number(double? value, int decimals) =>
        value == null ? null : Math.Round(value.Value, decimals);


    /// <summary>
    /// A decimal through its invariant text, as the TEXT column of the table handed it over before
    /// (11-12-2026), so the digest of a run is the same to the last digit.
    /// </summary>
    private static double? Number(decimal? value, int decimals) =>
        value == null ? null : Math.Round(double.Parse(value.Value.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture), decimals);
}
