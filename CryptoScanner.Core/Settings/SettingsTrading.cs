using CryptoScanner.Core.Enums;

using Dapper.Contrib.Extensions;

namespace CryptoScanner.Core.Settings;


[Serializable]
/// Watches how one coin behaves and pauses trading after a big move
public class PauseTradingRule
{
    public string Symbol { get; set; } = "";
    public double Percentage { get; set; }
    public int Candles { get; set; }
    public CryptoIntervalPeriod Interval { get; set; }

    // The cooldown is counted in candles of the BASE interval, not in minutes and not in candles of the
    // rule's own interval. Live the base interval is 1m, so it equals minutes there; an emulator run on a
    // 5m/15m base multiplies it accordingly.
    public int CoolDown { get; set; }

    // Which move counts and which side it pauses (04-12-2026). Both is the original rule: the range
    // between high and low, so a fast rise paused longs and a fast fall paused shorts as well. Down
    // pauses only long, Up only short. Settings and runs from before keep Both.
    public CryptoPauseDirection Direction { get; set; } = CryptoPauseDirection.Both;
}


/// <summary>
/// One balance a paper account starts with: a coin and the amount of it.
/// <para>
/// Any coin, not just a quote coin - a starting position of 0.1 BTC next to 10.000 USDT is exactly
/// what this list is for. See <see cref="SettingsTrading.PaperAssetDefaults"/>.
/// </para>
/// </summary>
[Serializable]
public class CryptoPaperAssetDefault
{
    // The coin (BTC, ETH, USDT and so on)
    public string Name { get; set; } = "";

    // The balance it starts with, in the coin itself
    public decimal Total { get; set; }
}


[Serializable]
public class CryptoDcaEntry
{
    // Entry amount multiplier for this DCA step, expressed as a percentage: 100 = invest the same
    // amount again (1x), 200 = invest twice the amount (2x), 400 = invest four times the amount (4x).
    public decimal Factor { get; set; }
    public decimal Percentage { get; set; }
}


[Serializable]
public class CryptoTpEntry
{
    // Share of the position quantity closed at this level, expressed as a percentage: 100 = close
    // the entire (remaining) position, 33 = close 33% of it. The LAST entry in SettingsTrading.TpList
    // always absorbs whatever remains (the "rest"), regardless of the value entered here - it only
    // matters for non-last entries.
    public decimal Factor { get; set; }
    // Profit distance (%) from the break-even price for this TP level
    public decimal Percentage { get; set; }
}


[Serializable]
public class SettingsTrading
{
    // Is de BOT actief
    public bool Active { get; set; } = false;

    //***************************
    // Account - Positie gerelateerd

    // De 3 account types zijn raar gekozen
    public CryptoTradeVia TradeVia { get; set; } = CryptoTradeVia.PaperTrade;

    /// <summary>
    /// The balances a paper account starts with, one entry per coin. This list IS the starting point
    /// of a paper account: it is handed out on an empty database and on every reset, and it is the
    /// only place the scanner reads a starting balance from.
    /// <para>
    /// Since 31-10-2026 this is the list of the active exchange, kept in the Asset table (column
    /// DefaultTotal) and filled from there by ExchangeSettingsStore. The settings file no longer holds
    /// it; an emulator run still stores it in its settings snapshot.
    /// </para>
    /// <para>
    /// Empty means the scanner hands out nothing at all - a paper account then starts at zero and
    /// says so in the log tab. Keep it empty in a data folder used for emulator runs, because a run
    /// carries its own start capital and a filled list overrules that one as well.
    /// </para>
    /// <para>
    /// Any coin may be in here, also one that is never traded as a quote coin - which is the point:
    /// 10.000 USDT next to 0.1 BTC cannot be said with one number. See PaperAssets.SeedStartBalances.
    /// </para>
    /// </summary>
    public List<CryptoPaperAssetDefault> PaperAssetDefaults { get; set; } = [];

