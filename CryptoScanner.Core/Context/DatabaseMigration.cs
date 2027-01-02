using CryptoScanner.Core.Core;

using Dapper;
using Dapper.Contrib.Extensions;

namespace CryptoScanner.Core.Context;

public class DatabaseMigration
{
    // Latest and greatest database version
    //public readonly static int CurrentDatabaseVersion = 120;
    //public readonly static int CurrentDatabaseVersion = 121;
    //public readonly static int CurrentDatabaseVersion = 122;
    //public readonly static int CurrentDatabaseVersion = 123;
    //public readonly static int CurrentDatabaseVersion = 124;
    //public readonly static int CurrentDatabaseVersion = 125;
    //public readonly static int CurrentDatabaseVersion = 126;
    public readonly static int CurrentDatabaseVersion = 127;


    /// <summary>
    /// Renames the candle database of every market that version 87 renamed: "&lt;exchange&gt; Futures.db"
    /// becomes "&lt;exchange&gt; Perpetual.db". Without this each renamed market opens an empty store and
    /// fetches its entire history again.
    ///
    /// The write ahead log and the shared memory file travel with it. SQLite derives their names from
    /// the database file, so moving the .db on its own would orphan whatever the last session had not
    /// checkpointed yet. Nothing has these files open at this point - the migration runs before the
    /// first candle database is constructed.
    ///
    /// Best effort: a file that cannot be moved, or whose target already exists, is left where it is
    /// and that market simply starts with an empty store.
    /// </summary>
    private static void RenameFuturesCandleDatabases()
    {
        try
        {
            string folder = CandleDatabase.ResolveCandleFolder();
            if (!Directory.Exists(folder))
                return;

            foreach (string file in Directory.GetFiles(folder, "* Futures.db"))
            {
                string target = file[..^" Futures.db".Length] + " Perpetual.db";
                if (File.Exists(target))
                    continue;

                foreach (string suffix in new[] { "", "-wal", "-shm" })
                {
                    if (File.Exists(file + suffix))
                        File.Move(file + suffix, target + suffix);
                }
                GlobalData.AddTextToLogTab($"Candle database renamed to {Path.GetFileName(target)}");
            }
        }
        catch (Exception error)
        {
            GlobalData.AddTextToLogTab($"Renaming the candle databases failed, they will be rebuilt: {error.Message}");
        }
    }


    private static void UpdateExchanges(CryptoDatabase database)
    {
        using var transaction = database.BeginTransaction();

        foreach (var e in CryptoDatabase.CreateExchangeList())
        {
            string sql = $"update Exchange set " +
                $"ExchangeType={(int)e.ExchangeType}, " +
                $"TradingType={(int)e.TradingType}, " +
                $"IsSupported={e.IsSupported}, " +
                $"lastTimeFetched=null " + // Make sure symbols are loaded again from the exchange so it wil fill the Symbol.ExchangeName
                $"where name=\'{e.Name}\'";
            int count = database.Connection.Execute(sql, transaction);
            if (count == 0)
            {
                sql = $"insert into exchange(ExchangeType, TradingType, Name, TakerFeeRate, MakerFeeRate, IsSupported)" +
                "Values(" +
                $"{(int)e.ExchangeType}, " +
                $"{(int)e.TradingType}, " +
                $"\'{e.Name}\', " +
                $"{e.TakerFeeRate.ToString(System.Globalization.CultureInfo.InvariantCulture)}," +
                $"{e.MakerFeeRate.ToString(System.Globalization.CultureInfo.InvariantCulture)}," +
                $"{e.IsSupported}" +
                $")";
                database.Connection.Execute(sql, transaction);
            }
        }

        // Forceer dat de symbol informatie (en funding rates) opgehaald wordt
        //database.Connection.Execute("update Exchange set LastTimeFetched=null", transaction);

        transaction.Commit();
    }


    /// <summary>
    /// Merges the rows of table Asset that hold the same coin for the same exchange into the oldest
    /// one: the balances added up, the highest default kept. In practice one of the two is empty.
    /// </summary>
    internal static void MergeDuplicateAssets(CryptoDatabase database, Microsoft.Data.Sqlite.SqliteTransaction transaction)
    {
        List<Model.CryptoAsset> rows = [.. database.Connection.Query<Model.CryptoAsset>(
            "select * from Asset where ExchangeId is not null order by Id", transaction: transaction)];
        foreach (var group in rows.GroupBy(r => (r.ExchangeId, r.Name)).Where(g => g.Count() > 1))
        {
            Model.CryptoAsset keep = group.First();
            foreach (Model.CryptoAsset other in group.Skip(1))
            {
                keep.Total += other.Total;
                keep.Free += other.Free;
                keep.Locked += other.Locked;
                keep.DefaultTotal = Math.Max(keep.DefaultTotal, other.DefaultTotal);
                database.Connection.Delete(other, transaction);
            }
            database.Connection.Update(keep, transaction);
        }
    }


