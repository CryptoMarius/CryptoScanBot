using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.Core.Settings;
using CryptoScanner.Core.SignalR;
using CryptoScanner.Core.Trader;

using Dapper.Contrib.Extensions;

using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;

namespace CryptoScanner.CoreTests.Trader;

/// <summary>
/// The position events for the SignalR clients (GlobalData.PositionChanged, CryptoPositionDto): which
/// events a real paper position reports from its entry to its close, each of them once, and what
/// arrives at a connected client.
/// </summary>
[TestClass]
[DoNotParallelize]
public class PositionChangedTests : TestBase
{
    private const decimal EntryPrice = 100m;

    private SettingsTrading _savedTrading = new();
    private ThreadCheckFinishedPosition? _savedThread;
    private bool _savedEmulatorMode;
    private readonly List<CryptoPositionDto> _events = [];

    [TestInitialize]
    public void Arrange()
    {
        InitTestSession();
        _savedTrading = GlobalData.Settings.Trading;
        _savedThread = GlobalData.ThreadCheckPosition;
        _savedEmulatorMode = GlobalData.IsEmulatorMode;
        GlobalData.IsEmulatorMode = true; // the position check runs synchronously inside the fill
        GlobalData.ThreadCheckPosition ??= new ThreadCheckFinishedPosition();
        GlobalData.Settings.Trading = new SettingsTrading
        {
            TradeVia = CryptoTradeVia.PaperTrade,
            TpList = [new CryptoTpEntry { Factor = 50m, Percentage = 2m }, new CryptoTpEntry { Factor = 50m, Percentage = 4m }],
            DcaList = [new CryptoDcaEntry { Factor = 100m, Percentage = 2m }],
            StopLossPercentage = 4m,
            MoveSlToBreakEven = false,
            AddDustToTp = false,
            MaxPositionDurationDays = 0,
        };
        GlobalData.PositionChanged = (position, positionEvent, part, step)
            => _events.Add(CryptoPositionDto.FromPosition(position, positionEvent, part, step));
    }

    [TestCleanup]
    public void Restore()
    {
        GlobalData.PositionChanged = null;
        GlobalData.Settings.Trading = _savedTrading;
        GlobalData.ThreadCheckPosition = _savedThread;
        GlobalData.IsEmulatorMode = _savedEmulatorMode;
    }


    private static CandleTime Window(int number)
        => CandleTime.AlignFromDateTime(new DateTime(2021, 7, 1, 0, 0, 0, DateTimeKind.Utc), 60) + (uint)number * 60;

