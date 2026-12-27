using System.Text.Json;

using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.Trader;
using CryptoScanner.Emulator.Engine;

namespace CryptoScanner.CoreTests.Trader;

/// <summary>
/// The entry amount worked out from the risk per trade (RiskSizing, 27-12-2026): what the whole position
/// loses at its stop-loss is a percentage of the account, and the position never takes more than 10% of it.
/// </summary>
[TestClass]
[DoNotParallelize]
public class RiskSizingTests : TestBase
{
    private static CryptoDcaEntry Dca(decimal percentage, decimal factor) => new() { Percentage = percentage, Factor = factor };

    private static (decimal LossPercentage, decimal DcaFactorSum)? Loss(CryptoTradeSide side, decimal? sl, decimal globalStop,
        List<CryptoDcaEntry> dcaList, decimal fee = 0m)
        => RiskSizing.LossAtStop(side, sl, globalStop, dcaList, dcaFromBreakEven: false, fee);


    [TestMethod]
    public void Entry_only_loses_the_stop_distance()
    {
        var loss = Loss(CryptoTradeSide.Long, 4m, 0m, []);
        Assert.AreEqual(4m, loss!.Value.LossPercentage);
        Assert.AreEqual(0m, loss.Value.DcaFactorSum);
        Assert.AreEqual(4m, Loss(CryptoTradeSide.Short, 4m, 0m, [])!.Value.LossPercentage);
    }


    /// <summary>
    /// One DCA at 5% of the same size and a global stop 10% behind it: the stop lies 15% from the entry.
    /// The entry loses 15%, the DCA 10 of the 95 (long) or of the 105 (short) it was filled at.
    /// </summary>
    [TestMethod]
    public void The_dca_counts_from_its_own_price()
    {
        var loss = Loss(CryptoTradeSide.Long, null, 10m, [Dca(5m, 100m)]);
        Assert.AreEqual(25.5263m, Math.Round(loss!.Value.LossPercentage, 4));
        Assert.AreEqual(100m, loss.Value.DcaFactorSum);

        loss = Loss(CryptoTradeSide.Short, null, 10m, [Dca(5m, 100m)]);
        Assert.AreEqual(24.5238m, Math.Round(loss!.Value.LossPercentage, 4));
    }


    [TestMethod]
    public void The_fees_count_on_the_way_in_and_out()
    {
        // 100 in at 0.1% and 96 out at 0.1%
        Assert.AreEqual(4.196m, Loss(CryptoTradeSide.Long, 4m, 0m, [], fee: 0.1m)!.Value.LossPercentage);
    }


    [TestMethod]
    public void A_dca_at_or_beyond_the_signal_stop_does_not_count()
    {
        var loss = Loss(CryptoTradeSide.Long, 4m, 0m, [Dca(2m, 100m), Dca(4m, 100m), Dca(6m, 100m)]);
        Assert.AreEqual(100m, loss!.Value.DcaFactorSum);
        Assert.AreEqual(4m + Math.Round(2m / 98m * 100m, 8), Math.Round(loss.Value.LossPercentage, 8));
    }


    [TestMethod]
    public void Without_a_stop_there_is_no_loss_to_work_with()
        => Assert.IsNull(Loss(CryptoTradeSide.Long, null, 0m, [Dca(5m, 100m)]));


    [TestMethod]
    public void The_whole_position_stays_within_ten_percent_of_the_account()
    {
        // Within the limit: 1% of 100.000 over a loss of 25.5263%
        var (amount, limited) = RiskSizing.EntryAmount(100_000m, 1m, 25.5263m, 100m);
        Assert.AreEqual(3917.5m, Math.Round(amount, 1));
        Assert.IsFalse(limited);

        // 1% risk on a stop at 4% asks for 25.000, the limit is 10.000
        (amount, limited) = RiskSizing.EntryAmount(100_000m, 1m, 4m, 0m);
        Assert.AreEqual(10_000m, amount);
        Assert.IsTrue(limited);

        // With a DCA of the same size the entry gets half of it
        (amount, limited) = RiskSizing.EntryAmount(100_000m, 2m, 10m, 100m);
        Assert.AreEqual(5_000m, amount);
        Assert.IsTrue(limited);
    }


    // ── Through the trader ──────────────────────────────────────────────────

