using System.Diagnostics;
using PGPMint.Core.Crypto;
using PGPMint.Core.Storage;

namespace PGPMint.Core.Search;

public sealed partial class MultiGpuCoordinator
{
    private bool HandleVerifiedHits(
        GpuDeviceInfo deviceInfo,
        Ed25519KeyPair[] keys,
        IReadOnlyList<uint>[] laneHits,
        KeyIdPattern pattern,
        bool allowAutoPause,
        CancellationToken failureToken)
    {
        for (int lane = 0; lane < keys.Length; lane++)
        {
            IReadOnlyList<uint> timestamps = laneHits[lane];
            if (timestamps.Count == 0)
            {
                continue;
            }

            uint ts = timestamps[0];
            string fingerprint = OpenPgpV4Packet.ComputeFingerprint(keys[lane].PublicKey, ts);
            ulong keyId = OpenPgpV4Packet.ComputeKeyIdUInt64(keys[lane].PublicKey, ts);
            KeyIdRule? matchedRule = pattern.FindMatchingRule(keyId);
            if (matchedRule is null)
            {
                throw new InvalidOperationException(
                    $"GPU hit verification failed on '{deviceInfo.Name}': keyId {keyId:X16} did not match {pattern.CanonicalMask}.");
            }
            string matchedMask = matchedRule.Value.CanonicalMask;

            lock (_lifecycleLock)
            {
                _sessionWork = _sessionWork with { VerifiedHits = _sessionWork.VerifiedHits + 1 };
            }

            MatchedKeyRecord record;
            bool stopAfterSave;
            lock (_submissionGate)
            {
                if (_submissionFailed || Volatile.Read(ref _autoPauseTriggered) != 0 || failureToken.IsCancellationRequested)
                {
                    return false;
                }

                int storedCount;
                bool wasAdded;
                try
                {
                    record = _vaultStore.SaveMatch(keys[lane].PrivateSeed, keys[lane].PublicKey, ts, fingerprint,
                        matchedMask, deviceInfo.Name, out storedCount, out wasAdded);
                }
                catch (Exception ex)
                {
                    _submissionFailed = true;
                    if (ex is VaultFullException)
                    {
                        _vaultIsFull = true;
                        _errorMessage = ex.Message;
                        throw;
                    }

                    throw new SearchSessionException(SearchFailure.SaveFailed, ex.Message, ex);
                }

                Interlocked.Exchange(ref _totalMatchesCount, storedCount);
                if (!wasAdded)
                {
                    return true;
                }

                PruneMilestonesForPublicKey(keys[lane].PublicKey);

                lock (_lifecycleLock)
                {
                    _sessionWork = _sessionWork with { SavedKeys = _sessionWork.SavedKeys + 1 };
                }

                _vaultIsFull = storedCount >= DpapiVaultStore.MaxStoredMatches;
                stopAfterSave = _vaultIsFull || (allowAutoPause && _autoPauseOnHit);
                if (stopAfterSave)
                {
                    Interlocked.Exchange(ref _autoPauseTriggered, 1);
                    Interlocked.Increment(ref _rateEpoch);
                }
            }

            if (stopAfterSave)
            {
                _activeOpCts?.Cancel();
            }

            NotifyMatchFound(record);
            return true;
        }

        return false;
    }

    private void NotifyMatchFound(MatchedKeyRecord record)
    {
        if (MatchFound is not { } handlers)
        {
            return;
        }

        foreach (EventHandler<MatchedKeyRecord> listener in handlers.GetInvocationList())
        {
            try
            {
                listener(this, record);
            }
            catch (Exception ex)
            {
                Trace.TraceError("A PGPMint match notification failed: {0}", ex.GetType().Name);
            }
        }
    }

