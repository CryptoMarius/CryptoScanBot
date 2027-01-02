using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Excel;
using CryptoScanner.Core.Helpers;
using CryptoScanner.Core.Messages;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Trader;
using CryptoScanner.Core.Trend;

using Dapper;
using Dapper.Contrib.Extensions;

using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CryptoScanner.UI.Services;

public class GridCommandService
{
    private readonly IJSRuntime _jsRuntime;
    private readonly SymbolService _symbolService;
    private readonly NavigationManager _navigationManager;
    private readonly ChartWindowService _chartWindowService;

    public GridCommandService(IJSRuntime jsRuntime, SymbolService symbolService, NavigationManager navigationManager,
        ChartWindowService chartWindowService)
    {
        _jsRuntime = jsRuntime;
        _symbolService = symbolService;
        _navigationManager = navigationManager;
        _chartWindowService = chartWindowService;
    }

    /// <summary>
    /// Put the chart on screen: in its own window when the host has one (Photino), otherwise on the
    /// Chart tab (the web host). The symbol has been selected already, and the chart follows that.
    /// </summary>
    private void ShowChart()
    {
        if (_chartWindowService.HasWindow)
            _chartWindowService.Open();
        else
            _navigationManager.NavigateTo("/chart");
    }

    /// <param name="interval">Interval of the row the chart was opened from, so the chart lands on
    /// the same interval the user was looking at (the Avalonia ChartWindowLauncher does the same).
    /// Null means the caller has no opinion: the chart keeps the interval of its own session.</param>
    /// <param name="signal">The signal the chart was opened from, marked with a vertical line.</param>
    public void OpenChart(CryptoSymbol symbol, CryptoInterval? interval = null, ChartSignalMarker? signal = null)
    {
        _symbolService.SetSelectedSymbol(symbol, interval, null, null, signal);
        ShowChart();
    }

    /// <summary>
    /// Open the chart on the stretch of history a position covers, instead of on "now". Without
    /// this a position that closed before the scanner's in-memory window starts (500 candles per
    /// interval — ten days on 30m) cannot be shown at all: its candles are still in candles.db,
    /// but nothing put them on screen. Same idea as ChartWindowLauncher's windowStart/windowEnd.
    /// </summary>
    /// <param name="closeTime">Null for a position that is still open — the window then runs to now.</param>
    public void OpenChart(CryptoSymbol symbol, CryptoInterval? interval, DateTime createTime, DateTime? closeTime)
    {
        _symbolService.SetSelectedSymbol(symbol, interval, createTime, closeTime);
        ShowChart();
    }

    public void OpenTradingViewInternal(CryptoSymbol symbol, CryptoInterval? interval = null)
    {
        // No NavigateTo("/tradingview") any more: that tab is gone. It was an iframe, and
        // www.tradingview.com refuses to be framed, so it could only ever show the anonymous embed
        // widget. ActivateTradingApp below reaches the host, which opens a real second window.
        _symbolService.SetSelectedSymbol(symbol);

        interval ??= GlobalData.IntervalListPeriod[GlobalData.Settings.General.DefaultInterval];
        ActivateTradingApp(CryptoTradingApp.TradingView, symbol, interval, CryptoExternalUrlType.Internal);
    }

    public void OpenTradingApp(CryptoSymbol symbol, CryptoInterval? interval)
    {
        interval ??= GlobalData.IntervalListPeriod[GlobalData.Settings.General.DefaultInterval];

        CryptoExternalUrlType tradingAppInternExtern = CryptoExternalUrlType.External;
        if (GlobalData.Settings.General.TradingApp == CryptoTradingApp.TradingView ||
            GlobalData.Settings.General.TradingApp == CryptoTradingApp.ExchangeUrl)
            tradingAppInternExtern = GlobalData.Settings.General.TradingAppInternExtern;

        ActivateTradingApp(GlobalData.Settings.General.TradingApp, symbol, interval, tradingAppInternExtern);
    }

    public void OpenTradingViewExternal(CryptoSymbol symbol, CryptoInterval? interval)
    {
        interval ??= GlobalData.IntervalListPeriod[GlobalData.Settings.General.DefaultInterval];
        ActivateTradingApp(CryptoTradingApp.TradingView, symbol, interval, CryptoExternalUrlType.External);
    }

    public void OpenExchange(CryptoSymbol symbol, CryptoInterval? interval)
    {
        interval ??= GlobalData.IntervalListPeriod[GlobalData.Settings.General.DefaultInterval];
        ActivateTradingApp(CryptoTradingApp.ExchangeUrl, symbol, interval, CryptoExternalUrlType.External);
    }

