using System.Globalization;

//using CryptoScanner.Analyzers.StobbBand;
//using CryptoScanner.Analyzers.StobbBand.Signal;
using CryptoScanner.Analyzers.Stobb;
using CryptoScanner.Analyzers.Stobb.Signal;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Exchange;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Signal;
using CryptoScanner.Core.Trader;

using Dapper.Contrib.Extensions;

namespace CryptoScanner.CoreTests.Scenario;

/// <summary>
/// Real stobb trades (band width without an upper limit, as stobb.band was until 09-12-2026) from start to finish, on the real candles of HyperLiquid Perpetual (2m),
/// instead of a whole emulator run: a take profit on MORPHOUSDC.PERP (08-12-2026) and a stop-loss
/// after the DCA on STRKUSDC.PERP (04-12-2026).
/// <para>
/// The candles come from a file next to this test (Scenario/Data), so the test does not depend on a
/// database. Everything after that is the real code:
/// <list type="bullet">
/// <item>the indicators through the indicator hub;</item>
/// <item>the stobb.band signal (IsSignal and the volume rule) and the levels the trading settings
/// put on it (CopyLevelsTo: stop-loss in band widths, take profit in the band);</item>
/// <item>the entry condition "increasing stoch" with the curve, asked on every 2m close the way
/// PositionMonitor asks it (GiveUp, AllowStepIn);</item>
/// <item>the position: the paper fills per minute, the DCA, take profit and stop-loss the trader
/// places itself after the entry, and the take profit that moves on every 2m close
/// (PositionMonitor.CheckStrategyTakeProfit).</item>
/// </list>
/// What is left out is the bookkeeping around a signal that does not change any price: the side
/// filters, slots and cooldowns of CreateOrExtendPositionAsync. The position is opened the way the
/// trader opens it, with a market entry at the close of the candle that let the signal in.
/// </para>
/// <para>
/// The MORPHO trade (times in UTC, an hour behind Dutch time): the 2m candle of 07:18 closes under the lower
/// band with %K 1.1 and %D 1.4 and a band width of 2.01%. %K then steps +1.1, +0.1, +1.7, +5.8, +11.0,
/// so the curve over 3 candles lets the signal in on the close of the 07:26 candle, at about 1.3208.
/// The price never comes back to the DCA and climbs past the SMA20: a take profit.
/// </para>
/// </summary>
[TestClass]
[DoNotParallelize]
public class StobbScenarioTests : TestBase
{
    public TestContext TestContext { get; set; } = null!;

    //private const string Strategy = "stobb.band";
    // stobb.band went into stobb on 09-12-2026: the same signal with BBMaxPercentage 0.
    private const string Strategy = "stobb";
    private const decimal EntryAmount = 100m;
    private const decimal StartCapital = 10_000m;
    private const decimal FeeRate = 0.1m;

    private const string MorphoFile = "MORPHOUSDC.PERP-2026-12-08.csv";
    private const string StrkFile = "STRKUSDC.PERP-2026-12-03.csv";
    private static readonly DateTime SignalCandle = new(2026, 12, 8, 7, 18, 0, DateTimeKind.Utc);

    // The candle file of the scenario that runs, and the price tick of its coin
    private string _file = MorphoFile;
    private decimal _tickSize = 0.0001m;
    // The take profit of the signal as the signal candle worked it out, before RecalculateEntry on the step-in candle
    private decimal? _signalCandleTp;
    private decimal? _signalCandleSafetyNet;

    private SettingsTrading _savedTrading = null!;
    private IClock _savedClock = null!;
    private ThreadCheckFinishedPosition? _savedThread;
    private CryptoQuoteData? _quoteData;
    private decimal _savedEntryAmount;
    private float _savedEntryPercentage;
    private float _savedRiskPercentage;
    // The risk per trade of the scenario, 0 = the fixed entry amount
    private float _riskPercentage;
    private CryptoScanner.Core.Model.CryptoExchange? _exchange;
    private decimal _savedTakerFee;
    private decimal _savedMakerFee;
    private CryptoTradingType _savedTradingType;
    private double _savedBBMaxPercentage;

    [TestInitialize]
    public void Setup()
    {
        InitTestSession();
        //RegisterAndEnablePlugin(new StobbBandPlugin());
        RegisterAndEnablePlugin(new StobbPlugin());
        _savedBBMaxPercentage = StobbPlugin.Settings.BBMaxPercentage;
        StobbPlugin.Settings.BBMaxPercentage = 0;
        _savedTrading = GlobalData.Settings.Trading;
        _savedClock = GlobalData.Clock;
        _savedThread = GlobalData.ThreadCheckPosition;
        GlobalData.Clock = new EmulatorClock();
        GlobalData.ThreadCheckPosition ??= new ThreadCheckFinishedPosition();
    }

    [TestCleanup]
    public void Cleanup()
    {
        GlobalData.Settings.Trading = _savedTrading;
        StobbPlugin.Settings.BBMaxPercentage = _savedBBMaxPercentage;
        GlobalData.Clock = _savedClock;
        GlobalData.ThreadCheckPosition = _savedThread;
        if (_quoteData != null)
        {
            _quoteData.EntryAmount = _savedEntryAmount;
            _quoteData.EntryPercentage = _savedEntryPercentage;
            _quoteData.RiskPercentage = _savedRiskPercentage;
        }
        if (_exchange != null)
        {
            _exchange.TakerFeeRate = _savedTakerFee;
            _exchange.MakerFeeRate = _savedMakerFee;
            _exchange.TradingType = _savedTradingType;
        }
    }


    /// <summary>
    /// The rules of stobb.band as trading settings (Regels stobb.band, 08-12-2026): a market entry, one
    /// DCA of 100 one band width under the break-even price, the stop-loss <paramref name="stopBandWidths"/>
    /// band widths under the break-even price after it, one take profit on the SMA20 (50% of the band)
    /// and at least 0.5%, the curve of %K over <paramref name="curveCandles"/> candles.
    /// </summary>
    private static SettingsTrading Rules(int curveCandles, decimal stopBandWidths, bool takeProfitMoving)
    {
        var trading = new SettingsTrading
        {
            Active = true,
            TradeVia = CryptoTradeVia.PaperTrade,
            EntryOrderType = CryptoOrderType.Market,
            EntryRemoveTime = 8,
            DcaUnit = CryptoLevelUnit.BandWidths,
            DcaList = [new CryptoDcaEntry { Percentage = 1m, Factor = 100m }],
            StopLossUnit = CryptoLevelUnit.BandWidths,
            StopLossPercentage = stopBandWidths,
            //StopLossLimitPercentage = 0m,
            TakeProfitUnit = CryptoTakeProfitUnit.BandLevel,
            TakeProfitBandPercentage = 50m,
            TakeProfitMinimumPercentage = 0.5m,
            TakeProfitMoving = takeProfitMoving,
            TpList = [new CryptoTpEntry { Percentage = 1m, Factor = 100m }],
            MoveSlToBreakEven = false,
            AddDustToTp = false,
            MaxPositionDurationDays = 0,
        };
        trading.EntryConditions.CheckIncreasingStoch = true;
        trading.EntryConditions.IncreasingStochCandles = curveCandles;
        trading.EntryConditions.IncreasingStochAccelerating = true;
        return trading;
    }


    // ── The candles ─────────────────────────────────────────────────────────

