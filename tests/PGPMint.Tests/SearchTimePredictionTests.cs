using PGPMint.Core.Search;
using Xunit;

namespace PGPMint.Tests;

public sealed class SearchTimePredictionTests
{
    [Theory]
    [InlineData("DEAD", 0.50)]
    [InlineData("0123456789", 0.50)]
    [InlineData("0123456789", 0.75)]
    [InlineData("0123456789", 0.90)]
    [InlineData("0123456789", 0.95)]
    [InlineData("0123456789", 0.99)]
    [InlineData("[0-9]{8}", 0.50)]
    [InlineData("twin:", 0.50)]
    public void RequiredCandidatesInvertCumulativeProbabilityAccurately(string input, double targetProbability)
    {
        KeyIdPattern pattern = KeyIdPattern.Parse(input);
        double required = pattern.ComputeRequiredCandidatesForProbability(targetProbability);
        Assert.True(required > 0.0 && double.IsFinite(required));

        ulong floorCount = (ulong)Math.Floor(required);
        ulong ceilCount = (ulong)Math.Ceiling(required);
        double probFloor = pattern.ComputeCumulativeProbability(floorCount);
        double probCeil = pattern.ComputeCumulativeProbability(ceilCount);
        Assert.True(probFloor <= targetProbability + 1e-6, $"Expected P({floorCount})={probFloor} <= {targetProbability}");
        Assert.True(probCeil >= targetProbability - 1e-6, $"Expected P({ceilCount})={probCeil} >= {targetProbability}");
    }

    [Fact]
    public void MilestoneCountdownDecreasesAndAdvancesAcrossAllMilestonesThenFallsBackToMean()
    {
        KeyIdPattern pattern = KeyIdPattern.Parse("0123456789"); // 16^10 ~= 1.0995e12
        const double hps = 25_000_000_000.0; // 25 GH/s

        SearchTimePrediction? p0 = pattern.EstimateTimePrediction(0UL, hps);
        Assert.NotNull(p0);
        Assert.Equal(0.50, p0.NextMilestoneProbability);
        Assert.True(p0.IsMilestoneCountdown);
        Assert.Equal(p0.MedianWait, p0.DisplayWait);

        double n50 = pattern.ComputeRequiredCandidatesForProbability(0.50);
        SearchTimePrediction? pHalf = pattern.EstimateTimePrediction((ulong)(n50 * 0.5), hps);
        Assert.NotNull(pHalf);
        Assert.Equal(0.50, pHalf.NextMilestoneProbability);
        Assert.True(pHalf.DisplayWait < p0.DisplayWait);
        Assert.InRange(pHalf.DisplayWait!.Value.TotalSeconds, p0.DisplayWait!.Value.TotalSeconds * 0.49, p0.DisplayWait.Value.TotalSeconds * 0.51);

        // Past 50% -> advances to 75%
        SearchTimePrediction? pAfter50 = pattern.EstimateTimePrediction((ulong)(n50 + 1_000_000.0), hps);
        Assert.NotNull(pAfter50);
        Assert.Equal(0.75, pAfter50.NextMilestoneProbability);

        // Past 75% -> advances to 90%
        double n75 = pattern.ComputeRequiredCandidatesForProbability(0.75);
        SearchTimePrediction? pAfter75 = pattern.EstimateTimePrediction((ulong)(n75 + 1_000_000.0), hps);
        Assert.NotNull(pAfter75);
        Assert.Equal(0.90, pAfter75.NextMilestoneProbability);

        // Past 90% -> advances to 95%
        double n90 = pattern.ComputeRequiredCandidatesForProbability(0.90);
        SearchTimePrediction? pAfter90 = pattern.EstimateTimePrediction((ulong)(n90 + 1_000_000.0), hps);
        Assert.NotNull(pAfter90);
        Assert.Equal(0.95, pAfter90.NextMilestoneProbability);

        // Past 95% -> advances to 99%
        double n95 = pattern.ComputeRequiredCandidatesForProbability(0.95);
        SearchTimePrediction? pAfter95 = pattern.EstimateTimePrediction((ulong)(n95 + 1_000_000.0), hps);
        Assert.NotNull(pAfter95);
        Assert.Equal(0.99, pAfter95.NextMilestoneProbability);

        // Past 99% -> falls back to memoryless mean wait
        double n99 = pattern.ComputeRequiredCandidatesForProbability(0.99);
        SearchTimePrediction? pAfter99 = pattern.EstimateTimePrediction((ulong)(n99 + 1_000_000.0), hps);
        Assert.NotNull(pAfter99);
        Assert.Null(pAfter99.NextMilestoneProbability);
        Assert.False(pAfter99.IsMilestoneCountdown);
        Assert.Equal(pAfter99.MeanWait, pAfter99.DisplayWait);

        // Verify quantile ordering: Median < Mean < P90 < P99
        Assert.True(p0.MedianWait < p0.MeanWait);
        Assert.True(p0.MeanWait < p0.P90Wait);
        Assert.True(p0.P90Wait < p0.P99Wait);
    }