    public async Task CopySymbolNameAsync(CryptoSymbol symbol)
    {
        await _jsRuntime.InvokeVoidAsync("navigator.clipboard.writeText", symbol.Name);
    }

    /// <summary>
    /// The names of a (multi) selection, one per line.
    /// </summary>
    public async Task CopySymbolNameAsync(IReadOnlyList<CryptoSymbol> symbols)
    {
        await _jsRuntime.InvokeVoidAsync("navigator.clipboard.writeText", string.Join(Environment.NewLine, symbols.Select(s => s.Name)));
    }

    public void CalculateLiquidityZones(IReadOnlyList<CryptoSymbol> symbols)
    {
        foreach (CryptoSymbol symbol in symbols)
            CalculateLiquidityZones(symbol);
    }

    public void CalculateLiquidityZones(CryptoSymbol symbol)
    {
        foreach (string intervalName in GlobalData.Settings.Signal.ZonesDlz.IntervalList)
        {
            if (GlobalData.IntervalListPeriodName.TryGetValue(intervalName, out CryptoInterval? intervalX))
            {
                GlobalData.ThreadZoneCalculate?.AddToQueue(symbol, intervalX);
            }
        }
    }

    public async Task CopyDataCellsAsync(string text)
    {
        await _jsRuntime.InvokeVoidAsync("navigator.clipboard.writeText", text);
    }

    /// <summary>
    /// Log the market trend for a symbol and write "Trend information.txt", identical to the
    /// Avalonia CommandShowTrendInformation (this host had two different half implementations:
    /// one that logged but wrote no file, one that wrote the file but skipped the market trend).
    /// </summary>
    public void ExportTrendToLog(CryptoSymbol symbol)
    {
        Task.Run(async () =>
        {
            try
            {
                var trend = GlobalData.Settings.Trend.Primary;
                var log = new System.Text.StringBuilder();
                log.AppendLine($"Symbol trend {symbol.Name}");
                GlobalData.AddTextToLogTab("");
                GlobalData.AddTextToLogTab($"Symbol trend {symbol.Name}");

                var symbolTrend = await SymbolTrend.CalculateSymbolTrendAsync(symbol, trend, log);

                log.AppendLine("");
                log.AppendLine("");

                foreach (var interval in GlobalData.IntervalList)
                {
                    var symbolInterval = symbol.GetSymbolInterval(interval.IntervalPeriod);
                    var intervalTrend = trend.TrendType == TrendType.Primary ? symbolInterval.TrendPrimary : symbolInterval.TrendSecondary;

                    string s = intervalTrend.Trend switch
                    {
                        CryptoTrendIndicator.Bullish => $"{symbol.Name} {interval.Name} trend=bullish",
                        CryptoTrendIndicator.Bearish => $"{symbol.Name} {interval.Name} trend=bearish",
                        _ => $"{symbol.Name} {interval.Name} trend=sideway's",
                    };
                    GlobalData.AddTextToLogTab(s);
                    log.AppendLine(s);
                }

                string t;
                if (symbolTrend.Percentage == null)
                    t = $"{symbol.Name} Symbol trend unknown";
                else
                {
                    var marketTrend = symbolTrend.Percentage;
                    if (marketTrend < 0)
                        t = $"{symbol.Name} Symbol trend={marketTrend:N2}% bearish";
                    else if (marketTrend > 0)
                        t = $"{symbol.Name} Symbol trend={marketTrend:N2}% bullish";
                    else
                        t = $"{symbol.Name} Symbol trend={marketTrend:N2}% unknown";
                }
                GlobalData.AddTextToLogTab(t);
                log.AppendLine(t);

                string filename = Path.Combine(GlobalData.AppDataFolder, "Trend information.txt");
                File.WriteAllText(filename, log.ToString());
            }
            catch (Exception ex)
            {
                GlobalData.AddTextToLogTab($"Error exporting trend info for {symbol.Name}: {ex.Message}");
            }
        });
    }

    public void ExportSymbolToExcel(CryptoSymbol symbol)
    {
        Task.Run(() => new ExcelSymbolDump(symbol).ExportToExcel());
    }

    public void ExportBarometerToExcel(CryptoSymbol symbol)
    {
        Task.Run(() => new ExcelBarometerDump(symbol).ExportToExcel());
    }

    public void ExportSignalToExcel(CryptoSignal signal)
    {
        Task.Run(() => new ExcelSignalDump(signal).ExportToExcel());
    }

    /// <summary>
    /// Hand the signal to Altrady as a prefilled trade setup (same as the Avalonia CommandAltradyTradeSetup).
    /// </summary>
    public void SendAltradyTradeSetup(CryptoSignal signal)
    {
        Core.Exchange.Altrady.AltradyTradeSetup.Send(signal);
    }