    /// <summary>
    /// Whether the balances actually constrain the trader (paper trading and the emulator only).
    /// <para>
    /// On: an entry is paid for out of the free balance, and a position is only opened
    /// when the entry AND every DCA level behind it fit in what is free. A run can therefore run out
    /// of money, which is what a real account does.
    /// </para>
    /// <para>
    /// Off (the default since 31-10-2026, it was on): the balances are still booked on every fill - so the assets screen and any chart built on
    /// it keep working, and the balance is allowed to go negative - but nothing is refused for lack of
    /// money. The entry is then the plain <c>EntryAmount</c> of the quote coin: with a balance that may
    /// run negative there is nothing left to take a percentage OF, so a quote coin configured with only
    /// a percentage cannot trade in this mode. Every entry is therefore the same size, and the run
    /// shows what the strategy does without a capital limit.
    /// </para>
    /// <para>
    /// Real trading never gets this far - reading balances from an exchange is not implemented, so
    /// AssetTools.FetchAssets refuses first. Altrady keeps whatever balance the database holds and
    /// never books against it, so there "on" measures against a balance that does not move.
    /// </para>
    /// </summary>
    //public bool UseAssetManagement { get; set; } = true;
    public bool UseAssetManagement { get; set; } = false;

    // Geen nieuwe posities openen (wel bijkopen voor openstaande posities)
    public bool DisableNewPositions { get; set; } = false;

    // =Overkill in de logging
    public bool LogCanceledOrders { get; set; } = true;

    /// <summary>
    /// How a price is put onto the exchange's tick grid. Quantities are not affected - those always
    /// round down. Default since 22-08-2026 is <see cref="CryptoPriceRounding.AgainstPosition"/>:
    /// long up, short down, so both sides are treated the same and both the unfavourable way.
    /// <para>
    /// The reason for the setting is that the original rule (always down) was the only one that did
    /// NOT treat the two sides the same, and that showed up in the numbers: measured over 50.683
    /// positions of the runs 98-163 the long target landed at 1.78772% against 1.81225% for the
    /// short, on a nominal 1.8%.
    /// </para>
    /// <para>
    /// Set it to <see cref="CryptoPriceRounding.FavourPosition"/> to turn the same rule around, or to
    /// <see cref="CryptoPriceRounding.Down"/> to put everything back exactly as it was before. Per
    /// emulator run it goes in a queue entry as "TradingOverrides": {"PriceRounding": 2}, and it is
    /// captured in the run's settings snapshot, so a finished run says which rule produced it.
    /// </para>
    /// </summary>
    public CryptoPriceRounding PriceRounding { get; set; } = CryptoPriceRounding.AgainstPosition;

    /// <summary>
    /// Which signal wins when several are ready on the same coin in the same minute. Only one
    /// position can be open per coin, so the first signal through opens it and the rest of that
    /// minute is never judged - see <see cref="CryptoSignalPriority"/> for what used to decide that,
    /// and why it was an accident rather than a choice.
    /// <para>
    /// The default reproduces the old order exactly, so moving to this build changes no run. Per
    /// emulator run it goes in a queue entry as "TradingOverrides": {"SignalPriority": 1}, and it
    /// lands in the settings snapshot of the run, so a finished run says which order produced it.
    /// </para>
    /// </summary>
    public CryptoSignalPriority SignalPriority { get; set; } = CryptoSignalPriority.ShortestIntervalFirst;

    //***************************
    // Slots
    //Maximaal aantal slots voor long en short
    public int SlotsMaximalLong { get; set; } = 1;
    public int SlotsMaximalShort { get; set; } = 1;

    /// <summary>
    /// How many positions may be open on one coin at the same time, long and short together, a waiting
    /// entry included. 1 (the default) is the one position per coin the trader always had. With more,
    /// a new signal opens a position of its own next to the ones already open; only when the coin is
    /// full does it replace a waiting (unfilled) entry, as before. Each position takes a long or short
    /// slot. Per emulator run it goes in a queue entry as "TradingOverrides": {"MaxPositionsPerCoin": 2}.
    /// Was a setting of the fvgladder strategy until 24-10-2026.
    /// </summary>
    public int MaxPositionsPerCoin { get; set; } = 1;


    //***************************
    // Entry conditions
    public SettingsEntryConditions EntryConditions { get; set; } = new();