    [Fact]
    public void PredictorTicksEverySecondForShortTargetsAndResetsOnIdleOrTierChange()
    {
        KeyIdPattern pattern = KeyIdPattern.Parse("0123456789"); // ~30.5s to 50% at 25 GH/s
        var predictor = new SearchTimePredictor();
        const double hps = 25_000_000_000.0;

        Assert.Null(predictor.Update(0.0, CoordinatorState.Idle, PowerTier.Max, 0, pattern, 1, hps, 0UL, false));

        SearchTimePrediction? s0 = predictor.Update(1.0, CoordinatorState.Running, PowerTier.Max, 0, pattern, 1, hps, 25_000_000_000UL, false);
        Assert.NotNull(s0);

        // Within 1s cadence (t=1.25s, 1.50s), latched display holds steady
        SearchTimePrediction? sMid = predictor.Update(1.5, CoordinatorState.Running, PowerTier.Max, 0, pattern, 1, hps, 37_500_000_000UL, false);
        Assert.Equal(s0.DisplayWait, sMid!.DisplayWait);

        // At t=2.0s (1.0s elapsed), display ticks down by ~1s
        SearchTimePrediction? s1 = predictor.Update(2.0, CoordinatorState.Running, PowerTier.Max, 0, pattern, 1, hps, 50_000_000_000UL, false);
        Assert.NotNull(s1);
        Assert.True(s1.DisplayWait < s0.DisplayWait);
        Assert.InRange((s0.DisplayWait!.Value - s1.DisplayWait!.Value).TotalSeconds, 0.9, 1.1);

        // Switching PowerTier resets immediately without carrying over Max speed
        SearchTimePrediction? eco = predictor.Update(2.25, CoordinatorState.Running, PowerTier.Eco, 1, pattern, 1, hps * 0.25, 56_000_000_000UL, false);
        Assert.NotNull(eco);
        Assert.InRange(eco.EffectiveHps, hps * 0.24, hps * 0.26);
        Assert.True(eco.DisplayWait > s1.DisplayWait * 3.0);

        // Returning to Idle clears prediction
        Assert.Null(predictor.Update(3.0, CoordinatorState.Idle, PowerTier.Eco, 1, pattern, 1, 0.0, 56_000_000_000UL, false));
    }