    /// <summary>
    /// A (multi) selection of signals, handed to Altrady one after the other.
    /// </summary>
    public void SendAltradyTradeSetup(IReadOnlyList<CryptoSignal> signals)
    {
        Core.Exchange.Altrady.AltradyTradeSetup.Send(signals);
    }

    public void PositionRecalculate(IReadOnlyList<CryptoPosition> positions)
    {
        Task.Run(async () =>
        {
            // One connection for the whole (multi) selection, one position after the other
            using CryptoDatabase db = new();
            db.Connection.Open();
            foreach (CryptoPosition position in positions)
            {
                try
                {
                    PositionTools.LoadPosition(db, position);
                    await TradeTools.CalculatePositionResultsViaOrders(db, position, forceCalculation: true);
                    GlobalData.AddTextToLogTab($"{position.Symbol.Name} manually recalculated position {position.Id}");
                }
                catch (Exception ex)
                {
                    ScannerLog.Logger.Error(ex, "");
                    GlobalData.AddTextToLogTab($"Error calculating position {position.Symbol.Name}: {ex.Message}");
                }
            }
        });
    }

    /// <summary>
    /// Deletes the given position(s) one after the other on one connection, so a multi selection does
    /// not start a database writer per row. The confirmation is the page's job.
    /// </summary>
    public void PositionDelete(IReadOnlyList<CryptoPosition> positions)
    {
        Task.Run(async () =>
        {
            using CryptoDatabase db = new();
            db.Connection.Open();
            foreach (CryptoPosition position in positions)
            {
                try
                {
                    PositionTools.LoadPosition(db, position);

                    // Steps, parts, the position itself AND the orders and trades that hang off it
                    PositionTools.DeleteFromDatabase(db, position);

                    position.Symbol.LastTradeDate = null;
                    position.Symbol.LastLossDate = null;
                    GlobalData.ThreadSaveObjects!.AddToQueue(position.Symbol);

                    // Tell the grids the position is gone (the Avalonia CommandPositionDelete does the
                    // same); without this the row stayed visible until a manual reload.
                    GlobalData.SendMvvmMessage(new PositionIsDeletedMessage(position));
                    GlobalData.PositionDeleted?.Invoke(position);

                    PositionTools.RemovePosition(GlobalData.ActiveExchange!, position, false);

                    // The position is gone, so what it did to the balances has to go with it. After
                    // RemovePosition on purpose: the reservation of its open orders is then already
                    // released, so the free balance comes out right in one go.
                    PaperAssets.ReversePosition(GlobalData.ActiveExchange!, position);

                    GlobalData.AddTextToLogTab($"{position.Symbol.Name} manually deleted position {position.Id} from the database");
                }
                catch (Exception ex)
                {
                    ScannerLog.Logger.Error(ex, "");
                    GlobalData.AddTextToLogTab($"Error deleting position {position.Id}: {ex.Message}");
                }
            }
        });
    }

    /// <summary>
    /// The number of positions "Delete all positions" would delete, which the user has to type.
    /// </summary>
    public int PositionCountAll()
    {
        using CryptoDatabase db = new();
        db.Connection.Open();
        return PositionTools.CountAllInDatabase(db);
    }

