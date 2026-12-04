namespace PGPMint.Core.Search;

public sealed record SearchTimePrediction(
    double EffectiveHps,
    double? NextMilestoneProbability,
    TimeSpan? RemainingToMilestone,
    TimeSpan? DisplayWait,
    TimeSpan? MedianWait,
    TimeSpan? MeanWait,
    TimeSpan? P90Wait,
    TimeSpan? P99Wait)
{
    public static readonly double[] Milestones = [0.50, 0.75, 0.90, 0.95, 0.99];

    public bool IsMilestoneCountdown => NextMilestoneProbability.HasValue && RemainingToMilestone.HasValue;
}

public sealed class SearchTimePredictor
{
    private const double WarmupDurationSeconds = 8.0;
    private const double WarmupTauSeconds = 2.5;
    private const double SteadyTauSeconds = 24.0;
    private const double StepChangeTauSeconds = 4.0;
    private const double StepChangeRelativeThreshold = 0.25;
    private const double StepChangeReleaseThreshold = 0.08;
    private const double StepChangeSustainSeconds = 4.0;
    private const double YieldGraceSeconds = 5.0;

    private const double ShortTierThresholdSeconds = 3600.0;
    private const double MediumTierThresholdSeconds = 86_400.0;
    private const double ShortCadenceSeconds = 0.95;
    private const double WarmupMaxCadenceSeconds = 2.0;
    private const double MediumCadenceSeconds = 9.95;
    private const double LongCadenceSeconds = 59.95;
    private const double LargeRateShiftThreshold = 0.15;
    private const double UpwardDeadbandRatio = 0.02;
    private const double MinShortUpwardDeadbandSeconds = 1.5;
    private const double MaxMediumUpwardDeadbandSeconds = 90.0;
    private const double WarmupDeadbandGraceSeconds = 5.0;

    private bool _hasContext;
    private CoordinatorState _contextState;
    private PowerTier _contextTier;
    private int _contextRateEpoch;
    private string _contextPatternMask = string.Empty;
    private int _contextDeviceFingerprint;

    private double _effectiveHps;
    private double _lastSampleSeconds;
    private double _activeRunSeconds;
    private double _stepDeviationSeconds;
    private bool _inFastAdaptation;
    private double? _yieldZeroStartSeconds;

    private SearchTimePrediction? _latchedPrediction;
    private double _lastLatchSeconds;
    private double _lastLatchedEffectiveHps;

    public void Reset()
    {
        _hasContext = false;
        _contextState = CoordinatorState.Idle;
        _contextTier = PowerTier.Max;
        _contextRateEpoch = 0;
        _contextPatternMask = string.Empty;
        _contextDeviceFingerprint = 0;
        ResetEstimatorState();
    }

    private void ResetEstimatorState()
    {
        _effectiveHps = 0.0;
        _lastSampleSeconds = 0.0;
        _activeRunSeconds = 0.0;
        _stepDeviationSeconds = 0.0;
        _inFastAdaptation = false;
        _yieldZeroStartSeconds = null;
        _latchedPrediction = null;
        _lastLatchSeconds = 0.0;
        _lastLatchedEffectiveHps = 0.0;
    }

