using CryptoScanner.Core.Core;
using CryptoScanner.Core.Enums;
using CryptoScanner.Core.Model;

namespace CryptoScanner.Core.Trend;

/// <summary>
/// The whole state of a ZigZag indicator as one compact string, so an emulator run that goes on from
/// a stored state (RunStateSnapshot) gets the indicator back exactly as it was instead of rebuilding
/// it from the warmup (12-12-2026).
/// <para>
/// A rebuild is not the same thing. The indicator only accepts a new swing low below the last swing
/// low and a new swing high above the last swing high (CanAddNewLow/CanAddNewHigh), so the points it
/// holds depend on where it started. Measured on KITEUSDT at 2026-02-02 00:00: built from January the
/// 10m and 15m trend were bullish, rebuilt from the 270 candles before February they were bearish,
/// because the January build still had the box of 29/30-01 and did not see the smaller swings inside it.
/// </para>
/// <para>
/// Everything goes in: both point lists with every field (the backed-up values included, Restore puts
/// them back), the swing references as positions in the list, the 8-candle buffer and the counters.
/// The candles themselves do NOT: only their open times, plus a checksum over their prices. Written out
/// they made close to 1 MB per symbol after gzip (KITEUSDT, 15 intervals, three indicators each), about
/// 110 MB for a run of 121 coins. The candles are in the candle database the run read them from, so
/// <see cref="LoadState"/> asks its caller for them and refuses them when the checksum differs.
/// A value that follows from its candle (the low of an L, the high of an H) is not written either.
/// </para>
/// <para>
/// The raw pivots (PivotList) are not written at all. They depend on the candles only - every candle
/// that is a swing low or high by the 8-candle pattern, whatever the run did with it - so they are
/// worked out again from the candles on load, from the first one still in the list up to the last
/// candle fed, and checked against a checksum. They were 27.000 of the points of a symbol and 90% of
/// the size: the list reaches back to the oldest point of the box, often weeks.
/// </para>
/// </summary>
public partial class ZigZagIndicator
{
    //private const byte StateVersion = 2;
    // Version 3 (12-12-2026) adds the stretches of candles the indicator was never fed (FeedJumps)
    private const byte StateVersion = 3;

    // How many candles before the first raw pivot are asked for to fill the 8-candle buffer again:
    // the pattern looks five back, the margin covers a missing candle or two
    private const int PivotLeadCandles = 20;

    // Flags of one point, first byte
    private const byte FlagHigh = 1;
    private const byte FlagDominant = 2;
    private const byte FlagIsValid = 4;
    private const byte FlagDummy = 8;
    private const byte FlagValueWritten = 16;
    private const byte FlagPivotIndexWritten = 32;
    private const byte FlagMore = 64;

    // Second byte, only with FlagMore
    private const byte FlagBackupValue = 1;
    private const byte FlagBackupValueWritten = 2;
    private const byte FlagBackupCandle = 4;
    private const byte FlagBackupIndex = 8;
    private const byte FlagCloseDate = 16;
    private const byte FlagZone = 32;

    // The open time of the last candle fed, the smallest step between two fed candles (the interval
    // length once two candles came in) and every jump over a longer stretch: (last candle before, first
    // candle after). The caller feeds the candles it holds since the last call (TrendTools.AddCandlesToIndicatorsAsync),
    // so candles the emulator pruned in between (a chunk boundary, symbols whose trend is rarely asked for)
    // are never fed. Run 2838 (12-12-2026): 237 of 3.565 indicators could not be put back because the raw
    // pivots worked out from every candle in the database did not match; on AKEUSDT 1m 14.301 against 3.173.
    private uint? lastCalculatedTime;
    private uint smallestStep = uint.MaxValue;
    private readonly List<(uint From, uint To)> FeedJumps = [];