    private void PruneMilestonesForPublicKey(byte[] publicKey)
    {
        try
        {
            string pubHex = Convert.ToHexString(publicKey);
            bool pruned;
            lock (_milestoneGate)
            {
                pruned = _milestoneStore.RemoveByPublicKeyHex(pubHex) > 0;
                if (pruned)
                {
                    RefreshActiveBestMilestoneLocked();
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceError("Failed to prune milestone after final match: {0}", ex.GetType().Name);
        }
    }

    private bool HandleLadderPrehits(
        GpuDeviceInfo deviceInfo,
        Ed25519KeyPair[] keys,
        IReadOnlyList<uint>[] laneHits,
        KeyIdPattern pattern,
        bool allowAutoPause,
        CancellationToken failureToken)
    {
        KeyIdPattern prefilter = LadderEvaluator.BuildPrefilterPattern(pattern);
        int bestScore = 0;
        int bestLane = -1;
        uint bestTs = 0;
        KeyIdRule bestRule = default;
        int bestTargetLength = 0;

        for (int lane = 0; lane < keys.Length; lane++)
        {
            IReadOnlyList<uint> timestamps = laneHits[lane];
            if (timestamps.Count == 0)
            {
                continue;
            }

            for (int tIdx = 0; tIdx < timestamps.Count; tIdx++)
            {
                uint ts = timestamps[tIdx];
                ulong keyId = OpenPgpV4Packet.ComputeKeyIdUInt64(keys[lane].PublicKey, ts);
                KeyIdRule? fullMatch = pattern.FindMatchingRule(keyId);
                if (fullMatch is not null)
                {
                    string matchedMask = fullMatch.Value.CanonicalMask;
                    string fingerprint = OpenPgpV4Packet.ComputeFingerprint(keys[lane].PublicKey, ts);

                    lock (_lifecycleLock)
                    {
                        _sessionWork = _sessionWork with { VerifiedHits = _sessionWork.VerifiedHits + 1 };
                    }

                    MatchedKeyRecord record;
                    bool stopAfterSave;
                    lock (_submissionGate)
                    {
                        if (_submissionFailed || Volatile.Read(ref _autoPauseTriggered) != 0 || failureToken.IsCancellationRequested)
                        {
                            return false;
                        }

                        int storedCount;
                        bool wasAdded;
                        try
                        {
                            record = _vaultStore.SaveMatch(keys[lane].PrivateSeed, keys[lane].PublicKey, ts, fingerprint,
                                matchedMask, deviceInfo.Name, out storedCount, out wasAdded);
                        }
                        catch (Exception ex)
                        {
                            _submissionFailed = true;
                            if (ex is VaultFullException)
                            {
                                _vaultIsFull = true;
                                _errorMessage = ex.Message;
                                throw;
                            }

                            throw new SearchSessionException(SearchFailure.SaveFailed, ex.Message, ex);
                        }

                        Interlocked.Exchange(ref _totalMatchesCount, storedCount);
                        if (!wasAdded)
                        {
                            return true;
                        }

                        PruneMilestonesForPublicKey(keys[lane].PublicKey);

                        lock (_lifecycleLock)
                        {
                            _sessionWork = _sessionWork with { SavedKeys = _sessionWork.SavedKeys + 1 };
                        }

                        _vaultIsFull = storedCount >= DpapiVaultStore.MaxStoredMatches;
                        stopAfterSave = _vaultIsFull || (allowAutoPause && _autoPauseOnHit);
                        if (stopAfterSave)
                        {
                            Interlocked.Exchange(ref _autoPauseTriggered, 1);
                            Interlocked.Increment(ref _rateEpoch);
                        }
                    }

                    if (stopAfterSave)
                    {
                        _activeOpCts?.Cancel();
                    }

                    NotifyMatchFound(record);
                    return true;
                }

                if (!prefilter.Matches(keyId))
                {
                    throw new InvalidOperationException(
                        $"GPU prehit verification failed on '{deviceInfo.Name}': keyId {keyId:X16} did not match H4 prefilter for {pattern.CanonicalMask}.");
                }

                int score = LadderEvaluator.EvaluateContiguousSuffixScore(keyId, pattern, out KeyIdRule rule, out int targetLength);
                if (score > bestScore || (score == bestScore && targetLength > bestTargetLength))
                {
                    bestScore = score;
                    bestLane = lane;
                    bestTs = ts;
                    bestRule = rule;
                    bestTargetLength = targetLength;
                }
            }
        }

        if (bestLane >= 0 &&
            bestScore >= LadderEvaluator.MinMilestoneScore &&
            bestScore < bestTargetLength &&
            bestScore > Volatile.Read(ref _activeBestMilestoneScore) &&
            !failureToken.IsCancellationRequested &&
            Volatile.Read(ref _autoPauseTriggered) == 0)
        {
            string fingerprint = OpenPgpV4Packet.ComputeFingerprint(keys[bestLane].PublicKey, bestTs);
            MilestoneKeyRecord? saved = null;
            lock (_milestoneGate)
            {
                if (!failureToken.IsCancellationRequested &&
                    Volatile.Read(ref _autoPauseTriggered) == 0 &&
                    bestScore > Volatile.Read(ref _activeBestMilestoneScore))
                {
                    saved = _milestoneStore.TrySaveBetterMilestone(
                        keys[bestLane].PrivateSeed,
                        keys[bestLane].PublicKey,
                        bestTs,
                        fingerprint,
                        pattern.CanonicalMask,
                        bestScore,
                        bestTargetLength,
                        bestRule.CanonicalMask,
                        deviceInfo.Name);

                    if (saved is not null)
                    {
                        Volatile.Write(ref _activeBestMilestone, saved);
                        Volatile.Write(ref _activeBestMilestoneScore, saved.MatchedHexLength);
                    }
                }
            }

            if (saved is not null)
            {
                PublishTelemetry();
                NotifyMilestoneFound(saved);
            }
        }

        // Milestones must NEVER retire keys or stop the ongoing search for the full target.
        return false;
    }

    internal bool InvokeHandleLadderPrehitsForTest(
        GpuDeviceInfo deviceInfo,
        Ed25519KeyPair[] keys,
        IReadOnlyList<uint>[] laneHits,
        KeyIdPattern pattern) =>
        HandleLadderPrehits(deviceInfo, keys, laneHits, pattern, allowAutoPause: true, CancellationToken.None);

    private void NotifyMilestoneFound(MilestoneKeyRecord record)
    {
        if (MilestoneFound is not { } handlers)
        {
            return;
        }

        foreach (EventHandler<MilestoneKeyRecord> listener in handlers.GetInvocationList())
        {
            try
            {
                listener(this, record);
            }
            catch (Exception ex)
            {
                Trace.TraceError("A PGPMint milestone notification failed: {0}", ex.GetType().Name);
            }
        }
    }

}