    public SearchTimePrediction? Update(
        double nowSeconds,
        CoordinatorState state,
        PowerTier tier,
        int rateEpoch,
        KeyIdPattern? pattern,
        int enabledDevicesFingerprint,
        double totalActualHps,
        ulong totalChecked,
        bool isOverloadYielding)
    {
        if (state is not (CoordinatorState.Running or CoordinatorState.Calibrating) || pattern is null)
        {
            Reset();
            return null;
        }

        string mask = pattern.CanonicalMask;
        if (!_hasContext ||
            _contextState != state ||
            _contextTier != tier ||
            _contextRateEpoch != rateEpoch ||
            !string.Equals(_contextPatternMask, mask, StringComparison.Ordinal) ||
            _contextDeviceFingerprint != enabledDevicesFingerprint)
        {
            _hasContext = true;
            _contextState = state;
            _contextTier = tier;
            _contextRateEpoch = rateEpoch;
            _contextPatternMask = mask;
            _contextDeviceFingerprint = enabledDevicesFingerprint;
            ResetEstimatorState();
        }

        if (double.IsNaN(nowSeconds) || double.IsInfinity(nowSeconds))
        {
            return _latchedPrediction;
        }

        if (totalActualHps > 0.0 && double.IsFinite(totalActualHps))
        {
            _yieldZeroStartSeconds = null;

            if (_effectiveHps <= 0.0)
            {
                _effectiveHps = totalActualHps;
                _lastSampleSeconds = nowSeconds;
                _activeRunSeconds = 0.0;
                _stepDeviationSeconds = 0.0;
            }
            else
            {
                double dt = Math.Clamp(nowSeconds - _lastSampleSeconds, 0.0, 5.0);
                _lastSampleSeconds = nowSeconds;

                if (dt > 0.0)
                {
                    _activeRunSeconds += dt;

                    double relDiff = Math.Abs(totalActualHps - _effectiveHps) / _effectiveHps;
                    if (_inFastAdaptation)
                    {
                        if (relDiff < StepChangeReleaseThreshold)
                        {
                            _inFastAdaptation = false;
                            _stepDeviationSeconds = 0.0;
                        }
                    }
                    else if (relDiff > StepChangeRelativeThreshold)
                    {
                        _stepDeviationSeconds += dt;
                        if (_stepDeviationSeconds >= StepChangeSustainSeconds)
                        {
                            _inFastAdaptation = true;
                        }
                    }
                    else
                    {
                        _stepDeviationSeconds = Math.Max(0.0, _stepDeviationSeconds - dt * 2.0);
                    }

                    double tau;
                    if (_activeRunSeconds < WarmupDurationSeconds)
                    {
                        tau = WarmupTauSeconds;
                    }
                    else if (_inFastAdaptation)
                    {
                        tau = StepChangeTauSeconds;
                    }
                    else
                    {
                        tau = SteadyTauSeconds;
                    }

                    double alpha = 1.0 - Math.Exp(-dt / tau);
                    _effectiveHps += alpha * (totalActualHps - _effectiveHps);
                }
            }
        }
        else if (isOverloadYielding && _effectiveHps > 0.0)
        {
            _yieldZeroStartSeconds ??= nowSeconds;
            if (nowSeconds - _yieldZeroStartSeconds.Value <= YieldGraceSeconds)
            {
                return _latchedPrediction;
            }

            ResetEstimatorState();
            return null;
        }
        else
        {
            if (_effectiveHps <= 0.0)
            {
                return null;
            }

            ResetEstimatorState();
            return null;
        }

        SearchTimePrediction? raw = pattern.EstimateTimePrediction(totalChecked, _effectiveHps);
        if (raw is null)
        {
            _latchedPrediction = null;
            return null;
        }

        if (_latchedPrediction is null)
        {
            _latchedPrediction = raw;
            _lastLatchSeconds = nowSeconds;
            _lastLatchedEffectiveHps = _effectiveHps;
            return _latchedPrediction;
        }

        bool milestoneChanged = raw.NextMilestoneProbability != _latchedPrediction.NextMilestoneProbability;
        int rawTier = GetScaleTier(raw.DisplayWait);
        int prevTier = GetScaleTier(_latchedPrediction.DisplayWait);
        bool scaleTierChanged = rawTier != prevTier;
        bool largeRateShift = _lastLatchedEffectiveHps > 0.0 &&
                              Math.Abs(_effectiveHps - _lastLatchedEffectiveHps) / _lastLatchedEffectiveHps >= LargeRateShiftThreshold;

        double cadence = GetCadenceSeconds(rawTier, _activeRunSeconds);
        bool cadenceDue = (nowSeconds - _lastLatchSeconds) >= cadence;

        if (!milestoneChanged && !scaleTierChanged && !largeRateShift && !cadenceDue)
        {
            return _latchedPrediction;
        }

        TimeSpan? nextDisplay = raw.DisplayWait;
        bool suppressedByDeadband = false;
        if (!milestoneChanged &&
            !scaleTierChanged &&
            !largeRateShift &&
            _activeRunSeconds >= WarmupDeadbandGraceSeconds &&
            raw.DisplayWait is { } rawWait &&
            _latchedPrediction.DisplayWait is { } prevWait &&
            rawWait != TimeSpan.MaxValue &&
            prevWait != TimeSpan.MaxValue &&
            rawWait > prevWait)
        {
            double deltaSec = (rawWait - prevWait).TotalSeconds;
            double deadbandSec = rawTier switch
            {
                0 => Math.Max(MinShortUpwardDeadbandSeconds, prevWait.TotalSeconds * UpwardDeadbandRatio),
                1 => Math.Min(MaxMediumUpwardDeadbandSeconds, prevWait.TotalSeconds * UpwardDeadbandRatio),
                _ => prevWait.TotalSeconds * UpwardDeadbandRatio
            };

            if (deltaSec < deadbandSec)
            {
                nextDisplay = prevWait;
                suppressedByDeadband = true;
            }
        }

        SearchTimePrediction updated = raw with
        {
            DisplayWait = nextDisplay,
            RemainingToMilestone = raw.IsMilestoneCountdown ? nextDisplay : null
        };

        _latchedPrediction = updated;
        _lastLatchSeconds = nowSeconds;
        if (!suppressedByDeadband)
        {
            _lastLatchedEffectiveHps = _effectiveHps;
        }

        return updated;
    }

    private static int GetScaleTier(TimeSpan? wait)
    {
        if (wait is null)
        {
            return 2;
        }

        if (wait.Value == TimeSpan.MaxValue)
        {
            return 2;
        }

        double seconds = wait.Value.TotalSeconds;
        if (seconds < ShortTierThresholdSeconds)
        {
            return 0;
        }

        return seconds < MediumTierThresholdSeconds ? 1 : 2;
    }

    private static double GetCadenceSeconds(int scaleTier, double activeRunSeconds)
    {
        double baseCadence = scaleTier switch
        {
            0 => ShortCadenceSeconds,
            1 => MediumCadenceSeconds,
            _ => LongCadenceSeconds
        };

        if (activeRunSeconds < WarmupDurationSeconds)
        {
            return Math.Min(baseCadence, WarmupMaxCadenceSeconds);
        }

        return baseCadence;
    }
}