    /// <summary>Keeps the stretches the feed skipped (see <see cref="FeedJumps"/>).</summary>
    private void NoteFedCandle(CandleTime time)
    {
        if (lastCalculatedTime.HasValue && time.Minutes > lastCalculatedTime.Value)
        {
            uint step = time.Minutes - lastCalculatedTime.Value;
            // The first step is kept too: it may itself be a jump, which only shows once a smaller step comes
            if (step > smallestStep || smallestStep == uint.MaxValue)
                FeedJumps.Add((lastCalculatedTime.Value, time.Minutes));
            if (step < smallestStep)
                smallestStep = step;
        }
        lastCalculatedTime = time.Minutes;
    }


    /// <summary>The jumps that end before the stretch a load works the raw pivots out from are not needed any more.</summary>
    private void TrimFeedJumps()
    {
        if (smallestStep == uint.MaxValue)
            return;
        // Steps that turned out to be ordinary once the real interval length showed up
        FeedJumps.RemoveAll(jump => jump.To - jump.From <= smallestStep);
        if (PivotList.Count == 0)
            return;
        uint first = PivotList[0].Candle.OpenTime.Minutes;
        uint lead = PivotLeadCandles * smallestStep;
        uint start = first > lead ? first - lead : 0;
        FeedJumps.RemoveAll(jump => jump.To < start);
    }