    private static void With(float risk, float percentage, decimal amount, bool assetManagement, decimal balance, Action<CryptoSymbol> test)
    {
        InitTestSession();
        SettingsTrading savedTrading = GlobalData.Settings.Trading;
        using CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        DeleteAllPositionRelatedStuff(database);

        CryptoQuoteData quote = symbol.QuoteData!;
        var saved = (quote.EntryAmount, quote.EntryPercentage, quote.RiskPercentage);
        decimal savedFee = GlobalData.ActiveExchange!.TakerFeeRate;
        try
        {
            GlobalData.CurrentEmulatorRunId = null;
            GlobalData.Settings.Trading = new SettingsTrading
            {
                TradeVia = CryptoTradeVia.PaperTrade,
                UseAssetManagement = assetManagement,
                StopLossPercentage = 10m,
                DcaList = [Dca(5m, 100m)],
            };
            GlobalData.ActiveExchange.TakerFeeRate = 0m;
            GlobalData.ActiveExchange.Data.AssetList.Clear();
            CryptoAsset asset = PaperAssets.FindOrCreateAsset(GlobalData.ActiveExchange, "USDT");
            asset.Total = balance;
            asset.Free = balance;
            asset.Locked = 0;
            symbol.LastPrice = 10m;
            (quote.EntryAmount, quote.EntryPercentage, quote.RiskPercentage) = (amount, percentage, risk);
            test(symbol);
        }
        finally
        {
            (quote.EntryAmount, quote.EntryPercentage, quote.RiskPercentage) = saved;
            GlobalData.ActiveExchange!.TakerFeeRate = savedFee;
            GlobalData.ActiveExchange.Data.AssetList.Clear();
            GlobalData.Settings.Trading = savedTrading;
        }
    }

    private static RiskSizing.Input Input(CryptoTradeSide side = CryptoTradeSide.Long, decimal? sl = null)
        => new(side, sl, null, null, null);


    [TestMethod]
    public void The_risk_goes_before_the_percentage_and_the_check_sees_the_same_entry()
    {
        With(1f, 2f, 15m, true, 100_000m, symbol =>
        {
            decimal entry = TradeTools.GetEntryAmount(symbol, GlobalData.ActiveExchange, Input());
            Assert.AreEqual(3917.53m, Math.Round(entry, 2));

            var (success, checkedEntry, _, reaction) = AssetTools.CheckAvailableAssets(GlobalData.ActiveExchange!, symbol,
                reserveForDca: true, risk: Input());
            Assert.IsTrue(success, reaction);
            Assert.AreEqual(entry, checkedEntry);
        });
    }


    [TestMethod]
    public void The_amount_is_the_floor_and_the_fallback()
    {
        // 1% of 100 over 25.5% is less than 4
        With(1f, 0f, 15m, true, 100m, symbol =>
            Assert.AreEqual(15m, TradeTools.GetEntryAmount(symbol, GlobalData.ActiveExchange, Input())));
        // Asset management off
        With(1f, 0f, 15m, false, 100_000m, symbol =>
            Assert.AreEqual(15m, TradeTools.GetEntryAmount(symbol, GlobalData.ActiveExchange, Input())));
        // No stop-loss
        With(1f, 0f, 15m, true, 100_000m, symbol =>
        {
            GlobalData.Settings.Trading.StopLossPercentage = 0m;
            decimal entry = RiskSizing.EntryAmount(symbol, GlobalData.ActiveExchange!, Input(), out string explanation);
            Assert.AreEqual(15m, entry);
            StringAssert.Contains(explanation, "no stop-loss");
        });
    }


    [TestMethod]
    public void Without_a_risk_nothing_changes()
    {
        With(0f, 2f, 15m, true, 100_000m, symbol =>
            Assert.AreEqual(2000m, TradeTools.GetEntryAmount(symbol, GlobalData.ActiveExchange, Input())));
    }


    // ── The queue ───────────────────────────────────────────────────────────

    [TestMethod]
    public void The_queue_sets_the_risk_and_puts_it_back()
    {
        InitTestSession();
        CryptoQuoteData quote = GlobalData.AddQuoteData("USDT");
        var saved = (quote.EntryAmount, quote.EntryPercentage, quote.RiskPercentage);
        try
        {
            (quote.EntryAmount, quote.EntryPercentage, quote.RiskPercentage) = (20m, 3f, 0.25f);

            EmulatorQueueEntry entry = JsonSerializer.Deserialize<EmulatorQueueEntry>("""{"EntryAmount":15,"RiskPercentage":1.5}""")!;
            var overrides = SignalGridExpander.Apply(entry);
            Assert.AreEqual((15m, 0f, 1.5f), (quote.EntryAmount, quote.EntryPercentage, quote.RiskPercentage));
            SignalGridExpander.Revert(overrides);
            Assert.AreEqual((20m, 3f, 0.25f), (quote.EntryAmount, quote.EntryPercentage, quote.RiskPercentage));

            // A fixed amount switches a standing risk off, or the amount would never be used
            overrides = SignalGridExpander.Apply(new EmulatorQueueEntry { EntryAmount = 100m });
            Assert.AreEqual(0f, quote.RiskPercentage);
            SignalGridExpander.Revert(overrides);
            Assert.AreEqual(0.25f, quote.RiskPercentage);

            // The queue starts on the defaults and gives the session its own value back
            QueueBaseline.Install();
            float installed = quote.RiskPercentage;
            QueueBaseline.Restore();
            Assert.AreEqual(0f, installed);
            Assert.AreEqual(0.25f, quote.RiskPercentage);
        }
        finally
        {
            (quote.EntryAmount, quote.EntryPercentage, quote.RiskPercentage) = saved;
        }
    }
}