    [Fact]
    public void PredictorSmoothsJitterAndUsesTieredCadenceForMultiHourTargets()
    {
        KeyIdPattern pattern = KeyIdPattern.Parse("0123456789AB"); // 12 hex: ~2h10m to 50% at 25 GH/s
        var predictor = new SearchTimePredictor();
        const double baseHps = 25_000_000_000.0;
        ulong checkedCount = 0UL;

        // Warm up past 8s
        SearchTimePrediction? settled = null;
        for (int step = 1; step <= 12; step++)
        {
            double t = step;
            checkedCount += (ulong)baseHps;
            settled = predictor.Update(t, CoordinatorState.Running, PowerTier.Max, 0, pattern, 1, baseHps, checkedCount, false);
        }
        Assert.NotNull(settled);

        // Small single-second noise dip (2%) should be smoothed and NOT bounce display upward
        double beforeSec = settled.DisplayWait!.Value.TotalSeconds;
        SearchTimePrediction? duringNoise = predictor.Update(13.0, CoordinatorState.Running, PowerTier.Max, 0, pattern, 1, baseHps * 0.98, checkedCount + (ulong)(baseHps * 0.98), false);
        Assert.NotNull(duringNoise);
        Assert.Equal(beforeSec, duringNoise.DisplayWait!.Value.TotalSeconds, precision: 3);

        // Wait 10s cadence with steady speed -> updates downward smoothly
        for (int step = 14; step <= 23; step++)
        {
            checkedCount += (ulong)baseHps;
            duringNoise = predictor.Update(step, CoordinatorState.Running, PowerTier.Max, 0, pattern, 1, baseHps, checkedCount, false);
        }
        Assert.NotNull(duringNoise);
        Assert.True(duringNoise.DisplayWait!.Value.TotalSeconds < beforeSec);

        // Sustained 50% thermal slowdown should adapt rapidly via step-change detector
        double afterSteadySec = duringNoise.DisplayWait!.Value.TotalSeconds;
        SearchTimePrediction? slowed = duringNoise;
        for (int step = 24; step <= 40; step++)
        {
            checkedCount += (ulong)(baseHps * 0.5);
            slowed = predictor.Update(step, CoordinatorState.Running, PowerTier.Max, 0, pattern, 1, baseHps * 0.5, checkedCount, false);
        }
        Assert.NotNull(slowed);
        Assert.True(slowed.EffectiveHps < baseHps * 0.65);
        Assert.True(slowed.DisplayWait!.Value.TotalSeconds > afterSteadySec * 1.50);
    }

    [Fact]
    public void PredictorHoldsDuringBriefOverloadYieldThenClearsAfterGraceWindow()
    {
        KeyIdPattern pattern = KeyIdPattern.Parse("0123456789");
        var predictor = new SearchTimePredictor();
        const double hps = 25_000_000_000.0;

        SearchTimePrediction? active = predictor.Update(1.0, CoordinatorState.Running, PowerTier.Balanced, 0, pattern, 1, hps, 25_000_000_000UL, false);
        Assert.NotNull(active);

        // Yielding for 3s (within 5s grace) holds latched prediction instead of flashing dash
        SearchTimePrediction? held = predictor.Update(4.0, CoordinatorState.Running, PowerTier.Balanced, 0, pattern, 1, 0.0, 25_000_000_000UL, isOverloadYielding: true);
        Assert.NotNull(held);
        Assert.Equal(active.DisplayWait, held.DisplayWait);

        // Yielding beyond 5s grace clears to null
        SearchTimePrediction? cleared = predictor.Update(10.0, CoordinatorState.Running, PowerTier.Balanced, 0, pattern, 1, 0.0, 25_000_000_000UL, isOverloadYielding: true);
        Assert.Null(cleared);
    }

    [Fact]
    public void FormatEtaCompactHandlesAllScalesAndRoundingBoundaries()
    {
        Assert.Equal("\u2014", FormattingHelpers.FormatEtaCompact(null));
        Assert.Equal("\u2014", FormattingHelpers.FormatEtaCompact(TimeSpan.FromSeconds(-1)));
        Assert.Equal("<1s", FormattingHelpers.FormatEtaCompact(TimeSpan.FromSeconds(0.0)));
        Assert.Equal("<1s", FormattingHelpers.FormatEtaCompact(TimeSpan.FromSeconds(0.95)));
        Assert.Equal("~1s", FormattingHelpers.FormatEtaCompact(TimeSpan.FromSeconds(1.0)));
        Assert.Equal("~42s", FormattingHelpers.FormatEtaCompact(TimeSpan.FromSeconds(42.3)));
        Assert.Equal("~1m00s", FormattingHelpers.FormatEtaCompact(TimeSpan.FromSeconds(59.6)));
        Assert.Equal("~8m07s", FormattingHelpers.FormatEtaCompact(TimeSpan.FromSeconds(487.2)));
        Assert.Equal("~1h00m", FormattingHelpers.FormatEtaCompact(TimeSpan.FromSeconds(3599.6)));
        Assert.Equal("~2h10m", FormattingHelpers.FormatEtaCompact(TimeSpan.FromSeconds(7804.0)));
        Assert.Equal("~1d00h", FormattingHelpers.FormatEtaCompact(TimeSpan.FromSeconds(86_399.0)));
        Assert.Equal("~1d11h", FormattingHelpers.FormatEtaCompact(TimeSpan.FromHours(34.7)));
        Assert.Equal("~1y00d", FormattingHelpers.FormatEtaCompact(TimeSpan.FromDays(365.24)));
        Assert.Equal("~2y35d", FormattingHelpers.FormatEtaCompact(TimeSpan.FromDays(765.5)));
        Assert.Equal("~150.4y", FormattingHelpers.FormatEtaCompact(TimeSpan.FromDays(150.4 * 365.25)));
        Assert.Equal("~12.5ky", FormattingHelpers.FormatEtaCompact(TimeSpan.FromDays(12_500 * 365.25)));
        Assert.Equal(">1My", FormattingHelpers.FormatEtaCompact(TimeSpan.MaxValue));
    }