    /// <summary>
    /// The state as a base64 string, or null when it cannot be written faithfully: a swing reference
    /// that is not in the zigzag list, two different candles with the same open time, or a point that
    /// is neither an L nor an H (never seen, but then a rebuild from the warmup is the honest answer).
    /// </summary>
    public string? SaveState()
    {
        int lastSwingLow = IndexOfPoint(LastSwingLow);
        int lastSwingHigh = IndexOfPoint(LastSwingHigh);
        int lastSwingPoint = IndexOfPoint(LastSwingPoint);
        if (lastSwingLow < -1 || lastSwingHigh < -1 || lastSwingPoint < -1)
            return null;
        List<int> dummies = new(AddedDummyZigZag.Count);
        foreach (ZigZagResult dummy in AddedDummyZigZag)
        {
            int index = IndexOfPoint(dummy);
            if (index < 0)
                return null;
            dummies.Add(index);
        }

        // Every candle the indicator holds, once, by open time
        SortedDictionary<uint, CryptoCandle> candles = [];
        bool AddCandle(CryptoCandle candle)
        {
            if (candles.TryGetValue(candle.OpenTime.Minutes, out CryptoCandle known))
                return SamePrices(known, candle);
            candles[candle.OpenTime.Minutes] = candle;
            return true;
        }
        foreach (CryptoCandle candle in ZigZagLanceBeggs.queue)
        {
            if (!AddCandle(candle))
                return null;
        }
        foreach (ZigZagResult point in ZigZagList)
        {
            if (point.PointType != 'L' && point.PointType != 'H')
                return null;
            if (!AddCandle(point.Candle))
                return null;
            if (HasBackupCandle(point) && !AddCandle(point.BackupCandle))
                return null;
        }
        // The raw pivots must be exactly what the pattern makes of their candle, or they cannot be worked out again
        for (int i = 0; i < PivotList.Count; i++)
        {
            if (!IsPlainPivot(PivotList[i], i))
                return null;
        }
        List<uint> times = [.. candles.Keys];
        Dictionary<uint, int> candleNumber = new(times.Count);
        for (int i = 0; i < times.Count; i++)
            candleNumber[times[i]] = i;

        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream))
        {
            writer.Write(StateVersion);
            writer.Write((int)TrendType);
            writer.Write(UseHighLow);
            writer.Write(UseOptimizing);
            writer.Write(Deviation);
            writer.Write(CandleCount);
            writer.Write(LastFedCandleTime.HasValue);
            writer.Write(LastFedCandleTime?.Minutes ?? 0);
            writer.Write(ZigZagLanceBeggs.UseIdenticalValues);
            writer.Write(ZigZagLanceBeggs.MarginPercentage);
            writer.Write7BitEncodedInt(lastSwingLow);
            writer.Write7BitEncodedInt(lastSwingHigh);
            writer.Write7BitEncodedInt(lastSwingPoint);
            writer.Write7BitEncodedInt(dummies.Count);
            foreach (int index in dummies)
                writer.Write7BitEncodedInt(index);

            // The candle times, ascending, as the distance to the one before
            writer.Write7BitEncodedInt(times.Count);
            uint previous = 0;
            foreach (uint time in times)
            {
                writer.Write7BitEncodedInt((int)(time - previous));
                previous = time;
            }
            writer.Write(Checksum(candles.Values));

            writer.Write7BitEncodedInt(ZigZagLanceBeggs.queue.Count);
            foreach (CryptoCandle candle in ZigZagLanceBeggs.queue)
                writer.Write7BitEncodedInt(candleNumber[candle.OpenTime.Minutes]);

            // The raw pivots: where they start and a checksum, nothing more
            writer.Write7BitEncodedInt(PivotList.Count);
            if (PivotList.Count > 0)
            {
                writer.Write(PivotList[0].Candle.OpenTime.Minutes);
                writer.Write(PivotList[0].PointType == 'H');
                writer.Write(PivotChecksum(PivotList));
            }

            // Version 3: where the feed stood and the stretches it skipped
            writer.Write(lastCalculatedTime.HasValue);
            writer.Write(lastCalculatedTime ?? 0);
            writer.Write(smallestStep);
            List<(uint From, uint To)> jumps = [.. FeedJumps.Where(jump => jump.To - jump.From > smallestStep || smallestStep == uint.MaxValue)];
            writer.Write7BitEncodedInt(jumps.Count);
            foreach ((uint jumpFrom, uint jumpTo) in jumps)
            {
                writer.Write(jumpFrom);
                writer.Write(jumpTo);
            }
            WritePoints(writer, ZigZagList, candleNumber);
        }
        return Convert.ToBase64String(stream.ToArray());
    }


    /// <summary>
    /// An indicator in exactly the state <see cref="SaveState"/> wrote. <paramref name="candlesInRange"/>
    /// returns the candles of the interval between two open times (both included, ascending, null when it
    /// has none); <paramref name="intervalDuration"/> is the length of a candle in minutes. Null when the
    /// state is of a version this does not know, or when the candles differ from the ones that were stored;
    /// <paramref name="refused"/> then gets the reason.
    /// </summary>
    //public static ZigZagIndicator? LoadState(string state, uint intervalDuration, Func<CandleTime, CandleTime, IReadOnlyList<CryptoCandle>?> candlesInRange)
    public static ZigZagIndicator? LoadState(string state, uint intervalDuration, Func<CandleTime, CandleTime, IReadOnlyList<CryptoCandle>?> candlesInRange,
        Action<string>? refused = null)
    {
        ZigZagIndicator? Refuse(string reason)
        {
            refused?.Invoke(reason);
            return null;
        }

        using MemoryStream stream = new(Convert.FromBase64String(state));
        using BinaryReader reader = new(stream);
        //if (reader.ReadByte() != StateVersion)
        //    return Refuse("unknown version");
        // Version 2 has no feed jumps: it is read as one without any
        byte version = reader.ReadByte();
        if (version != StateVersion && version != 2)
            return Refuse("unknown version");

        TrendType trendType = (TrendType)reader.ReadInt32();
        bool useHighLow = reader.ReadBoolean();
        bool useOptimizing = reader.ReadBoolean();
        double deviation = reader.ReadDouble();
        ZigZagIndicator indicator = new(trendType, useHighLow, deviation)
        {
            UseOptimizing = useOptimizing,
            CandleCount = reader.ReadInt32(),
        };
        bool hasLastFed = reader.ReadBoolean();
        uint lastFed = reader.ReadUInt32();
        indicator.LastFedCandleTime = hasLastFed ? new CandleTime(lastFed) : null;
        indicator.ZigZagLanceBeggs.UseIdenticalValues = reader.ReadBoolean();
        indicator.ZigZagLanceBeggs.MarginPercentage = reader.ReadDecimal();
        int lastSwingLow = reader.Read7BitEncodedInt();
        int lastSwingHigh = reader.Read7BitEncodedInt();
        int lastSwingPoint = reader.Read7BitEncodedInt();
        int dummyCount = reader.Read7BitEncodedInt();
        List<int> dummies = new(dummyCount);
        for (int i = 0; i < dummyCount; i++)
            dummies.Add(reader.Read7BitEncodedInt());

        int timeCount = reader.Read7BitEncodedInt();
        List<CandleTime> times = new(timeCount);
        uint time = 0;
        for (int i = 0; i < timeCount; i++)
        {
            time += (uint)reader.Read7BitEncodedInt();
            times.Add(new CandleTime(time));
        }
        ulong checksum = reader.ReadUInt64();
        int queueCount = reader.Read7BitEncodedInt();
        List<int> queue = new(queueCount);
        for (int i = 0; i < queueCount; i++)
            queue.Add(reader.Read7BitEncodedInt());
        int pivotCount = reader.Read7BitEncodedInt();
        uint firstPivotTime = 0;
        bool firstPivotHigh = false;
        ulong pivotChecksum = 0;
        if (pivotCount > 0)
        {
            firstPivotTime = reader.ReadUInt32();
            firstPivotHigh = reader.ReadBoolean();
            pivotChecksum = reader.ReadUInt64();
        }
        if (version >= 3)
        {
            indicator.lastCalculatedTime = reader.ReadBoolean() ? reader.ReadUInt32() : null;
            if (indicator.lastCalculatedTime == null)
                reader.ReadUInt32();
            indicator.smallestStep = reader.ReadUInt32();
            int jumpCount = reader.Read7BitEncodedInt();
            for (int i = 0; i < jumpCount; i++)
                indicator.FeedJumps.Add((reader.ReadUInt32(), reader.ReadUInt32()));
        }

        // One read of the candles for both: the ones the points refer to, and the stretch the raw
        // pivots are worked out from (up to the last candle fed)
        uint from = uint.MaxValue, to = 0;
        if (timeCount > 0)
        {
            from = times[0].Minutes;
            to = times[^1].Minutes;
        }
        if (pivotCount > 0)
        {
            if (!hasLastFed)
                return Refuse("raw pivots without a last candle fed");
            uint lead = PivotLeadCandles * intervalDuration;
            from = Math.Min(from, firstPivotTime > lead ? firstPivotTime - lead : 0);
            to = Math.Max(to, lastFed);
        }
        Dictionary<CandleTime, CryptoCandle> byTime = [];
        List<CryptoCandle> series = [];
        if (from <= to)
        {
            IReadOnlyList<CryptoCandle>? loaded = candlesInRange(new CandleTime(from), new CandleTime(to));
            if (loaded == null)
                return Refuse("no candles");
            foreach (CryptoCandle candle in loaded)
            {
                byTime[candle.OpenTime] = candle;
                series.Add(candle);
            }
        }

        CryptoCandle[] candles = new CryptoCandle[timeCount];
        for (int i = 0; i < timeCount; i++)
        {
            if (!byTime.TryGetValue(times[i], out candles[i]))
                return Refuse($"candle {times[i].ToDateTime():yyyy-MM-dd HH:mm} missing");
        }
        if (Checksum(candles) != checksum)
            return Refuse("candle prices differ");

        foreach (int number in queue)
            indicator.ZigZagLanceBeggs.Add(candles[number]);
        //if (pivotCount > 0 && !indicator.RebuildPivots(series, firstPivotTime, firstPivotHigh, pivotCount, lastFed, pivotChecksum))
        //    return null;
        if (pivotCount > 0 && indicator.RebuildPivots(series, firstPivotTime, firstPivotHigh, pivotCount, lastFed, pivotChecksum) is string pivotReason)
            return Refuse(pivotReason);
        indicator.ReadPoints(reader, indicator.ZigZagList, candles);

        indicator.LastSwingLow = lastSwingLow >= 0 ? indicator.ZigZagList[lastSwingLow] : null;
        indicator.LastSwingHigh = lastSwingHigh >= 0 ? indicator.ZigZagList[lastSwingHigh] : null;
        indicator.LastSwingPoint = lastSwingPoint >= 0 ? indicator.ZigZagList[lastSwingPoint] : null;
        foreach (int index in dummies)
            indicator.AddedDummyZigZag.Add(indicator.ZigZagList[index]);
        return indicator;
    }


    /// <summary>The position of <paramref name="point"/> in the zigzag list, -1 for none, -2 when it is not in the list.</summary>
    private int IndexOfPoint(ZigZagResult? point)
    {
        if (point == null)
            return -1;
        for (int i = 0; i < ZigZagList.Count; i++)
        {
            if (ReferenceEquals(ZigZagList[i], point))
                return i;
        }
        return -2;
    }


    private static bool HasBackupCandle(ZigZagResult point) => !EqualityComparer<CryptoCandle>.Default.Equals(point.BackupCandle, default);


    /// <summary>A raw pivot as CheckNewLow/CheckNewHigh made it: at its own index, its value from its candle, nothing else set.</summary>
    private bool IsPlainPivot(ZigZagResult point, int position)
        => (point.PointType == 'L' || point.PointType == 'H') && point.PivotIndex == position
        && point.Value == ValueOf(point.PointType, point.Candle)
        && !point.Dominant && !point.IsValid && !point.Dummy && point.NiceIntro == "" && point.Strength == CryptoZoneStrength.None
        && point.BackupValue == null && !HasBackupCandle(point) && point.BackupIndex == null
        && point.Top == 0 && point.Bottom == 0 && point.Percentage == 0 && point.CloseDate == null;


    /// <summary>FNV-1a over the time, the kind and the value of every raw pivot, and the prices of its candle (it can become a zigzag point).</summary>
    private static ulong PivotChecksum(IEnumerable<ZigZagResult> pivots)
    {
        ulong hash = 14695981039346656037UL;
        void Mix(ulong value)
        {
            for (int i = 0; i < 8; i++)
            {
                hash ^= (value >> (8 * i)) & 0xFF;
                hash *= 1099511628211UL;
            }
        }
        foreach (ZigZagResult pivot in pivots)
        {
            Mix(pivot.Candle.OpenTime.Minutes);
            Mix(pivot.PointType);
            Mix((ulong)BitConverter.DoubleToInt64Bits(pivot.Value));
            Mix(Checksum([pivot.Candle]));
        }
        return hash;
    }


    /// <summary>
    /// The raw pivots worked out again from <paramref name="series"/>, the way Calculate finds them: a
    /// candle in the middle of the 8-candle buffer that is a swing low and/or high, in the order of HighComesFirst. Kept from
    /// the first stored one on; the reason when the start, the count or the checksum is not what was stored, else null.
    /// </summary>
    //private bool RebuildPivots(List<CryptoCandle> series, uint firstTime, bool firstHigh, int count, uint lastFed, ulong checksum)
    private string? RebuildPivots(List<CryptoCandle> series, uint firstTime, bool firstHigh, int count, uint lastFed, ulong checksum)
    {
        ZigZagLanceBeggs buffer = new(UseHighLow)
        {
            UseIdenticalValues = ZigZagLanceBeggs.UseIdenticalValues,
            MarginPercentage = ZigZagLanceBeggs.MarginPercentage,
        };
        bool started = false;
        int jump = 0;
        foreach (CryptoCandle candle in series)
        {
            if (candle.OpenTime.Minutes > lastFed)
                break;
            // Skip what the feed skipped
            uint time = candle.OpenTime.Minutes;
            while (jump < FeedJumps.Count && FeedJumps[jump].To <= time)
                jump++;
            if (jump < FeedJumps.Count && FeedJumps[jump].From < time)
                continue;
            if (!buffer.Add(candle))
                continue;
            CryptoCandle middle = buffer.queue[5];
            //foreach (char pointType in new[] { 'L', 'H' })
            char[] order = HighComesFirst(middle) ? ['H', 'L'] : ['L', 'H'];
            foreach (char pointType in order)
            {
                bool found = pointType == 'L' ? buffer.IsLowPoint(true, 5) : buffer.IsHighPoint(true, 5);
                // The first stored pivot can end a flat stretch that began before the series (31-12-2026). It is a
                // pivot because it was stored as one; the checksum below still compares its candle.
                if (!found && !started && middle.OpenTime.Minutes == firstTime && (pointType == 'H') == firstHigh)
                    found = true;
                if (!found)
                    continue;
                if (!started)
                {
                    // Before the first stored one, or the first of the same candle when the list starts with its second
                    //if (middle.OpenTime.Minutes < firstTime || (middle.OpenTime.Minutes == firstTime && pointType == 'L' && firstHigh))
                    if (middle.OpenTime.Minutes < firstTime || (middle.OpenTime.Minutes == firstTime && pointType == order[0] && (pointType == 'H') != firstHigh))
                        continue;
                    if (middle.OpenTime.Minutes != firstTime || (pointType == 'H') != firstHigh)
                        return $"first raw pivot {pointType} {middle.OpenTime.ToDateTime():yyyy-MM-dd HH:mm}, stored {(firstHigh ? 'H' : 'L')} {new CandleTime(firstTime).ToDateTime():yyyy-MM-dd HH:mm}";
                    started = true;
                }
                PivotList.Add(new() { PointType = pointType, Candle = middle, Value = ValueOf(pointType, middle), PivotIndex = PivotList.Count });
            }
        }
        //return PivotList.Count == count && PivotChecksum(PivotList) == checksum;
        if (!started)
            return $"first raw pivot {new CandleTime(firstTime).ToDateTime():yyyy-MM-dd HH:mm} not found again";
        if (PivotList.Count != count)
            return $"{PivotList.Count} raw pivots, stored {count}";
        if (PivotChecksum(PivotList) != checksum)
            return "raw pivots differ";
        // The buffer of the indicator itself was filled from its 8 candles only
        ZigZagLanceBeggs.TakeFlatStretches(buffer);
        return null;
    }


    /// <summary>The value a point of <paramref name="pointType"/> takes from its candle (AddZigZagPoint).</summary>
    private double ValueOf(char pointType, CryptoCandle candle) => pointType == 'L' ? GetLowValue(candle) : GetHighValue(candle);


    private static bool SamePrices(CryptoCandle a, CryptoCandle b)
        => a.OpenTime == b.OpenTime && a.Open == b.Open && a.High == b.High && a.Low == b.Low && a.Close == b.Close;


    /// <summary>
    /// FNV-1a over the open time and the four prices of every candle. The volume and the filled flag are
    /// left out: the indicator reads neither, and the volume of a candle in memory is not always the one
    /// in the database.
    /// </summary>
    private static ulong Checksum(IEnumerable<CryptoCandle> candles)
    {
        ulong hash = 14695981039346656037UL;
        void Mix(ulong value)
        {
            for (int i = 0; i < 8; i++)
            {
                hash ^= (value >> (8 * i)) & 0xFF;
                hash *= 1099511628211UL;
            }
        }
        foreach (CryptoCandle candle in candles)
        {
            Mix(candle.OpenTime.Minutes);
            foreach (decimal price in new[] { candle.Open, candle.High, candle.Low, candle.Close })
            {
                int[] bits = decimal.GetBits(decimal.Round(price, 12) / 1.000000000000000000000000000m);
                Mix((ulong)(uint)bits[0] | ((ulong)(uint)bits[1] << 32));
                Mix((ulong)(uint)bits[2] | ((ulong)(uint)bits[3] << 32));
            }
        }
        return hash;
    }


    private void WritePoints(BinaryWriter writer, List<ZigZagResult> list, Dictionary<uint, int> candleNumber)
    {
        writer.Write7BitEncodedInt(list.Count);
        for (int position = 0; position < list.Count; position++)
        {
            ZigZagResult point = list[position];
            bool valueWritten = point.Value != ValueOf(point.PointType, point.Candle);
            bool hasBackupCandle = HasBackupCandle(point);
            bool backupValueWritten = point.BackupValue.HasValue
                && (!hasBackupCandle || point.BackupValue.Value != ValueOf(point.PointType, point.BackupCandle));
            bool hasZone = point.Top != 0 || point.Bottom != 0 || point.Percentage != 0 || point.NiceIntro != "" || point.Strength != CryptoZoneStrength.None;

            byte more = 0;
            if (point.BackupValue.HasValue)
                more |= FlagBackupValue;
            if (backupValueWritten)
                more |= FlagBackupValueWritten;
            if (hasBackupCandle)
                more |= FlagBackupCandle;
            if (point.BackupIndex.HasValue)
                more |= FlagBackupIndex;
            if (point.CloseDate.HasValue)
                more |= FlagCloseDate;
            if (hasZone)
                more |= FlagZone;

            byte flags = 0;
            if (point.PointType == 'H')
                flags |= FlagHigh;
            if (point.Dominant)
                flags |= FlagDominant;
            if (point.IsValid)
                flags |= FlagIsValid;
            if (point.Dummy)
                flags |= FlagDummy;
            if (valueWritten)
                flags |= FlagValueWritten;
            // A raw pivot sits at its own index in the pivot list, so that one is mostly not written
            if (point.PivotIndex != position)
                flags |= FlagPivotIndexWritten;
            if (more != 0)
                flags |= FlagMore;

            writer.Write(flags);
            if (more != 0)
                writer.Write(more);
            writer.Write7BitEncodedInt(candleNumber[point.Candle.OpenTime.Minutes]);
            if (valueWritten)
                writer.Write(point.Value);
            if (point.PivotIndex != position)
                writer.Write7BitEncodedInt(point.PivotIndex);
            if (hasBackupCandle)
                writer.Write7BitEncodedInt(candleNumber[point.BackupCandle.OpenTime.Minutes]);
            if (backupValueWritten)
                writer.Write(point.BackupValue!.Value);
            if (point.BackupIndex.HasValue)
                writer.Write7BitEncodedInt(point.BackupIndex.Value);
            if (point.CloseDate.HasValue)
                writer.Write(point.CloseDate.Value.Minutes);
            if (hasZone)
            {
                writer.Write(point.Top);
                writer.Write(point.Bottom);
                writer.Write(point.Percentage);
                writer.Write(point.NiceIntro);
                writer.Write((int)point.Strength);
            }
        }
    }


    private void ReadPoints(BinaryReader reader, List<ZigZagResult> list, CryptoCandle[] candles)
    {
        int count = reader.Read7BitEncodedInt();
        list.Capacity = Math.Max(list.Capacity, count);
        for (int position = 0; position < count; position++)
        {
            byte flags = reader.ReadByte();
            byte more = (flags & FlagMore) != 0 ? reader.ReadByte() : (byte)0;
            char pointType = (flags & FlagHigh) != 0 ? 'H' : 'L';
            CryptoCandle candle = candles[reader.Read7BitEncodedInt()];
            ZigZagResult point = new()
            {
                PointType = pointType,
                Candle = candle,
                Value = (flags & FlagValueWritten) != 0 ? reader.ReadDouble() : ValueOf(pointType, candle),
                Dominant = (flags & FlagDominant) != 0,
                IsValid = (flags & FlagIsValid) != 0,
                Dummy = (flags & FlagDummy) != 0,
            };
            point.PivotIndex = (flags & FlagPivotIndexWritten) != 0 ? reader.Read7BitEncodedInt() : position;
            if ((more & FlagBackupCandle) != 0)
                point.BackupCandle = candles[reader.Read7BitEncodedInt()];
            if ((more & FlagBackupValue) != 0)
                point.BackupValue = (more & FlagBackupValueWritten) != 0 ? reader.ReadDouble() : ValueOf(pointType, point.BackupCandle);
            if ((more & FlagBackupIndex) != 0)
                point.BackupIndex = reader.Read7BitEncodedInt();
            if ((more & FlagCloseDate) != 0)
                point.CloseDate = new CandleTime(reader.ReadUInt32());
            if ((more & FlagZone) != 0)
            {
                point.Top = reader.ReadDecimal();
                point.Bottom = reader.ReadDecimal();
                point.Percentage = reader.ReadDouble();
                point.NiceIntro = reader.ReadString();
                point.Strength = (CryptoZoneStrength)reader.ReadInt32();
            }
            list.Add(point);
        }
    }
}
