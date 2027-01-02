using System.Reflection;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;

namespace CryptoScanner.CoreTests.Trader;

/// <summary>
/// A coin without a position is analysed without a database connection (31-12-2026). The connection opens on
/// first use, but the order check asked for it on every candle of every coin.
/// </summary>
[TestClass]
[DoNotParallelize]
public class PositionMonitorConnectionTests : TestBase
{
    [TestMethod]
    public async Task ACoinWithoutAPositionOpensNoConnection()
    {
        InitTestSession();
        int savedDays = GlobalData.Settings.Signal.SymbolMustExistsDays;
        bool savedActive = GlobalData.Settings.Signal.Active;
        CandleTime time = new(8_000_640);
        CryptoCandle candle = new() { OpenTime = time, TickDecimals = 2, Open = 100m, High = 101m, Low = 99m, Close = 100m, Volume = 1000 };
        CryptoSymbol symbol = new()
        {
            Exchange = GlobalData.ActiveExchange!,
            ExchangeName = "NOPOSTSTM",
            Name = "NOPOSTSTM",
            Base = "NOPOS",
            Quote = "TSTM",
            QuoteData = new() { Name = "TSTM", MinimalVolume = 0, FetchCandles = true },
            Status = 1,
            PriceTickSize = 0.01m,
            LastPrice = 100m,
        };
        symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m).CandleList.Add(time, candle);
        try
        {
            GlobalData.Settings.Signal.SymbolMustExistsDays = 0;
            GlobalData.Settings.Signal.Active = true;
            Assert.AreEqual(CryptoTradeVia.PaperTrade, GlobalData.Settings.Trading.TradeVia, "The order check only runs on paper");

            using PositionMonitor monitor = new(symbol, candle, 1);
            await monitor.PrepareCandleAsync();

            Assert.IsTrue((bool)Field("tradeStepWanted").GetValue(monitor)!, "The first half did not run to its end");
            Assert.IsNull(Field("database").GetValue(monitor));
        }
        finally
        {
            GlobalData.Settings.Signal.SymbolMustExistsDays = savedDays;
            GlobalData.Settings.Signal.Active = savedActive;
        }
    }


    private static FieldInfo Field(string name)
        => typeof(PositionMonitor).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException(name);
}
