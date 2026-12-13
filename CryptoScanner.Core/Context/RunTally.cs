using System.Text;
using System.Text.Json;

using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

namespace CryptoScanner.Core.Context;

/// <summary>
/// The totals of the CLOSED positions of an emulator run, kept up while the run goes (12-12-2026):
/// every position adds itself once, at the moment it has closed and left the position list (RunStore),
/// and is then gone from memory. At the end of the run only the positions still open are added on top
/// (<see cref="Totals"/>), so the end of a run is no longer a recount of every position.
/// <para>
/// What is kept per position is only what cannot be summed on the spot:
/// <list type="bullet">
/// <item>its row of the position digest, as JSON text;</item>
/// <item>its open and close moment with the money in it, for the peak capital (the peak needs the
/// events in time order, and a position opened long ago can close after many others);</item>
/// <item>its filled entries and DCA's, for the capital use (time in the market merges the spans).</item>
/// </list>
/// The rules are the ones of the SQL queries on the Position table that were used until 11-12-2026;
/// RunStatisticsEquivalenceTests keeps those queries and checks both give the same.
/// </para>
/// </summary>
public sealed class RunTally
{
    private const int TimeoutStatus = (int)CryptoPositionStatus.Timeout;
    private const int CancelledStatus = (int)CryptoPositionStatus.Cancelled;
    private const int ExpiredStatus = (int)CryptoPositionStatus.Expired;
    private const int LongSide = (int)CryptoTradeSide.Long;

    /// <summary>A moment the money in trades changes: the open (+) and the close (-) of a traded position.</summary>
    public readonly record struct PeakEvent(DateTime At, decimal Amount, int One);

    /// <summary>A filled entry or DCA of a closed position: from its fill until the position closed.</summary>
    public readonly record struct CapitalPiece(DateTime From, DateTime Until, decimal Quote);

    // Every closed position
    public int Count { get; private set; }
    public int Timeout { get; private set; }
    public int Cancelled { get; private set; }
    public int Expired { get; private set; }
    public int Won { get; private set; }
    public int Lost { get; private set; }
    public decimal Profit { get; private set; }
    public decimal Invested { get; private set; }

    // The traded ones (RunPosition.IsTraded)
    public int TradedLong { get; private set; }
    public int TradedShort { get; private set; }
    public decimal ProfitLong { get; private set; }
    public decimal ProfitShort { get; private set; }
    public int WinCount { get; private set; }
    public decimal WinSum { get; private set; }
    public int LossCount { get; private set; }
    public decimal LossSum { get; private set; }
    public int DurationCount { get; private set; }
    public double DurationSum { get; private set; }
    public double DurationMin { get; private set; } = double.MaxValue;
    public double DurationMax { get; private set; } = double.MinValue;

    // Not readonly: Copy gives a copy its own
    private SortedDictionary<int, CryptoDcaBucket> dca = [];
    private List<PeakEvent> peakEvents = [];
    private List<CapitalPiece> capitalPieces = [];
    private List<(int Id, string Row)> digestRows = [];
    private List<Trader.CapitalCheck.Position> capitalCheck = [];
    // The rows of the closed positions of the period before an extension, in the order they were
    // stored (an extended run starts from the digest on its run row, which has no Id column)
    private List<string> earlierRows = [];


    /// <summary>The DCA breakdown so far, per number of filled parts.</summary>
    public IReadOnlyCollection<CryptoDcaBucket> DcaBuckets => dca.Values;

    /// <summary>The open and close moments of the traded positions so far.</summary>
    public IReadOnlyList<PeakEvent> PeakEvents => peakEvents;

    /// <summary>The filled entries and DCA's of the closed positions so far.</summary>
    public IReadOnlyList<CapitalPiece> CapitalPieces => capitalPieces;


    /// <summary>
    /// The positions for the check that no quote coin went over its capital (CapitalCheck): the closed
    /// ones with money in them, with those of <paramref name="open"/>.
    /// </summary>
    public IEnumerable<Trader.CapitalCheck.Position> CapitalCheckPositions(IReadOnlyList<RunPosition> open) =>
        capitalCheck.Concat(open.Where(p => p.Invested > 0 && p.Quote != null).Select(CheckPosition));


