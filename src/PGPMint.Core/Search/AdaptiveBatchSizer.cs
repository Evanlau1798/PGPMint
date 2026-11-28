namespace PGPMint.Core.Search;

internal sealed class AdaptiveBatchSizer
{
    private const long InitialCandidateLimit = 1L << 18;
    private const double TargetWallMilliseconds = 30;
    private readonly int _keysPerBatch;
    private readonly uint _maxTimestamps;
    private readonly uint _initialTimestamps;
    private double _lastDispatchWallMilliseconds;

    internal AdaptiveBatchSizer(long maxCandidates, int keysPerBatch, int suffixHexLength)
        : this(maxCandidates, keysPerBatch, suffixHexLength >= 1 && suffixHexLength <= 16 ? Math.Pow(16.0, -suffixHexLength) : throw new ArgumentOutOfRangeException(nameof(suffixHexLength)), validateHexRange: true)
    {
    }

    internal static AdaptiveBatchSizer ForPattern(long maxCandidates, int keysPerBatch, double hitProbabilityPerCandidate) =>
        new(maxCandidates, keysPerBatch, hitProbabilityPerCandidate, validateHexRange: false);

    private AdaptiveBatchSizer(long maxCandidates, int keysPerBatch, double hitProbabilityPerCandidate, bool validateHexRange)
    {
        _ = validateHexRange;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(keysPerBatch);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCandidates, keysPerBatch);

        _keysPerBatch = keysPerBatch;
        long candidateLimit = maxCandidates;
        double safeProb = double.IsFinite(hitProbabilityPerCandidate) && hitProbabilityPerCandidate > 0.0
            ? Math.Min(0.999999, hitProbabilityPerCandidate)
            : 1e-18;
        if (safeProb >= Math.Pow(16.0, -4))
        {
            long likelyHitLimit = (long)Math.Ceiling(Math.Log(0.01) / Math.Log(1.0 - safeProb));
            candidateLimit = Math.Min(maxCandidates, Math.Max(512L, likelyHitLimit));
        }

        _maxTimestamps = (uint)Math.Clamp(candidateLimit / keysPerBatch, 1, uint.MaxValue);
        _initialTimestamps = Math.Min(_maxTimestamps, (uint)Math.Max(1, InitialCandidateLimit / keysPerBatch));
        NextTimestampLimit = _initialTimestamps;
    }

    internal uint NextTimestampLimit { get; private set; }
    internal long NextCandidateLimit => (long)NextTimestampLimit * _keysPerBatch;
    internal double LastDispatchWallMilliseconds => Volatile.Read(ref _lastDispatchWallMilliseconds);

    internal void Observe(uint completedTimestamps, double dispatchWallMilliseconds)
    {
        if (completedTimestamps == 0 || completedTimestamps > _maxTimestamps ||
            !double.IsFinite(dispatchWallMilliseconds) || dispatchWallMilliseconds <= 0)
        {
            Volatile.Write(ref _lastDispatchWallMilliseconds, 0);
            NextTimestampLimit = _initialTimestamps;
            return;
        }

        Volatile.Write(ref _lastDispatchWallMilliseconds, dispatchWallMilliseconds);
        if (completedTimestamps < NextTimestampLimit && dispatchWallMilliseconds <= TargetWallMilliseconds)
        {
            return;
        }

        double desired = completedTimestamps * TargetWallMilliseconds / dispatchWallMilliseconds;
        uint minimum = Math.Max(1u, completedTimestamps / 2);
        ulong maximum = Math.Min(_maxTimestamps, (ulong)completedTimestamps * 2);
        NextTimestampLimit = (uint)Math.Clamp(desired, minimum, maximum);
    }
}