    //***************************
    // Entry
    public CryptoOrderType EntryOrderType { get; set; } = CryptoOrderType.Market;
    // Verwijder de order indien niet na zoveel candles gevuld
    // Shown as "Entry valid for" (candles of the signal interval). It has two effects: a signal that waits
    // for its entry conditions or a free slot is dropped after this many candles from the signal candle's
    // open (SignalBase.GiveUp, also with a market order), and an unfilled limit entry is cancelled after this
    // many candles from the moment it was placed (PositionMonitor; Altrady gets the same expiry). With a limit
    // entry the two add up, so the whole window can last up to twice this value.
    public int EntryRemoveTime { get; set; } = 5;
    // Only for a limit entry: how far better than the signal price the order is placed, 0 = at the
    // signal price. Below it for a long and above it for a short, so the entry waits for a pullback;
    // when the pullback does not come within EntryRemoveTime candles the entry is cancelled. The
    // Altrady webhook sends the resulting price as signal_price.
    public decimal EntryLimitOffsetPercentage { get; set; } = 0m;
    // A position whose entry never filled ends as a timeout. It stays this many hours after it closed, so
    // it can still be traced, and is then deleted (PositionTools.RemoveExpiredTimeoutPositions). Only
    // timeouts with nothing bought; a cancelled position and every position that traded stay. 0 = keep them.
    // Not in the emulator: a run counts its timeouts.
    public int RemoveTimeoutPositionsAfterHours { get; set; } = 24;
    // Het afwijkend percentage bij het kopen
    //public decimal GlobalBuyVarying { get; set; } = -0.01m; // verlagen


    //***************************
    // Dca
    // DcaOrderType sat here until 24-10-2026. A DCA is always a limit order (PositionMonitor places
    // it as such), so the setting only offered that one choice. Old settings files keep the key
    // until they are next saved - it is skipped on load.
    // EntryPullbackPercentage and DcaPullbackPercentage sat here until 28-08-2026. The mechanism
    // behind them went out in d6fc08e3 (03-06-2026, "Removed EntryPullbackPercentage + UI") and
    // 2acb3b2e (01-08-2026, "Removed CryptoEntryOrDcaPricing"); the two values stayed behind, still
    // loaded and saved by the Photino settings screen and read by nothing at all. Old settings
    // files keep the keys until they are next saved - they are skipped on load.

    // Tijd na een buy om niets te doen (om ladders te voorkomen)
    public int GlobalBuyCooldownTime { get; set; } = 30;

    // Minutes after a FILL (entry, dca, take profit or stop loss - LastTradeDate) in which no new
    // signal is created for that symbol. GlobalBuyCooldownTime above holds off OPENING a position;
    // this one holds off creating the signal in the first place.
    //
    // It also removes a base-interval dependency: whether the position had already left
    // PositionList by the time the signal phase ran depended on how far into the candle it closed,
    // which differs per base interval. Asking "did we trade recently" instead does not.
    // Keep it at or above the coarsest base interval used.
    public int SignalCooldownAfterTradeTime { get; set; } = 15;

    // Minutes to stay out of a symbol after a position on it closed at a LOSS, counted from that
    // close. Replaces GlobalBuyCooldownTime for that symbol while it lasts, so it only ever makes
    // the wait longer, never shorter. Zero switches it off, which is the default: the existing two
    // cooldowns keep behaving exactly as before until a value is entered.
    //
    // Only a real loss counts (position.Profit below zero on a Ready position). A position that
    // timed out never bought anything, so it is not a losing trade.
    public int LossCooldownTime { get; set; } = 0;

    // When true, GlobalBuyCooldownTime and LossCooldownTime are counted in CANDLES of the interval of
    // the signal that wants to step in, instead of in minutes: 2 is two 15m candles on a 15m signal
    // and two 1m candles on a 1m signal (open point 69). Off by default, so existing settings keep
    // meaning minutes. SignalCooldownAfterTradeTime stays in minutes either way: it guards against
    // a base-interval dependency, not against a strategy interval.
    public bool CooldownInCandles { get; set; } = false;

    // Days a position may stay open before it is closed at whatever the market offers, counted
    // from position.CreateTime. Zero switches it off, which is the default: nothing changes until
    // a value is entered.
    //
    // It exists because the take profit sets no deadline of its own. A wide take profit turns the
    // rare position that never comes back into one that stays open for months - measured on a dbr
    // run with take profit 7.5%: four positions of 2527 ran past 30 days, the longest 64.6 days.
    // They are a small drag (-19.77 USDT on a +511.89 run) but they hold capital that cannot be
    // put to work anywhere else.
    //
    // Fractional values are allowed, so sub-day deadlines can be measured too.
    public decimal MaxPositionDurationDays { get; set; } = 0m;

