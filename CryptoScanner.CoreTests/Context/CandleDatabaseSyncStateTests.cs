using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

using Dapper;

namespace CryptoScanner.CoreTests.Context;

/// <summary>
/// The start of the emulator reads how far every interval is synchronized and no candles: a fetch has to
/// go on where it ended, and nothing else needs candles before a run or a chart asks for them.
/// </summary>
[TestClass]
[DoNotParallelize]
public class CandleDatabaseSyncStateTests : TestBase
{
    private const uint Start = 1000 * 1440;

    private global::CryptoScanner.Core.Model.CryptoExchange? previousExchange;

    [TestInitialize]
    public void RememberExchange() => previousExchange = GlobalData.ActiveExchange;

    [TestCleanup]
    public void RestoreExchange() => GlobalData.ActiveExchange = previousExchange;

    private static CryptoSymbol StoreOneSymbol()
    {
        InitTestSession();
        CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        symbol.Status = 1;
        symbol.QuoteData.FetchCandles = true;
        GlobalData.ActiveExchange = symbol.Exchange;
        CandleDatabase.InitializeSchema(symbol.Exchange);

        using var candleDb = new CandleDatabase(symbol.Exchange);
        candleDb.Open();
        candleDb.Connection.Execute("DELETE FROM Candle");
        symbol.ClearCandles();

        CryptoSymbolInterval minute = symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m);
        for (uint i = 0; i < 100; i++)
        {
            CandleTime time = new(Start + i);
            minute.CandleList.TryAdd(time, new CryptoCandle
            {
                OpenTime = time, TickDecimals = 2, Open = 100m, High = 101m, Low = 99m, Close = 100.5m, Volume = 1,
            });
        }
        minute.LastCandleSynchronized = new CandleTime(Start + 100);
        symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1h).LastCandleSynchronized = new CandleTime(Start + 60);
        CandleDatabase.SaveCandlesForSymbol(candleDb.Connection, symbol);
        return symbol;
    }

    [TestMethod]
    public async Task TheSyncStateComesBackWithoutCandles()
    {
        CryptoSymbol symbol = StoreOneSymbol();
        foreach (CryptoSymbolInterval symbolInterval in symbol.Data.SymbolIntervalList)
            symbolInterval.LastCandleSynchronized = null;

        // The candles are still in memory here, as after another data folder
        await CandleDatabase.LoadSyncStateAsync();

        Assert.AreEqual(new CandleTime(Start + 100), symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m).LastCandleSynchronized);
        Assert.AreEqual(new CandleTime(Start + 60), symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1h).LastCandleSynchronized);
        foreach (CryptoSymbolInterval symbolInterval in symbol.Data.SymbolIntervalList)
            Assert.AreEqual(0, symbolInterval.CandleList.Count, symbolInterval.Interval.Name);
    }

    [TestMethod]
    public async Task TheStoredCandlesStayAndCanStillBeRead()
    {
        CryptoSymbol symbol = StoreOneSymbol();
        await CandleDatabase.LoadSyncStateAsync();

        using var candleDb = new CandleDatabase(symbol.Exchange);
        candleDb.Open();
        List<CryptoCandle> candles = CandleDatabase.LoadStoredCandlesInRange(candleDb.Connection, symbol,
            symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m).Interval, Start, Start + 99);
        Assert.AreEqual(100, candles.Count);
    }

    [TestMethod]
    public async Task ASymbolThatIsNotFollowedIsLeftAlone()
    {
        CryptoSymbol symbol = StoreOneSymbol();
        symbol.Status = 0;
        symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m).LastCandleSynchronized = null;
        try
        {
            await CandleDatabase.LoadSyncStateAsync();
            Assert.IsNull(symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m).LastCandleSynchronized);
        }
        finally
        {
            symbol.Status = 1;
        }
    }
}