    private static Trader.CapitalCheck.Position CheckPosition(RunPosition p) =>
        new(p.Quote!, p.CreateTime, p.CloseTime, p.Invested!.Value, p.Profit ?? 0m);


    /// <summary>Count one closed position. An open one is refused: it belongs in <see cref="Totals"/>.</summary>
    public void Add(RunPosition position)
    {
        if (position.CloseTime == null)
            throw new ArgumentException($"Position {position.Id} is still open", nameof(position));

        Count++;
        if (position.Status == TimeoutStatus)
            Timeout++;
        else if (position.Status == CancelledStatus)
            Cancelled++;
        else
        {
            // Expired is a real trade (closed at market at the end of its duration), so it is won or lost
            if (position.Status == ExpiredStatus)
                Expired++;
            if (position.Profit > 0)
                Won++;
            else
                Lost++;
        }
        Profit += position.Profit ?? 0;
        Invested += position.Invested ?? 0;

        if (position.IsTraded)
        {
            decimal profit = position.Profit ?? 0;
            if (position.Side == LongSide)
            {
                TradedLong++;
                ProfitLong += profit;
            }
            else
            {
                TradedShort++;
                ProfitShort += profit;
            }

            if (position.Profit > 0)
            {
                WinCount++;
                WinSum += position.Profit.Value;
            }
            else if (position.Profit != null)
            {
                LossCount++;
                LossSum += position.Profit.Value;
            }

            double seconds = (position.CloseTime.Value - position.CreateTime).TotalSeconds;
            DurationCount++;
            DurationSum += seconds;
            if (seconds < DurationMin)
                DurationMin = seconds;
            if (seconds > DurationMax)
                DurationMax = seconds;

            if (!dca.TryGetValue(position.PartCount, out CryptoDcaBucket? bucket))
                dca[position.PartCount] = bucket = new CryptoDcaBucket { Parts = position.PartCount };
            bucket.Count++;
            if (position.Profit > 0)
                bucket.Won++;
            bucket.Profit += profit;
            bucket.Invested += position.Invested ?? 0;

            peakEvents.Add(new PeakEvent(position.CreateTime, position.Invested!.Value, 1));
            peakEvents.Add(new PeakEvent(position.CloseTime.Value, -position.Invested!.Value, -1));
        }

        foreach (RunPosition.RunFill fill in position.Fills)
            capitalPieces.Add(new CapitalPiece(fill.FilledAt, position.CloseTime.Value, fill.Quote));

        if (position.Invested > 0 && position.Quote != null)
            capitalCheck.Add(CheckPosition(position));

        digestRows.Add((position.Id, JsonSerializer.Serialize(PositionDigest.Row(position))));
    }


    /// <summary>
    /// The digest of the run: the rows of the closed positions with those of <paramref name="open"/>,
    /// in Id order, as PositionDigest.Build writes it; null when there are no positions at all.
    /// </summary>
    public string? Digest(IReadOnlyList<RunPosition> open)
    {
        if (digestRows.Count == 0 && open.Count == 0 && earlierRows.Count == 0)
            return null;

        List<(int Id, string Row)> rows = [.. digestRows];
        foreach (RunPosition position in open)
            rows.Add((position.Id, JsonSerializer.Serialize(PositionDigest.Row(position))));
        rows.Sort((a, b) => a.Id.CompareTo(b.Id));
        // The period before an extension first, as it was stored
        if (earlierRows.Count > 0)
            rows.InsertRange(0, earlierRows.Select(row => (0, row)));

        // The same text as serializing the whole object at once: the header with an empty row list,
        // and the rows put in between its brackets
        string empty = JsonSerializer.Serialize(new
        {
            v = CryptoPositionDigest.CurrentVersion,
            cols = CryptoPositionDigest.Columns,
            rows = Array.Empty<object>(),
        });
        StringBuilder text = new(empty.Length + rows.Sum(r => r.Row.Length + 1));
        text.Append(empty, 0, empty.Length - 2);
        for (int i = 0; i < rows.Count; i++)
        {
            if (i > 0)
                text.Append(',');
            text.Append(rows[i].Row);
        }
        text.Append("]}");
        return text.ToString();
    }