    // Hours after which a position is closed as soon as it stands at a profit: from then on the first
    // candle that closes ProfitExitPercentage or more above the break-even price (below it for a
    // short) sells the whole position at the market. Counted from position.CreateTime, like
    // MaxPositionDurationDays. Zero switches it off, which is the default.
    //
    // The quick winners keep their full take profit, only the positions that linger leave once they
    // have paid their fees (see PositionMonitor.ProfitExitDue). Measured on stobb long, HyperLiquid
    // Perpetual (01-01-2027, a Python study: 4 hours and 0.1%), not on the other strategies.
    public decimal ProfitExitAfterHours { get; set; } = 0m;
    // How far beyond the break-even price the candle has to close, in percent. That price counts the
    // exit at the maker fee and this exit pays the taker fee, so a little less than this is left.
    public decimal ProfitExitPercentage { get; set; } = 0.1m;


    // Allow previous (small) dust to be added to the TP
    public bool AddDustToTp { get; set; } = true;
    // Trailing on the LAST take profit level, 0 = off. Once the price reaches that level it is not
    // sold there: a stop follows the best price at this distance and only ever moves towards more
    // profit. Altrady does the same with trailing_distance on its last take profit, so the webhook
    // hands this over and the position is managed there as well.
    public decimal TakeProfitTrailPercentage { get; set; } = 0m;
    // Zet een OCO zodra we in de winst zijn (kan het geen verlies trade meer worden, samen met tracing)
    //public bool LockProfits { get; set; } = false;

    //***************************
    // Stop loss
    public decimal StopLossPercentage { get; set; } = 0m;
    //public decimal StopLossLimitPercentage { get; set; } = 0m;
    // StopLossLimitPercentage ("Stop loss worst fill %", the limit price of a stop-limit order) was
    // removed on 09-12-2026: paper trading, the emulator and Altrady never read it. The limit of a
    // stop now always lies 1% beyond the stop (StopLossCalculator).
    // The unit of StopLossPercentage. BandWidths places the stop that many Bollinger band widths of
    // the signal candle beyond the break-even price after the last DCA (fees included), worked out
    // when the signal is made and handed to the trader as a distance from the entry, the way a
    // strategy hands over a stop-loss of its own (see BandLevels.StopLossPercentage).
    public CryptoLevelUnit StopLossUnit { get; set; } = CryptoLevelUnit.Percentage;

    // SL protection (break-even): once an open position reaches MoveSlToBreakEvenPercentage in profit,
    // the stop-loss is pulled up to the break-even price and kept there (sticky, never loosened again).
    // Paper-trade only, same as the rest of the stop-loss handling.
    public bool MoveSlToBreakEven { get; set; } = false;
    // The trigger: how far above (long) or below (short) break-even the price has to reach before
    // the profit lock arms itself. The whole candle has to be past that level - the low for a long,
    // the high for a short - so a wick through the trigger does not arm the lock on its own.
    public decimal MoveSlToBreakEvenPercentage { get; set; } = 0.5m;
    // Where the stop-loss is placed once the trigger is reached, again measured from break-even.
    // Keeping this below the trigger leaves room between the price and the stop, so the position is
    // not stopped out by the very move that armed the lock. Values above the trigger are capped to
    // the trigger, which reproduces the original behaviour (stop exactly at the trigger level).
    // Only used by CryptoProfitLockMethod.Fixed.
    public decimal MoveSlToBreakEvenSlPercentage { get; set; } = 0.5m;
    // What happens after the trigger: one fixed stop, or a stop that follows the price.
    public CryptoProfitLockMethod MoveSlToBreakEvenMethod { get; set; } = CryptoProfitLockMethod.Fixed;
    // How far below the highest price (above the lowest, for a short) the stop follows along, once
    // the trigger has armed the lock. Only used by CryptoProfitLockMethod.TrailingPercentage.
    public decimal MoveSlToBreakEvenTrailPercentage { get; set; } = 1.5m;


    //***************************
    // Perpetual / Futures
    // De buy en sell leverage (die zijn in alle gevallen gelijk)
    public decimal Leverage { get; set; } = 1m;
    // Cross Of Isolated Margin trading
    public int CrossOrIsolated { get; set; } = 1;