    public void PositionAddDca(IReadOnlyList<CryptoPosition> positions)
    {
        Task.Run(async () =>
        {
            // One connection for the whole (multi) selection, one position after the other
            using CryptoDatabase db = new();
            db.Connection.Open();
            foreach (CryptoPosition position in positions)
            {
                try
                {
                    PositionTools.LoadPosition(db, position);
                    await TradeTools.CalculatePositionResultsViaOrders(db, position, forceCalculation: true);

                    if (position.Symbol.LastPrice.HasValue)
                    {
                        decimal price = (decimal)position.Symbol.LastPrice;
                        if (position.Side == CryptoTradeSide.Long)
                        {
                            if (position.Symbol.LastPrice < price)
                                price = (decimal)position.Symbol.LastPrice - position.Symbol.PriceTickSize;
                        }
                        else
                        {
                            if (position.Symbol.LastPrice > price)
                                price = (decimal)position.Symbol.LastPrice + position.Symbol.PriceTickSize;
                        }

                        PositionTools.ExtendPosition(db, position, CryptoPartPurpose.Dca, position.Interval!, position.Strategy,
                            price, GlobalData.Clock.UtcNow, true);
                        GlobalData.AddTextToLogTab($"{position.Symbol.Name} manually added DCA to position {position.Id}");

                        var symbolPeriod = position.Symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m);
                        if (symbolPeriod.CandleList.Count > 0)
                        {
                            var lastCandle1m = symbolPeriod.CandleList.Values.Last();
                            using PositionMonitor positionMonitor = new(position.Symbol, lastCandle1m);
                            await positionMonitor.HandlePosition(position);
                        }
                    }
                }
                catch (Exception ex)
                {
                    ScannerLog.Logger.Error(ex, "");
                    GlobalData.AddTextToLogTab($"Error adding DCA for {position.Symbol.Name}: {ex.Message}");
                }
            }
        });
    }

    public void PositionCancelDca(IReadOnlyList<CryptoPosition> positions)
    {
        Task.Run(async () =>
        {
            // One connection for the whole (multi) selection, one position after the other
            using CryptoDatabase db = new();
            db.Connection.Open();
            foreach (CryptoPosition position in positions)
            {
                try
                {
                    PositionTools.LoadPosition(db, position);
                    await TradeTools.CalculatePositionResultsViaOrders(db, position, forceCalculation: true);

                    var symbolPeriod = position.Symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m);
                    if (symbolPeriod.CandleList.Count > 0)
                    {
                        var lastCandle1m = symbolPeriod.CandleList.Values.Last();
                        CandleTime lastCandle1mCloseTime = lastCandle1m.OpenTime + 1;
                        DateTime lastCandle1mCloseTimeDate = lastCandle1mCloseTime.ToDateTime();

                        using PositionMonitor positionMonitor = new(position.Symbol, lastCandle1m);
                        await positionMonitor.HandlePosition(position);

                        var entryOrderSide = position.GetEntryOrderSide();
                        foreach (CryptoPositionPart part in position.PartList.Values.ToList())
                        {
                            if (!part.CloseTime.HasValue && part.Purpose == CryptoPartPurpose.Dca)
                            {
                                foreach (CryptoPositionStep step in part.StepList.Values.ToList())
                                {
                                    if (!step.CloseTime.HasValue && step.Side == entryOrderSide)
                                    {
                                        string cancelReason = $"cancel due to manual DCA cancellation of position {position.Id}";
                                        var (success, _) = await TradeTools.CancelOrder(db, position, part, step,
                                            lastCandle1mCloseTimeDate, CryptoOrderStatus.ManuallyByUser, cancelReason);
                                        if (success)
                                        {
                                            part.CloseTime = DateTime.UtcNow;
                                            db.Connection.Update<CryptoPositionPart>(part);
                                            position.ActiveDca = false;
                                            db.Connection.Update<CryptoPosition>(position);
                                            GlobalData.AddTextToLogTab($"{position.Symbol.Name} position {position.Id} manually cancelled open DCA {part.PartNumber}");
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ScannerLog.Logger.Error(ex, "");
                    GlobalData.AddTextToLogTab($"Error cancelling DCA for {position.Symbol.Name}: {ex.Message}");
                }
            }
        });
    }

    /// <summary>
    /// Manual override: removes the stop loss of an open position without closing it. Sets
    /// Position.StopLossDisabled and immediately runs HandlePosition so the current exit order
    /// (stop + take profit combined on one order) is replaced by a take-profit-only order right
    /// away, instead of waiting for the next 1m candle.
    /// </summary>
    public void PositionRemoveStopLoss(IReadOnlyList<CryptoPosition> positions)
    {
        Task.Run(async () =>
        {
            // One connection for the whole (multi) selection, one position after the other
            using CryptoDatabase db = new();
            db.Connection.Open();
            foreach (CryptoPosition position in positions)
            {
                try
                {
                    PositionTools.LoadPosition(db, position);
                    await TradeTools.CalculatePositionResultsViaOrders(db, position, forceCalculation: true);

                    position.StopLossDisabled = true;
                    db.Connection.Update<CryptoPosition>(position);

                    var symbolPeriod = position.Symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m);
                    if (symbolPeriod.CandleList.Count > 0)
                    {
                        var lastCandle1m = symbolPeriod.CandleList.Values.Last();
                        using PositionMonitor positionMonitor = new(position.Symbol, lastCandle1m);
                        await positionMonitor.HandlePosition(position);
                    }

                    GlobalData.AddTextToLogTab($"{position.Symbol.Name} position {position.Id} manually removed the stop loss (position stays open)");
                }
                catch (Exception ex)
                {
                    ScannerLog.Logger.Error(ex, "");
                    GlobalData.AddTextToLogTab($"Error removing stop loss for {position.Symbol.Name}: {ex.Message}");
                }
            }
        });
    }

    /// <summary>
    /// "Position close": take the profit or the loss right now. The work is in ManualExit, shared with
    /// the Avalonia CommandPositionClose; the confirmation is asked by the page before it gets here.
    /// </summary>
    public void PositionClose(IReadOnlyList<CryptoPosition> positions)
    {
        Task.Run(async () =>
        {
            // One connection for the whole (multi) selection, one position after the other
            using CryptoDatabase db = new();
            db.Connection.Open();
            foreach (CryptoPosition position in positions)
            {
                try
                {
                    await ManualExit.RequestExitAsync(db, position);
                }
                catch (Exception ex)
                {
                    ScannerLog.Logger.Error(ex, "");
                    GlobalData.AddTextToLogTab($"Error closing position {position.Id} {position.Symbol.Name}: {ex.Message}");
                }
            }
        });
    }

    public static void ExportPositionToExcel(CryptoPosition position)
    {
        Task.Run(() =>
        {
            try
            {
                new ExcelPositionDump(position).ExportToExcel();
                GlobalData.AddTextToLogTab($"Exported position {position.Symbol.Name} to Excel");
            }
            catch (Exception ex)
            {
                GlobalData.AddTextToLogTab($"Error exporting position to Excel: {ex.Message}");
            }
        });
    }

    public void PositionDeleteAll()
    {
        Task.Run(() =>
        {
            try
            {
                var exchange = GlobalData.ActiveExchange;
                if (exchange == null)
                    return;

                using CryptoDatabase db = new();
                db.Connection.Open();
                // Steps, parts, the positions themselves AND the orders and trades that hang off them
                PositionTools.DeleteAllFromDatabase(db);

                exchange.Data.PositionList.Clear();
                foreach (var symbol in exchange.SymbolListId.Values)
                {
                    symbol.LastTradeDate = null;
                    symbol.LastLossDate = null;
                    GlobalData.ThreadSaveObjects!.AddToQueue(symbol);
                }

                // Remove the positions from open or closed positions
                GlobalData.SendMvvmMessage(new PositionDeleteAllMessage());
                GlobalData.PositionDeletedAll?.Invoke();

                GlobalData.AddTextToLogTab("Manually deleted all positions from the database");

                // The balances carry the result of the positions that were just deleted, so they have
                // to go back to the start as well - see PaperAssetsEditor.ResetAfterDeletingAllPositions.
                PaperAssetsEditor.ResetAfterDeletingAllPositions(exchange);
            }
            catch (Exception ex)
            {
                ScannerLog.Logger.Error(ex, "");
                GlobalData.AddTextToLogTab($"Error deleting all positions: {ex.Message}");
            }
        });
    }

    public void HandleDoubleClick(CryptoSymbol symbol, CryptoInterval? interval, ChartSignalMarker? signal = null)
    {
        switch (GlobalData.Settings.General.DoubleClickAction)
        {
            case CryptoDoubleClickAction.ActivateChartForm:
                // This host has its own chart page now, so "Show chart form" shows that chart instead of
                // the old TradingView-in-an-external-browser fallback (same as Avalonia CommandShowChart).
                OpenChart(symbol, interval, signal);
                break;
            case CryptoDoubleClickAction.TradingViewInternal:
                OpenTradingViewInternal(symbol, interval);
                break;
            case CryptoDoubleClickAction.TradingViewExternal:
                OpenTradingViewExternal(symbol, interval);
                break;
            case CryptoDoubleClickAction.ExchangeUrl:
                OpenExchange(symbol, interval);
                break;
            default:
                OpenTradingApp(symbol, interval);
                break;
        }
    }

    /// <summary>
    /// Open a plain URL, honouring the internal browser tab when the host provides one.
    /// </summary>
    public void OpenUrl(string url, bool switchTab = true)
    {
        if (string.IsNullOrEmpty(url))
            return;

        if (ExternalLinkHelper.OpenInternalBrowser != null)
        {
            ExternalLinkHelper.OpenInternalBrowser.Invoke(url, switchTab);
            return;
        }

        ExternalLinkHelper.OpenSystemBrowser(url);
    }

    private static void ActivateTradingApp(CryptoTradingApp tradingApp,
        CryptoSymbol symbol, CryptoInterval interval, CryptoExternalUrlType viaTradingBrowser)
    {
        // Route through the shared helper so the Blazor hosts get exactly the same behaviour as
        // Avalonia: "internal" really means the embedded browser tab, and the hidden-browser
        // path (Altrady deep links) uses a real browser instead of a bare HTTP GET.
        ExternalLinkHelper.ActivateTradingApp(tradingApp, symbol, interval, viaTradingBrowser);
    }
}