    /// <summary>
    /// Peak capital and the peak number of simultaneously open positions over the traded positions:
    /// a running total over the open and close moments in time order. At an identical moment the
    /// closes go first (ordered on the amount, the negative ones in front), so a position that frees
    /// its money in the same minute another one takes it does not stack. (0, 0) without any.
    /// </summary>
    public (decimal Money, int Positions) Peak()
    {
        if (peakEvents.Count == 0)
            return (0m, 0);

        decimal money = 0m, peakMoney = decimal.MinValue;
        int count = 0, peakCount = int.MinValue;
        foreach (PeakEvent e in peakEvents.OrderBy(e => e.At).ThenBy(e => e.Amount))
        {
            money += e.Amount;
            count += e.One;
            if (money > peakMoney)
                peakMoney = money;
            if (count > peakCount)
                peakCount = count;
        }
        return (peakMoney, peakCount);
    }


    /// <summary>
    /// The capital use over the period: the filled entries and DCA's of the closed positions, and those
    /// of <paramref name="open"/> counted until <paramref name="toDate"/>.
    /// </summary>
    public RunCapitalUse? CapitalUse(IReadOnlyList<RunPosition> open, DateTime fromDate, DateTime toDate, decimal? averageAccountValue)
    {
        List<RunCapitalUse.Piece> pieces = new(capitalPieces.Count);
        foreach (CapitalPiece piece in capitalPieces)
            pieces.Add(new RunCapitalUse.Piece(piece.From, piece.Until, RunPosition.ToDouble(piece.Quote)));
        foreach (RunPosition position in open)
        {
            foreach (RunPosition.RunFill fill in position.Fills)
                pieces.Add(new RunCapitalUse.Piece(fill.FilledAt, position.CloseTime ?? toDate, RunPosition.ToDouble(fill.Quote)));
        }
        return RunCapitalUse.Compute(pieces, fromDate, toDate, averageAccountValue, estimated: false);
    }


    /// <summary>
    /// This tally with <paramref name="others"/> on top: the closed ones among them counted on a copy
    /// (this tally stays as it is), the open ones handed back. Without closed ones, this tally itself.
    /// </summary>
    public (RunTally Closed, List<RunPosition> Open) With(IEnumerable<RunPosition> others)
    {
        List<RunPosition> list = [.. others];
        RunTally result = list.Any(p => p.CloseTime != null) ? Copy() : this;
        List<RunPosition> open = [];
        foreach (RunPosition position in list)
        {
            if (position.CloseTime == null)
                open.Add(position);
            else
                result.Add(position);
        }
        return (result, open);
    }


    private RunTally Copy()
    {
        RunTally copy = (RunTally)MemberwiseClone();
        // MemberwiseClone shares the lists and the buckets; the copy needs its own
        copy.dca = new SortedDictionary<int, CryptoDcaBucket>(dca.ToDictionary(kv => kv.Key, kv => new CryptoDcaBucket
        {
            Parts = kv.Value.Parts,
            Count = kv.Value.Count,
            Won = kv.Value.Won,
            Profit = kv.Value.Profit,
            Invested = kv.Value.Invested,
        }));
        copy.peakEvents = [.. peakEvents];
        copy.capitalPieces = [.. capitalPieces];
        copy.digestRows = [.. digestRows];
        copy.capitalCheck = [.. capitalCheck];
        copy.earlierRows = [.. earlierRows];
        return copy;
    }


    /// <summary>
    /// Everything of the tally but the rows of the digest, to continue it later (an extension of the
    /// run, or the run itself after a crash past a saved interim state). The digest rows are not in it:
    /// they are on the run row already, and storing them twice doubles the biggest column of the
    /// database. <see cref="FromState"/> takes them back from that digest.
    /// </summary>
    public sealed class State
    {
        public int Count { get; set; }
        public int Timeout { get; set; }
        public int Cancelled { get; set; }
        public int Expired { get; set; }
        public int Won { get; set; }
        public int Lost { get; set; }
        public decimal Profit { get; set; }
        public decimal Invested { get; set; }
        public int TradedLong { get; set; }
        public int TradedShort { get; set; }
        public decimal ProfitLong { get; set; }
        public decimal ProfitShort { get; set; }
        public int WinCount { get; set; }
        public decimal WinSum { get; set; }
        public int LossCount { get; set; }
        public decimal LossSum { get; set; }
        public int DurationCount { get; set; }
        public double DurationSum { get; set; }
        public double DurationMin { get; set; }
        public double DurationMax { get; set; }
        public List<CryptoDcaBucket> Dca { get; set; } = [];
        public List<PeakEvent> PeakEvents { get; set; } = [];
        public List<CapitalPiece> CapitalPieces { get; set; } = [];
        public List<Trader.CapitalCheck.Position> CapitalCheck { get; set; } = [];
        /// <summary>How many rows of the digest belong to the closed positions counted here.</summary>
        public int DigestRows { get; set; }
    }


