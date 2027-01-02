using CryptoScanner.Core.Context;
using CryptoScanner.Core.Model;

using Dapper;

using Microsoft.Data.Sqlite;

namespace CryptoScanner.CoreTests.Context;

/// <summary>
/// The weekly VACUUM of the candle file: it runs when due, leaves the file in WAL and stamps the date, does nothing while the date is recent, and steps aside
/// without stamping when another connection has the file open.
/// </summary>
[TestClass]
[DoNotParallelize]
public class CandleDatabaseVacuumTests : TestBase
{
    private static CryptoSymbol Setup()
    {
        InitTestSession();
        CryptoDatabase database = new();
        database.Open();
        CryptoSymbol symbol = CreateTestSymbol(database);
        CandleDatabase.InitializeSchema(symbol.Exchange);
        CandleDatabase.DeleteMeta(symbol.Exchange, CandleDatabase.LastVacuumMetaKey);
        return symbol;
    }

    [TestMethod]
    public void VacuumRunsWhenDueAndKeepsWal()
    {
        CryptoSymbol symbol = Setup();

        string? line = CandleDatabase.VacuumIfDue(symbol.Exchange, CandleDatabase.VacuumInterval);

        Assert.IsNotNull(line);
        Assert.IsFalse(line.Contains("skipped") || line.Contains("FAILED"), line);
        Assert.IsNotNull(CandleDatabase.ReadMeta(symbol.Exchange, CandleDatabase.LastVacuumMetaKey));

        using var candleDb = new CandleDatabase(symbol.Exchange);
        candleDb.Open();
        Assert.AreEqual("wal", candleDb.Connection.ExecuteScalar<string>("PRAGMA journal_mode"));
    }

    [TestMethod]
    public void VacuumIsSkippedWhileTheDateIsRecent()
    {
        CryptoSymbol symbol = Setup();
        CandleDatabase.VacuumIfDue(symbol.Exchange, CandleDatabase.VacuumInterval);

        Assert.IsNull(CandleDatabase.VacuumIfDue(symbol.Exchange, CandleDatabase.VacuumInterval));
    }

    [TestMethod]
    public void VacuumStepsAsideWhenTheFileIsInUse()
    {
        CryptoSymbol symbol = Setup();

        // A second, unpooled connection that stays open, as another process would
        string dbFile = Path.Combine(CandleDatabase.ResolveCandleFolder(), symbol.Exchange.Name + ".db");
        using (SqliteConnection other = new($"Filename={dbFile};Mode=ReadWrite;Pooling=False;"))
        {
            other.Open();
            other.ExecuteScalar<int>("SELECT COUNT(*) FROM Meta");

            string? line = CandleDatabase.VacuumIfDue(symbol.Exchange, CandleDatabase.VacuumInterval);

            Assert.IsNotNull(line);
            StringAssert.Contains(line, "skipped");
        }
        Assert.IsNull(CandleDatabase.ReadMeta(symbol.Exchange, CandleDatabase.LastVacuumMetaKey));
    }

    [TestMethod]
    public void ANewFileGetsTheLargePageSize()
    {
        InitTestSession();
        CryptoScanner.Core.Model.CryptoExchange exchange = new() { Name = "PageSizeNew" };
        string dbFile = Path.Combine(CandleDatabase.ResolveCandleFolder(), exchange.Name + ".db");
        DeleteFile(dbFile);
        try
        {
            CandleDatabase.InitializeSchema(exchange);

            using var candleDb = new CandleDatabase(exchange);
            candleDb.Open();
            Assert.AreEqual(8192L, candleDb.Connection.ExecuteScalar<long>("PRAGMA page_size"));
            Assert.AreEqual("wal", candleDb.Connection.ExecuteScalar<string>("PRAGMA journal_mode"));
        }
        finally
        {
            DeleteFile(dbFile);
        }
    }

    [TestMethod]
    public void TheVacuumConvertsTheOldPageSizeAndKeepsTheRows()
    {
        InitTestSession();
        CryptoScanner.Core.Model.CryptoExchange exchange = new() { Name = "PageSizeOld" };
        string dbFile = Path.Combine(CandleDatabase.ResolveCandleFolder(), exchange.Name + ".db");
        DeleteFile(dbFile);
        try
        {
            using (SqliteConnection old = new($"Filename={dbFile};Pooling=False;"))
            {
                old.Open();
                old.Execute("PRAGMA page_size = 4096");
                old.Execute("PRAGMA journal_mode = WAL");
                old.Execute("CREATE TABLE Meta (Key TEXT NOT NULL PRIMARY KEY, Value TEXT NOT NULL) WITHOUT ROWID");
                old.Execute("INSERT INTO Meta VALUES ('Marker', 'kept')");
            }
            using (var before = new CandleDatabase(exchange))
            {
                before.Open();
                Assert.AreEqual(4096L, before.Connection.ExecuteScalar<long>("PRAGMA page_size"), "opening alone changes nothing");
            }

            string? line = CandleDatabase.VacuumIfDue(exchange, CandleDatabase.VacuumInterval);

            Assert.IsNotNull(line);
            Assert.IsFalse(line.Contains("skipped") || line.Contains("FAILED"), line);
            using var candleDb = new CandleDatabase(exchange);
            candleDb.Open();
            Assert.AreEqual(8192L, candleDb.Connection.ExecuteScalar<long>("PRAGMA page_size"));
            Assert.AreEqual("wal", candleDb.Connection.ExecuteScalar<string>("PRAGMA journal_mode"));
            Assert.AreEqual("kept", CandleDatabase.ReadMeta(exchange, "Marker"));
        }
        finally
        {
            DeleteFile(dbFile);
        }
    }

    [TestMethod]
    public void TheCacheIsOnlySetWhenAsked()
    {
        CryptoSymbol symbol = Setup();
        int saved = CandleDatabase.CacheMegabytes;
        try
        {
            // The pool hands back a connection with the cache it had
            SqliteConnection.ClearAllPools();
            CandleDatabase.CacheMegabytes = 0;
            using (var candleDb = new CandleDatabase(symbol.Exchange))
            {
                candleDb.Open();
                Assert.AreEqual(-2000L, candleDb.Connection.ExecuteScalar<long>("PRAGMA cache_size"));
            }

            CandleDatabase.CacheMegabytes = 64;
            using (var candleDb = new CandleDatabase(symbol.Exchange))
            {
                candleDb.Open();
                Assert.AreEqual(-65536L, candleDb.Connection.ExecuteScalar<long>("PRAGMA cache_size"));
            }
        }
        finally
        {
            CandleDatabase.CacheMegabytes = saved;
            SqliteConnection.ClearAllPools();
        }
    }

    private static void DeleteFile(string dbFile)
    {
        SqliteConnection.ClearAllPools();
        foreach (string file in new[] { dbFile, dbFile + "-wal", dbFile + "-shm" })
            File.Delete(file);
    }
}