    private static async Task Candle(CryptoDatabase database, CryptoSymbol symbol, CandleTime openTime, decimal high, decimal low, decimal close)
    {
        CryptoCandle candle = new() { TickDecimals = 4, OpenTime = openTime, Open = symbol.LastPrice!.Value, High = high, Low = low, Close = close, Volume = 1000m };
        symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m).CandleList.Add(openTime, candle);
        symbol.LastPrice = close;
        await PaperTrading.PaperTradingCheckOrders(database, GlobalData.ActiveExchange!, symbol, candle);
    }

    /// <summary>A long position with an open market entry, filled on the first flat candle.</summary>
    private static async Task<(CryptoDatabase database, CryptoSymbol symbol, CryptoPosition position)> Open(CandleTime window)
    {
        CryptoDatabase database = new();
        database.Open();
        DeleteAllPositionRelatedStuff(database);
        CryptoSymbol symbol = CreateTestSymbol(database);
        symbol.LastPrice = EntryPrice;
        CryptoAsset quote = new() { Name = symbol.Quote };
        GlobalData.ActiveExchange!.Data.AssetList.TryAdd(quote.Name, quote);
        quote = GlobalData.ActiveExchange!.Data.AssetList[quote.Name];
        quote.Total = 10_000m;
        quote.Free = 10_000m;
        quote.Locked = 0;
        database.Connection.Insert(quote);

        DateTime createTime = window.ToDateTime().AddHours(-1);
        CryptoSymbolInterval symbolInterval = symbol.GetSymbolInterval(CryptoIntervalPeriod.interval1m);
        CryptoPosition position = PositionTools.CreatePosition(symbol, "dbr", CryptoTradeSide.Long, "test", symbolInterval, createTime);
        position.EntryPrice = EntryPrice;
        position.EntryAmount = EntryPrice;
        database.Connection.Insert(position);
        PositionTools.AddPosition(position);
        CryptoPositionPart part = PositionTools.ExtendPosition(database, position, CryptoPartPurpose.Entry,
            symbolInterval.Interval, position.Strategy, EntryPrice, createTime);
        var tradeParams = CreateTradeParams(database, createTime, CryptoOrderSide.Buy, CryptoOrderType.Market, EntryPrice, 1m);
        CryptoPositionStep step = PositionTools.CreatePositionStep(position, part, tradeParams);
        database.Connection.Insert(step);
        PositionTools.AddPositionPartStep(part, step);
        PaperAssets.Change(GlobalData.ActiveExchange!, symbol, position.Side, CryptoOrderSide.Buy,
            step.Status, tradeParams.Quantity, tradeParams.QuoteQuantity, "test entry");

        await Candle(database, symbol, window, EntryPrice, EntryPrice, EntryPrice);
        return (database, symbol, position);
    }

    private string Names() => string.Join(",", _events.Select(e => e.CloseReason == null ? e.Event : $"{e.Event}:{e.CloseReason}"));


    [TestMethod]
    public async Task EntryDcaAndTwoTakeProfits_ReportsEachFillOnce()
    {
        CandleTime window = Window(1);
        var (database, symbol, position) = await Open(window);
        using var _ = database;
        await Candle(database, symbol, window + 1, 100m, 97.5m, 98m);      // the DCA at 98
        await Candle(database, symbol, window + 2, 101.5m, 98m, 101.4m);   // the first take profit, about 101
        await Candle(database, symbol, window + 3, 105m, 101.4m, 104m);    // the second one, about 103

        Assert.AreEqual("EntryFilled,DcaFilled,TakeProfitFilled,Closed:TakeProfit", Names());
        Assert.IsTrue(_events.All(e => e.Id == position.Id && e.Id > 0));
        Assert.AreEqual(1, _events[1].OrderNumber);
        Assert.AreEqual(1, _events[1].DcaCount);
        Assert.AreEqual("Trading", _events[2].Status);
        Assert.AreEqual("Ready", _events[3].Status);
        Assert.AreEqual(position.Profit, _events[3].Profit);
        Assert.IsTrue(_events[3].Profit > 0 && _events[3].ProfitPercentage > 0 && _events[3].ProfitPercentage < 10);
        Assert.IsNotNull(_events[3].CloseTime);
    }


    [TestMethod]
    public async Task StopLoss_ClosesWithReasonStopLoss()
    {
        CandleTime window = Window(2);
        var (database, symbol, position) = await Open(window);
        using var _ = database;
        await Candle(database, symbol, window + 1, 100m, 97.5m, 98m);
        // Two take profit parts carry the stop, so one or more fills before the one that closes
        await Candle(database, symbol, window + 2, 98m, 85m, 86m);

        Assert.AreEqual(CryptoPositionStatus.Ready, position.Status);
        Assert.AreEqual("Closed:StopLoss", Names().Split(',').Last());
        Assert.AreEqual(1, _events.Count(e => e.Event == "Closed"));
        Assert.IsFalse(_events.Any(e => e.Event == "TakeProfitFilled"), Names());
        Assert.IsTrue(_events.Last().Profit < 0);
    }


    [TestMethod]
    public async Task ClosedWithoutTrading_AndDeleted()
    {
        CandleTime window = Window(3);
        var (database, _, position) = await Open(window);
        using var _ = database;
        _events.Clear();
        position.Status = CryptoPositionStatus.Timeout;
        PositionTools.RemovePosition(GlobalData.ActiveExchange!, position, true);
        PositionTools.RemovePosition(GlobalData.ActiveExchange!, position, true); // not listed any more
        Assert.AreEqual("Closed:Timeout", Names());

        _events.Clear();
        position.Status = CryptoPositionStatus.Trading;
        PositionTools.AddPosition(position);
        PositionTools.RemovePosition(GlobalData.ActiveExchange!, position, false);
        Assert.AreEqual("Deleted", Names());

        // A finished trade was reported at its closing fill, moving it to the closed list is no news
        _events.Clear();
        position.Status = CryptoPositionStatus.Ready;
        PositionTools.AddPosition(position);
        PositionTools.RemovePosition(GlobalData.ActiveExchange!, position, true);
        Assert.AreEqual("", Names());
    }


    /// <summary>The real server with a real client (the SignalR JSON protocol over a bare web socket).</summary>
    [TestMethod]
    [Timeout(30_000)]
    public async Task ConnectedClient_ReceivesThePosition()
    {
        var (database, _, position) = await Open(Window(4));
        using var _ = database;
        bool savedEnabled = GlobalData.Settings.General.SignalREnabled;
        int savedPort = GlobalData.Settings.General.SignalRPort;
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using SignalRService service = new();
        try
        {
            GlobalData.IsEmulatorMode = false;
            GlobalData.Settings.General.SignalREnabled = true;
            GlobalData.Settings.General.SignalRPort = port;
            await service.StartAsync();
            Assert.IsTrue(service.IsRunning);

            using ClientWebSocket socket = new();
            await socket.ConnectAsync(new Uri($"ws://localhost:{port}/signalr/signals"), CancellationToken.None);
            await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, CancellationToken.None);
            await ReadUntil(socket, "{}\u001e"); // handshake accepted

            GlobalData.PositionChanged!.Invoke(position, CryptoPositionEvent.New, null, null);
            string text = await ReadUntil(socket, "\"ReceivePosition\"");
            StringAssert.Contains(text, $"\"Id\":{position.Id},");
            StringAssert.Contains(text, "\"Event\":\"New\"");

            await service.StopAsync();
            Assert.IsNull(GlobalData.PositionChanged);
        }
        finally
        {
            await service.StopAsync();
            GlobalData.IsEmulatorMode = _savedEmulatorMode;
            GlobalData.Settings.General.SignalREnabled = savedEnabled;
            GlobalData.Settings.General.SignalRPort = savedPort;
        }
    }

    /// <summary>Reads whole messages until one contains the text (pings and dashboard updates pass by).</summary>
    private static async Task<string> ReadUntil(ClientWebSocket socket, string wanted)
    {
        byte[] buffer = new byte[64 * 1024];
        while (true)
        {
            StringBuilder message = new();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                message.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
            }
            while (!result.EndOfMessage);
            if (message.ToString().Contains(wanted))
                return message.ToString();
        }
    }
}
