using System.Text.Json;

using CryptoScanner.Core.Model;

namespace CryptoScanner.Core.Context;

/// <summary>
/// Reads the positions of one coin back from a position digest (<see cref="CryptoEmulatorRun.PositionDigestJson"/>),
/// for the chart of an emulator run: the Position table only ever held the latest run, and since
/// 11-12-2026 not even that (14-12-2026). The columns are looked up by name, so a digest with fewer
/// columns (an older run) still reads; what it does not have stays null.
/// </summary>
public static class PositionDigestReader
{
    /// <summary>One filled entry or DCA order.</summary>
    public readonly record struct Fill(DateTime FilledAt, decimal Price, decimal Quote);


    /// <summary>One position of the digest.</summary>
    public sealed class Entry
    {
        /// <summary>The place in the digest, 1-based: the digest keeps no position id.</summary>
        public int Number { get; init; }
        public int SymbolId { get; init; }
        public int Side { get; init; }
        public int Status { get; init; }
        public string? Strategy { get; init; }
        public int? IntervalId { get; init; }
        public DateTime CreateTime { get; init; }
        public DateTime? CloseTime { get; init; }
        public int PartCount { get; init; }
        public decimal? Profit { get; init; }
        public decimal? Invested { get; init; }
        public decimal? SignalPrice { get; init; }
        public decimal? SlPercentage { get; init; }
        public decimal? ExitPrice { get; init; }
        public decimal? TakeProfitPrice { get; init; }
        public decimal? StopPrice { get; init; }
        public List<Fill> Fills { get; init; } = [];
    }


    /// <summary>
    /// The positions of <paramref name="symbolId"/> whose lifetime overlaps [<paramref name="from"/>,
    /// <paramref name="to"/>], in the order of the digest. Empty when the digest is empty or unreadable.
    /// </summary>
    public static List<Entry> ForSymbol(string? storedDigest, int symbolId, DateTime from, DateTime to)
    {
        List<Entry> result = [];
        string? json = PositionDigest.Unpack(storedDigest);
        if (string.IsNullOrEmpty(json))
            return result;

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (!root.TryGetProperty("cols", out JsonElement cols) || !root.TryGetProperty("rows", out JsonElement rows))
            return result;
        List<string> columns = [.. cols.EnumerateArray().Select(c => c.GetString() ?? "")];
        int Column(string name) => columns.IndexOf(name);
        int sym = Column("sym"), side = Column("side"), open = Column("open"), close = Column("close"),
            profit = Column("profit"), invested = Column("invested"), dca = Column("dca"), status = Column("status"),
            strat = Column("strat"), iv = Column("iv"), price = Column("price"), sl = Column("sl"),
            exit = Column("exit"), tp = Column("tp"), stop = Column("stop"), fills = Column("fills");
        if (sym < 0 || open < 0)
            return result;

        static bool Has(JsonElement row, int index) =>
            index >= 0 && index < row.GetArrayLength() && row[index].ValueKind != JsonValueKind.Null;
        static decimal? Decimal(JsonElement row, int index) =>
            Has(row, index) && row[index].ValueKind == JsonValueKind.Number ? row[index].GetDecimal() : null;
        //static DateTime Moment(long minutes) => DateTime.SpecifyKind(CandleTime.Epoch.AddMinutes(minutes), DateTimeKind.Unspecified);
        // UTC (14-12-2026): with Unspecified the chart (CandleTime.FromDateTime -> ToUniversalTime) took the
        // moment for local time, and every position from a digest stood an hour too early in winter.
        static DateTime Moment(long minutes) => DateTime.SpecifyKind(CandleTime.Epoch.AddMinutes(minutes), DateTimeKind.Utc);

        int number = 0;
        foreach (JsonElement row in rows.EnumerateArray())
        {
            number++;
            if (!Has(row, sym) || row[sym].GetInt32() != symbolId || !Has(row, open))
                continue;
            DateTime createTime = Moment(row[open].GetInt64());
            DateTime? closeTime = Has(row, close) ? Moment(row[close].GetInt64()) : null;
            if (createTime > to || (closeTime != null && closeTime < from))
                continue;

            List<Fill> fillList = [];
            if (Has(row, fills) && row[fills].ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement fill in row[fills].EnumerateArray())
                {
                    if (fill.ValueKind == JsonValueKind.Array && fill.GetArrayLength() >= 3
                        && fill[0].ValueKind == JsonValueKind.Number && fill[1].ValueKind == JsonValueKind.Number)
                    {
                        decimal quote = fill[2].ValueKind == JsonValueKind.Number ? fill[2].GetDecimal() : 0m;
                        fillList.Add(new Fill(Moment(fill[0].GetInt64()), fill[1].GetDecimal(), quote));
                    }
                }
            }

            result.Add(new Entry
            {
                Number = number,
                SymbolId = symbolId,
                Side = Has(row, side) ? row[side].GetInt32() : 0,
                Status = Has(row, status) ? row[status].GetInt32() : 0,
                Strategy = Has(row, strat) ? row[strat].GetString() : null,
                IntervalId = Has(row, iv) ? row[iv].GetInt32() : null,
                CreateTime = createTime,
                CloseTime = closeTime,
                PartCount = Has(row, dca) ? row[dca].GetInt32() : 0,
                Profit = Decimal(row, profit),
                Invested = Decimal(row, invested),
                SignalPrice = Decimal(row, price),
                SlPercentage = Decimal(row, sl),
                ExitPrice = Decimal(row, exit),
                TakeProfitPrice = Decimal(row, tp),
                StopPrice = Decimal(row, stop),
                Fills = fillList,
            });
        }
        return result;
    }
}