    [Fact]
    public void BuildEtaTooltipFormatsMilestoneAndMeanFallbackCleanly()
    {
        Assert.Null(FormattingHelpers.BuildEtaTooltip(null, EtaTooltipStrings.English));

        var milestonePred = new SearchTimePrediction(
            EffectiveHps: 25_000_000_000.0,
            NextMilestoneProbability: 0.50,
            RemainingToMilestone: TimeSpan.FromMinutes(130),
            DisplayWait: TimeSpan.FromMinutes(130),
            MedianWait: TimeSpan.FromMinutes(175),
            MeanWait: TimeSpan.FromMinutes(252),
            P90Wait: TimeSpan.FromMinutes(581),
            P99Wait: TimeSpan.FromMinutes(1162));

        string? tip = FormattingHelpers.BuildEtaTooltip(milestonePred, EtaTooltipStrings.English);
        Assert.NotNull(tip);
        Assert.Contains("To reach 50% cumulative chance: ~2h10m", tip);
        Assert.Contains("50% median: ~2h55m", tip);
        Assert.Contains("Average (63.2%): ~4h12m", tip);
        Assert.Contains("90% conservative: ~9h41m", tip);
        Assert.Contains("99% upper bound: ~19h22m", tip);
        Assert.Contains("Effective rate: 25.00 GH/s", tip);
        Assert.Contains("memoryless", tip);

        var fallbackPred = milestonePred with
        {
            NextMilestoneProbability = null,
            RemainingToMilestone = null,
            DisplayWait = milestonePred.MeanWait
        };
        string? fallbackTip = FormattingHelpers.BuildEtaTooltip(fallbackPred, EtaTooltipStrings.English);
        Assert.NotNull(fallbackTip);
        Assert.Contains("Expected average wait: ~4h12m", fallbackTip);
        Assert.DoesNotContain("Average (63.2%)", fallbackTip);
    }

    [Fact]
    public void SingleRuleExtendedPatternProbabilityDetailReflectsActualProbability()
    {
        KeyIdPattern digits8 = KeyIdPattern.Parse("[0-9]{8}");
        string detailDigits = FormattingHelpers.FormatSingleHashProbabilityDetail(digits8);
        Assert.DoesNotContain("1 / 16", detailDigits);
        Assert.Contains("2.33", detailDigits); // (10/16)^8 ~= 0.023283 -> 2.33 x 10^-2

        KeyIdPattern twinOnly = KeyIdPattern.Parse("twin:");
        string detailTwin = FormattingHelpers.FormatSingleHashProbabilityDetail(twinOnly);
        Assert.DoesNotContain("1 / 16", detailTwin);
        Assert.Contains("2.33", detailTwin); // 16^-8 ~= 2.3283e-10

        KeyIdPattern standard = KeyIdPattern.Parse("DEADBEEF");
        string detailStandard = FormattingHelpers.FormatSingleHashProbabilityDetail(standard);
        Assert.StartsWith("1 / 16", detailStandard);
    }
}