    /// <summary>The tally without its digest rows (see <see cref="State"/>).</summary>
    public State ToState() => new()
    {
        Count = Count,
        Timeout = Timeout,
        Cancelled = Cancelled,
        Expired = Expired,
        Won = Won,
        Lost = Lost,
        Profit = Profit,
        Invested = Invested,
        TradedLong = TradedLong,
        TradedShort = TradedShort,
        ProfitLong = ProfitLong,
        ProfitShort = ProfitShort,
        WinCount = WinCount,
        WinSum = WinSum,
        LossCount = LossCount,
        LossSum = LossSum,
        DurationCount = DurationCount,
        DurationSum = DurationSum,
        DurationMin = DurationMin,
        DurationMax = DurationMax,
        Dca = dca.Values.Select(b => new CryptoDcaBucket { Parts = b.Parts, Count = b.Count, Won = b.Won, Profit = b.Profit, Invested = b.Invested }).ToList(),
        PeakEvents = [.. peakEvents],
        CapitalPieces = [.. capitalPieces],
        CapitalCheck = [.. capitalCheck],
        DigestRows = digestRows.Count + earlierRows.Count,
    };


    /// <summary>
    /// The tally back from <paramref name="state"/>, with <paramref name="rows"/> as the digest rows of
    /// its closed positions (taken from the digest on the run row; their number has to match).
    /// </summary>
    public static RunTally FromState(State state, IReadOnlyList<string> rows)
    {
        if (rows.Count != state.DigestRows)
            throw new InvalidOperationException(
                $"The digest on the run row has {rows.Count} closed position(s), the saved state counted {state.DigestRows}");

        RunTally tally = new()
        {
            Count = state.Count,
            Timeout = state.Timeout,
            Cancelled = state.Cancelled,
            Expired = state.Expired,
            Won = state.Won,
            Lost = state.Lost,
            Profit = state.Profit,
            Invested = state.Invested,
            TradedLong = state.TradedLong,
            TradedShort = state.TradedShort,
            ProfitLong = state.ProfitLong,
            ProfitShort = state.ProfitShort,
            WinCount = state.WinCount,
            WinSum = state.WinSum,
            LossCount = state.LossCount,
            LossSum = state.LossSum,
            DurationCount = state.DurationCount,
            DurationSum = state.DurationSum,
            DurationMin = state.DurationMin,
            DurationMax = state.DurationMax,
        };
        foreach (CryptoDcaBucket bucket in state.Dca)
            tally.dca[bucket.Parts] = new CryptoDcaBucket { Parts = bucket.Parts, Count = bucket.Count, Won = bucket.Won, Profit = bucket.Profit, Invested = bucket.Invested };
        tally.peakEvents = [.. state.PeakEvents];
        tally.capitalPieces = [.. state.CapitalPieces];
        tally.capitalCheck = [.. state.CapitalCheck];
        tally.earlierRows = [.. rows];
        return tally;
    }


    /// <summary>
    /// The tally of a list of positions in one go (the runs whose positions are in the Position table):
    /// the closed ones counted, the open ones handed back.
    /// </summary>
    public static (RunTally Closed, List<RunPosition> Open) Of(IEnumerable<RunPosition> positions)
    {
        RunTally tally = new();
        List<RunPosition> open = [];
        foreach (RunPosition position in positions)
        {
            if (position.CloseTime == null)
                open.Add(position);
            else
                tally.Add(position);
        }
        return (tally, open);
    }
}