    public static void Execute(CryptoDatabase database, int CurrentVersion)
    {
        bool updateExchanges = false;
        CryptoVersion version = database.Connection.GetAll<CryptoVersion>().First();
        if (CurrentVersion != version.Version || version.Version < 2)
            updateExchanges = true;


        if (CurrentVersion > version.Version)
        {
            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 1)
            {
                using var transaction = database.BeginTransaction();

                // De fee moet erbij zodat we achteraf kunnen rapporteren (anders moet dat via de trades)
                database.Connection.Execute("alter table PositionStep add Commission TEXT NOT NULL default 0", transaction);

                // Bybit Futures, ondersteunen van de FundingRate en FundingInterval
                // Wat het inhoud weet ik nog niet (toegevoegde waarde, voor trading is er waarschijnlijk wel)
                // Het type is waarschijnlijk ook niet goed ingesteld, maar met text kom je een heel eind
                // https://bybit-exchange.github.io/docs/v5/market/History-fund-rate
                database.Connection.Execute("alter table symbol add FundingRate TEXT", transaction);
                database.Connection.Execute("alter table symbol add FundingInterval TEXT", transaction);

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }



            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 2)
            {
                using var transaction = database.BeginTransaction();

                // Ongebruikte kolommen
                database.Connection.Execute("alter table PositionPart drop column BuyAmount", transaction);
                database.Connection.Execute("alter table PositionPart drop column Sellprice", transaction);

                // Duidelijke naam geven
                database.Connection.Execute("alter table PositionPart rename column BuyPrice TO SignalPrice", transaction);

                // De reden van aankoop (c.q. methode van aankoop)
                database.Connection.Execute("alter table PositionPart add StepInMethod Integer", transaction);
                // De reden van verkoop (c.q. methode van verkoop)
                database.Connection.Execute("alter table PositionPart add StepOutMethod Integer", transaction);


                // De gemiddelde prijs dat het gekocht of verkocht is (meerdere trades ivm market of stoplimit)
                database.Connection.Execute("alter table PositionStep add AvgPrice TEXT", transaction);

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }



            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 3)
            {
                using var transaction = database.BeginTransaction();

                // De laatste mutatie datum van een positie ("leeft" de positie?)
                database.Connection.Execute("alter table Position add UpdateTime TEXT", transaction);
                database.Connection.Execute("alter table Position add Reposition Integer", transaction);

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }


            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 4)
            {
                using var transaction = database.BeginTransaction();

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }


            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 5)
            {
                using var transaction = database.BeginTransaction();

                // Op wat voor signaal doen we de aan- of bijkoop
                database.Connection.Execute("alter table PositionPart add Strategy Integer;", transaction);

                // Welk interval had de BUY of DCA? (buy trailen in het juiste interval)
                database.Connection.Execute("alter table PositionPart add IntervalId Integer;", transaction);
                // Je kunt achteraf niet een contraint toevoegen, dan moet de hele tabel opnieuw gemaakt worden, pfft..
                //database.Connection.Execute("alter table PositionPart add constraint fkPositionPartInterval foreign key(IntervalId) references Interval(id);", transaction);

                database.Connection.Execute("CREATE INDEX IdxPositionPartIntervalId ON PositionPart(IntervalId)");

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }


            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 6)
            {
                using var transaction = database.BeginTransaction();

                // +Introductie van een Exchange.FeeRate en deze vullen voor alle exchanges (de default fee voor een exchange)
                //  0.01% voor limt orders en 0.015 voor market orders of iets dergelijks (iets met maker en taker)
                database.Connection.Execute("alter table Exchange add FeeRate TEXT", transaction);
                // Alle exchanges staan voorlopig op dezelfde feerate
                database.Connection.Execute("update Exchange set FeeRate=0.001", transaction);

                // -Verwijderen van de Part.Status + de laatste code (verplicht veld)
                database.Connection.Execute("alter table PositionPart drop column Status", transaction);

                // -Verwijderen van de Step.ExchangeSymbol, dit is een alias voor de Side
                database.Connection.Execute("alter table PositionStep drop column Name", transaction);

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }


            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 7)
            {
                using var transaction = database.BeginTransaction();

                // Introductie van een nummer per part (initiele buy/sell=0, >0 zijn de dca's)
                database.Connection.Execute("alter table PositionPart add PartNumber Integer", transaction);
                database.Connection.Execute("update PositionPart set PartNumber=0 where name='BUY'", transaction);
                database.Connection.Execute("update PositionPart set PartNumber=1 where name='DCA'", transaction);

                // Op verzoek enige trend indicatoren per interval (slechts een paar)
                database.Connection.Execute("alter table Signal add Trend15m Integer", transaction);
                database.Connection.Execute("alter table Signal add Trend30m Integer", transaction);
                database.Connection.Execute("alter table Signal add Trend1h Integer", transaction);
                database.Connection.Execute("alter table Signal add Trend4h Integer", transaction);
                database.Connection.Execute("alter table Signal add Trend1d Integer", transaction);

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }



            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 8)
            {
                using var transaction = database.BeginTransaction();

                // -Een ongebruikte kolom
                database.Connection.Execute("alter table Position drop column BuyAmount", transaction);

                // ? of verwijder ik de buy en sell price helemaal?

                // Vervangt de buyprice (naamgeving ivm long/short)
                database.Connection.Execute("alter table Position add EntryPrice TEXT null", transaction);
                database.Connection.Execute("update Position set EntryPrice=buyPrice", transaction);
                database.Connection.Execute("alter table Position drop column BuyPrice", transaction);

                // Vervangt de sellprice (naamgeving ivm long/short)
                database.Connection.Execute("alter table Position add ProfitPrice TEXT null", transaction);
                database.Connection.Execute("update Position set ProfitPrice=sellPrice", transaction);
                database.Connection.Execute("alter table Position drop column SellPrice", transaction);

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }


            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 9)
            {
                using var transaction = database.BeginTransaction();

                // Vanwege DCA bijkoop (daarvoor was die ongebruikte kolom BuyAmount dus bedoeld!)
                database.Connection.Execute("alter table Position add EntryAmount TEXT null", transaction);


                // Introductie van een purpose voor vasstellen van het doen van een part (entry of dca)
                database.Connection.Execute("alter table PositionPart add Purpose Integer", transaction);
                database.Connection.Execute("update PositionPart set Purpose=0 where name='BUY'", transaction);
                database.Connection.Execute("update PositionPart set Purpose=1 where name='DCA'", transaction);

                // Daardoor vervalt het bestaansrecht van de velden ExchangeSymbol en Side
                database.Connection.Execute("alter table PositionPart drop column Name", transaction);
                database.Connection.Execute("alter table PositionPart drop column Side", transaction);


                // Vervangt de StepInMethod door EntryMethod (naamgeving ivm long/short)
                database.Connection.Execute("alter table PositionPart add EntryMethod TEXT null", transaction);
                database.Connection.Execute("update PositionPart set EntryMethod=StepInMethod", transaction);
                database.Connection.Execute("alter table PositionPart drop column StepInMethod", transaction);

                // Vervangt de StepOutMethod door ProfitMethod (naamgeving ivm long/short)
                database.Connection.Execute("alter table PositionPart add ProfitMethod TEXT null", transaction);
                database.Connection.Execute("update PositionPart set ProfitMethod=StepOutMethod", transaction);
                database.Connection.Execute("alter table PositionPart drop column StepOutMethod", transaction);

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }


            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 10)
            {
                using var transaction = database.BeginTransaction();

                database.Connection.Execute("alter table PositionPart add EntryAmount TEXT null", transaction);

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }


            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 11)
            {
                using var transaction = database.BeginTransaction();

                // Indicatie dat er een openstaande DCA aanwezig is + migratie
                // Voor een nieuw statistiek idee moet de partcount alleen de actieve dca's bevatten
                database.Connection.Execute("alter table Position add ActiveDca Integer null", transaction);
                database.Connection.Execute("update Position set ActiveDca=0", transaction);
                database.Connection.Execute("update Position set ActiveDca=(select count(*) from positionpart where positionpart.positionid=Position.id and invested <= 0.0)", transaction);
                database.Connection.Execute("update Position set ActiveDca=1 where ActiveDca>1", transaction);

                // Administratie voor het geval we handmatig een order openen (en we deze niet willen laten aanpassen)
                database.Connection.Execute("alter table PositionPart add ManualOrder Integer", transaction);
                database.Connection.Execute("update PositionPart set ManualOrder=0", transaction);

                // Deze bestaat reeds op position niveau en kan daarom weg
                database.Connection.Execute("alter table PositionPart drop column EntryAmount", transaction);

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }


            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 12)
            {
                using var transaction = database.BeginTransaction();

                // Indicatie van wat er aan DCA's gereserveerd is (extra geld welke nodig is voor de dca's)
                database.Connection.Execute("alter table Position add Reserved TEXT NULL", transaction);
                database.Connection.Execute("alter table PositionPart add Reserved TEXT NULL", transaction);

                // Voor Bybit spot moeten we bijhouden hoeveel dust we overhouden (administratie)
                database.Connection.Execute("alter table positionstep add RemainingDust Text null", transaction);
                database.Connection.Execute("alter table PositionPart add RemainingDust Text null", transaction);
                database.Connection.Execute("alter table Position add RemainingDust Text null", transaction);

                // Voor Bybit spot moeten we bijhouden in welke asset de commisie wordt afgetrokken
                // TODO: Leuk voro de debug, maar kan ook al weer weg
                database.Connection.Execute("alter table PositionStep add CommissionAsset Text null", transaction);

                // In de trade tabel is het een not nullable veld, mag null zijn (blijkbaar)
                database.Connection.Execute("alter table Trade drop column CommissionAsset", transaction);
                database.Connection.Execute("alter table Trade add CommissionAsset Text null", transaction);

                // Voor Bybit spot moeten we bijhouden hoeveel dust we overhouden (administratie)
                database.Connection.Execute("alter table positionstep add CommissionBase Text null", transaction);
                database.Connection.Execute("alter table PositionPart add CommissionBase Text null", transaction);
                database.Connection.Execute("alter table Position add CommissionBase Text null", transaction);

                // Voor Bybit spot moeten we bijhouden hoeveel dust we overhouden (administratie)
                database.Connection.Execute("alter table positionstep add CommissionQuote Text null", transaction);
                database.Connection.Execute("alter table PositionPart add CommissionQuote Text null", transaction);
                database.Connection.Execute("alter table Position add CommissionQuote Text null", transaction);

                // Bybit spot doet de administratie op ID ipv date
                database.Connection.Execute("alter table symbol add LastTradeIdFetched integer null", transaction);
                database.Connection.Execute("alter table symbol add LastOrderFetched Text null", transaction);

                // Bybit spot levert deze niet aan en om problemen te vermijden uit de orders halen
                database.Connection.Execute("alter table trade drop column side", transaction);

                // Boundaries for Quote Value
                database.Connection.Execute("alter table symbol add QuoteValueMinimum Text null", transaction);
                database.Connection.Execute("alter table symbol add QuoteValueMaximum Text null", transaction);

                database.Connection.Execute("alter table positionstep add AveragePrice Text null", transaction);
                database.Connection.Execute("alter table positionstep drop column AvgPrice", transaction);
                database.Connection.Execute("alter table positionstep drop column CommissionAsset", transaction);

                database.Connection.Execute("alter table PositionPart add QuantityEntry Text null", transaction);
                database.Connection.Execute("alter table PositionPart add QuantityTakeProfit Text null", transaction);
                database.Connection.Execute("alter table Position add QuantityEntry Text null", transaction);
                database.Connection.Execute("alter table Position add QuantityTakeProfit Text null", transaction);

                // De trade tabel is nu vervangen door de order tabel
                //database.Connection.Execute("drop table trade", transaction);

                // vervallen? step.AvgPrice

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }


            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 13)
            {
                using var transaction = database.BeginTransaction();

                database.Connection.Execute("alter table positionstep add CancelInProgress INTEGER NULL DEFAULT 0", transaction);
                database.Connection.Execute("update positionstep set CancelInProgress=0", transaction);
                database.Connection.Execute("update positionstep set CancelInProgress=1 where status>4", transaction);

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }


            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 14)
            {
                using var transaction = database.BeginTransaction();

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }


            //***********************************************************
            if (CurrentVersion > version.Version && version.Version == 15)
            {
                using var transaction = database.BeginTransaction();

                // psar values debug
                database.Connection.Execute("alter table signal add PSarDave Text null", transaction);
                database.Connection.Execute("alter table signal add PSarJason Text null", transaction);
                database.Connection.Execute("alter table signal add PSarTulip Text null", transaction);

                // statistics
                database.Connection.Execute("alter table signal add PriceMin Text null", transaction);
                database.Connection.Execute("alter table signal add PriceMax Text null", transaction);
                database.Connection.Execute("alter table signal add PriceMinPerc Text null", transaction);
                database.Connection.Execute("alter table signal add PriceMaxPerc Text null", transaction);

                // For now Kraken is not fully supported (so we make it inactive until it is fixed)
                database.Connection.Execute("alter table exchange add IsActive Integer", transaction);
                database.Connection.Execute("update exchange set IsActive=1", transaction);

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }




            //***********************************************************
            // 20240602 1.9.3 in progress
            if (CurrentVersion > version.Version && version.Version == 16)
            {
                using var transaction = database.BeginTransaction();

                // rename Signal.FluxIndicator5m LuxIndicator5m (typo)
                database.Connection.Execute("alter table signal add LuxIndicator5m Text null", transaction);
                database.Connection.Execute("update signal set LuxIndicator5m=FluxIndicator5m", transaction);
                database.Connection.Execute("alter table signal drop column FluxIndicator5m", transaction);

                // Introduce Signal.Backtest (because of emulator)
                database.Connection.Execute("alter table signal add Backtest Integer null", transaction);

                // After some tweaking no longer needed (we correct the quantity field instead)
                database.Connection.Execute("alter table PositionPart drop column QuantityEntry", transaction);
                database.Connection.Execute("alter table PositionPart drop column QuantityTakeProfit", transaction);
                database.Connection.Execute("alter table Position drop column QuantityEntry", transaction);
                database.Connection.Execute("alter table Position drop column QuantityTakeProfit", transaction);

                // Feerate was recently increased, also for market orders.
                database.Connection.Execute("update exchange set FeeRate=0.15 where Name like '%Bybit Spot%'", transaction);


                // Introduce separate fee for market orders and fee for limit orders?

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }



            //***********************************************************
            // 20240615 1.9.3 in progress
            if (CurrentVersion > version.Version && version.Version == 17)
            {
                using var transaction = database.BeginTransaction();

                // remove unused ScannerSymbol.LastOrderFetched
                database.Connection.Execute("alter table Symbol drop column LastOrderFetched", transaction);

                // remove ScannerSymbol.TrendPercentage
                database.Connection.Execute("alter table Symbol drop column TrendPercentage", transaction);

                // remove ScannerSymbol.TrendInfoDate
                database.Connection.Execute("alter table Symbol drop column TrendInfoDate", transaction);

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }

            //***********************************************************
            // 20240618 1.9.3 in progress
            if (CurrentVersion > version.Version && version.Version == 18)
            {
                using var transaction = database.BeginTransaction();

                // Exchange, AccountType=spot or futures
                database.Connection.Execute("alter table Exchange add TradingType Integer null", transaction);
                database.Connection.Execute("update exchange set TradingType=0", transaction);

                // Purpose was if the exchange can be truely supported
                database.Connection.Execute("alter table exchange rename column IsActive to IsSupported", transaction);

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }

        }


        //***********************************************************
        if (CurrentVersion > version.Version && version.Version == 19)
        {
            using var transaction = database.BeginTransaction();

            // symbol, drop LastPrice
            database.Connection.Execute("alter table symbol drop column LastPrice", transaction);

            // signal, drop psar comparison columns
            database.Connection.Execute("alter table signal drop column PSarDave", transaction);
            database.Connection.Execute("alter table signal drop column PSarJason", transaction);
            database.Connection.Execute("alter table signal drop column PSarTulip", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        if (CurrentVersion > version.Version && version.Version == 20)
        {
            using var transaction = database.BeginTransaction();

            // unused field afaics
            database.Connection.Execute("alter table Signal drop column InfoDate", transaction);
            database.Connection.Execute("alter table Signal drop column Last48Hours", transaction);

            // Added a long time ago, but not in db?
            database.Connection.Execute("alter table Signal add Last10DaysEffective text", transaction);


            // add data from the original signal (for statistics etc)
            database.Connection.Execute("alter table Position add SignalEventTime Text null", transaction);
            database.Connection.Execute("alter table Position add SignalPrice Text null", transaction);
            database.Connection.Execute("alter table Position add SignalVolume Text null", transaction);

            database.Connection.Execute("alter table Position add Last24HoursChange Text null", transaction);
            database.Connection.Execute("alter table Position add Last24HoursEffective Text null", transaction);
            database.Connection.Execute("alter table Position add Last10DaysEffective Text null", transaction);

            database.Connection.Execute("alter table Position add TrendPercentage Text null", transaction);
            database.Connection.Execute("alter table Position add TrendIndicator Text null", transaction);

            database.Connection.Execute("alter table Position add StochOscillator Text null", transaction);
            database.Connection.Execute("alter table Position add StochSignal Text null", transaction);

            database.Connection.Execute("alter table Position add BollingerBandsUpperBand Text null", transaction);
            database.Connection.Execute("alter table Position add BollingerBandsLowerBand Text null", transaction);
            database.Connection.Execute("alter table Position add BollingerBandsPercentage Text null", transaction);

            database.Connection.Execute("alter table Position add PSar Text null", transaction);
            database.Connection.Execute("alter table Position add Rsi Text null", transaction);
            database.Connection.Execute("alter table Position add LuxIndicator5m Text null", transaction);

            database.Connection.Execute("alter table Position add Sma20 Text null", transaction);
            database.Connection.Execute("alter table Position add Sma50 Text null", transaction);
            database.Connection.Execute("alter table Position add Sma200 Text null", transaction);

            database.Connection.Execute("alter table Position add CandlesWithZeroVolume Text null", transaction);
            database.Connection.Execute("alter table Position add CandlesWithFlatPrice Text null", transaction);
            database.Connection.Execute("alter table Position add AboveBollingerBandsSma Text null", transaction);
            database.Connection.Execute("alter table Position add AboveBollingerBandsUpper Text null", transaction);

            database.Connection.Execute("alter table Position add Trend15m Integer", transaction);
            database.Connection.Execute("alter table Position add Trend30m Integer", transaction);
            database.Connection.Execute("alter table Position add Trend1h Integer", transaction);
            database.Connection.Execute("alter table Position add Trend4h Integer", transaction);
            database.Connection.Execute("alter table Position add Trend1d Integer", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        if (CurrentVersion > version.Version && version.Version == 21)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute("alter table Signal add Barometer15m Text null", transaction);
            database.Connection.Execute("alter table Signal add Barometer30m Text null", transaction);
            database.Connection.Execute("alter table Signal add Barometer1h Text null", transaction);
            database.Connection.Execute("alter table Signal add Barometer4h Text null", transaction);
            database.Connection.Execute("alter table Signal add Barometer1d Text null", transaction);

            database.Connection.Execute("alter table Position add Barometer15m Text null", transaction);
            database.Connection.Execute("alter table Position add Barometer30m Text null", transaction);
            database.Connection.Execute("alter table Position add Barometer1h Text null", transaction);
            database.Connection.Execute("alter table Position add Barometer4h Text null", transaction);
            database.Connection.Execute("alter table Position add Barometer1d Text null", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        if (CurrentVersion > version.Version && version.Version == 22)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute("alter table signal drop column Trend12h", transaction);
            database.Connection.Execute("alter table signal add Trend1d Integer", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        if (CurrentVersion > version.Version && version.Version == 23)
        {
            using var transaction = database.BeginTransaction();

            // This update is empty because I made a mess..

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        if (CurrentVersion > version.Version && version.Version == 24)
        {
            using var transaction = database.BeginTransaction();

            // This update is empty because I made a mess..

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        if (CurrentVersion > version.Version && version.Version == 25)
        {
            using var transaction = database.BeginTransaction();

            // Note: Add a AT signal string to the position table from the Altrady response
            database.Connection.Execute("alter table Position add AltradyPositionId Text null", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 04-10-2024, added slopes + make signal and position table more the same
        if (CurrentVersion > version.Version && version.Version == 26)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute("alter table Signal add SlopeSma100 Text null", transaction);
            database.Connection.Execute("alter table Position add SlopeSma100 Text null", transaction);

            database.Connection.Execute("alter table Signal add SlopeSma200 Text null", transaction);
            database.Connection.Execute("alter table Position add SlopeSma200 Text null", transaction);

            database.Connection.Execute("alter table Signal add MacdValue Text null", transaction);
            database.Connection.Execute("alter table Signal add MacdSignal Text null", transaction);
            database.Connection.Execute("alter table Signal add MacdHistogram Text null", transaction);

            database.Connection.Execute("alter table Position add MacdValue Text null", transaction);
            database.Connection.Execute("alter table Position add MacdSignal Text null", transaction);
            database.Connection.Execute("alter table Position add MacdHistogram Text null", transaction);

            database.Connection.Execute("alter table Position add BollingerBandsDeviation Text null", transaction);
            database.Connection.Execute("alter table Position drop column BollingerBandsLowerBand", transaction);
            database.Connection.Execute("alter table Position drop column BollingerBandsUpperBand", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }



        //***********************************************************
        // 04-10-2024, make signal and position table more the same
        if (CurrentVersion > version.Version && version.Version == 27)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute("alter table Signal rename column Price to SignalPrice", transaction);
            database.Connection.Execute("alter table Signal rename column Volume to SignalVolume", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 08-10-2024, make signal and position table more the same (added statistics)
        if (CurrentVersion > version.Version && version.Version == 28)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute("alter table Position add PriceMin Text null", transaction);
            database.Connection.Execute("alter table Position add PriceMax Text null", transaction);
            database.Connection.Execute("alter table Position add PriceMinPerc Text null", transaction);
            database.Connection.Execute("alter table Position add PriceMaxPerc Text null", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        if (CurrentVersion > version.Version && version.Version == 29)
        {
            using var transaction = database.BeginTransaction();

            // This update is empty because I made a mess..

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 08-10-2024, problems with the slope fields (added way back perhaps, or not?)
        if (CurrentVersion > version.Version && version.Version == 30)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Signal add Sma20 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Signal add Sma50 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Signal add Sma100 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Signal add Sma200 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Signal add SlopeRsi Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Signal add SlopeSma20 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Signal add SlopeSma50 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Signal add SlopeSma100 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Signal add SlopeSma200 Text null", transaction); } catch { } // ignore

            try { database.Connection.Execute("alter table Position add Sma20 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position add Sma50 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position add Sma100 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position add Sma200 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position add SlopeRsi Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position add SlopeSma20 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position add SlopeSma50 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position add SlopeSma100 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position add SlopeSma200 Text null", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 29-10-2024, problems with paper asset management
        if (CurrentVersion > version.Version && version.Version == 31)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("delete from asset", transaction); } catch { } // ignore, start from scratch
            try { database.Connection.Execute("alter table PositionStep add IsCalculated INTEGER NOT NULL DEFAULT 0", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 30-10-2024, AvgBb introduced properly
        if (CurrentVersion > version.Version && version.Version == 32)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute("alter table Signal add AvgBb Text null", transaction);
            database.Connection.Execute("alter table Position add AvgBb Text null", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }



        //***********************************************************
        // 24-11-2024, zones, startdate
        if (CurrentVersion > version.Version && version.Version == 33)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 25-11-2024, CloseTime -> CloseTime
        if (CurrentVersion > version.Version && version.Version == 34)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 09-12-2024, deleted two columns
        if (CurrentVersion > version.Version && version.Version == 35)
        {
            using var transaction = database.BeginTransaction();

            // set the feerates of futures to 0
            try { database.Connection.Execute("update table exchange set feerate=0 where TradingType=1", transaction); } catch { }

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 11-12-2024, to show invalid zones
        if (CurrentVersion > version.Version && version.Version == 36)
        {
            using var transaction = database.BeginTransaction();

            // Barometer problem, clean symbols without a name and dump the price and volume barometer
            try { database.Connection.Execute("delete from symbol where name = ''", transaction); } catch { } // ignore
            try { database.Connection.Execute("delete from symbol where name like '$BMP%'", transaction); } catch { } // ignore
            try { database.Connection.Execute("delete from symbol where name like '$BMV%'", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 20-12-2024, to show other kind of zones?
        if (CurrentVersion > version.Version && version.Version == 37)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 23-01-2025, added interval to zone table (foreign key, just drop the table)
        if (CurrentVersion > version.Version && version.Version == 38)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 25-01-2025, added OKX experimental
        if (CurrentVersion > version.Version && version.Version == 39)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();

            // todo: Delete CryptoScanner-weblinks.json?
        }


        //***********************************************************
        // 31-01-2025 Indication of weak or strong boxes
        if (CurrentVersion > version.Version && version.Version == 40)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 31-01-2025, added Coinbase experimental
        if (CurrentVersion > version.Version && version.Version == 41)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 12-02-2025, mixed up some statistics fields
        if (CurrentVersion > version.Version && version.Version == 42)
        {
            using var transaction = database.BeginTransaction();

            // Signals: mixed up statistics fields
            try { database.Connection.Execute("alter table Signal add LastXDaysEffective Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("update Signal set LastXDaysEffective=Last10DaysEffective", transaction); } catch { } // ignore

            try { database.Connection.Execute("alter table Signal drop column Last48Hours", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Signal drop column Last24HoursEffective", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Signal drop column Last10DaysEffective", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }



        //***********************************************************
        // 19-02-2025, secondary trend, two extra variables for total surface area oversold stoch/rsi?
        if (CurrentVersion > version.Version && version.Version == 43)
        {
            using var transaction = database.BeginTransaction();

            // signal, add StochSurface and RsiSurface
            // Position and Signal table: TrendPercentage, split into primary or secundary trend
            database.Connection.Execute("alter table Signal rename column TrendPercentage to TrendPercentagePrimary", transaction);
            database.Connection.Execute("alter table Signal add column TrendPercentageSecondary TEXT null", transaction);
            database.Connection.Execute("alter table Signal add column RsiSurface TEXT null", transaction);
            database.Connection.Execute("alter table Signal add column StochSurface TEXT null", transaction);
            database.Connection.Execute("alter table Signal add column RsiSurface2 TEXT null", transaction);
            database.Connection.Execute("alter table Signal add column StochSurface2 TEXT null", transaction);

            database.Connection.Execute("alter table Position rename column TrendPercentage to TrendPercentagePrimary", transaction);
            database.Connection.Execute("alter table Position add column TrendPercentageSecondary TEXT null", transaction);
            database.Connection.Execute("alter table Position add column RsiSurface TEXT null", transaction);
            database.Connection.Execute("alter table Position add column StochSurface TEXT null", transaction);
            database.Connection.Execute("alter table Position add column RsiSurface2 TEXT null", transaction);
            database.Connection.Execute("alter table Position add column StochSurface2 TEXT null", transaction);

            // Unused fields
            try { database.Connection.Execute("alter table Symbol drop column TrendInfoDate", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Symbol drop column TrendPercentage", transaction); } catch { } // ignore

            // A much better fieldname
            database.Connection.Execute("alter table Signal rename column TrendIndicator to TrendInterval", transaction);
            database.Connection.Execute("alter table Position rename column TrendIndicator to TrendInterval", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 23-08-2025
        if (CurrentVersion > version.Version && version.Version == 44)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 28-08-2025 add week interval
        if (CurrentVersion > version.Version && version.Version == 45)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("insert into interval(intervalperiod, name, duration, constructfromid) values(15, '1w', 10080, 15)", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 02-09-2025, added HyperLiquid spot experimental
        if (CurrentVersion > version.Version && version.Version == 46)
        {
            using var transaction = database.BeginTransaction();

            // Problem, sqlite does not support dropping foreign key.
            // So we make the db corrupt because of "drop table tradeAccount!"
            try { database.Connection.Execute("drop table [TradeAccount]", transaction); } catch { } // ignore
            try { database.Connection.Execute("drop table [Zone]", transaction); } catch { } // has an accountid field

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 02-09-2025, added HyperLiquid Futures experimental
        if (CurrentVersion > version.Version && version.Version == 47)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 03-09-2025, added Kraken futures
        if (CurrentVersion > version.Version && version.Version == 48)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 04-09-2025, added BitMart
        if (CurrentVersion > version.Version && version.Version == 49)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 04-09-2025, correction, forgot to rename Position.Last10DaysEffective
        if (CurrentVersion > version.Version && version.Version == 50)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Position add LastXDaysEffective Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("update Position set LastXDaysEffective=Last10DaysEffective", transaction); } catch { } // ignore

            try { database.Connection.Execute("alter table Position drop column Last48Hours", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position drop column Last24HoursEffective", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position drop column Last10DaysEffective", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 04-09-2025, added BitMart
        if (CurrentVersion > version.Version && version.Version == 51)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 11-09-2025, added Bybit EU
        if (CurrentVersion > version.Version && version.Version == 52)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 18-10-2025
        // Kraken spot is unstable, high cpu and no signals
        // Bybit EU Futures does yet not have any symbols
        // HyperLiquid Spot does not have any symbols and Altrady doesn't support it
        // Kraken is not stable enough (memory overflow problems etc)
        // Store the symbol name of the exchange (the mapping is getting complicated)
        if (CurrentVersion > version.Version && version.Version == 53)
        {
            using var transaction = database.BeginTransaction();
            // Store the symbol name of the exchange (the mapping is getting quite complicated), give it a default
            try { database.Connection.Execute("alter table symbol add ExchangeName TEXT NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("update symbol set ExchangeName=Name", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 22-10-2025
        // Fix migration problems with the exchanges.
        if (CurrentVersion > version.Version && version.Version == 54)
        {
            using var transaction = database.BeginTransaction();

            // Has an accountid field whichs was not properly removed before (insert errors)
            try { database.Connection.Execute("drop table [Zone]", transaction); } catch { }

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 31-10-2025 Added SignalStatus
        if (CurrentVersion > version.Version && version.Version == 55)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute("alter table Signal add column SignalStatus TEXT null", transaction);
            database.Connection.Execute("alter table Position add column SignalStatus TEXT null", transaction);
            database.Connection.Execute("update Signal set SignalStatus=0", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 18-02-2026 Changed Zone.OpenTime and CloseTime to CandleTime
        if (CurrentVersion > version.Version && version.Version == 56)
        {
            using var transaction = database.BeginTransaction();

            // Both statements are optional: a database coming from version 46 or 54 already had
            // its Zone table dropped there (it is only recreated by CreateTables *after* the
            // migration finished), which made this step abort with "no such table: zone".
            try { database.Connection.Execute("alter table signal drop column [EventTime]", transaction); } catch { } // ignore
            try { database.Connection.Execute("drop table [zone]", transaction); } catch { } // ignore, already dropped in version 46/54

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 03-04-2026 Added Bitvavo (experiment) and Alpaca
        // There are no field changes, only version number for UpdateExchanges
        if (CurrentVersion > version.Version && version.Version == 57)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }



        //***********************************************************
        // 30-05-2026 Changed position
        if (CurrentVersion > version.Version && version.Version == 58)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute("alter table Position drop column Data", transaction);
            database.Connection.Execute("alter table Position add column EventText TEXT null", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 05-06-2026 (Emulator preperation)
        // - Signal.Backtest (+ adjust SQL for loading signals)
        if (CurrentVersion > version.Version && version.Version == 59)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute("alter table Signal drop column Backtest", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 05-06-2026 Emulator run-metadata
        // - Signal.EmulatorRunId  (NULL for live signals, FK to EmulatorRun)
        // - Position.EmulatorRunId (idem for positions)
        // The EmulatorRun table itself is created by Database.CreateTables() before
        // Migration.Execute runs, so it always exists when the FK targets resolve.
        // Same migration applies to the live DB; columns just stay NULL there and
        // the EmulatorRun table remains empty, invisible to the live workflow.
        if (CurrentVersion > version.Version && version.Version == 60)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute("alter table Signal add EmulatorRunId Integer null REFERENCES EmulatorRun(Id)", transaction);
            database.Connection.Execute("alter table Position add EmulatorRunId Integer null REFERENCES EmulatorRun(Id)", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 07-06-2026 Emulator run-metadata: snapshot of the scanner settings.json
        // - EmulatorRun.SettingsJson (full GlobalData.Settings at run start, so the exact
        //   configuration that produced a run can be inspected/restored later)
        // The EmulatorRun table is created by Database.CreateTables() before Migration.Execute,
        // so it always exists here. On the live DB the table stays empty; the column just rides
        // along unused.
        if (CurrentVersion > version.Version && version.Version == 61)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table EmulatorRun add SettingsJson Text null", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 07-06-2026 Emulator run outcome columns: replay period + position breakdown + profit
        // - EmulatorRun.FromDate / ToDate     (the replay window, so the grid can show the period)
        // - EmulatorRun.PositionsOpen/Won/Lost (outcome split, filled at run end)
        // - EmulatorRun.Profit                (summed realised result of the run)
        // Same migration on the live DB; the columns just ride along unused there.
        if (CurrentVersion > version.Version && version.Version == 62)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table EmulatorRun add FromDate Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add ToDate Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add PositionsOpen Integer not null default 0", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add PositionsWon Integer not null default 0", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add PositionsLost Integer not null default 0", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add Profit Text null", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 11-06-2026 Emulator run invested column: total invested capital of the closed positions,
        // so the Results grid can show the total return as a percentage of the investment.
        // Same migration on the live DB; the column just rides along unused there.
        if (CurrentVersion > version.Version && version.Version == 63)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table EmulatorRun add Invested Text null", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 12-06-2026 Persist the per-signal / per-position SL and TP levels (previously [Computed],
        // i.e. in-memory only). Columns added to both Signal and Position so the strategy-anchored
        // SL/TP survive an app restart instead of falling back to the default percentage TP.
        // 12-06-2026 Store the per-signal / per-position stop-loss as a distance percentage instead of
        // an absolute price (SlPrice, added in v65, is now a legacy/unused column). A percentage is
        // reference-independent: it maps straight onto Altrady and works for market orders.
        // 12-06-2026 Store the per-signal / per-position take-profit as a distance percentage too
        // (TpPrice, added in v65, is now a legacy/unused column). Same rationale as SlPercentage.
        if (CurrentVersion > version.Version && version.Version == 64)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Signal add TpPercentage Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Signal add SlPercentage Text null", transaction); } catch { } // ignore

            try { database.Connection.Execute("alter table Position add TpPercentage Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position add SlPercentage Text null", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 13-06-2026 Emulator run Label column: copied from the run config at run start so the Results
        // grid can show it directly, instead of deserializing ConfigJson per row (that per-row JSON
        // parse was what made the Results tab take ~10s to open). Same column on the live DB, unused.
        if (CurrentVersion > version.Version && version.Version == 65)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table EmulatorRun add Label Text null", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 13-06-2026 Per-run zones
        // - Zone.EmulatorRunId (NULL for live zones, FK to EmulatorRun)
        // Until now zones were shared across runs and wiped per run start to avoid look-ahead
        // contamination. Tagging each zone with its run lets ZoneDlz load only one run's zones, so
        // runs stay isolated/reproducible AND a finished run's zones survive for the chart to show.
        // The EmulatorRun table is created by Database.CreateTables() before Migration.Execute runs,
        // so the FK target always exists; on the live DB the column just stays NULL.
        if (CurrentVersion > version.Version && version.Version == 66)
        {
            using var transaction = database.BeginTransaction();
            try { database.Connection.Execute("alter table Zone add EmulatorRunId Integer null REFERENCES EmulatorRun(Id)", transaction); } catch { } // ignore
            try { database.Connection.Execute("CREATE INDEX IdxPositionEmulatorRunId ON Position(EmulatorRunId)", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 13-06-2026 Add signal id to releate position with signal
        if (CurrentVersion > version.Version && version.Version == 67)
        {
            using var transaction = database.BeginTransaction();
            // not needed any more
            //database.Connection.Execute("alter table Position add SignalId Integer null REFERENCES Signal(Id)", transaction);
            //database.Connection.Execute("CREATE INDEX IdxPositionSignalId ON Position(SignalId)", transaction);
            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 20-06-2026 Remove signal id again
        if (CurrentVersion > version.Version && version.Version == 68)
        {
            using var transaction = database.BeginTransaction();
            // not needed any more
            //try { database.Connection.Execute("drop INDEX IdxPositionSignalId", transaction); } catch { } // ignore
            //try { database.Connection.Execute("alter table Position drop column SignalId", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 21-06-2026 Emulator run timeout column: positions whose entry order never filled (status
        // Timeout) are now counted separately instead of falling into PositionsLost, since they never
        // became a real trade. Same migration on the live DB; the column rides along unused there.
        if (CurrentVersion > version.Version && version.Version == 69)
        {
            using var transaction = database.BeginTransaction();
            try { database.Connection.Execute("alter table EmulatorRun add PositionsTimeout Integer not null default 0", transaction); } catch { } // ignore

            // Its back, but without a fk
            try { database.Connection.Execute("alter table Position add SignalId Integer null", transaction); } catch { } // ignore
            try { database.Connection.Execute("CREATE INDEX IdxPositionSignalId ON Position(SignalId)", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 23-06-2026 Fixed TP/DCA grid anchor price (TpGridAnchorPrice), separate from
        // BreakEvenPrice: the fixed-percentage TP/DCA grid needs an anchor that shifts when a DCA
        // fills (averaging the cost basis) but stays put when a sibling TP fills (BreakEvenPrice
        // banks the realized profit into Returned/Quantity, which moved every still-open TP level).
        if (CurrentVersion > version.Version && version.Version == 70)
        {
            using var transaction = database.BeginTransaction();
            try { database.Connection.Execute("alter table Position add TpGridAnchorPrice Text null", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 05-07-2026 Persist zone touch/mitigation state and exchange-level zone checkpoint
        // - Zone.TouchCount / IsMitigated: survive scanner restarts so the count is not lost
        // - Exchange.LastZoneCheckTime: resume zone invalidation from this point instead of
        //   doing a full historical rescan after restart
        if (CurrentVersion > version.Version && version.Version == 71)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Exchange add LastZoneCheckTime TEXT NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Zone add TouchCount INTEGER NOT NULL DEFAULT 0", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Zone add IsMitigated INTEGER NOT NULL DEFAULT 0", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 22-07-2026 Persist SlMovedToBreakEven flag so the SL stays at break-even after a restart
        if (CurrentVersion > version.Version && version.Version == 72)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Position add SlMovedToBreakEven INTEGER NOT NULL DEFAULT 0", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 01-08-2026 Removing trading properties
        if (CurrentVersion > version.Version && version.Version == 73)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table PositionPart drop column EntryMethod", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table PositionPart drop column ProfitMethod", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 01-08-2026 Strategy2 column: the strategy name (e.g. "vbs"), set alongside the existing Strategy
        // enum column. Lets Signal/Position eventually be addressed by name instead of by the
        // CryptoSignalStrategy enum value (see the "TODO: Remove this enumeration" note on the enum).
        if (CurrentVersion > version.Version && version.Version == 74)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Signal add Strategy2 Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position add Strategy2 Text null", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 06-08-2026 PositionsCancelled column: track cancelled (replaced) positions separately
        // so they are excluded from won/lost statistics in emulator run results.
        if (CurrentVersion > version.Version && version.Version == 75)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table EmulatorRun add PositionsCancelled INTEGER NOT NULL DEFAULT 0", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 11-08-2026 Strategy by name. The Strategy column stops holding the CryptoSignalStrategy
        // enum value and starts holding the strategy name ("atrrb") - on Signal, Position and
        // PositionPart alike. Strategy2 was a short-lived companion column (database version 75)
        // that never reached most installations; it is dropped where it does exist.
        //
        // The map below is the LAST place the CryptoSignalStrategy values exist. It is written out
        // literally on purpose: this migration has to keep working after the enum is deleted from
        // the code, and it is the historical record of what those numbers meant. Bbma (42) and
        // StochDir (52) are absent because no plugin ever registered them; a row holding a value
        // that is not in the map keeps that value, so it stays visible instead of turning into null.
        //
        // The numbers were reused over time: 28 was AtrRb until 2026-06-19, then the strategy that
        // is now Vbs, and 0c73b955 (2026-07-23) gave it that name and renamed Bre to Dbr, neither
        // of them changing what the strategy does. Checked
        // against every database here: no row with 28/29/30 predates that renumbering, so mapping
        // them to today's names is correct. 20/22 (Stoch/SmaDist) were dropped in a93939e7
        // (2026-03-29) and only survive as history in a few old databases.
        if (CurrentVersion > version.Version && version.Version == 76)
        {
            using var transaction = database.BeginTransaction();

            (int Value, string Name)[] strategyNames =
            [
                (0, "jump"),
                (1, "sbm1"), (2, "sbm2"), (3, "sbm3"),
                (6, "stobb"), (7, "stobb.multi"),
                (10, "storsi"), (11, "storsi.multi"),
                (20, "stoch"), (22, "smadist"),   // removed experiments, still in old databases
                (25, "nwe"), (26, "nwe.np"), (27, "nwe.bb"),
                (28, "vbs"), (29, "atrrb"), (30, "dbr"), (31, "trend"),
                (43, "bbma.omni"),
                (53, "bbrsiengulfing"), (54, "ichimoku.kumo.breakout"), (55, "bbsqueeze"),
                (56, "supertrendbreakout"), (57, "kumosqueeze"),
                (60, "choch.primary"), (61, "choch.primary.pullback"),
                (62, "choch.secondary"), (63, "choch.secondary.pullback"),
                (1000, "dlz"), (1001, "dlz.near"), (1003, "fvg"),
                (1004, "smc"), (1006, "smc.rejection"),
            ];

            // CAST because PositionPart.Strategy is a TEXT column holding the number as text ("30")
            // where Signal and Position hold it as an integer - the cast makes one expression fit
            // all three.
            //
            // The WHERE is what makes this safe to run twice. CAST('atrrb' AS INTEGER) is 0 in
            // SQLite, so without it a second pass over already-converted rows would match "when 0"
            // and turn every strategy into "jump". Only rows that still hold a number are touched:
            // an integer (Signal/Position) or text starting with a digit (PositionPart). Names and
            // NULLs match neither and are left alone.
            string whenList = string.Concat(strategyNames.Select(s => $" when {s.Value} then '{s.Name}'"));
            foreach (string table in new[] { "Signal", "Position", "PositionPart" })
            {
                database.Connection.Execute(
                    $"update {table} set Strategy = case cast(Strategy as integer){whenList} else Strategy end " +
                    "where typeof(Strategy) = 'integer' or Strategy glob '[0-9]*'",
                    transaction: transaction);
            }

            try { database.Connection.Execute("alter table Signal drop column Strategy2", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position drop column Strategy2", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }

        //***********************************************************
        // 11-08-2026 LastLossDate on Symbol: close time of the last position that ended at a loss,
        // used by the loss cooldown (SettingsTrading.LossCooldownTime). Sits next to LastTradeDate,
        // which drives the two cooldowns that already existed.
        if (CurrentVersion > version.Version && version.Version == 77)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Symbol add LastLossDate TEXT NULL", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 12-08-2026 Kraken Futures reactivated. It was switched off because the symbols and the
        // candles were wrong: the symbol list was filtered on category "DeFi" (dropping BTC and
        // ETH, which are "Layer 1"), the trade snapshot Kraken sends on every (re)connect was
        // merged into the candle cache, and the history was stored in base volume while the live
        // candles hold quote volume. Empty step: only the version bump is needed, so that
        // UpdateExchanges() below picks up the new IsSupported for existing databases.
        if (CurrentVersion > version.Version && version.Version == 78)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 14-08-2026 HyperLiquid Spot reactivated. It was switched off for "having only 1 symbol",
        // but that was the 24 hour volume boundary of a much larger exchange being applied to it:
        // the exchange lists 324 pairs and about 11 of them trade over 250.000 a day. The boundary
        // is now stated per exchange (ExchangeOptions.MinimalVolume). Empty step: only the version
        // bump is needed, so that UpdateExchanges() below picks up the new IsSupported for existing
        // databases.
        if (CurrentVersion > version.Version && version.Version == 79)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 14-08-2026 BloFin Futures activated. It was added as an experiment and never worked: the
        // kline subscription was made on the scanner name (BTCUSDT) instead of the instrument id
        // (BTC-USDT) so not a single candle arrived, and the 24 hour volume was taken as a contract
        // count instead of an amount in the quote currency. Empty step: only the version bump is
        // needed, so that UpdateExchanges() below picks up the new IsSupported for existing databases.
        if (CurrentVersion > version.Version && version.Version == 80)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 14-08-2026 Alpaca activated. It was added as an experiment and never worked: every kline
        // group opened a data stream of its own while the account is allowed one, the inactivity check
        // restarted those streams every four minutes of the seventeen hours a day the stock market is
        // closed, a period without bars (a weekend) stopped the candle history for good, the history
        // was not corrected for stock splits and the volume was a number of shares where the rest of
        // the scanner works in the quote currency. Empty step: only the version bump is needed, so that
        // UpdateExchanges() below picks up the new IsSupported for existing databases.
        if (CurrentVersion > version.Version && version.Version == 81)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 14-08-2026 BitMart Futures activated. Both BitMart markets were added as an experiment and
        // never worked: the kline subscription was made on the scanner name (BTCUSDT) instead of the
        // pair name (BTC_USDT) so not a single candle arrived on the spot side, the spot price step
        // was taken from quote_increment (which is the quantity step, so DOGE_USDT rounded every price
        // to 0 and BTC_USDT overflowed the tick count), the futures price step was not read at all,
        // the spot candle limit asked for more candles per call than the endpoint accepts so the
        // history never got started, and the 24 hour volume was a base amount on the spot side and a
        // contract count on the futures side where the rest of the scanner works in the quote currency.
        // Both sides are repaired, but only the futures market is switched on: the spot market lists
        // 32 pairs in its default quote of which 6 stay above the volume boundary, against 1187
        // contracts and 92 symbols on the futures side.
        // Empty step: only the version bump is needed, so that UpdateExchanges() below picks up the
        // new IsSupported values of this version for existing databases - which is also what carries
        // the Coinbase activation.
        if (CurrentVersion > version.Version && version.Version == 82)
        {
            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 16-08-2026 Record the band-range statistics with every signal and position. BandRangeIndex
        // is the median Bollinger band width times the ratio between the favourable and the adverse
        // excursion after a band touch (see BandRangeTracker), BandRangeCount is the number of
        // completed excursions behind it - below ten the index is not filled at all. Nothing acts on
        // these two yet; they are stored so it can be measured afterwards whether signals on a wide,
        // well-behaved symbol really do perform better.
        if (CurrentVersion > version.Version && version.Version == 83)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute("alter table Signal add column BandRangeIndex TEXT null", transaction);
            database.Connection.Execute("alter table Signal add column BandRangeCount INTEGER null", transaction);
            database.Connection.Execute("alter table Position add column BandRangeIndex TEXT null", transaction);
            database.Connection.Execute("alter table Position add column BandRangeCount INTEGER null", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 23-08-2026 TpGridAnchorPrice renamed to TpGridBreakEvenPrice. It is not an "anchor", it is
        // simply the break-even price as anyone would compute it: the average buy price of the entry
        // and every DCA fill, plus the commission of both sides (0.1% in and 0.1% predicted out at
        // Binance Futures). The name came from the code and meant nothing to the reader, and it kept
        // being confused with the Position.BreakEvenPrice field next to it - which is a narrower
        // thing, the break-even of what is still HELD, so it only differs once profit is taken in
        // parts. With one take profit level at 100% the two are the same number throughout.
        // Renaming the column rather than adding a second one: a value that lives under two names is
        // exactly how the confusion started.
        if (CurrentVersion > version.Version && version.Version == 84)
        {
            using var transaction = database.BeginTransaction();

            // Three cases, and all three occur in the wild. The step that introduced the column
            // (version 70) swallows its own failure with an empty catch, so there are databases at
            // this version that never got it - the test database in bin\Debug is one. Renaming
            // blindly throws on those, and an empty catch here would hide a real failure just as
            // effectively, so ask the table what it has.
            List<string> columns = [.. database.Connection.Query<string>(
                "select name from pragma_table_info('Position')", transaction: transaction)];

            if (columns.Contains("TpGridBreakEvenPrice"))
            {
                // Already there - a database created after the rename, nothing to do.
            }
            else if (columns.Contains("TpGridAnchorPrice"))
                database.Connection.Execute("alter table Position rename column TpGridAnchorPrice to TpGridBreakEvenPrice", transaction);
            else
                database.Connection.Execute("alter table Position add column TpGridBreakEvenPrice TEXT null", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // 24-08-2026 Zone.IsMitigated renamed to Zone.ReachedMidpoint. "Mitigated" is a term from the
        // order-block school - the story that the unfilled orders which made this level are getting
        // filled as price comes back, so there is less left to push with. The column does not store
        // that story, it stores one fact: price has been at or past the middle of the zone. The name
        // said nothing about what it measures and could not be checked against a chart; this one can.
        // Renaming rather than adding a second column, for the same reason as version 85.
        if (CurrentVersion > version.Version && version.Version == 85)
        {
            using var transaction = database.BeginTransaction();

            // Same three cases as version 85: the step that added IsMitigated swallows its own
            // failure with an empty catch, so there are databases at this version that never got it.
            List<string> columns = [.. database.Connection.Query<string>(
                "select name from pragma_table_info('Zone')", transaction: transaction)];

            if (columns.Count == 0)
            {
                // There is a fourth case: no Zone table at all. Versions 46 and 54 drop it and it is
                // only recreated by CreateTables *after* the migration has finished, so every
                // database coming from below version 55 passes through here without one. The empty
                // column list then fell into the else below and the alter table ended the
                // application with "no such table: Zone" - seen in the field on 13-09-2026. Nothing
                // to migrate: CreateTables builds the table with ReachedMidpoint already in it.
            }
            else if (columns.Contains("ReachedMidpoint"))
            {
                // Already there - a database created after the rename, nothing to do.
            }
            else if (columns.Contains("IsMitigated"))
                database.Connection.Execute("alter table Zone rename column IsMitigated to ReachedMidpoint", transaction);
            else
                database.Connection.Execute("alter table Zone add ReachedMidpoint INTEGER NOT NULL DEFAULT 0", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 27-08-2026 Every derivatives market renamed from "<exchange> Futures" to
        // "<exchange> Perpetual", and the "Okx XPerp" market added. What the scanner follows on those
        // markets are perpetuals: contracts without an expiry date. "Futures" is the name of a
        // contract that DOES expire, which is exactly the product the scanner deliberately leaves
        // alone - so the old name pointed at the one thing it is not.
        //
        // The name is an identity here, not a label: UpdateExchanges() below matches the Exchange row
        // on it, the settings file holds it, and the candle database file is called "<name>.db". So
        // the rows are RENAMED rather than re-inserted, which keeps every symbol, signal and position
        // attached to their ExchangeId, and the candle files are renamed with them.
        if (CurrentVersion > version.Version && version.Version == 86)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute(
                "update Exchange set Name = replace(Name, ' Futures', ' Perpetual') where Name like '% Futures'",
                transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();

            RenameFuturesCandleDatabases();
        }


        // Which market inside the exchange a symbol lives on. HyperLiquid runs the markets that
        // outside parties deployed next to its own ("xyz:GOLD" beside "BTC"), and this column is
        // what separates them in the symbol list. Empty for everything that existed before, which
        // is exactly right: all of it came from the exchange's own market.
        if (CurrentVersion > version.Version && version.Version == 87)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute(
                "alter table Symbol add column SubMarket TEXT NOT NULL DEFAULT ''", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // The product a symbol is - SPOT, PERP, XPERP, or the market an outside party deployed - moves
        // into the name behind a dot, and SubMarket becomes that same field. Two things made this
        // necessary at once: one market can now hold several products (Okx Perpetual carries the swaps
        // and the X-Perps), and IsSymbolAccepted recognises a symbol by the name the exchange gave it
        // rather than by base + quote. Without the product in the name BTC-USDT and BTC-USDT-SWAP both
        // read BTCUSDT, and GlobalData.AddSymbol drops the second one without a word.
        //
        // Renaming symbols is cheap here: candles, positions and signals all refer to SymbolId, never
        // to the name. Only the black and white list hold a name, and their match now ignores the part
        // behind the dot, so the rules a user typed keep meaning what they meant.
        if (CurrentVersion > version.Version && version.Version == 88)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute("alter table Symbol rename column SubMarket to Product", transaction);

            // The deployer of a market used to sit IN FRONT of the base ("hyna:BTC" became HYNABTCUSDC),
            // which was the only way to keep that name unique before the product existed. It made the
            // base a lie - BTC is the coin, HYNABTC is not - and {BASE} in a link unusable. Now that the
            // product carries it, the base is the coin again.
            database.Connection.Execute(
                "update Symbol set Base = substr(Base, length(Product) + 1) " +
                " where Product <> '' and upper(substr(Base, 1, length(Product))) = upper(Product)", transaction);

            // Everything else came from a market that offers one product, so its trading type says
            // which. The numbers are the values of CryptoTradingType: Spot 0, Perpetual 1, XPerp 2.
            database.Connection.Execute(
                "update Symbol set Product = (select case e.TradingType" +
                "   when 0 then 'SPOT' when 1 then 'PERP' when 2 then 'XPERP' else '' end" +
                "   from Exchange e where e.Id = Symbol.ExchangeId)" +
                " where Product = ''", transaction);

            // The barometer symbols are ours, not an instrument of any exchange. Their name already
            // cannot collide with anything ($BMPUSDT), so they keep it unchanged.
            database.Connection.Execute("update Symbol set Product = '' where Name like '$BM%'", transaction);

            database.Connection.Execute("update Symbol set Product = upper(Product)", transaction);

            database.Connection.Execute(
                "update Symbol set Name = upper(Base) || upper(Quote) || " +
                " case when Product <> '' then '.' || Product else '' end", transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // The X-Perps of Okx no longer have a market of their own. They sit in Okx Perpetual now,
        // beside the swaps, told apart by their product - which is what the product in the name was
        // built for. Every data folder carries the full exchange list, so the row exists in all of
        // them and has to go everywhere.
        //
        // The symbols of that market go with it. They are not lost: Okx Perpetual fetches the same
        // contracts and gives them a row of its own, with the candles fetched again. Anything that
        // ever traded there would be kept - a position refers to a symbol - so the delete stops at
        // the first sign of one rather than tearing history out from under it.
        if (CurrentVersion > version.Version && version.Version == 89)
        {
            using var transaction = database.BeginTransaction();

            int? exchangeId = database.Connection.QueryFirstOrDefault<int?>(
                "select Id from Exchange where Name = 'Okx XPerp'", null, transaction);

            if (exchangeId.HasValue)
            {
                int traded = database.Connection.QueryFirstOrDefault<int>(
                    "select count(*) from Position where SymbolId in (select Id from Symbol where ExchangeId = @id)",
                    new { id = exchangeId.Value }, transaction);

                if (traded > 0)
                {
                    // Left alone on purpose, and said out loud: a market with a history behind it is
                    // not something to remove without the user knowing.
                    GlobalData.AddTextToLogTab($"Okx XPerp still has {traded} positions, so the market is kept. " +
                        "Its contracts are also in Okx Perpetual now.");
                }
                else
                {
                    database.Connection.Execute(
                        "delete from Signal where SymbolId in (select Id from Symbol where ExchangeId = @id)",
                        new { id = exchangeId.Value }, transaction);
                    database.Connection.Execute("delete from Symbol where ExchangeId = @id",
                        new { id = exchangeId.Value }, transaction);
                    database.Connection.Execute("delete from Exchange where Id = @id",
                        new { id = exchangeId.Value }, transaction);
                }
            }

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 30-08-2026 Run summary on EmulatorRun. Peak capital, the long/short split, the average
        // winner and loser, the position durations and the DCA breakdown are all derived from the
        // run's positions - and were therefore lost the moment those positions were archived away.
        // Session0 is the warning: 6.366 runs of which only the counters survive, so not one of them
        // can be put in a money table any more. Computing the summary at run end fixes that going
        // forward; EmulatorDb.RecalculateRuns fills it in for existing runs that still have their
        // positions.
        if (CurrentVersion > version.Version && version.Version == 90)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table EmulatorRun add PeakInvested TEXT NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add PeakPositions INTEGER NOT NULL DEFAULT 0", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add PositionsLong INTEGER NOT NULL DEFAULT 0", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add PositionsShort INTEGER NOT NULL DEFAULT 0", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add ProfitLong TEXT NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add ProfitShort TEXT NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add AverageWin TEXT NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add AverageLoss TEXT NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add AvgDurationSec REAL NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add MinDurationSec REAL NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add MaxDurationSec REAL NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add DcaBreakdownJson TEXT NULL", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 31-08-2026 Trailing profit lock. The level the stop trails at has to survive a restart:
        // recomputing it from the current candle would hand back the ground the position already
        // gained, which is the one thing a trailing stop must never do.
        if (CurrentVersion > version.Version && version.Version == 91)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Position add TrailingStopPrice TEXT NULL", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        if (CurrentVersion > version.Version && version.Version == 92)
        {
            using var transaction = database.BeginTransaction();

            // One line per position, so a run stays answerable after its positions are deleted.
            // This step only adds the room; step 93 fills it.
            try { database.Connection.Execute("alter table EmulatorRun add PositionDigestJson TEXT NULL", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        if (CurrentVersion > version.Version && version.Version == 93)
        {
            // Fill the digest of every run that still has its positions, so the emulator can start
            // clearing them without anything being lost. A live scanner database has no emulator
            // runs and is through this in a millisecond; the emulator's own session pays once.
            //
            // Deliberately NOT one big transaction: a session with hundreds of runs writes hundreds
            // of megabytes here, and an interrupted migration would have to roll all of it back and
            // do it again. Per run instead, and the version is only raised once every run has one -
            // so an interrupted run leaves the version at 93 and the next start picks up where it
            // stopped, skipping what is already filled.
            List<int> todo = database.Connection.Query<int>(
                "select r.Id from EmulatorRun r " +
                "where (r.PositionDigestJson is null or r.PositionDigestJson = '') " +
                "  and exists (select 1 from Position p where p.EmulatorRunId = r.Id)").AsList();

            foreach (int runId in todo)
            {
                string? digest = PositionDigest.Build(database, runId);
                if (digest == null)
                    continue;
                database.Connection.Execute(
                    "update EmulatorRun set PositionDigestJson = @digest where Id = @id",
                    new { digest, id = runId });
            }

            using var transaction = database.BeginTransaction();
            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        if (CurrentVersion > version.Version && version.Version == 94)
        {
            using var transaction = database.BeginTransaction();

            // The zones of the two HyperLiquid markets were computed on candles stored with a wrong
            // tick size: Perpetual on a Windows with a decimal comma (tick 1), Spot on every machine
            // until 17-08-2026 (the number of decimals assigned as the tick). CandleDatabase
            // .MigrateToVersion5 removes those candles and clears the dlz marker so the zone engine
            // redoes the history. Zones built on prices rounded to whole numbers, and on zeros for
            // every coin under 0.50, are not worth keeping. Only the live zones: a zone of an emulator
            // run belongs to that run's result, wrong or not.
            // Only when the table is there. A database coming from below version 55 had its Zone
            // table dropped by version 46/54 and does not get it back until CreateTables runs after
            // the migration, and this delete used to end the application with "no such table: Zone".
            // Such a database has no zones to clean up either, so skipping is the whole answer.
            int zones = 0;
            if (database.Connection.Query<string>(
                "select name from pragma_table_info('Zone')", transaction: transaction).Any())
                zones = database.Connection.Execute(
                    "delete from Zone where EmulatorRunId is null " +
                    "and ExchangeId in (select Id from Exchange where Name in ('HyperLiquid Perpetual', 'HyperLiquid Spot'))",
                    transaction: transaction);
            if (zones > 0)
                GlobalData.AddTextToLogTab($"Database version 95: {zones} zone(s) of HyperLiquid removed, they are rebuilt from the refetched candles");

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        if (CurrentVersion > version.Version && version.Version == 95)
        {
            // Foreign keys OFF for the drop, and OUTSIDE the transaction because the pragma is a
            // no-op inside one. BarometerSnapshot references EmulatorRun, and with enforcement on
            // SQLite turns a DROP TABLE into a delete plus a constraint check PER ROW - on the
            // 5.566.145 rows this table reached that is the hours-long drop we already ran into
            // once (see EmulatorDb.PurgeBeforeRun). Restored to what it was, not blindly to on:
            // Microsoft.Data.Sqlite pools the native handle per connection string.
            int previousForeignKeys = database.Connection.ExecuteScalar<int>("PRAGMA foreign_keys");
            database.Connection.Execute("PRAGMA foreign_keys = OFF");
            try
            {
                database.Connection.Execute("DROP TABLE IF EXISTS BarometerSnapshot");
            }
            finally
            {
                database.Connection.Execute($"PRAGMA foreign_keys = {previousForeignKeys}");
            }

            using var transaction = database.BeginTransaction();

            // BarometerSnapshot is gone: the emulator now writes its barometer into the candles of
            // the $BMP/$BMX symbols, the same place the live scanner has always put it, so the table
            // held a second copy of a measurement the candle format already carries. Its own summary
            // named the reason it existed - "which the emulator does not write" - and that reason no
            // longer holds.
            //
            // It was never cleared either: the purge before a run did not cover it, so it grew with
            // every run instead of with one. On this machine it reached 5.566.145 rows over 151 runs,
            // most of the 1,27 GB the database had grown to, and the write-ahead log that came with
            // it made a run fail with "database is locked" on 04-09-2026.
            //
            // Nothing reads it: only the emulator wrote it, and what a finished run needs sits on the
            // run row and on the position (Barometer15m..Barometer1d).
            GlobalData.AddTextToLogTab("Database version 96: BarometerSnapshot removed, the barometer lives in the $BMP/$BMX candles");

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        if (CurrentVersion > version.Version && version.Version == 96)
        {
            using var transaction = database.BeginTransaction();

            // The band range index is gone. It was recorded with every signal and position from
            // 16-08-2026 (version 78) to see whether a symbol with room between its Bollinger bands
            // and well-behaved excursions traded better. Measured on the dbr setup that earns money
            // (stop-loss 3%, take-profit 7.5%): without the filter 2.294 positions and +547,86 USDT,
            // with it at 2.0 only 1.404 positions and -239,04 USDT, at 3.5 just 528 positions and
            // -103,56 USDT. Not only fewer trades but WORSE ones - the profit per position turned
            // from +0,24 to -0,17 - so the index selected against us. The tracker behind it also
            // cost about a quarter of the indicator warm-up time.
            //
            // The columns go with it: their only reader was the grid that no longer exists.
            database.Connection.Execute("alter table Signal drop column BandRangeIndex", transaction);
            database.Connection.Execute("alter table Signal drop column BandRangeCount", transaction);
            database.Connection.Execute("alter table Position drop column BandRangeIndex", transaction);
            database.Connection.Execute("alter table Position drop column BandRangeCount", transaction);
            GlobalData.AddTextToLogTab("Database version 97: band range index removed from Signal and Position");

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 17-09-2026 Repair Symbol.ExchangeName where it was never filled.
        //
        // The column arrived in version 53, which adds it as TEXT NULL and then fills it from Name.
        // CreateTables declares it NOT NULL, so a database built from scratch cannot carry an empty
        // one - but a migrated table keeps the nullable declaration for good, and any build that
        // does not know the column writes rows without it. That is what happened in the field: a
        // data folder shared with an older scanner collected symbols with ExchangeName NULL.
        //
        // One such row was enough to stop the scanner. SymbolListName and SymbolListExchangeName are
        // SortedList<string, ...>, GlobalData.AddSymbol keys into them, and a null key throws -
        // leaving every later symbol unloaded. AddSymbol now skips and reports those rows instead,
        // but skipping means the symbol stays invisible, so the data itself is put right here.
        //
        // Name is the same value version 53 would have used. A row without a Name cannot be repaired
        // from within the database; it is only counted, so the number shows up in the log rather
        // than the symbol quietly staying away.
        if (CurrentVersion > version.Version && version.Version == 97)
        {
            using var transaction = database.BeginTransaction();

            int repaired = database.Connection.Execute(
                "update Symbol set ExchangeName = Name " +
                "where (ExchangeName is null or ExchangeName = '') and Name is not null and Name <> ''",
                transaction: transaction);
            if (repaired > 0)
                GlobalData.AddTextToLogTab($"Database version 98: {repaired} symbol(s) had no ExchangeName, filled from the symbol name");

            int unrepairable = database.Connection.ExecuteScalar<int>(
                "select count(*) from Symbol where Name is null or Name = ''",
                transaction: transaction);
            if (unrepairable > 0)
                GlobalData.AddErrorToLogTab($"Database version 98: {unrepairable} symbol(s) have no name at all and are skipped while loading");

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        if (CurrentVersion > version.Version && version.Version == 98)
        {
            using var transaction = database.BeginTransaction();

            // Which build produced a run could not be answered: GitSha is only filled when the
            // emulator runs from a working copy and the change was committed, which on this machine
            // is 65 of 1473 runs and none of the MAC ones. The write time of the emulator's own
            // assembly changes with every build and costs no tracked file.
            //
            // Guarded like every other EmulatorRun column: a database from before the emulator has no
            // EmulatorRun table, so CreateTables builds it with BuildStamp already in it before the
            // migration runs, and the alter then failed with "duplicate column name: BuildStamp".
            try { database.Connection.Execute("alter table EmulatorRun add column BuildStamp text", transaction); } catch { } // ignore
            GlobalData.AddTextToLogTab("Database version 99: EmulatorRun records the build date of "
                + "the binary that made the run");

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // The deepest capital drawdown of a run, next to the peak capital it already stores (open
        // point 47). Computed at run end from the daily AssetSnapshot rows; existing runs get it
        // through the recalculation in the emulator, as long as their snapshots are still there.
        if (CurrentVersion > version.Version && version.Version == 99)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table EmulatorRun add MaxDrawdownPercentage TEXT NULL", transaction); } catch { } // ignore
            GlobalData.AddTextToLogTab("Database version 100: EmulatorRun records the deepest capital drawdown of the run");

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // The market breadth (percentage of rising coins, 1h) at the moment of the signal, on the
        // signal and on the position, so it can be measured whether signals in a broad market do
        // better (open point 11, phase 2).
        if (CurrentVersion > version.Version && version.Version == 100)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Signal add MarketBreadth1h TEXT NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position add MarketBreadth1h TEXT NULL", transaction); } catch { } // ignore
            GlobalData.AddTextToLogTab("Database version 101: signals and positions record the market breadth (1h)");

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // This step was numbered 96 as well, next to the band range step of 05-09-2026, so it never
        // ran: the band range step comes first and leaves the database at 97. Renumbered to 101 on
        // 28-09-2026. Runs that already have a start capital are skipped, so it is safe where it did run.
        if (CurrentVersion > version.Version && version.Version == 101)
        {
            using var transaction = database.BeginTransaction();

            // Runs from before the run configuration carried a start capital have no StartCapital in
            // their ConfigJson, so the results grid shows no Return % for them - 403 of the 1290 runs
            // on this machine, ids 1 to 420.
            //
            // Ten thousand is not a guess. EmulatorRunConfig.StartCapital has defaulted to 10000 for
            // as long as the field has existed, and PaperAssets handed that same fallback out, so
            // those runs really did start on it; the number simply was not written down yet. Checked
            // as well: the highest peak capital among them is 3.322, so a balance of 10000 would not
            // have constrained a single one of them even if it had been enforced (which it was not -
            // the balances only started limiting the trader on 27-08-2026, after all of these).
            //
            // Replaying them instead was the alternative and it is the wrong one: 403 runs of about
            // twenty minutes is over 130 hours, and the code has moved on so far that it would not
            // restore those runs, it would replace them with different numbers under the same label.
            List<(int Id, string Config)> runs = database.Connection.Query<(int, string)>(
                "select Id, ConfigJson from EmulatorRun where ConfigJson is not null and ConfigJson <> ''",
                transaction: transaction).AsList();

            int filled = 0;
            foreach ((int id, string config) in runs)
            {
                try
                {
                    if (System.Text.Json.Nodes.JsonNode.Parse(config) is not System.Text.Json.Nodes.JsonObject obj)
                        continue;
                    if (obj["StartCapital"] != null && obj["StartCapital"]!.GetValue<decimal>() > 0)
                        continue;

                    obj["StartCapital"] = 10000m;
                    database.Connection.Execute(
                        "update EmulatorRun set ConfigJson = @config where Id = @id",
                        new { config = obj.ToJsonString(), id }, transaction);
                    filled++;
                }
                catch (System.Text.Json.JsonException)
                {
                    // A configuration that cannot be read is left exactly as it is: one run without a
                    // percentage is better than a row rewritten on a guess.
                }
            }
            if (filled > 0)
                GlobalData.AddTextToLogTab($"Database version 102: start capital of 10.000 recorded on {filled} older run(s), so they show a return percentage again");

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // What was under water while a run was going, kept on the run row. The daily AssetSnapshot
        // rows value the open positions at the price of the day, but they are dropped before the next
        // run (EmulatorDb.PurgeBeforeRun) and only a percentage of the whole account survived - over
        // 20.000 of start capital that read as 0,14% for a fall of 28 USDT, and nobody looked at it.
        // Existing runs keep these empty: their snapshots are gone.
        if (CurrentVersion > version.Version && version.Version == 102)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table EmulatorRun add OpenDrawdown TEXT NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add OpenDrawdownDate TEXT NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add EquityCurveJson TEXT NULL", transaction); } catch { } // ignore
            GlobalData.AddTextToLogTab("Database version 103: EmulatorRun records the fall including open positions, in USDT, and the daily account value");

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // The position digests stored compressed, and the three risk checks of the run report kept
        // as plain columns. The digests were 556 MB of the 718 MB emulator database (04-10-2026);
        // gzipped they are a fraction of that. A query cannot look inside a compressed digest, so
        // what beste-runs.sql read from it - months in profit, the longest loser, the worst
        // position, the profit without the ten best trades - is worked out here once per run and stored next to it (see RunRiskMetrics).
        //
        // Per run and not one big transaction, for the same reason as version 94: an interrupted
        // migration picks up where it stopped. A run counts as done once its digest carries the
        // compressed prefix; the version is only raised when every run is. The freed space comes back
        // with the next VACUUM (the emulator runs one when a queue is finished).
        if (CurrentVersion > version.Version && version.Version == 103)
        {
            try { database.Connection.Execute("alter table EmulatorRun add MonthsInProfit INTEGER NULL"); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add MonthsTotal INTEGER NULL"); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add LongestLoserDays TEXT NULL"); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add WorstPositionPercentage TEXT NULL"); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add ProfitWithoutBestTen TEXT NULL"); } catch { } // ignore

            List<(int Id, DateTime FromDate, DateTime ToDate)> todo = database.Connection.Query<(int, DateTime, DateTime)>(
                "select Id, FromDate, ToDate from EmulatorRun " +
                "where PositionDigestJson is not null and PositionDigestJson <> '' " +
                "  and PositionDigestJson not like @prefix",
                new { prefix = PositionDigest.CompressedPrefix + "%" }).AsList();

            if (todo.Count > 0)
                GlobalData.AddTextToLogTab($"Database version 104: compressing the position digest of {todo.Count} emulator run(s)...");

            int done = 0;
            foreach ((int runId, DateTime fromDate, DateTime toDate) in todo)
            {
                string? digest = database.Connection.ExecuteScalar<string?>(
                    "select PositionDigestJson from EmulatorRun where Id = @id", new { id = runId });
                RunRiskMetrics? metrics = null;
                try { metrics = RunRiskMetrics.FromDigest(digest, fromDate, toDate); } catch { } // a damaged digest keeps empty metrics

                database.Connection.Execute(
                    "update EmulatorRun set PositionDigestJson = @digest, MonthsInProfit = @monthsInProfit, " +
                    "MonthsTotal = @monthsTotal, LongestLoserDays = @longestLoser, WorstPositionPercentage = @worst, " +
                    "ProfitWithoutBestTen = @withoutBestTen where Id = @id",
                    new
                    {
                        digest = PositionDigest.Pack(digest),
                        monthsInProfit = metrics?.MonthsInProfit,
                        monthsTotal = metrics?.MonthsTotal,
                        longestLoser = metrics?.LongestLoserDays,
                        worst = metrics?.WorstPositionPercentage,
                        withoutBestTen = metrics?.ProfitWithoutBestTen,
                        id = runId,
                    });

                if (++done % 100 == 0)
                    GlobalData.AddTextToLogTab($"Database version 104: {done} of {todo.Count} digests compressed");
            }

            // The settings and configuration of every run stored flat as well: the indentation was
            // a third of those two columns (39,8 MB against 27,1 MB on Session1).
            List<int> indented = database.Connection.Query<int>(
                "select Id from EmulatorRun where SettingsJson like @newline or ConfigJson like @newline",
                new { newline = "%" + (char)10 + "%" }).AsList();
            foreach (int runId in indented)
            {
                (string? settingsJson, string? configJson) = database.Connection.QuerySingle<(string?, string?)>(
                    "select SettingsJson, ConfigJson from EmulatorRun where Id = @id", new { id = runId });
                database.Connection.Execute(
                    "update EmulatorRun set SettingsJson = @settings, ConfigJson = @config where Id = @id",
                    new { settings = JsonCompact.Flatten(settingsJson), config = JsonCompact.Flatten(configJson) ?? "", id = runId });
            }

            using var transaction = database.BeginTransaction();
            GlobalData.AddTextToLogTab("Database version 104: position digests stored compressed, risk checks stored per run");
            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 08-10-2026 Trailing last take profit. Like TrailingStopPrice the level has to survive a
        // restart, otherwise the trail would restart from the current candle.
        if (CurrentVersion > version.Version && version.Version == 104)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Position add TakeProfitTrailStopPrice TEXT NULL", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 16-10-2026 Real fee rates (taker, lowest tier) instead of the 0.1% that was set for every exchange.
        // The rates come from CryptoDatabase.CreateExchangeList. Altrady's paper account charges 0.05% per side on Binance Perpetual.
        if (CurrentVersion > version.Version && version.Version == 105)
        {
            using var transaction = database.BeginTransaction();

            foreach (var e in CryptoDatabase.CreateExchangeList())
                database.Connection.Execute("update Exchange set FeeRate=@feeRate where Name=@name",
                    new { feeRate = e.TakerFeeRate.ToString(System.Globalization.CultureInfo.InvariantCulture), name = e.Name }, transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 17-10-2026 A DCA ladder of its own per signal and position (DcaLevels, see Trader.DcaLadder):
        // a strategy that puts its DCAs on its own price levels (mac on the cloud lines) hands them over.
        if (CurrentVersion > version.Version && version.Version == 106)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Signal add DcaLevels Text null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position add DcaLevels Text null", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 19-10-2026 The unrealised PnL of an emulator run per side, so the total PnL can be shown per side.
        if (CurrentVersion > version.Version && version.Version == 107)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table EmulatorRun add UnrealizedPnlLong TEXT NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add UnrealizedPnlShort TEXT NULL", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 19-10-2026 The unrealised PnL per side filled in for the runs written before version 108, so
        // Total PnL Long/Short can be compared over the older runs as well. Only where the position
        // digest says it exactly: open positions on one side only (or none). Runs with open longs AND
        // shorts stay empty, the digest has no quantities to value them with (see RunUnrealizedSplit).
        if (CurrentVersion > version.Version && version.Version == 108)
        {
            using var transaction = database.BeginTransaction();

            // The unrealised PnL as the Results grid computes it: last minus first value of the
            // equity curve, minus the realised profit.
            List<(int Id, int PositionsOpen, double Unrealized)> todo = database.Connection.Query<(int, int, double)>(
                "select Id, PositionsOpen, " +
                "  CAST(json_extract(EquityCurveJson, '$.rows[#-1][1]') AS REAL) - CAST(json_extract(EquityCurveJson, '$.rows[0][1]') AS REAL) " +
                "  - CAST(Profit AS REAL) " +
                "from EmulatorRun " +
                "where UnrealizedPnlLong is null and UnrealizedPnlShort is null " +
                "  and EquityCurveJson is not null and EquityCurveJson <> '' " +
                "  and json_extract(EquityCurveJson, '$.rows[0][1]') is not null", transaction: transaction).AsList();

            int filled = 0;
            foreach ((int runId, int positionsOpen, double unrealized) in todo)
            {
                string? digest = database.Connection.ExecuteScalar<string?>(
                    "select PositionDigestJson from EmulatorRun where Id = @id", new { id = runId }, transaction);
                (decimal Long, decimal Short)? split = null;
                try { split = RunUnrealizedSplit.Split(digest, positionsOpen, (decimal)unrealized); } catch { } // a damaged digest stays empty
                if (split == null)
                    continue;

                database.Connection.Execute(
                    "update EmulatorRun set UnrealizedPnlLong = @unrealizedLong, UnrealizedPnlShort = @unrealizedShort where Id = @id",
                    new { unrealizedLong = split.Value.Long, unrealizedShort = split.Value.Short, id = runId }, transaction);
                filled++;
            }

            if (todo.Count > 0)
                GlobalData.AddTextToLogTab($"Database version 109: unrealised PnL per side filled in for {filled} of {todo.Count} emulator run(s)");

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 25-10-2026 How much of the account was at work in trades per emulator run: the average capital
        // in trades, the exposure (that average against the average account value) and the time in
        // market, see RunCapitalUse. A run that still has its positions gets the exact figures from its
        // fills; the others an estimate from the position digest, marked as such because it runs high.
        // Read first and written in one transaction afterwards: the calculation queries the connection
        // itself and cannot run inside the transaction.
        if (CurrentVersion > version.Version && version.Version == 109)
        {
            try { database.Connection.Execute("alter table EmulatorRun add AvgInvested TEXT NULL"); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add ExposurePercentage TEXT NULL"); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add TimeInMarketPercentage TEXT NULL"); } catch { } // ignore
            try { database.Connection.Execute("alter table EmulatorRun add CapitalUseEstimated INTEGER NULL"); } catch { } // ignore

            HashSet<int> withPositions = [.. database.Connection.Query<int>(
                "select distinct EmulatorRunId from Position where EmulatorRunId is not null")];
            List<(int Id, DateTime FromDate, DateTime ToDate)> todo = database.Connection.Query<(int, DateTime, DateTime)>(
                "select Id, FromDate, ToDate from EmulatorRun " +
                "where CapitalUseEstimated is null and FromDate is not null and ToDate is not null").AsList();

            if (todo.Count > 0)
                GlobalData.AddTextToLogTab($"Database version 110: working out the capital use of {todo.Count} emulator run(s)...");

            List<(int Id, RunCapitalUse CapitalUse)> found = [];
            foreach ((int runId, DateTime fromDate, DateTime toDate) in todo)
            {
                RunCapitalUse? capitalUse = null;
                try
                {
                    string? curve = database.Connection.ExecuteScalar<string?>(
                        "select EquityCurveJson from EmulatorRun where Id = @id", new { id = runId });
                    decimal? accountValue = RunCapitalUse.AverageAccountValue(curve);
                    if (withPositions.Contains(runId))
                        capitalUse = RunCapitalUse.FromFills(database.Connection, runId, fromDate, toDate, accountValue);
                    else
                    {
                        string? digest = database.Connection.ExecuteScalar<string?>(
                            "select PositionDigestJson from EmulatorRun where Id = @id", new { id = runId });
                        capitalUse = RunCapitalUse.FromDigest(PositionDigest.Unpack(digest), fromDate, toDate, accountValue);
                    }
                }
                catch { } // a damaged digest or curve stays empty
                if (capitalUse != null)
                    found.Add((runId, capitalUse.Value));
            }

            using var transaction = database.BeginTransaction();

            foreach ((int runId, RunCapitalUse capitalUse) in found)
                database.Connection.Execute(
                    "update EmulatorRun set AvgInvested = @avgInvested, ExposurePercentage = @exposure, " +
                    "TimeInMarketPercentage = @timeInMarket, CapitalUseEstimated = @estimated where Id = @id",
                    new
                    {
                        avgInvested = capitalUse.AvgInvested,
                        exposure = capitalUse.ExposurePercentage,
                        timeInMarket = capitalUse.TimeInMarketPercentage,
                        estimated = capitalUse.Estimated,
                        id = runId,
                    }, transaction);

            if (todo.Count > 0)
                GlobalData.AddTextToLogTab($"Database version 110: capital use filled in for {found.Count} of {todo.Count} emulator run(s), " +
                    $"{found.Count(f => !f.CapitalUse.Estimated)} exactly from the fills");

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        //***********************************************************
        // 31-10-2026 The paper account and the quote coins per exchange. The balances, the capital line
        // and its ledger get the exchange they belong to, and the Default column of Paper assets moves
        // from the settings file into the asset row. The rows already there get no exchange here: the
        // migration runs before the settings are read, so it does not know which exchange that is. The
        // first exchange that is activated claims them (ExchangeSettingsStore.ClaimUnassignedRows), and
        // that is the exchange they were made on. The Quote table itself is made by CreateTables.
        if (CurrentVersion > version.Version && version.Version == 110)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Asset add ExchangeId INTEGER NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Asset add DefaultTotal TEXT NOT NULL DEFAULT '0'", transaction); } catch { } // ignore
            try { database.Connection.Execute("CREATE INDEX IdxAssetExchangeId ON Asset(ExchangeId)", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table AssetSnapshot add ExchangeId INTEGER NULL", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table AssetAdjustment add ExchangeId INTEGER NULL", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Version 112 (31-10-2026): one balance per coin per exchange. The emulator could leave a second
        // row for a coin with a default (an empty row with the default, and one with the balance), see
        // PaperAssets.ResetAssets. Such pairs are merged into the oldest row before the unique index
        // can be made.
        if (CurrentVersion > version.Version && version.Version == 111)
        {
            using var transaction = database.BeginTransaction();

            MergeDuplicateAssets(database, transaction);
            try { database.Connection.Execute("CREATE UNIQUE INDEX IdxAssetExchangeIdName ON Asset(ExchangeId, Name)", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Version 113 (03-11-2026): a maker and a taker rate per exchange. FeeRate held the taker rate and was
        // charged on every order; Altrady charges a filled limit order the maker rate (HyperLiquid 0.015
        // against 0.045 taker), so the paper administration ended up with higher fees and a higher TP.
        // The column keeps its place under its proper name; both rates are then set to the defaults of
        // CryptoDatabase.CreateExchangeList (Coinbase changed its tiers on 16-09-2026).
        if (CurrentVersion > version.Version && version.Version == 112)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute("alter table Exchange rename column FeeRate to TakerFeeRate", transaction);
            database.Connection.Execute("alter table Exchange add MakerFeeRate TEXT not NULL default 0.1", transaction);
            foreach (var e in CryptoDatabase.CreateExchangeList())
                database.Connection.Execute("update Exchange set TakerFeeRate=@takerFeeRate, MakerFeeRate=@makerFeeRate where Name=@name",
                    new
                    {
                        takerFeeRate = e.TakerFeeRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        makerFeeRate = e.MakerFeeRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        name = e.Name
                    }, transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Version 114 (07-11-2026): the interval of the zone a signal is about, so the chart and TradingView
        // open a fvgladder signal or position (1m) on the 1h or 4h gap it trades. Display only.
        if (CurrentVersion > version.Version && version.Version == 113)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Signal add ZoneIntervalId INTEGER null", transaction); } catch { } // ignore
            try { database.Connection.Execute("alter table Position add ZoneIntervalId INTEGER null", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Version 115 (20-11-2026): manual "Position remove stop loss" override. Defaults to 0 (false)
        // for every existing position, so nothing changes until the menu item is used.
        if (CurrentVersion > version.Version && version.Version == 114)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Position add StopLossDisabled INTEGER NOT NULL DEFAULT 0", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Version 116 (24-11-2026): the funding settled on a position (received positive, paid negative),
        // part of its profit. Null for every existing position, which reads as zero.
        if (CurrentVersion > version.Version && version.Version == 115)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Position add Funding TEXT NULL", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Version 117 (05-12-2026): the market state per whole hour of an emulator run, drawn under the
        // capital line. Null for every existing run: those were never measured.
        if (CurrentVersion > version.Version && version.Version == 116)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table EmulatorRun add MarketStateJson TEXT NULL", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Version 118 (10-12-2026): the Ulcer Index of an emulator run, from its daily account values.
        // Filled in from the stored equity curve for the runs that have one; read first and written in
        // one transaction afterwards, like version 110.
        if (CurrentVersion > version.Version && version.Version == 117)
        {
            try { database.Connection.Execute("alter table EmulatorRun add UlcerIndex TEXT NULL"); } catch { } // ignore

            List<int> todo = database.Connection.Query<int>(
                "select Id from EmulatorRun where UlcerIndex is null and EquityCurveJson is not null and EquityCurveJson <> ''").AsList();

            List<(int Id, decimal UlcerIndex)> found = [];
            foreach (int runId in todo)
            {
                try
                {
                    string? curve = database.Connection.ExecuteScalar<string?>(
                        "select EquityCurveJson from EmulatorRun where Id = @id", new { id = runId });
                    decimal? ulcerIndex = Trader.AccountReturn.UlcerIndex(curve);
                    if (ulcerIndex != null)
                        found.Add((runId, ulcerIndex.Value));
                }
                catch { } // a damaged curve stays empty
            }

            using var transaction = database.BeginTransaction();

            foreach ((int runId, decimal ulcerIndex) in found)
                database.Connection.Execute("update EmulatorRun set UlcerIndex = @ulcerIndex where Id = @id",
                    new { ulcerIndex, id = runId }, transaction);

            if (todo.Count > 0)
                GlobalData.AddTextToLogTab($"Database version 118: Ulcer Index filled in for {found.Count} of {todo.Count} emulator run(s)");

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Version 119 (10-12-2026): the number of positions of an emulator run that closed with status
        // Expired (their maximum duration ran out). Zero for every existing run: the status is new.
        if (CurrentVersion > version.Version && version.Version == 118)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table EmulatorRun add PositionsExpired INTEGER NOT NULL DEFAULT 0", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Version 120 (11-12-2026): the state of an emulator run at its end (open positions with their
        // parts, steps, orders and trades, balances, pause rules, cooldowns, waiting signals), so a run
        // can later be extended with a new period. Null for every existing run: never captured.
        if (CurrentVersion > version.Version && version.Version == 119)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table EmulatorRun add RunStateJson TEXT NULL", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Version 121 (12-12-2026): the table EmulatorRun rebuilt with its large text columns last, plus
        // the start capital, the asset-management switch and the number of quote coins as columns of
        // their own (EmulatorRunTable). The columns added after 04-10-2026 sat behind the position
        // digest and the market state, so every read of the Results grid walked about a megabyte per run.
        // The usual rebuild of SQLite (create, copy, drop, rename) with the foreign keys off: with them
        // on, dropping the old table would take the rows that point to it along.
        if (CurrentVersion > version.Version && version.Version == 120)
        {
            bool foreignKeys = database.Connection.ExecuteScalar<long>("PRAGMA foreign_keys") == 1;
            database.Connection.Execute("PRAGMA foreign_keys = OFF");
            try
            {
                using var transaction = database.BeginTransaction();

                long? sequence = database.Connection.ExecuteScalar<long?>(
                    "select seq from sqlite_sequence where name = 'EmulatorRun'", transaction: transaction);
                HashSet<string> existing = new(database.Connection.Query<string>(
                    "select name from pragma_table_info('EmulatorRun')", transaction: transaction), StringComparer.OrdinalIgnoreCase);
                string columns = string.Join(", ", EmulatorRunTable.ColumnNames.Where(existing.Contains));

                database.Connection.Execute("DROP TABLE IF EXISTS EmulatorRun_new", transaction: transaction);
                database.Connection.Execute(EmulatorRunTable.CreateSql("EmulatorRun_new"), transaction: transaction);
                int copied = database.Connection.Execute(
                    $"insert into EmulatorRun_new ({columns}) select {columns} from EmulatorRun", transaction: transaction);
                database.Connection.Execute("DROP TABLE EmulatorRun", transaction: transaction);
                database.Connection.Execute("ALTER TABLE EmulatorRun_new RENAME TO EmulatorRun", transaction: transaction);
                database.Connection.Execute("CREATE INDEX IF NOT EXISTS IdxEmulatorRunId ON EmulatorRun(Id)", transaction: transaction);
                // The next run must not get the Id of a run that was deleted
                if (sequence != null)
                {
                    database.Connection.Execute("delete from sqlite_sequence where name = 'EmulatorRun'", transaction: transaction);
                    database.Connection.Execute("insert into sqlite_sequence (name, seq) values ('EmulatorRun', @sequence)",
                        new { sequence }, transaction);
                }
                database.Connection.Execute(EmulatorRunTable.FillDerivedSql, transaction: transaction);

                if (copied > 0)
                    GlobalData.AddTextToLogTab($"Database version 121: table EmulatorRun rebuilt with the large columns last ({copied} run(s))");

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }
            finally
            {
                database.Connection.Execute($"PRAGMA foreign_keys = {(foreignKeys ? "ON" : "OFF")}");
            }
        }


        // Version 122 (14-12-2026): the manual order of a run that is prepared but not run yet (Result
        // "draft"/"hold"/"queued" - see EmulatorDb) - lower goes first. Null for every existing run.
        if (CurrentVersion > version.Version && version.Version == 121)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table EmulatorRun add QueuePriority INTEGER NULL", transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Version 123 (14-12-2026): the System Quality Number of the closed trades of every run
        // (RunRiskMetrics), worked out from the position digest like the other risk checks of version
        // 104. Per run and not one big transaction, so an interrupted migration picks up where it
        // stopped: a run with a digest and no number yet is still to do. Afterwards the table is built
        // again in the column order of EmulatorRunTable (as version 121 did), so this column and
        // QueuePriority of version 122 stand before the large text columns instead of after them.
        if (CurrentVersion > version.Version && version.Version == 122)
        {
            try { database.Connection.Execute("alter table EmulatorRun add SystemQualityNumber TEXT NULL"); } catch { } // ignore

            List<(int Id, DateTime FromDate, DateTime ToDate)> todo = database.Connection.Query<(int, DateTime, DateTime)>(
                "select Id, FromDate, ToDate from EmulatorRun " +
                "where SystemQualityNumber is null and PositionDigestJson is not null and PositionDigestJson <> ''").AsList();

            if (todo.Count > 0)
                GlobalData.AddTextToLogTab($"Database version 123: the System Quality Number of {todo.Count} emulator run(s)...");

            int done = 0;
            foreach ((int runId, DateTime fromDate, DateTime toDate) in todo)
            {
                string? stored = database.Connection.ExecuteScalar<string?>(
                    "select PositionDigestJson from EmulatorRun where Id = @id", new { id = runId });
                decimal? quality = null;
                try { quality = RunRiskMetrics.FromDigest(PositionDigest.Unpack(stored), fromDate, toDate)?.SystemQualityNumber; } catch { } // a damaged digest keeps no number

                if (quality.HasValue)
                    database.Connection.Execute("update EmulatorRun set SystemQualityNumber = @quality where Id = @id",
                        new { quality, id = runId });

                if (++done % 250 == 0)
                    GlobalData.AddTextToLogTab($"Database version 123: {done} of {todo.Count} runs");
            }

            bool foreignKeys = database.Connection.ExecuteScalar<long>("PRAGMA foreign_keys") == 1;
            database.Connection.Execute("PRAGMA foreign_keys = OFF");
            try
            {
                using var transaction = database.BeginTransaction();

                // The same rebuild as version 121
                long? sequence = database.Connection.ExecuteScalar<long?>(
                    "select seq from sqlite_sequence where name = 'EmulatorRun'", transaction: transaction);
                HashSet<string> existing = new(database.Connection.Query<string>(
                    "select name from pragma_table_info('EmulatorRun')", transaction: transaction), StringComparer.OrdinalIgnoreCase);
                string columns = string.Join(", ", EmulatorRunTable.ColumnNames.Where(existing.Contains));

                database.Connection.Execute("DROP TABLE IF EXISTS EmulatorRun_new", transaction: transaction);
                database.Connection.Execute(EmulatorRunTable.CreateSql("EmulatorRun_new"), transaction: transaction);
                int copied = database.Connection.Execute(
                    $"insert into EmulatorRun_new ({columns}) select {columns} from EmulatorRun", transaction: transaction);
                database.Connection.Execute("DROP TABLE EmulatorRun", transaction: transaction);
                database.Connection.Execute("ALTER TABLE EmulatorRun_new RENAME TO EmulatorRun", transaction: transaction);
                database.Connection.Execute("CREATE INDEX IF NOT EXISTS IdxEmulatorRunId ON EmulatorRun(Id)", transaction: transaction);
                // The next run must not get the Id of a run that was deleted
                if (sequence != null)
                {
                    database.Connection.Execute("delete from sqlite_sequence where name = 'EmulatorRun'", transaction: transaction);
                    database.Connection.Execute("insert into sqlite_sequence (name, seq) values ('EmulatorRun', @sequence)",
                        new { sequence }, transaction);
                }

                if (copied > 0)
                    GlobalData.AddTextToLogTab($"Database version 123: table EmulatorRun rebuilt with SystemQualityNumber and QueuePriority in place ({copied} run(s))");

                // update version
                version.Version += 1;
                database.Connection.Update(version, transaction);
                transaction.Commit();
            }
            finally
            {
                database.Connection.Execute($"PRAGMA foreign_keys = {(foreignKeys ? "ON" : "OFF")}");
            }
        }


        // Version 124 (27-12-2026): the risk per trade of a quote coin (CryptoQuoteData.RiskPercentage),
        // 0 = off, so nothing changes until it is filled in
        if (CurrentVersion > version.Version && version.Version == 123)
        {
            using var transaction = database.BeginTransaction();

            try { database.Connection.Execute("alter table Quote add RiskPercentage REAL NOT NULL DEFAULT 0", transaction: transaction); } catch { } // ignore

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Version 125 (28-12-2026): a continuation (an extension, or a run resumed after an
        // interruption) never went through EmulatorDb.StartRun, which is what clears QueuePriority for
        // an ordinary run once it starts - so a completed continuation could keep showing the manual
        // order it was queued with (e.g. -1 from "queue first") in the Results grid's Order column
        // forever. Clears it on every run that is not itself still a prepared row (Result
        // "draft"/"hold"/"queued", see EmulatorDb), where QueuePriority no longer means anything.
        if (CurrentVersion > version.Version && version.Version == 124)
        {
            using var transaction = database.BeginTransaction();

            database.Connection.Execute(
                "update EmulatorRun set QueuePriority = null " +
                "where QueuePriority is not null and Result not in ('draft', 'hold', 'queued')", transaction: transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Version 126 (30-12-2026): the account value at the start and the end of a run as columns, and an
        // index with everything the Results grid shows (EmulatorRunTable). The grid read the equity curve
        // of every run on every refresh, up to minutes with 3.300 runs. The columns are generated, so no
        // row is rewritten; making the index reads every equity curve one last time.
        if (CurrentVersion > version.Version && version.Version == 125)
        {
            long runs = database.Connection.ExecuteScalar<long>("select count(*) from EmulatorRun");
            if (runs > 0)
                GlobalData.AddTextToLogTab($"Database version 126: indexing {runs} emulator run(s) for the Results grid, this can take a few minutes...");

            using var transaction = database.BeginTransaction();

            // A table rebuilt by version 121 or 123 just now has them already
            HashSet<string> existing = new(database.Connection.Query<string>(
                "select name from pragma_table_xinfo('EmulatorRun')", transaction: transaction), StringComparer.OrdinalIgnoreCase);
            foreach ((string name, string definition) in EmulatorRunTable.GeneratedColumns)
            {
                if (!existing.Contains(name))
                    database.Connection.Execute($"alter table EmulatorRun add {name} {definition}", transaction: transaction);
            }
            database.Connection.Execute(EmulatorRunTable.CreateGridIndexSql, transaction: transaction);

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Version 127 (30-12-2026): the state a run ended with moves from the column RunStateJson to a table
        // of its own (EmulatorRunStateTable), so a hold or an extend no longer rewrites it. A transaction
        // per run: a migration that is interrupted goes on with the runs that are left, and the space a
        // state leaves in the file is used again by the next ones.
        if (CurrentVersion > version.Version && version.Version == 126)
        {
            database.Connection.Execute(EmulatorRunStateTable.CreateSql);

            // Only in a database that had an early build of version 126
            if (database.Connection.ExecuteScalar<long>("select count(*) from pragma_table_xinfo('EmulatorRun') where name = 'HasRunState'") > 0)
            {
                using var cleanup = database.BeginTransaction();
                database.Connection.Execute($"drop index if exists {EmulatorRunTable.GridIndexName}", transaction: cleanup);
                database.Connection.Execute("alter table EmulatorRun drop column HasRunState", transaction: cleanup);
                database.Connection.Execute(EmulatorRunTable.CreateGridIndexSql, transaction: cleanup);
                cleanup.Commit();
            }

            // typeof() looks at the header of the row only, not at the state
            List<int> todo = database.Connection.Query<int>(
                "select Id from EmulatorRun where typeof(RunStateJson) <> 'null'").AsList();
            if (todo.Count > 0)
                GlobalData.AddTextToLogTab($"Database version 127: moving the stored state of {todo.Count} emulator run(s) to its own table, this can take several minutes...");

            int done = 0;
            foreach (int runId in todo)
            {
                using var move = database.BeginTransaction();
                database.Connection.Execute(
                    "insert into EmulatorRunState (RunId, StateJson) select Id, RunStateJson from EmulatorRun where Id = @runId and RunStateJson <> '' " +
                    "on conflict (RunId) do update set StateJson = excluded.StateJson", new { runId }, move);
                database.Connection.Execute("update EmulatorRun set RunStateJson = null where Id = @runId", new { runId }, move);
                move.Commit();

                if (++done % 100 == 0)
                    GlobalData.AddTextToLogTab($"Database version 127: {done} of {todo.Count} runs");
            }

            using var transaction = database.BeginTransaction();

            // update version
            version.Version += 1;
            database.Connection.Update(version, transaction);
            transaction.Commit();
        }


        // Apply the exchange defaults with each update
        if (updateExchanges)
            UpdateExchanges(database);
    }
}