    // Op welke intervallen, strategieën, trend, barometer willen we traden?
    public SettingsTextual Long { get; set; } = new();
    public SettingsTextual Short { get; set; } = new();

    public List<PauseTradingRule> PauseTradingRules { get; set; } = [];

    // Multi-level dca (e.g. 33% at +1%, 33% at +2%, rest at +3%)
    public List<CryptoDcaEntry> DcaList { get; set; } = [];

    // The unit of the Percentage column of DcaList. BandWidths reads it as Bollinger band widths of
    // the signal candle (1 = one band width under the break-even price for a long), converted per
    // position in TradeTools.EffectiveDcaList. Every level stays measured from the break-even price
    // after the entry, as the percentages are.
    public CryptoLevelUnit DcaUnit { get; set; } = CryptoLevelUnit.Percentage;

    // Multi-level take profit (e.g. 33% at +1%, 33% at +2%, rest at +3%). Defaults to a single
    // level (0.75%, 100% of the position).
    public List<CryptoTpEntry> TpList { get; set; } = [new CryptoTpEntry { Percentage = 0.75m, Factor = 100m }];

    // Percentage = the TpList above. BandLevel = one take profit for the whole position on a level in
    // the Bollinger band, see BandLevels and SignalCreateBase.CopyLevelsTo.
    public CryptoTakeProfitUnit TakeProfitUnit { get; set; } = CryptoTakeProfitUnit.Percentage;
    // BandLevel: the level in the band, measured from the band on the side of the trade: 50 is the
    // SMA20, 100 the opposite band.
    public decimal TakeProfitBandPercentage { get; set; } = 50m;
    // BandLevel: the take profit is never closer than this to the break-even price.
    public decimal TakeProfitMinimumPercentage { get; set; } = 0.5m;
    // BandLevel: the take profit is never further than this from the entry (and with a moving take
    // profit from the break-even price); 0 = no maximum. A very wide band put the level of a 75% take
    // profit 15% and more away, where nine in ten positions ran into the time limit instead (run 2827,
    // 12-12-2026). Over the minimum when the two cross.
    public decimal TakeProfitMaximumPercentage { get; set; } = 0m;
    // BandLevel: on every close of a candle of the position's interval the take profit moves to the
    // same level in the band of that candle (never closer than the minimum to the break-even price).
    // Altrady cannot move a take profit, so it gets the opposite band of the signal candle as a
    // safety net and the scanner closes the position there when its own level is reached.
    public bool TakeProfitMoving { get; set; } = false;



    public SettingsTrading()
    {
        Long.Barometer.List.Add("1h", (-1.5m, 999m));
        Short.Barometer.List.Add("1h", (-999m, 1.5m));

        Long.IntervalTrend.List.Add("1h");
        Short.IntervalTrend.List.Add("1h");

        //Long.SymbolTrend.List.Add((0m, 100m));
        //Short.SymbolTrend.List.Add((-100m, 0));

        // No symbol on purpose: the exchange fills it in with its own name for bitcoin (see
        // ExchangeOptions.PauseSymbol). "BTCUSDT" was hardcoded here, which does not exist on
        // Kraken (BTCUSD), Kucoin Perpetual (XBTUSDC) or HyperLiquid Spot (UBTCUSDC), so on those
        // exchanges the rule quietly did nothing. An empty symbol keeps working after switching
        // exchange; filling one in yourself pins the rule to that one coin.
        PauseTradingRules.Add(new PauseTradingRule()
        {
            Symbol = "",
            Percentage = 1.5,
            Candles = 5,
            Interval = CryptoIntervalPeriod.interval2m,
            CoolDown = 20,
        });

        PauseTradingRules.Add(new PauseTradingRule()
        {
            Symbol = "",
            Percentage = 2.5,
            Candles = 5,
            Interval = CryptoIntervalPeriod.interval5m,
            CoolDown = 20,
        });


        DcaList.Add(new CryptoDcaEntry()
        {
            Factor = 200m, // 2x the entry amount
            Percentage = 1.5m,
        });
        DcaList.Add(new CryptoDcaEntry()
        {
            Factor = 400m, // 4x the entry amount
            Percentage = 4.5m,
        });
    }

}

