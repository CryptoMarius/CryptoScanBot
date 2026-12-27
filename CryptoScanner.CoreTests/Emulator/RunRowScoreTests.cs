// The Score column of the Results grid was removed on 14-12-2026 (Martin ratio and SQN took its place);
// its tests are kept here as they were.
//using CryptoScanner.Emulator.ViewModels;

//namespace CryptoScanner.CoreTests.Emulator;

///// <summary>
///// The Score column of the Results grid: per measure the best of the runs shown gets 100 and the
///// worst 0, and the score is the average of the total result, the recovery factor and the Ulcer
///// index (lower is better). The figures are those of three stobb runs of Session2.
///// </summary>
//[TestClass]
//public class RunRowScoreTests
//{
//    private static RunRow Run(int id, decimal profit, decimal fall, decimal ulcer, string label = "stobb") => new()
//    {
//        Id = id,
//        Label = label,
//        Profit = profit,
//        OpenDrawdown = fall,
//        UlcerIndex = ulcer,
//        PositionsWon = 1000,
//        PositionsLost = 500,
//        ProfitWithoutBestTen = profit / 2,
//    };

//    [TestMethod]
//    public void Score_IsTheAverageOfTheThreePlaces()
//    {
//        RunRow reference = Run(2726, 9602m, 1749m, 0.372m);
//        RunRow noWeekend = Run(2765, 9557m, 854m, 0.278m);
//        RunRow previousSignal = Run(2768, 5487m, 860m, 0.138m);

//        RunResultsViewModel.ComputeScores([reference, noWeekend, previousSignal], _ => true);

//        // result 100 / recovery factor 0 / Ulcer 0
//        Assert.AreEqual(33.33m, Math.Round(reference.Score!.Value, 2));
//        // result 50 / recovery factor 100 / Ulcer 50
//        Assert.AreEqual(66.67m, Math.Round(noWeekend.Score!.Value, 2));
//        // result 0 / recovery factor 50 / Ulcer 100
//        Assert.AreEqual(50m, Math.Round(previousSignal.Score!.Value, 2));
//        Assert.AreEqual("67", noWeekend.ScoreText);
//        Assert.AreEqual(Math.Round(noWeekend.Score!.Value, 2), Math.Round(RunResultsViewModel.FilterFields["score"](noWeekend)!.Value, 2));
//    }

//    [TestMethod]
//    public void RunsOutsideTheSet_GetNoScore_AndDoNotMoveTheOthers()
//    {
//        RunRow reference = Run(2726, 9602m, 1749m, 0.372m);
//        RunRow noWeekend = Run(2765, 9557m, 854m, 0.278m);
//        RunRow other = Run(2759, 7649m, 1524m, 0.281m, "storsi");

//        RunResultsViewModel.ComputeScores([reference, noWeekend, other], r => r.Label == "stobb");

//        Assert.IsNull(other.Score);
//        Assert.AreEqual("—", other.ScoreText);
//        // Of the two left: the reference has the higher result, the run without weekend wins the other two
//        Assert.AreEqual(33.33m, Math.Round(reference.Score!.Value, 2));
//        Assert.AreEqual(66.67m, Math.Round(noWeekend.Score!.Value, 2));
//    }

//    [TestMethod]
//    public void RunWhoseRecoveryFactorDoesNotCount_GetsNoScore()
//    {
//        RunRow counts = Run(1, 1000m, 100m, 0.1m);
//        RunRow fewTrades = Run(2, 5000m, 100m, 0.1m);
//        fewTrades.PositionsWon = 10;
//        fewTrades.PositionsLost = 5;

//        RunResultsViewModel.ComputeScores([counts, fewTrades], _ => true);

//        Assert.IsNull(fewTrades.Score);
//        Assert.AreEqual(100m, counts.Score);
//    }

//    [TestMethod]
//    public void EqualValues_ShareTheirPlace()
//    {
//        RunRow a = Run(1, 1000m, 100m, 0.1m);
//        RunRow b = Run(2, 1000m, 100m, 0.1m);
//        RunRow c = Run(3, 2000m, 100m, 0.05m);

//        RunResultsViewModel.ComputeScores([a, b, c], _ => true);

//        // a and b share places 0 and 50 on every measure, c is best on every measure
//        Assert.AreEqual(25m, a.Score);
//        Assert.AreEqual(25m, b.Score);
//        Assert.AreEqual(100m, c.Score);
//    }

//    [TestMethod]
//    public void ScoreCondition_IsMarkedSoItIsLeftOutOfTheSet()
//    {
//        var (_, conditions) = RunResultsViewModel.ParseFilter("stobb score>80 pos>100", out _);

//        Assert.AreEqual(2, conditions.Count);
//        Assert.IsTrue(conditions[0].OnScore);
//        Assert.IsFalse(conditions[1].OnScore);
//    }
//}
