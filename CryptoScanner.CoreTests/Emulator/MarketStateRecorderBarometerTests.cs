using CryptoScanner.Core.Barometer;
using CryptoScanner.Core.Context;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Trader;
using CryptoScanner.Emulator.Engine;

using System.Text.Json;

using Exchange = CryptoScanner.Core.Model.CryptoExchange;

namespace CryptoScanner.CoreTests.Emulator;

/// <summary>
/// Since 07-12-2026 a run stores the barometer figures of every whole hour itself, next to the market
/// state, so the strip under its capital line no longer depends on the barometer candles of the candle
/// store (which a later run over other coins measures again and overwrites).
/// </summary>
[TestClass]
public class MarketStateRecorderBarometerTests
{
    private readonly Dictionary<CryptoTradeSide, SettingsCompiled?> saved = [];


    [TestInitialize]
    public void Setup()
    {
        foreach (CryptoTradeSide side in new[] { CryptoTradeSide.Long, CryptoTradeSide.Short })
        {
            saved[side] = TradingConfig.Trading.TryGetValue(side, out var existing) ? existing : null;
            TradingConfig.Trading[side] = new SettingsCompiled();
        }
    }


    [TestCleanup]
    public void Cleanup()
    {
        foreach ((CryptoTradeSide side, SettingsCompiled? previous) in saved)
        {
            if (previous == null)
                TradingConfig.Trading.Remove(side);
            else
                TradingConfig.Trading[side] = previous;
        }
    }


    private static (MarketStateRecorder Recorder, Exchange Exchange) Create()
    {
        var exchange = new Exchange { Id = 1, Name = "TestExchange" };
        var symbol = new CryptoSymbol
        {
            Id = 1,
            Status = 1,
            Base = "TEST",
            Quote = "USDT",
            Name = "TESTUSDT",
            Exchange = exchange,
            ExchangeName = exchange.Name,
            QuoteData = new CryptoQuoteData { Name = "USDT" },
        };
        MarketStateRecorder? recorder = MarketStateRecorder.Create([symbol]);
        Assert.IsNotNull(recorder);
        return (recorder, exchange);
    }


    /// <summary>The figure of the whole hour lands in its own column, and an interval not measured stays empty.</summary>
    [TestMethod]
    public void TheBarometerOfTheWholeHourIsStored()
    {
        (MarketStateRecorder recorder, Exchange exchange) = Create();
        CandleTime hour = new(60u * 24 * 365 * 16);
        CryptoBarometerData data = exchange.Data.GetBarometer("USDT", CryptoIntervalPeriod.interval4h);
        data.PriceDateTime = hour - 1u;
        data.PriceBarometer = -2.5123m;
        data.PriceMovement = 1.25m;

        recorder.RecordIfDue(hour - 30u); // not a whole hour: nothing
        recorder.RecordIfDue(hour);

        string? json = PositionDigest.Unpack(recorder.ToJson());
        Assert.IsNotNull(json);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement barometer = document.RootElement.GetProperty("barometer");
        List<string> columns = barometer.GetProperty("cols").EnumerateArray().Select(c => c.GetString()!).ToList();
        JsonElement[] rows = [.. barometer.GetProperty("rows").EnumerateArray()];

        Assert.AreEqual(1, rows.Length);
        Assert.AreEqual(1 + 5 * 6, columns.Count);
        Assert.AreEqual(hour.Minutes, rows[0][columns.IndexOf("time")].GetUInt32());
        Assert.AreEqual(-2.512, rows[0][columns.IndexOf(MarketStateRecorder.BarometerColumn("4h", BarometerGraphValue.Average))].GetDouble(), 1e-9);
        Assert.AreEqual(1.25, rows[0][columns.IndexOf(MarketStateRecorder.BarometerColumn("4h", BarometerGraphValue.Movement))].GetDouble(), 1e-9);
        Assert.AreEqual(JsonValueKind.Null, rows[0][columns.IndexOf(MarketStateRecorder.BarometerColumn("1h", BarometerGraphValue.Average))].ValueKind);
    }


    /// <summary>A measurement left over from hours ago is not written down as the value of this hour.</summary>
    [TestMethod]
    public void AnOldMeasurementIsNotStored()
    {
        (MarketStateRecorder recorder, Exchange exchange) = Create();
        CandleTime hour = new(60u * 24 * 365 * 16);
        CryptoBarometerData data = exchange.Data.GetBarometer("USDT", CryptoIntervalPeriod.interval4h);
        data.PriceDateTime = hour - 180u;
        data.PriceBarometer = -2.5m;

        recorder.RecordIfDue(hour);

        Assert.IsNull(recorder.ToJson());
    }
}
