using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

using Dapper;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.CoreTests.Context;

/// <summary>
/// The number of new candles that a save reports to CandleSync. Until 31-12-2026 CandleSync counted every
/// candle of the symbol before and after its fetch; the save has to come to the same number.
/// </summary>
[TestClass]
[DoNotParallelize]
public class CandleDatabaseAddedTests : TestBase
{
    private const uint Start = 1000 * 1440;

    private static CryptoSymbol Setup()
    {
        InitTestSession();
        CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        CandleDatabase.InitializeSchema(symbol.Exchange);
        using var candleDb = new CandleDatabase(symbol.Exchange);
        candleDb.Open();
        candleDb.Connection.Execute("DELETE FROM Candle");
        symbol.ClearCandles();
        return symbol;
    }

    private static void Fill(CryptoSymbol symbol, CryptoIntervalPeriod period, uint from, int count)
    {
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(period);
        for (int i = 0; i < count; i++)
        {
            CandleTime time = new(from + (uint)i * symbolInterval.Interval.Duration);
            symbolInterval.CandleList.TryAdd(time, new CryptoCandle
            {
                OpenTime = time, TickDecimals = 2, Open = 100m, High = 101m, Low = 99m, Close = 100.5m, Volume = 1,
            });
        }
    }

    /// <summary>Saves and compares the reported number with the count over the whole table, as CandleSync did it</summary>
    private static long Save(SqliteConnection connection, CryptoSymbol symbol)
    {
        long before = connection.ExecuteScalar<long>("SELECT COUNT(*) FROM Candle");
        long added = CandleDatabase.SaveCandlesForSymbol(connection, symbol, countAdded: true);
        Assert.AreEqual(connection.ExecuteScalar<long>("SELECT COUNT(*) FROM Candle") - before, added);
        symbol.ClearCandles();
        return added;
    }

    [TestMethod]
    public void OnlyTheNewCandlesCountOverAllIntervals()
    {
        CryptoSymbol symbol = Setup();
        using var candleDb = new CandleDatabase(symbol.Exchange);
        candleDb.Open();

        Fill(symbol, CryptoIntervalPeriod.interval1m, Start, 100);
        Fill(symbol, CryptoIntervalPeriod.interval5m, Start, 20);
        Assert.AreEqual(120, Save(candleDb.Connection, symbol), "everything is new");

        Fill(symbol, CryptoIntervalPeriod.interval1m, Start, 100);
        Assert.AreEqual(0, Save(candleDb.Connection, symbol), "the same candles again");

        Fill(symbol, CryptoIntervalPeriod.interval1m, Start - 10, 130);
        Assert.AreEqual(30, Save(candleDb.Connection, symbol), "10 before and 20 after the stored ones");
    }

    [TestMethod]
    public void StoredCandlesThatAreNotInMemoryDoNotDisturbTheCount()
    {
        CryptoSymbol symbol = Setup();
        using var candleDb = new CandleDatabase(symbol.Exchange);
        candleDb.Open();
        Fill(symbol, CryptoIntervalPeriod.interval1m, Start + 50, 10);
        Fill(symbol, CryptoIntervalPeriod.interval1m, Start + 500, 10);
        Save(candleDb.Connection, symbol);

        // A list with a hole where the database has candles: 5 and 5 new, the 10 in between stay
        Fill(symbol, CryptoIntervalPeriod.interval1m, Start, 5);
        Fill(symbol, CryptoIntervalPeriod.interval1m, Start + 100, 5);
        Assert.AreEqual(10, Save(candleDb.Connection, symbol));
        Assert.AreEqual(30, candleDb.Connection.ExecuteScalar<long>("SELECT COUNT(*) FROM Candle"));
    }

    [TestMethod]
    public void NothingIsCountedWithoutAskingOrWithoutCandles()
    {
        CryptoSymbol symbol = Setup();
        using var candleDb = new CandleDatabase(symbol.Exchange);
        candleDb.Open();

        Assert.AreEqual(0, Save(candleDb.Connection, symbol), "no candles in memory");

        Fill(symbol, CryptoIntervalPeriod.interval1m, Start, 100);
        Assert.AreEqual(0, CandleDatabase.SaveCandlesForSymbol(candleDb.Connection, symbol));
        Assert.AreEqual(100, candleDb.Connection.ExecuteScalar<long>("SELECT COUNT(*) FROM Candle"));
    }
}
