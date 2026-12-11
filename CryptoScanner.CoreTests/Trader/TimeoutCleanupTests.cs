using CryptoScanner.Core.Context;
using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;
using CryptoScanner.CoreTests;

using Dapper;
using Dapper.Contrib.Extensions;

namespace CryptoScanner.Core.Trader.Tests;

/// <summary>
/// PositionTools.RemoveExpiredTimeoutPositions: only a timeout without a fill that closed longer ago
/// than Trading.RemoveTimeoutPositionsAfterHours goes; everything else stays.
/// </summary>
[TestClass]
public class TimeoutCleanupTests : TestBase
{
    private static int _savedHours;
    private static bool _savedEmulatorMode;

    [TestInitialize]
    public void Setup()
    {
        InitTestSession();
        _savedHours = GlobalData.Settings.Trading.RemoveTimeoutPositionsAfterHours;
        _savedEmulatorMode = GlobalData.IsEmulatorMode;
        GlobalData.Settings.Trading.RemoveTimeoutPositionsAfterHours = 24;
    }

    [TestCleanup]
    public void Cleanup()
    {
        GlobalData.Settings.Trading.RemoveTimeoutPositionsAfterHours = _savedHours;
        GlobalData.IsEmulatorMode = _savedEmulatorMode;
    }


    private static CryptoPosition Insert(CryptoDatabase database, CryptoSymbol symbol, CryptoPositionStatus status,
        double hoursAgo, decimal invested)
    {
        DateTime closeTime = GlobalData.Clock.UtcNow.AddHours(-hoursAgo);
        CryptoPosition position = PositionTools.CreatePosition(symbol, "stobb", CryptoTradeSide.Long, "Test",
            symbol.Data.SymbolIntervalList[0], closeTime.AddMinutes(-15));
        position.Status = status;
        position.CloseTime = closeTime;
        position.UpdateTime = closeTime;
        position.Invested = invested;
        database.Connection.Insert(position);
        return position;
    }


    private static bool Exists(CryptoDatabase database, CryptoPosition position) =>
        database.Connection.ExecuteScalar<int>("select count(*) from Position where Id = @id", new { id = position.Id }) == 1;


    [TestMethod]
    public void OnlyOldTimeoutsWithoutAFillAreRemoved()
    {
        using CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        DeleteAllPositionRelatedStuff(database);
        GlobalData.IsEmulatorMode = false;

        CryptoPosition oldTimeout = Insert(database, symbol, CryptoPositionStatus.Timeout, 25, 0m);
        CryptoPosition recentTimeout = Insert(database, symbol, CryptoPositionStatus.Timeout, 23, 0m);
        CryptoPosition oldTimeoutWithFill = Insert(database, symbol, CryptoPositionStatus.Timeout, 25, 15m);
        CryptoPosition oldCancelled = Insert(database, symbol, CryptoPositionStatus.Cancelled, 25, 0m);
        CryptoPosition oldReady = Insert(database, symbol, CryptoPositionStatus.Ready, 25, 15m);

        PositionTools.RemoveExpiredTimeoutPositions(database, force: true);

        Assert.IsFalse(Exists(database, oldTimeout), "a timeout without a fill older than 24 hours goes");
        Assert.IsTrue(Exists(database, recentTimeout), "a timeout of 23 hours stays");
        Assert.IsTrue(Exists(database, oldTimeoutWithFill), "a timeout that bought something stays");
        Assert.IsTrue(Exists(database, oldCancelled), "a cancelled position stays");
        Assert.IsTrue(Exists(database, oldReady), "a closed position that traded stays");
    }


    [TestMethod]
    public void NothingIsRemovedInTheEmulatorOrWithZeroHours()
    {
        using CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        DeleteAllPositionRelatedStuff(database);
        CryptoPosition oldTimeout = Insert(database, symbol, CryptoPositionStatus.Timeout, 48, 0m);

        GlobalData.IsEmulatorMode = true;
        PositionTools.RemoveExpiredTimeoutPositions(database, force: true);
        Assert.IsTrue(Exists(database, oldTimeout), "the emulator keeps its timeouts");

        GlobalData.IsEmulatorMode = false;
        GlobalData.Settings.Trading.RemoveTimeoutPositionsAfterHours = 0;
        PositionTools.RemoveExpiredTimeoutPositions(database, force: true);
        Assert.IsTrue(Exists(database, oldTimeout), "0 hours keeps them");
    }
}