    // The candles of the file that have not closed yet, in time order. Handed to the symbol as the
    // replay reaches their close (AdvanceTo), the way the emulator does: the trader takes the last 1m
    // candle of the symbol as "now", so a candle from the future makes every order it places look as
    // if it was created later, and such an order never fills on the candles in between.
    private readonly List<(CryptoIntervalPeriod Period, uint Duration, CryptoCandle Candle)> _pending = [];

    /// <summary>
    /// Reads the candle file: everything that closed at or before <paramref name="until"/> goes into
    /// the candle lists of the symbol, the rest waits for <see cref="AdvanceTo"/>.
    /// </summary>
    private void LoadCandles(CryptoSymbol symbol, DateTime until)
    {
        _pending.Clear();
        foreach (string line in File.ReadLines(CandleFilePath(_file)))
        {
            if (line.Length == 0 || line[0] == '#')
                continue;
            string[] f = line.Split(';');
            CryptoIntervalPeriod period = f[0] == "1m" ? CryptoIntervalPeriod.interval1m : CryptoIntervalPeriod.interval2m;
            uint duration = f[0] == "1m" ? 1u : 2u;
            DateTime open = DateTime.SpecifyKind(DateTime.ParseExact(f[1], "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), DateTimeKind.Utc);
            var candle = new CryptoCandle
            {
                TickDecimals = (byte)_tickSize.Scale,
                OpenTime = CandleTime.FromDateTime(open),
                Open = decimal.Parse(f[2], CultureInfo.InvariantCulture),
                High = decimal.Parse(f[3], CultureInfo.InvariantCulture),
                Low = decimal.Parse(f[4], CultureInfo.InvariantCulture),
                Close = decimal.Parse(f[5], CultureInfo.InvariantCulture),
                Volume = decimal.Parse(f[6], CultureInfo.InvariantCulture),
            };
            _pending.Add((period, duration, candle));
        }
        _pending.Sort((x, y) => (x.Candle.OpenTime + x.Duration).CompareTo(y.Candle.OpenTime + y.Duration));
        AdvanceTo(symbol, until);
    }


    /// <summary>
    /// The candle file: a bare name is one of the files next to this test (Scenario/Data), a full path
    /// is used as it is.
    /// </summary>
    private static string CandleFilePath(string file)
        => Path.IsPathRooted(file) ? file : Path.Combine(AppContext.BaseDirectory, "Scenario", "Data", file);


    /// <summary>
    /// The price tick of the coin in the candle file: the most decimals any price in it has.
    /// </summary>
    private static decimal TickSizeOf(string file)
    {
        int decimals = 0;
        foreach (string line in File.ReadLines(CandleFilePath(file)))
        {
            if (line.Length == 0 || line[0] == '#')
                continue;
            string[] f = line.Split(';');
            for (int i = 2; i <= 5; i++)
            {
                int dot = f[i].IndexOf('.');
                if (dot >= 0)
                    decimals = Math.Max(decimals, f[i].Length - dot - 1);
            }
        }
        return 1m / (decimal)Math.Pow(10, decimals);
    }


    /// <summary>Hands the symbol every candle that has closed at <paramref name="time"/>.</summary>
    private void AdvanceTo(CryptoSymbol symbol, DateTime time)
    {
        CandleTime now = CandleTime.FromDateTime(time);
        int count = 0;
        while (count < _pending.Count && _pending[count].Candle.OpenTime + _pending[count].Duration <= now)
        {
            var (period, _, candle) = _pending[count];
            symbol.GetSymbolInterval(period).CandleList.TryAdd(candle.OpenTime, candle);
            if (period == CryptoIntervalPeriod.interval1m)
                symbol.LastPrice = candle.Close;
            count++;
        }
        _pending.RemoveRange(0, count);
    }


    /// <summary>The 2m candle at <paramref name="open"/> with its indicators, as the trader reads it.</summary>
    private static MyData Candle2m(CryptoSymbol symbol, DateTime open)
    {
        CryptoInterval interval = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval2m];
        var result = IndicatorEngine.CalculateIndicatorsForInterval(symbol, interval, CandleTime.FromDateTime(open), interval.IntervalPeriod);
        Assert.IsTrue(result.success, $"indicators of the 2m candle of {open:HH:mm}");
        return result.candle!;
    }


    private static SignalCreateBase Algorithm(CryptoSymbol symbol, MyData candle, CryptoTradeSide side)
    {
        CryptoInterval interval = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval2m];
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);
        if (side == CryptoTradeSide.Long)
            return new SignalStobbLong { Symbol = symbol, Interval = interval, SymbolInterval = symbolInterval, SignalSide = side, SignalStrategy = Strategy, CandleLast = candle };
        else
            return new SignalStobbShort { Symbol = symbol, Interval = interval, SymbolInterval = symbolInterval, SignalSide = side, SignalStrategy = Strategy, CandleLast = candle };
    }


    // ── The signal ──────────────────────────────────────────────────────────

    /// <summary>
    /// The signal of the candle at <paramref name="open"/> the way SignalCreate builds it (CreateSignal
    /// and PrepareAndSendSignalAsync): the strategy's rules, the common indicator values and the levels.
    /// Null when the strategy says no.
    /// </summary>
    private CryptoSignal? Signal(CryptoSymbol symbol, DateTime open, CryptoTradeSide side)
    {
        AdvanceTo(symbol, open.AddMinutes(2));
        MyData data = Candle2m(symbol, open);
        SignalCreateBase algorithm = Algorithm(symbol, data, side);
        if (!algorithm.IndicatorsOkay(data) || !algorithm.EntryConditionsBeforeSignal() || !algorithm.IsSignal()
            || !algorithm.EntryConditionsAfterSignal() || !algorithm.AdditionalChecks(data, out _))
            return null;

        CryptoInterval interval = algorithm.Interval;
        var signal = new CryptoSignal
        {
            Exchange = symbol.Exchange,
            ExchangeId = symbol.ExchangeId,
            Symbol = symbol,
            SymbolId = symbol.Id,
            Interval = interval,
            IntervalId = interval.Id,
            Candle = data.Candle,
            SignalPrice = data.Candle.Close,
            SignalStatus = CryptoSignalStatus.Run,
            Side = side,
            Strategy = Strategy,
            OpenDate = data.Candle.OpenTime.ToDateTime(),
            CloseDate = data.Candle.OpenTime.ToDateTime().AddMinutes(interval.Duration),
        };
        signal.AssignValues(data.CandleData!);
        algorithm.CopyLevelsTo(signal);
        TestContext.WriteLine($"signal {open:HH:mm} price {signal.SignalPrice} band width {signal.BollingerBandsPercentage:N2}% "
            + $"sl {signal.SlPercentage}% tp {signal.TpPercentage}% safety net {signal.TpSafetyNetPercentage}%");
        return signal;
    }


    /// <summary>
    /// Asks the signal on every 2m close from the signal candle on, as PositionMonitor does: GiveUp, then
    /// AllowStepIn, and RecalculateEntry on the candle that let it in. Returns the open time of that 2m candle, null when it expired.
    /// </summary>
    private DateTime? StepIn(CryptoSymbol symbol, CryptoSignal signal)
    {
        for (DateTime open = signal.OpenDate; open < signal.OpenDate.AddMinutes(40); open = open.AddMinutes(2))
        {
            AdvanceTo(symbol, open.AddMinutes(2));
            SignalCreateBase algorithm = Algorithm(symbol, Candle2m(symbol, open), signal.Side);
            if (algorithm.GiveUp(signal))
            {
                TestContext.WriteLine($"{open:HH:mm} give up: {algorithm.ExtraText}");
                return null;
            }
            if (algorithm.AllowStepIn(signal))
            {
                TestContext.WriteLine($"{open:HH:mm} step in");
                // As PositionMonitor does right after AllowStepIn
                algorithm.ExtraText = "";
                if (algorithm.RecalculateEntry(signal))
                    TestContext.WriteLine($"{open:HH:mm} entry worked out again{algorithm.ExtraText}");
                return open;
            }
            TestContext.WriteLine($"{open:HH:mm} waiting: {algorithm.ExtraText}");
        }
        return null;
    }


    // ── The position ────────────────────────────────────────────────────────

    /// <summary>
    /// A clean database and test symbol with the candles of <paramref name="file"/> up to
    /// <paramref name="until"/>, the price tick of that coin, the entry amount and the start capital.
    /// </summary>
    private (CryptoDatabase database, CryptoSymbol symbol) Environment(string file, DateTime until)
    {
        _file = file;
        _tickSize = TickSizeOf(file);
        CryptoDatabase database = new();
        database.Open();
        DeleteAllPositionRelatedStuff(database);
        GlobalData.ActiveExchange!.Data.PositionList.Clear();
        CryptoSymbol symbol = CreateTestSymbol(database);
        symbol.PriceTickSize = _tickSize;
        symbol.DeriveDecimalsFromTickSizes();
        // A perpetual like the exchange the candles come from (the fee always in the quote coin, also on
        // the buy that closes a short), and the fee the levels below are worked out with, whatever an
        // earlier test left on the exchange
        if (_exchange == null)
        {
            _exchange = symbol.Exchange!;
            _savedTakerFee = _exchange.TakerFeeRate;
            _savedMakerFee = _exchange.MakerFeeRate;
            _savedTradingType = _exchange.TradingType;
        }
        _exchange!.TradingType = CryptoTradingType.Perpetual;
        _exchange.TakerFeeRate = FeeRate;
        _exchange.MakerFeeRate = FeeRate;
        TestBase.ResetIndicatorState(symbol);
        LoadCandles(symbol, until);
        if (_quoteData == null)
        {
            _quoteData = symbol.QuoteData!;
            _savedEntryAmount = _quoteData.EntryAmount;
            _savedEntryPercentage = _quoteData.EntryPercentage;
            _savedRiskPercentage = _quoteData.RiskPercentage;
        }
        _quoteData.EntryAmount = EntryAmount;
        _quoteData.EntryPercentage = 0f;
        _quoteData.RiskPercentage = _riskPercentage;
        if (_riskPercentage > 0)
            GlobalData.Settings.Trading.UseAssetManagement = true;

        CryptoAsset assetQuote = new() { Name = symbol.Quote, Total = StartCapital, Free = StartCapital, Locked = 0 };
        GlobalData.ActiveExchange!.Data.AssetList.TryAdd(assetQuote.Name, assetQuote);
        assetQuote = GlobalData.ActiveExchange!.Data.AssetList[assetQuote.Name];
        assetQuote.Total = StartCapital;
        assetQuote.Free = StartCapital;
        assetQuote.Locked = 0;
        database.Connection.Insert(assetQuote);
        return (database, symbol);
    }


    /// <summary>
    /// Opens the position the way PositionMonitor.CreateOrExtendPositionAsync does at
    /// <paramref name="time"/> (the close of the candle that let the signal in): the position with
    /// the levels of the signal and an entry part at the last price. The trader itself then places
    /// the entry order (and, in the emulator, fills a market order on the spot) in the position check.
    /// </summary>
    private static async Task<CryptoPosition> OpenPosition(CryptoDatabase database, CryptoSymbol symbol, CryptoSignal signal, DateTime time)
    {
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(CryptoIntervalPeriod.interval2m);
        decimal price = symbol.LastPrice!.Value;

        CryptoPosition position = PositionTools.CreatePosition(symbol, Strategy, signal.Side, "Scenario", symbolInterval, time);
        PositionTools.AddSignalProperties(position, signal);
        position.PlannedEntryAmount = EntryAmount;
        database.Connection.Insert(position);
        PositionTools.AddPosition(position);
        PositionTools.ExtendPosition(database, position, CryptoPartPurpose.Entry, symbolInterval.Interval, Strategy, price, time);

        CryptoCandle last = symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m).CandleList[CandleTime.FromDateTime(time.AddMinutes(-1))];
        using (EmulatorClock.Scoped(time))
        {
            using PositionMonitor monitor = new(symbol, last, 1);
            await GlobalData.ThreadCheckPosition!.AddToQueue(position);
        }
        return position;
    }


    /// <summary>
    /// One minute of the trader for an open position, in the order of PrepareCandleAsync: on a 2m
    /// close the take profit that moves, then the fills of this minute and the position check after them.
    /// </summary>
    private async Task Minute(CryptoSymbol symbol, CryptoPosition position, DateTime open)
    {
        AdvanceTo(symbol, open.AddMinutes(1));
        CryptoCandle candle = symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m).CandleList[CandleTime.FromDateTime(open)];
        symbol.LastPrice = candle.Close;
        using (EmulatorClock.Scoped(open.AddMinutes(1)))
        {
            using PositionMonitor monitor = new(symbol, candle, 1);
            monitor.CheckStrategyTakeProfit(position);
            await monitor.ProcessOrdersAsync();
        }
    }


    private static List<CryptoPositionStep> Steps(CryptoPosition position, CryptoOrderSide side, Func<CryptoPositionStep, bool> which)
        => position.PartList.Values.SelectMany(p => p.StepList.Values).Where(s => s.Side == side && which(s)).ToList();


    private void Trace(CryptoPosition position, DateTime open)
    {
        string orders = string.Join(" ", position.PartList.Values.SelectMany(p => p.StepList.Values)
            .Where(s => s.Status == CryptoOrderStatus.New)
            .Select(s => $"{s.Side} {s.OrderType} {s.Price}" + (s.StopPrice.HasValue ? $" stop {s.StopPrice}" : "")));
        TestContext.WriteLine($"{open:HH:mm} {position.Status} qty {position.Quantity} be {position.BreakEvenPrice} tp% {position.TpPercentage} | {orders}");
    }


    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// The whole trade: the signal of the 2m candle at <paramref name="signalCandle"/> in
    /// <paramref name="file"/>, the wait for the curve, the entry and every minute after it until the
    /// position closes or <paramref name="minutes"/> have passed.
    /// </summary>
    private async Task<(CryptoSignal Signal, DateTime StepIn, CryptoPosition Position, CryptoPositionStep FirstExit, CryptoPositionStep FirstDca, DateTime? Closed)>
        Trade(string file, DateTime signalCandle, int curveCandles, bool takeProfitMoving, int minutes = 90,
            CryptoTradeSide side = CryptoTradeSide.Long, decimal minimumK = 0m, decimal maxDurationDays = 0m,
            decimal profitExitHours = 0m, decimal profitExitPercentage = 0.1m, List<CryptoTpEntry>? fixedTps = null)
    {
        GlobalData.Settings.Trading = Rules(curveCandles, stopBandWidths: 3m, takeProfitMoving);
        GlobalData.Settings.Trading.EntryConditions.IncreasingStochMinimumK = minimumK;
        GlobalData.Settings.Trading.MaxPositionDurationDays = maxDurationDays;
        GlobalData.Settings.Trading.ProfitExitAfterHours = profitExitHours;
        GlobalData.Settings.Trading.ProfitExitPercentage = profitExitPercentage;
        if (fixedTps != null)
        {
            GlobalData.Settings.Trading.TakeProfitUnit = CryptoTakeProfitUnit.Percentage;
            GlobalData.Settings.Trading.TpList = fixedTps;
        }
        // Up to the close of the candle before the signal; the rest arrives minute by minute
        var (database, symbol) = Environment(file, signalCandle.AddMinutes(-2));

        // The first signal of the series: the candle before it is none, so the trader has not acted yet
        Assert.IsNull(Signal(symbol, signalCandle.AddMinutes(-2), side), $"{signalCandle.AddMinutes(-2):HH:mm} is no signal");
        CryptoSignal? signal = Signal(symbol, signalCandle, side);
        Assert.IsNotNull(signal, $"{signalCandle:HH:mm} is a stobb signal");

        _signalCandleTp = signal.TpPercentage;
        _signalCandleSafetyNet = signal.TpSafetyNetPercentage;
        DateTime? stepIn = StepIn(symbol, signal);
        Assert.IsNotNull(stepIn, "the curve lets the signal in before it expires");

        DateTime entryTime = stepIn.Value.AddMinutes(2);
        CryptoPosition position = await OpenPosition(database, symbol, signal, entryTime);
        Trace(position, entryTime.AddMinutes(-1));
        CryptoOrderSide entrySide = position.GetEntryOrderSide();
        CryptoOrderSide exitSide = entrySide == CryptoOrderSide.Buy ? CryptoOrderSide.Sell : CryptoOrderSide.Buy;
        CryptoPositionStep? firstExit = Steps(position, exitSide, s => s.Status == CryptoOrderStatus.New).FirstOrDefault();
        Assert.IsNotNull(firstExit, "the trader placed the exit order right after the entry filled");
        CryptoPositionStep? firstDca = Steps(position, entrySide, s => s.Status == CryptoOrderStatus.New).SingleOrDefault();
        Assert.IsNotNull(firstDca, "the trader placed the one DCA right after the entry filled");

        DateTime? closed = null;
        for (DateTime open = entryTime; open < entryTime.AddMinutes(minutes) && position.CloseTime == null; open = open.AddMinutes(1))
        {
            await Minute(symbol, position, open);
            Trace(position, open);
            if (position.CloseTime != null)
                closed = open;
        }
        return (signal, stepIn.Value, position, firstExit, firstDca, closed);
    }


    private static DateTime Utc(int hour, int minute) => new(2026, 12, 8, hour, minute, 0, DateTimeKind.Utc);

    /// <summary>
    /// A price on the tick grid of the coin, rounded the way the trader rounds it
    /// (Trading.PriceRounding, AgainstPosition by default: up for a long, down for a short).
    /// </summary>
    private decimal Tick(decimal price, CryptoTradeSide side = CryptoTradeSide.Long) => price.ClampPrice(side, 0m, 0m, _tickSize);


    /// <summary>
    /// The levels the signal candle put on the signal, worked out by hand from the close of the signal candle
    /// (<paramref name="price"/>), its band width and its SMA20. The take profit is the distance from the close to the SMA20; the stop-loss is the
    /// distance from the entry (1) to 3 band widths under the break-even price after one DCA of 100 one
    /// band width under the break-even price after the entry, the fee counted twice each time.
    /// </summary>
    private void AssertSignalLevels(CryptoSignal signal, decimal fee, decimal price, decimal bandWidth)
    {
        if (signal.Side == CryptoTradeSide.Short)
        {
            AssertShortSignalLevels(signal, fee, price, bandWidth);
            return;
        }
        decimal width = (decimal)signal.BollingerBandsPercentage!.Value;
        decimal sma = (decimal)signal.Sma20!.Value;
        decimal upper = (decimal)(signal.Sma20!.Value + signal.BollingerBandsDeviation!.Value);
        Assert.AreEqual(price, signal.SignalPrice);
        Assert.AreEqual(bandWidth, Math.Round(width, 2));

        decimal fees = 2m * fee / 100m;
        decimal dca = (1m + fees) * (1m - width / 100m);
        decimal average = 2m / (1m + 1m / dca);
        decimal stop = average * (1m + fees) * (1m - 3m * width / 100m);
        Assert.AreEqual(Math.Round((1m - stop) * 100m, 4), signal.SlPercentage, "stop-loss in % from the entry");

        Assert.AreEqual(Math.Round((sma / price - 1m) * 100m, 4), _signalCandleTp, "take profit on the SMA20");
        if (_signalCandleSafetyNet != null)
            Assert.AreEqual(Math.Round((upper / price - 1m) * 100m, 4), _signalCandleSafetyNet, "safety net on the upper band");
    }


    /// <summary>
    /// <see cref="AssertSignalLevels"/> mirrored: the DCA one band width above the break-even price
    /// after the entry, the stop-loss 3 band widths above the break-even price after the DCA, the take
    /// profit from the close down to the SMA20 and the safety net on the lower band.
    /// </summary>
    private void AssertShortSignalLevels(CryptoSignal signal, decimal fee, decimal price, decimal bandWidth)
    {
        decimal width = (decimal)signal.BollingerBandsPercentage!.Value;
        decimal sma = (decimal)signal.Sma20!.Value;
        decimal lower = (decimal)(signal.Sma20!.Value - signal.BollingerBandsDeviation!.Value);
        Assert.AreEqual(price, signal.SignalPrice);
        Assert.AreEqual(bandWidth, Math.Round(width, 2));

        decimal fees = 2m * fee / 100m;
        decimal dca = (1m - fees) * (1m + width / 100m);
        decimal average = 2m / (1m + 1m / dca);
        decimal stop = average * (1m - fees) * (1m + 3m * width / 100m);
        // Within the last of the four decimals the percentage is rounded to
        Assert.IsTrue(Math.Abs((stop - 1m) * 100m - signal.SlPercentage!.Value) <= 0.0001m, $"stop-loss {signal.SlPercentage}% from the entry");

        Assert.AreEqual(Math.Round((1m - sma / price) * 100m, 4), _signalCandleTp, "take profit on the SMA20");
        if (_signalCandleSafetyNet != null)
            Assert.AreEqual(Math.Round((1m - lower / price) * 100m, 4), _signalCandleSafetyNet, "safety net on the lower band");
    }


    /// <summary>
    /// The take profit after RecalculateEntry: the step-in waited for a later candle, so the trader works
    /// it out again on the band of that candle and from its close (the price the entry is placed on),
    /// never closer than the minimum of 0.5%. The safety net of a moving take profit likewise.
    /// </summary>
    private static void AssertTakeProfitOnStepInCandle(CryptoSignal signal, CryptoPosition position, DateTime stepIn)
    {
        CryptoSymbolInterval symbolInterval = position.Symbol.GetSymbolInterval(CryptoIntervalPeriod.interval2m);
        CandleTime open = CandleTime.FromDateTime(stepIn);
        decimal price = symbolInterval.CandleList[open].Close;
        CryptoData data = symbolInterval.Data[open];
        decimal sma = (decimal)data.Sma20!.Value;
        decimal deviation = (decimal)data.BollingerBandsDeviation!.Value;
        bool isLong = signal.Side == CryptoTradeSide.Long;
        decimal distance = isLong ? (sma / price - 1m) * 100m : (1m - sma / price) * 100m;
        Assert.AreEqual(Math.Round(Math.Max(0.5m, distance), 4), signal.TpPercentage, "take profit on the SMA20 of the step-in candle");
        if (signal.TpSafetyNetPercentage != null)
        {
            decimal net = isLong ? ((sma + deviation) / price - 1m) * 100m : (1m - (sma - deviation) / price) * 100m;
            Assert.AreEqual(Math.Round(Math.Max(0.5m, net), 4), signal.TpSafetyNetPercentage, "safety net on the opposite band of the step-in candle");
        }
    }


    /// <summary>
    /// The orders the trader placed after the entry: the DCA one band width under the break-even price,
    /// the stop at the signal's distance from the entry, the take profit from the break-even price.
    /// </summary>
    private void AssertOrdersAfterEntry(CryptoSignal signal, CryptoPosition position, CryptoPositionStep exit,
        CryptoPositionStep dca, decimal entry, decimal fee)
    {
        decimal width = (decimal)signal.BollingerBandsPercentage!.Value;
        // +1 for a long, -1 for a short: the direction the position wants the price to go
        decimal way = signal.Side == CryptoTradeSide.Long ? 1m : -1m;
        decimal breakEven = entry * (1m + way * 2m * fee / 100m);

        // The first fill on the entry side; a DCA may have filled after it by the time this is asked
        CryptoPositionStep entryStep = Steps(position, position.GetEntryOrderSide(), s => s.Status.IsFilled()).OrderBy(s => s.CloseTime).First();
        Assert.AreEqual(entry, entryStep.AveragePrice, "market entry at the close of the last 1m candle");

        Assert.AreEqual(Tick(breakEven * (1m - way * width / 100m), signal.Side), dca.Price, "DCA one band width beyond the break-even price");
        Assert.AreEqual(Tick(entry * (1m - way * signal.SlPercentage!.Value / 100m), signal.Side), exit.StopPrice, "stop-loss");
        // A short's target is break-even / (1 + p), the way Altrady places it (PricePlacement.TakeProfit)
        decimal takeProfit = signal.Side == CryptoTradeSide.Long
            ? breakEven * (1m + signal.TpPercentage!.Value / 100m)
            : breakEven / (1m + signal.TpPercentage!.Value / 100m);
        Assert.AreEqual(Tick(takeProfit, signal.Side), exit.Price, "take profit from the break-even price");
    }


    /// <summary>
    /// The MORPHO trade of 08-12-2026 (07:16 is no signal: not under the band).
    /// </summary>
    private Task<(CryptoSignal Signal, DateTime StepIn, CryptoPosition Position, CryptoPositionStep FirstExit, CryptoPositionStep FirstDca, DateTime? Closed)>
        Morpho(int curveCandles, bool takeProfitMoving)
        => Trade(MorphoFile, SignalCandle, curveCandles, takeProfitMoving);


    /// <summary>
    /// Curve over 3 candles, take profit moving. In at 07:28 at 1.3208. On the first 2m close the SMA20
    /// (1.3272) lies closer than 0.5% to the break-even price, so the take profit drops to the minimum,
    /// 1.3301; the 07:37 candle reaches 1.3314 and closes the position there.
    /// </summary>
    [TestMethod]
    public async Task CurveOverThreeCandles_MovingTakeProfit_ClosesAt0737()
    {
        var (signal, stepIn, position, firstExit, firstDca, closed) = await Morpho(curveCandles: 3, takeProfitMoving: true);
        decimal fee = position.Symbol.Exchange!.TakerFeeRate;

        AssertSignalLevels(signal, fee, 1.3169m, 2.01m);
        Assert.IsNotNull(signal.TpSafetyNetPercentage, "a moving take profit sends Altrady the opposite band");
        Assert.AreEqual(Utc(7, 26), stepIn, "the curve over 3 candles (+0.04, +1.7, +5.8) lets it in on the 07:26 candle");
        AssertTakeProfitOnStepInCandle(signal, position, stepIn);
        AssertOrdersAfterEntry(signal, position, firstExit, firstDca, 1.3208m, fee);

        decimal breakEven = 1.3208m * (1m + 2m * fee / 100m);
        CryptoPositionStep takeProfit = Steps(position, CryptoOrderSide.Sell, s => s.Status.IsFilled()).Single();
        Assert.AreEqual(Tick(breakEven * 1.005m), takeProfit.AveragePrice, "filled on the minimum of 0.5% above the break-even price");
        Assert.AreEqual(Utc(7, 37), closed);
        Assert.AreEqual(CryptoPositionStatus.Ready, position.Status);
        Assert.AreEqual(0, Steps(position, CryptoOrderSide.Buy, s => s.Status.IsFilled()).Count - 1, "no DCA filled");
        Assert.IsTrue(position.Profit > 0, $"profit {position.Profit}");
    }


    /// <summary>
    /// The same trade with a fixed take profit. Until 08-12-2026 it stayed on the SMA20 distance of the
    /// signal candle (1.0969%, 1.3380 from the break-even price) and closed at 08:12. Since then the trader
    /// works it out again on the 07:26 candle that let it in: its SMA20 lies 0.5360% above the close of
    /// 1.3208, so the take profit is 1.3306 and does not move; the 07:37 candle reaches 1.3314 and closes it.
    /// </summary>
    [TestMethod]
    public async Task CurveOverThreeCandles_FixedTakeProfit_ClosesAt0737()
    {
        var (signal, stepIn, position, firstExit, firstDca, closed) = await Morpho(curveCandles: 3, takeProfitMoving: false);
        decimal fee = position.Symbol.Exchange!.TakerFeeRate;

        AssertSignalLevels(signal, fee, 1.3169m, 2.01m);
        Assert.IsNull(signal.TpSafetyNetPercentage, "no safety net without a moving take profit");
        Assert.AreEqual(Utc(7, 26), stepIn);
        AssertTakeProfitOnStepInCandle(signal, position, stepIn);
        AssertOrdersAfterEntry(signal, position, firstExit, firstDca, 1.3208m, fee);

        CryptoPositionStep takeProfit = Steps(position, CryptoOrderSide.Sell, s => s.Status.IsFilled()).Single();
        Assert.AreEqual(firstExit.Price, takeProfit.AveragePrice, "the take profit did not move");
        Assert.AreEqual(1.3306m, takeProfit.AveragePrice);
        Assert.AreEqual(Utc(7, 37), closed);
        Assert.AreEqual(CryptoPositionStatus.Ready, position.Status);
    }


    /// <summary>
    /// Curve over 2 candles: the steps +0.04 and +1.7 already bend upwards, so it enters one candle
    /// earlier, on the close of the 07:24 candle at 1.3181.
    /// </summary>
    [TestMethod]
    public async Task CurveOverTwoCandles_EntersOneCandleEarlier()
    {
        var (signal, stepIn, position, firstExit, firstDca, closed) = await Morpho(curveCandles: 2, takeProfitMoving: true);
        decimal fee = position.Symbol.Exchange!.TakerFeeRate;

        Assert.AreEqual(Utc(7, 24), stepIn);
        AssertTakeProfitOnStepInCandle(signal, position, stepIn);
        AssertOrdersAfterEntry(signal, position, firstExit, firstDca, 1.3181m, fee);
        Assert.IsNotNull(closed, "closed within the window");
        Assert.AreEqual(CryptoPositionStatus.Ready, position.Status);
        Assert.IsTrue(position.Profit > 0, $"profit {position.Profit}");
    }


    /// <summary>
    /// A losing long on STRKUSDC.PERP (HyperLiquid Perpetual, 04-12-2026), the stop-loss after the DCA.
    /// <para>
    /// The 2m candle of 21:22 closes under the lower band at 0.03239 with a band width of 2.87%: the
    /// stop-loss lies 9.6859% under the entry, the take profit 1.7274% above it. %K keeps falling for
    /// four candles; the curve over 3 candles lets it in on the 21:32 candle, at the 21:33 close of 0.03244.
    /// The price slides on: the 21:45 candle (low 0.03153) fills the DCA at 0.03158, the break-even price
    /// drops to 0.032068, the take profit that moves follows it (0.5% above it at least), but the price
    /// never gets back to it. The 22:47 candle falls to 0.02930, exactly the stop: 6249.18 sold at
    /// 0.0293 for 183.10 against 200 put in, minus 0.38 fee (0.1% on each of the three orders, in USDC
    /// as on a perpetual), is -17.28, 8.64% of the 200.
    /// </para>
    /// </summary>
    [TestMethod]
    public async Task Strk_StopLossAfterTheDca_ClosesAt2247()
    {
        var (signal, stepIn, position, firstExit, firstDca, closed) = await Trade(StrkFile,
            new DateTime(2026, 12, 4, 21, 22, 0, DateTimeKind.Utc), curveCandles: 3, takeProfitMoving: true, minutes: 180);
        decimal fee = position.Symbol.Exchange!.TakerFeeRate;
        decimal width = (decimal)signal.BollingerBandsPercentage!.Value;

        AssertSignalLevels(signal, fee, 0.03239m, 2.87m);
        Assert.AreEqual(new DateTime(2026, 12, 4, 21, 32, 0, DateTimeKind.Utc), stepIn);
        AssertTakeProfitOnStepInCandle(signal, position, stepIn);
        Assert.AreEqual(0.03158m, firstDca.Price);
        Assert.AreEqual(0.0293m, firstExit.StopPrice);

        List<CryptoPositionStep> buys = Steps(position, CryptoOrderSide.Buy, s => s.Status.IsFilled()).OrderBy(s => s.CloseTime).ToList();
        Assert.AreEqual(2, buys.Count, "the entry and the one DCA");
        Assert.AreEqual(0.03244m, buys[0].AveragePrice, "market entry at the close of the 21:33 candle");
        Assert.AreEqual(0.03158m, buys[1].AveragePrice, "the DCA on its own price");

        // The stop was set from the entry with the planned DCA; after the real DCA it still lies
        // 3 band widths under the break-even price, give or take the tick both prices were rounded to
        decimal quantity = buys.Sum(s => s.QuantityFilled);
        decimal breakEven = buys.Sum(s => s.QuantityFilled * s.AveragePrice) / quantity * (1m + 2m * fee / 100m);
        Assert.IsTrue(Math.Abs(breakEven * (1m - 3m * width / 100m) - firstExit.StopPrice!.Value) <= _tickSize,
            $"stop {firstExit.StopPrice} against 3 band widths under the break-even price {breakEven:N6}");

        CryptoPositionStep stop = Steps(position, CryptoOrderSide.Sell, s => s.Status.IsFilled()).Single();
        Assert.AreEqual(0.0293m, stop.AveragePrice, "filled on the stop price: the 22:47 candle reaches it exactly");
        Assert.AreEqual(new DateTime(2026, 12, 4, 22, 47, 0, DateTimeKind.Utc), closed);
        Assert.AreEqual(CryptoPositionStatus.Ready, position.Status);
        Assert.AreEqual(-17.28m, Math.Round(position.Profit, 2));
    }


    /// <summary>
    /// The same losing trades with the entry worked out from the risk per trade (RiskSizing): 0.5% of
    /// the account of 10.000 is 50, and that is what the position loses after its entry, its DCA and its
    /// stop-loss, fees included. With 1% the limit decides: the entry and the DCA together stay
    /// within 10% of the account, so the loss stays under the 100 that was allowed.
    /// </summary>
    [TestMethod]
    [DataRow(CryptoTradeSide.Long, 0.5f)]
    [DataRow(CryptoTradeSide.Short, 0.5f)]
    [DataRow(CryptoTradeSide.Long, 1f)]
    [DataRow(CryptoTradeSide.Short, 1f)]
    public async Task Strk_RiskPerTrade_LosesWhatWasAllowed(CryptoTradeSide side, float risk)
    {
        _riskPercentage = risk;
        DateTime signalCandle = side == CryptoTradeSide.Long
            ? new DateTime(2026, 12, 4, 21, 22, 0, DateTimeKind.Utc)
            : new DateTime(2026, 12, 4, 9, 10, 0, DateTimeKind.Utc);
        var (_, _, position, _, _, closed) = await Trade(StrkFile, signalCandle, curveCandles: 3, takeProfitMoving: true,
            minutes: 300, side: side);

        Assert.IsNotNull(closed, "closed on the stop-loss");
        List<CryptoPositionStep> fills = Steps(position, position.GetEntryOrderSide(), s => s.Status.IsFilled());
        Assert.AreEqual(2, fills.Count, "the entry and the one DCA");
        decimal invested = fills.Sum(s => s.QuantityFilled * s.AveragePrice);
        TestContext.WriteLine($"risk {risk}% entry {position.EntryAmount} invested {invested:N2} profit {position.Profit:N2}");

        if (risk == 0.5f)
            Assert.AreEqual(-50m, position.Profit, 0.5m, "0.5% of 10.000, give or take the ticks");
        else
        {
            Assert.AreEqual(1000m, invested, 1m, "10% of 10.000 for the entry and the DCA together");
            Assert.IsTrue(position.Profit < 0 && position.Profit > -100m, $"loss {position.Profit} under the 100 that was allowed");
        }
    }


    /// <summary>
    /// The same losing long with a maximum duration of 0.02 days (28.8 minutes): the position is
    /// created at 21:34, so from 22:02:48 on the exit is repriced to the market and the position
    /// leaves on the next minutes, long before the stop of 22:47. Closed because the deadline ran out,
    /// so the status is Expired, the special form of Ready (10-12-2026).
    /// </summary>
    [TestMethod]
    public async Task Strk_PastTheMaxDuration_ClosesAsExpired()
    {
        var (_, _, position, _, _, closed) = await Trade(StrkFile,
            new DateTime(2026, 12, 4, 21, 22, 0, DateTimeKind.Utc), curveCandles: 3, takeProfitMoving: true, minutes: 180,
            maxDurationDays: 0.02m);

        Assert.IsNotNull(closed, "closed within the window");
        DateTime deadline = position.CreateTime.AddDays(0.02);
        TestContext.WriteLine($"created {position.CreateTime:HH:mm:ss} deadline {deadline:HH:mm:ss} closed {closed:HH:mm} profit {position.Profit}");
        Assert.IsTrue(closed!.Value.AddMinutes(1) >= deadline, $"closed at {closed:HH:mm}, not before the deadline {deadline:HH:mm:ss}");
        Assert.IsTrue(closed.Value < new DateTime(2026, 12, 4, 22, 47, 0, DateTimeKind.Utc), "long before the stop-loss");
        Assert.AreEqual(CryptoPositionStatus.Expired, position.Status);
        Assert.IsTrue(position.Status.IsReady(), "Expired counts as a finished trade");
        Assert.AreEqual(0m, position.Quantity, "everything sold");
    }


    /// <summary>
    /// Trading.ProfitExitAfterHours on real candles: the minute the position leaves and the price it
    /// gets are worked out here from the candles alone - the first candle after the deadline that closes
    /// the percentage beyond the break-even price asks for the exit, and the order goes one tick through
    /// the last close every minute until a minute reaches it (on MORPHO the 07:32 candle does not: 1.3256
    /// against an order on 1.3260, so it fills a minute later on 1.3255).
    /// </summary>
    [TestMethod]
    [DataRow(MorphoFile, CryptoTradeSide.Long, 0.01, 0.1)]
    [DataRow(MorphoFile, CryptoTradeSide.Long, 0.05, 0.0)]
    [DataRow(StrkFile, CryptoTradeSide.Short, 0.01, 0.0)]
    public async Task ProfitExit_LeavesOnTheFirstCloseInProfitAfterTheDeadline(string file, CryptoTradeSide side, double hours, double percentage)
    {
        bool isLong = side == CryptoTradeSide.Long;
        decimal after = (decimal)hours;
        decimal pct = (decimal)percentage;
        DateTime signalCandle = file == MorphoFile ? SignalCandle : new(2026, 12, 4, 9, 10, 0, DateTimeKind.Utc);
        var (_, _, position, _, _, closed) = await Trade(file, signalCandle, curveCandles: 3, takeProfitMoving: false,
            minutes: 300, side: side, profitExitHours: after, profitExitPercentage: pct);
        Assert.IsNotNull(closed, "closed within the window");

        List<CryptoPositionStep> entries = Steps(position, position.GetEntryOrderSide(), s => s.Status.IsFilled()).ToList();
        decimal fee = position.Symbol.Exchange!.TakerFeeRate;
        decimal average = entries.Sum(s => s.QuantityFilled * s.AveragePrice) / entries.Sum(s => s.QuantityFilled);
        Assert.AreEqual(1, entries.Count, "no DCA in these trades, so one break-even price all along");
        decimal level = isLong ? average * (1m + 2m * fee / 100m) * (1m + pct / 100m) : average * (1m - 2m * fee / 100m) * (1m - pct / 100m);

        CryptoCandleList candles = position.Symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m).CandleList;
        DateTime deadline = position.CreateTime.AddHours(hours);
        DateTime asked = position.CreateTime;
        while (asked.AddMinutes(1) < deadline || (isLong ? candles[CandleTime.FromDateTime(asked)].Close < level : candles[CandleTime.FromDateTime(asked)].Close > level))
            asked = asked.AddMinutes(1);
        TestContext.WriteLine($"created {position.CreateTime:HH:mm} deadline {deadline:HH:mm:ss} level {level} asked {asked:HH:mm} closed {closed:HH:mm} profit {position.Profit}");
        DateTime fill = asked;
        decimal order;
        do
        {
            decimal close = candles[CandleTime.FromDateTime(fill)].Close;
            order = isLong ? close - _tickSize : close + _tickSize;
            fill = fill.AddMinutes(1);
        }
        while (isLong ? candles[CandleTime.FromDateTime(fill)].High < order : candles[CandleTime.FromDateTime(fill)].Low > order);
        Assert.AreEqual(fill, closed, "filled on the first minute that reaches the order");

        CryptoPositionStep exit = Steps(position, position.GetTakeProfitOrderSide(), s => s.Status.IsFilled()).Single();
        Assert.AreEqual(order, exit.AveragePrice, "one tick through the last close");
        Assert.AreEqual(entries.Sum(s => s.QuantityFilled), exit.QuantityFilled, "the whole position in one order");
        Assert.AreEqual(0m, position.Quantity, "everything sold");
        Assert.IsTrue(position.ExitRequested);
        Assert.AreEqual(CryptoPositionStatus.Ready, position.Status, "Ready, not Expired");
        Assert.IsFalse(ThreadCheckFinishedPosition.ClosedOnTakeProfit(position, closed!.Value.AddMinutes(1)), "Altrady gets the close signal");
        Assert.IsFalse(Steps(position, position.GetEntryOrderSide(), s => s.Status == CryptoOrderStatus.New).Count > 0, "the DCA is off the book");
    }


    /// <summary>
    /// The same trade of 03-12-2026 with its filled DCA and two take profits far away (8% and 16%): the
    /// 17:19 close of 0.0375 asks for the exit, measured from the break-even price after the DCA, and
    /// both take profits leave together for the whole quantity.
    /// </summary>
    [TestMethod]
    public async Task ProfitExit_AfterTheDcaWithTwoTakeProfits_ClosesEverything()
    {
        var (_, _, position, _, _, closed) = await Trade(StrkFile, new DateTime(2026, 12, 3, 16, 12, 0, DateTimeKind.Utc),
            curveCandles: 3, takeProfitMoving: false, minutes: 180, profitExitHours: 0.5m,
            fixedTps: [new CryptoTpEntry { Percentage = 8m, Factor = 50m }, new CryptoTpEntry { Percentage = 16m, Factor = 50m }]);

        List<CryptoPositionStep> exits = Steps(position, CryptoOrderSide.Sell, s => s.Status.IsFilled()).ToList();
        foreach (CryptoPositionStep exit in exits)
            TestContext.WriteLine($"exit {exit.AveragePrice} x {exit.QuantityFilled} at {exit.CloseTime:HH:mm}");
        Assert.IsNotNull(closed, "closed within the window");
        Assert.IsTrue(closed > new DateTime(2026, 12, 3, 17, 19, 0, DateTimeKind.Utc), "after the candle that asked for it");
        Assert.IsTrue(position.ExitRequested);
        List<CryptoPositionStep> buys = Steps(position, CryptoOrderSide.Buy, s => s.Status.IsFilled()).ToList();
        Assert.AreEqual(2, buys.Count, "the entry and the one DCA");
        Assert.AreEqual(2, exits.Count, "both take profits");
        Assert.AreEqual(buys.Sum(s => s.QuantityFilled), exits.Sum(s => s.QuantityFilled), "the whole position, not more");
        decimal average = buys.Sum(s => s.QuantityFilled * s.AveragePrice) / buys.Sum(s => s.QuantityFilled);
        Assert.IsTrue(exits.All(s => s.AveragePrice > average && s.AveragePrice < average * 1.08m), "before its own target");
        Assert.AreEqual(0m, position.Quantity);
        Assert.AreEqual(CryptoPositionStatus.Ready, position.Status);
        Assert.AreEqual(0, position.PartList.Values.SelectMany(p => p.StepList.Values).Count(s => s.Status == CryptoOrderStatus.New), "no order left behind");
    }


    /// <summary>
    /// The trade of 03-12-2026 stays under its break-even price until the 17:19 candle jumps from there
    /// through the take profit. That candle closes far beyond the level as well, but the take profit has
    /// filled by then: the position closes on its target and no exit was asked for, so Altrady gets no
    /// close signal either.
    /// </summary>
    [TestMethod]
    public async Task ProfitExit_ACandleThroughTheTakeProfit_ClosesOnTheTakeProfit()
    {
        var (_, _, position, _, _, closed) = await Trade(StrkFile, new DateTime(2026, 12, 3, 16, 12, 0, DateTimeKind.Utc),
            curveCandles: 3, takeProfitMoving: false, minutes: 180, profitExitHours: 0.5m);

        Assert.AreEqual(new DateTime(2026, 12, 3, 17, 19, 0, DateTimeKind.Utc), closed);
        CryptoPositionStep exit = Steps(position, CryptoOrderSide.Sell, s => s.Status.IsFilled()).Single();
        Assert.AreEqual(exit.Price, exit.AveragePrice, "filled on its own target");
        Assert.AreEqual(0.03678m, exit.AveragePrice);
        Assert.IsFalse(position.ExitRequested);
        Assert.IsTrue(ThreadCheckFinishedPosition.ClosedOnTakeProfit(position, closed!.Value.AddMinutes(1)));
    }


    /// <summary>
    /// A long on STRKUSDC.PERP (03-12-2026) where the DCA fills and the take profit still comes:
    /// signal 16:12 at 0.03688 with a wide band (6.02%), in on the 16:18 candle at 0.03661, the DCA
    /// fills at 0.03448, and the take profit that moves closes on 0.5% above the new break-even price.
    /// </summary>
    [TestMethod]
    public async Task Strk_DcaThenTakeProfit_ClosesAt1719()
    {
        var (signal, stepIn, position, firstExit, firstDca, closed) = await Trade(StrkFile,
            new DateTime(2026, 12, 3, 16, 12, 0, DateTimeKind.Utc), curveCandles: 3, takeProfitMoving: true, minutes: 180);
        decimal fee = position.Symbol.Exchange!.TakerFeeRate;

        AssertSignalLevels(signal, fee, 0.03688m, 6.02m);
        Assert.AreEqual(new DateTime(2026, 12, 3, 16, 18, 0, DateTimeKind.Utc), stepIn);
        AssertTakeProfitOnStepInCandle(signal, position, stepIn);
        AssertOrdersAfterEntry(signal, position, firstExit, firstDca, 0.03661m, fee);

        List<CryptoPositionStep> buys = Steps(position, CryptoOrderSide.Buy, s => s.Status.IsFilled()).OrderBy(s => s.CloseTime).ToList();
        Assert.AreEqual(2, buys.Count, "the entry and the one DCA");
        Assert.AreEqual(0.03448m, buys[1].AveragePrice, "the DCA on its own price");

        decimal quantity = buys.Sum(s => s.QuantityFilled);
        decimal breakEven = buys.Sum(s => s.QuantityFilled * s.AveragePrice) / quantity * (1m + 2m * fee / 100m);
        CryptoPositionStep takeProfit = Steps(position, CryptoOrderSide.Sell, s => s.Status.IsFilled()).Single();
        Assert.AreEqual(Tick(breakEven * 1.005m), takeProfit.AveragePrice, "0.5% above the break-even price after the DCA");
        Assert.AreEqual(new DateTime(2026, 12, 3, 17, 19, 0, DateTimeKind.Utc), closed);
        Assert.AreEqual(CryptoPositionStatus.Ready, position.Status);
        Assert.AreEqual(1.05m, Math.Round(position.Profit, 2));
    }


    /// <summary>
    /// The mirror image: a short on STRKUSDC.PERP (04-12-2026) that ends on the stop-loss after the DCA.
    /// Signal 09:10, the close 0.03138 above the upper band with a band width of 2.90%; in on the 09:22
    /// candle at 0.03172, the DCA above it fills at 0.03257, and the price keeps rising to the stop at 0.03487.
    /// </summary>
    [TestMethod]
    public async Task StrkShort_StopLossAfterTheDca_ClosesAt1242()
    {
        var (signal, stepIn, position, firstExit, firstDca, closed) = await Trade(StrkFile,
            new DateTime(2026, 12, 4, 9, 10, 0, DateTimeKind.Utc), curveCandles: 3, takeProfitMoving: true, minutes: 300,
            side: CryptoTradeSide.Short);
        decimal fee = position.Symbol.Exchange!.TakerFeeRate;

        AssertSignalLevels(signal, fee, 0.03138m, 2.90m);
        Assert.AreEqual(new DateTime(2026, 12, 4, 9, 22, 0, DateTimeKind.Utc), stepIn);
        AssertTakeProfitOnStepInCandle(signal, position, stepIn);
        AssertOrdersAfterEntry(signal, position, firstExit, firstDca, 0.03172m, fee);

        List<CryptoPositionStep> sells = Steps(position, CryptoOrderSide.Sell, s => s.Status.IsFilled()).OrderBy(s => s.CloseTime).ToList();
        Assert.AreEqual(2, sells.Count, "the entry and the one DCA");
        Assert.AreEqual(0.03257m, sells[1].AveragePrice, "the DCA on its own price");

        CryptoPositionStep stop = Steps(position, CryptoOrderSide.Buy, s => s.Status.IsFilled()).Single();
        Assert.AreEqual(firstExit.StopPrice, stop.AveragePrice, "bought back on the stop price");
        Assert.AreEqual(0.03487m, stop.AveragePrice);
        Assert.AreEqual(sells.Sum(s => s.QuantityFilled), stop.QuantityFilled, "bought back exactly what was sold, in one order");
        Assert.AreEqual(new DateTime(2026, 12, 4, 12, 42, 0, DateTimeKind.Utc), closed);
        Assert.AreEqual(CryptoPositionStatus.Ready, position.Status);
        Assert.AreEqual(-17.41m, Math.Round(position.Profit, 2));
    }


    /// <summary>
    /// Minimum %K of 20 on the MORPHO trade: the 07:26 candle bends up nicely but %K is only 9.8, so it
    /// waits; the 07:28 candle (%K 20.8, still a curve) lets it in, one candle later than without it.
    /// </summary>
    [TestMethod]
    public async Task MinimumK20_Morpho_StepsInOneCandleLater()
    {
        var (_, stepIn, position, _, _, closed) = await Trade(MorphoFile, SignalCandle, curveCandles: 3, takeProfitMoving: true,
            minimumK: 20m);
        Assert.AreEqual(Utc(7, 28), stepIn);
        Assert.IsNotNull(closed, "closed within the window");
        Assert.IsTrue(position.Profit > 0, $"profit {position.Profit}");
    }


    /// <summary>
    /// Minimum %K of 20 on the losing STRK long of 04-12-2026: %K bends up to 11.6 and 13.0 and then
    /// falls back, it never reaches 20 before the signal expires, so there is no position at all.
    /// </summary>
    [TestMethod]
    public void MinimumK20_StrkLoser_NeverStepsIn()
    {
        DateTime signalCandle = new(2026, 12, 4, 21, 22, 0, DateTimeKind.Utc);
        GlobalData.Settings.Trading = Rules(curveCandles: 3, stopBandWidths: 3m, takeProfitMoving: true);
        GlobalData.Settings.Trading.EntryConditions.IncreasingStochMinimumK = 20m;
        var (_, symbol) = Environment(StrkFile, signalCandle.AddMinutes(-2));
        CryptoSignal? signal = Signal(symbol, signalCandle, CryptoTradeSide.Long);
        Assert.IsNotNull(signal, "the signal itself is still there");
        Assert.IsNull(StepIn(symbol, signal), "%K stays under 20 until the signal expires");
    }
}
