using PGPMint.Core.Storage;

namespace PGPMint.Core.Search;

public sealed partial class MultiGpuCoordinator
{
    public bool DeleteVaultMatch(string recordId)
    {
        lock (_submissionGate)
        {
            if (!_vaultStore.DeleteMatch(recordId, out int remainingCount))
            {
                return false;
            }

            RecordVaultRemoval(remainingCount);
        }

        PublishTelemetry();
        return true;
    }

    public int ClearVaultMatches()
    {
        int removed;
        lock (_submissionGate)
        {
            removed = _vaultStore.ClearAllMatches();
            RecordVaultRemoval(0);
        }

        PublishTelemetry();
        return removed;
    }

    public IReadOnlyList<MilestoneKeyRecord> LoadMilestones()
    {
        lock (_milestoneGate)
        {
            return _milestoneStore.LoadMilestones();
        }
    }

    public byte[] DecryptMilestonePrivateSeed(MilestoneKeyRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return _milestoneStore.DecryptPrivateSeed(record);
    }

    public bool DeleteMilestone(string recordId)
    {
        bool deleted;
        lock (_milestoneGate)
        {
            deleted = _milestoneStore.DeleteMilestone(recordId);
            if (deleted)
            {
                RefreshActiveBestMilestoneLocked();
            }
        }

        if (deleted)
        {
            PublishTelemetry();
        }

        return deleted;
    }

    public int ClearMilestones()
    {
        int removed;
        lock (_milestoneGate)
        {
            removed = _milestoneStore.ClearAllMilestones();
            Volatile.Write(ref _activeBestMilestone, null);
            Volatile.Write(ref _activeBestMilestoneScore, 0);
        }

        if (removed > 0)
        {
            PublishTelemetry();
        }

        return removed;
    }

    private void RefreshActiveBestMilestone()
    {
        lock (_milestoneGate)
        {
            RefreshActiveBestMilestoneLocked();
        }
    }

    private void RefreshActiveBestMilestoneLocked()
    {
        string? activeMask;
        lock (_lifecycleLock)
        {
            activeMask = _activePattern?.CanonicalMask;
            if (string.IsNullOrEmpty(activeMask))
            {
                activeMask = _persistedPatternMask;
            }
        }

        try
        {
            IReadOnlyList<MilestoneKeyRecord> all = _milestoneStore.LoadMilestones();
            MilestoneKeyRecord? match = string.IsNullOrEmpty(activeMask)
                ? all.FirstOrDefault()
                : all.FirstOrDefault(m => string.Equals(m.TargetPatternMask, activeMask, StringComparison.Ordinal));
            Volatile.Write(ref _activeBestMilestone, match);
            Volatile.Write(ref _activeBestMilestoneScore, match?.MatchedHexLength ?? 0);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("Failed to refresh milestone cache: {0}", ex.GetType().Name);
            Volatile.Write(ref _activeBestMilestone, null);
            Volatile.Write(ref _activeBestMilestoneScore, 0);
        }
    }

    private void RecordVaultRemoval(int remainingCount)
    {
        Interlocked.Exchange(ref _totalMatchesCount, remainingCount);
        lock (_lifecycleLock)
        {
            if (_vaultIsFull && remainingCount < DpapiVaultStore.MaxStoredMatches)
            {
                _vaultIsFull = false;
                _errorMessage = null;
            }
        }
    }

    private bool CheckVaultCapacity()
    {
        lock (_submissionGate)
        {
            int storedCount = _vaultStore.LoadMatches().Count;
            Interlocked.Exchange(ref _totalMatchesCount, storedCount);
            if (storedCount < DpapiVaultStore.MaxStoredMatches)
            {
                return true;
            }

            _vaultIsFull = true;
            _errorMessage = new VaultFullException(DpapiVaultStore.MaxStoredMatches).Message;
            _state = CoordinatorState.Faulted;
            return false;
        }
    }
}
