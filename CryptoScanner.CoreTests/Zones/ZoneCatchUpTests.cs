using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Signal;
using CryptoScanner.Core.Zones;
using CryptoScanner.Emulator.Engine;

using System.Reflection;

namespace CryptoScanner.CoreTests.Zones;

/// <summary>
/// The zones of a coin that was not analysed for a while (30-12-2026, <see cref="ZoneCatchUp"/>). The same
/// series twice through SignalPrepare, on the bundled ETHUSDT 1h candles: once hour after hour, once with a
/// quiet period in which the coin let go of its candles (CoinParticipation). After the first candle back
/// the zones have to be the ones of the coin that never stopped.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ZoneCatchUpTests : TestBase
{
    private const int RunId = 987654;
    private const int Window = 500;

    private readonly Dictionary<object, List<string>> savedLists = [];
    private readonly List<CryptoSymbol> created = [];
    private CryptoScanner.Core.Model.CryptoExchange exchange = null!;
    private CryptoInterval interval = null!;
    private IClock savedClock = null!;
    private bool savedMode;
    private int? savedRun;


    [TestInitialize]
    public void Setup()
    {
        InitTestSession();
        ZoneDlzTests.ConfigureSettingsForTest();
        GlobalData.ThreadSaveObjects ??= new ThreadSaveObjects();
        exchange = GlobalData.ActiveExchange!;
        CandleDatabase.InitializeSchema(exchange);
        interval = GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval1h];
        savedClock = GlobalData.Clock;
        savedMode = GlobalData.IsEmulatorMode;
        savedRun = GlobalData.CurrentEmulatorRunId;

        var signal = GlobalData.Settings.Signal;
        foreach (List<string> list in new[] { signal.ZonesDlz.IntervalList, signal.ZonesFvg.IntervalList, signal.ZonesSmc.IntervalList, signal.Long.Strategy, signal.Short.Strategy })
        {
            savedLists[list] = [.. list];
            list.Clear();
        }
        signal.ZonesDlz.IntervalList.Add("1h");
        signal.ZonesFvg.IntervalList.Add("1h");
        signal.ZonesSmc.IntervalList.Add("1h");
        // Prepared as the live scanner does, so no zone strategy has to be enabled
        GlobalData.IsEmulatorMode = false;
        SignalPrepare.Prepare();
        GlobalData.IsEmulatorMode = true;
        GlobalData.CurrentEmulatorRunId = RunId;
        GlobalData.Clock = new EmulatorClock();
    }


    [TestCleanup]
    public void Cleanup()
    {
        foreach (var (list, saved) in savedLists)
        {
            ((List<string>)list).Clear();
            ((List<string>)list).AddRange(saved);
        }
        savedLists.Clear();
        GlobalData.IsEmulatorMode = false;
        SignalPrepare.Prepare();
        GlobalData.IsEmulatorMode = savedMode;
        GlobalData.CurrentEmulatorRunId = savedRun;
        GlobalData.Clock = savedClock;
        foreach (CryptoSymbol symbol in created)
        {
            CandleDatabase.DeleteCandles(exchange, symbol);
            exchange.SymbolListName.Remove(symbol.Name);
        }
        created.Clear();
    }


    private static List<CryptoCandle> Series()
    {
        CryptoCandleList list = [];
        string path = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        LoadCandleDataFromDisk(list, Path.Combine(path, "Trend", "ETHUSDT", "ETHUSDT-1h.json"));
        return [.. list.Values];
    }


    private CryptoSymbol Coin(string baseName, List<CryptoCandle> candles)
    {
        CryptoSymbol symbol = new()
        {
            Id = 900_000 + created.Count, Exchange = exchange, ExchangeId = exchange.Id, ExchangeName = baseName + "TSTZ",
            Name = baseName + "TSTZ", Base = baseName, Quote = "TSTZ", Status = 1, PriceTickSize = 0.01m, Volume = 1,
            QuoteData = new CryptoQuoteData { Name = "TSTZ", MinimalVolume = 0, FetchCandles = true },
        };
        created.Add(symbol);
        exchange.SymbolListName[symbol.Name] = symbol;
        CryptoCandleList list = symbol.GetSymbolInterval(interval.IntervalPeriod).CandleList;
        foreach (CryptoCandle candle in candles)
            list.TryAdd(candle.OpenTime, candle);
        using (CandleDatabase database = new(exchange))
        {
            database.Open();
            CandleDatabase.SaveCandlesForSymbol(database.Connection, symbol);
        }
        list.Clear();
        symbol.Data.LastCandleSkipped = true;
        return symbol;
    }


    /// <summary>
    /// Replays the candles, except that the coin is away for those from <paramref name="leave"/> to
    /// <paramref name="back"/>. Returns the DLZ zones that were open when it went away.
    /// </summary>
    private async Task<List<CryptoZone>> ReplayAsync(CryptoSymbol symbol, List<CryptoCandle> candles, int until, int leave = -1, int back = -1)
    {
        List<CryptoZone> openAtLeave = [];
        CryptoCandleList list = symbol.GetSymbolInterval(interval.IntervalPeriod).CandleList;
        for (int i = 0; i < until; i++)
        {
            CryptoCandle candle = candles[i];
            CandleTime close = candle.OpenTime + interval.Duration;
            list.TryAdd(candle.OpenTime, candle);
            ((EmulatorClock)GlobalData.Clock).UtcNow = close.ToDateTime();
            if (i < Window)
                continue;
            list.RemoveBefore(close - Window * interval.Duration);
            symbol.Data.ZoneCandleWindows.ForgetBefore(interval.IntervalPeriod, close - Window * interval.Duration, interval.Duration);
            if (i == leave)
            {
                CryptoSymbolIntervalZones dlz = symbol.GetSymbolInterval(interval.IntervalPeriod).Dlz.Zones;
                openAtLeave = [.. dlz.LongOpen, .. dlz.ShortOpen];
                CoinParticipation.Release(symbol);
            }
            if (i >= leave && i < back)
                continue;
            await SignalPrepare.ExecuteAsync(symbol, candle, close);
            symbol.Data.LastCandleSkipped = false;
            // Never a candle that is still forming: candles.db holds it complete (ZoneCandleEngine.CalculateDates)
            Assert.IsFalse(list.ContainsKey(close), $"The candle of {close.ToDateTime():yyyy-MM-dd HH:mm} is still forming");
        }
        return openAtLeave;
    }


    private static string Text(CryptoZone z)
        => $"{z.Kind} {z.Side} {z.OpenTime.ToDateTime():yyyy-MM-dd HH:mm} {z.Bottom:0.####}..{z.Top:0.####} closed {z.CloseTime?.ToDateTime():yyyy-MM-dd HH:mm} touches {z.TouchCount}";

    private static List<string> Texts(IEnumerable<CryptoZone> zones) => [.. zones.Select(Text).Order(StringComparer.Ordinal)];

    private static IEnumerable<CryptoZone> All(CryptoSymbolIntervalZones zones)
        => zones.LongOpen.Concat(zones.ShortOpen).Concat(zones.LongClosed).Concat(zones.ShortClosed);


    private static void Report(string kind, List<string> want, List<string> have)
    {
        Console.WriteLine($"{kind}: {want.Count} without a break, {have.Count} with, {want.Intersect(have).Count()} the same");
        foreach (var twice in want.GroupBy(t => t).Where(g => g.Count() > 1))
            Console.WriteLine($"  {twice.Count()} times: {twice.Key}");
        foreach (string text in want.Except(have).Take(8))
            Console.WriteLine($"  only without a break: {text}");
        foreach (string text in have.Except(want).Take(8))
            Console.WriteLine($"  only with a break:    {text}");
    }


    /// <summary>A short break, inside the candle window, and one far longer than it.</summary>
    [TestMethod]
    [DataRow(100)]
    [DataRow(700)]
    public async Task AfterABreakTheZonesAreThoseOfACoinThatNeverStopped(int away)
    {
        List<CryptoCandle> candles = Series();
        int leave = Window + 400;
        int back = leave + away;
        int until = back + 50;
        Assert.IsTrue(until < candles.Count, $"{candles.Count} candles");

        CryptoSymbol stays = Coin("STAY", candles);
        CryptoSymbol returns = Coin("BACK", candles);
        await ReplayAsync(stays, candles, until);
        List<CryptoZone> openAtLeave = await ReplayAsync(returns, candles, until, leave, back);

        CryptoSymbolInterval want = stays.GetSymbolInterval(interval.IntervalPeriod);
        CryptoSymbolInterval have = returns.GetSymbolInterval(interval.IntervalPeriod);
        List<string> wantFvg = Texts(All(want.Fvg.Zones)), haveFvg = Texts(All(have.Fvg.Zones));
        List<string> wantSmc = Texts(want.Smc.Zones), haveSmc = Texts(have.Smc.Zones);
        Report("fvg", wantFvg, haveFvg);
        Report("smc", wantSmc, haveSmc);
        Report("dlz", Texts(All(want.Dlz.Zones)), Texts(All(have.Dlz.Zones)));

        Assert.IsTrue(wantFvg.Count > 0 && wantSmc.Count > 0 && All(want.Dlz.Zones).Any(), "The series has zones of every kind");
        CollectionAssert.AreEqual(wantFvg, haveFvg);
        CollectionAssert.AreEqual(wantSmc, haveSmc);

        // The DLZ pivots start again from the candle window, so a pivot can be judged on another moment and
        // newer zones differ. What was open when the coin went away has to be closed by the same candle.
        int compared = 0;
        int closed = 0;
        foreach (CryptoZone zone in openAtLeave.Where(All(have.Dlz.Zones).Contains))
        {
            CryptoZone? same = All(want.Dlz.Zones).FirstOrDefault(z => z.OpenTime == zone.OpenTime && z.Side == zone.Side
                && z.Top == zone.Top && z.Bottom == zone.Bottom);
            if (same == null)
                continue;
            compared++;
            if (zone.CloseTime != null)
                closed++;
            Assert.AreEqual(Text(same), Text(zone));
        }
        Console.WriteLine($"dlz: {openAtLeave.Count} open when it went away, {compared} compared, {closed} of them closed since");
        Assert.IsTrue(closed > 0, "No DLZ zone from before the break that was broken since");
    }


    /// <summary>A gap that price went through while the coin was away is closed on the first candle back.</summary>
    [TestMethod]
    public async Task GapsThatWereBrokenMeanwhileAreClosedOnTheFirstCandleBack()
    {
        List<CryptoCandle> candles = Series();
        CryptoSymbol coin = Coin("OLD", candles);
        int leave = Window + 400, back = leave + 300;
        await ReplayAsync(coin, candles, leave);
        List<CryptoZone> open = [.. coin.GetSymbolInterval(interval.IntervalPeriod).Fvg.Zones.LongOpen, .. coin.GetSymbolInterval(interval.IntervalPeriod).Fvg.Zones.ShortOpen];
        Assert.IsTrue(open.Count > 0);

        CryptoCandleList list = coin.GetSymbolInterval(interval.IntervalPeriod).CandleList;
        for (int i = leave; i <= back; i++)
            list.TryAdd(candles[i].OpenTime, candles[i]);
        CandleTime close = candles[back].OpenTime + interval.Duration;
        ((EmulatorClock)GlobalData.Clock).UtcNow = close.ToDateTime();
        CoinParticipation.Release(coin);
        await SignalPrepare.ExecuteAsync(coin, candles[back], close);

        int closed = open.Count(z => z.CloseTime != null);
        Assert.IsTrue(closed > 0, "Price went through at least one of them in 300 hours");
        Assert.IsTrue(open.Where(z => z.CloseTime != null).All(z => z.CloseTime <= close));
    }
}
