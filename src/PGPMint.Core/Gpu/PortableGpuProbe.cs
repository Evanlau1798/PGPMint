using PGPMint.Core.Search;
using PGPMint.Core.Crypto;
using System.Diagnostics;

namespace PGPMint.Core.Gpu;

internal static class PortableGpuProbe
{
    private const uint InitialCount = 65536;
    private const uint MaxTimedCount = 1u << 25;
    private const uint PairMaxTimedCount = 1u << 26;
    private const double TargetDispatchSeconds = 0.002;
    private const double PairTargetDispatchSeconds = 0.012;
    private const int WarmupDispatches = 16;
    private const int MinSteadyWarmups = 4;
    private const int PairSteadyWarmups = 3;
    private const int TimedDispatches = 31;
    private const int SymmetricBlocks = 2;
    private const int SymmetricRunsPerLeg = 3;

    internal static void VerifyOracle(IGpuSearchDevice device, KeyIdPattern pattern)
    {
        if (device.KeysPerBatch != 4) throw new NotSupportedException("Portable GPU selection requires four-key batches.");
        byte[][] keys = CreateDeterministicProbeKeys();
        VerifyOracleWithKeys(device, pattern, keys);
    }

    internal static double Measure(IGpuSearchDevice device, KeyIdPattern pattern)
    {
        if (device.KeysPerBatch != 4) throw new NotSupportedException("Portable GPU selection requires four-key batches.");
        byte[][] keys = CreateDeterministicProbeKeys();
        VerifyOracleWithKeys(device, pattern, keys);

        if (device.MaxCandidatesPerBatch < InitialCount * 4L) throw new NotSupportedException("GPU batch ceiling is below the selection workload.");
        uint maxCount = pattern.MinFixedHexLength <= 4
            ? InitialCount
            : (uint)Math.Min(device.MaxCandidatesPerBatch / 4L, MaxTimedCount);
        uint count = InitialCount;
        for (int i = 0; i < WarmupDispatches; i++)
        {
            long warmupStart = Stopwatch.GetTimestamp();
            DispatchProbeBatch(device, keys, pattern, count);
            double warmupSeconds = Stopwatch.GetElapsedTime(warmupStart).TotalSeconds;
            if (i < WarmupDispatches - MinSteadyWarmups && count < maxCount && warmupSeconds < TargetDispatchSeconds)
            {
                count = (uint)Math.Min((ulong)maxCount, (ulong)count * 2UL);
            }
        }

        var samples = new double[TimedDispatches];
        for (int i = 0; i < samples.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            DispatchProbeBatch(device, keys, pattern, count);
            samples[i] = Stopwatch.GetElapsedTime(start).TotalSeconds;
        }
        Array.Sort(samples);
        return (double)count * 4.0 / Math.Max(samples[15], 1.0 / Stopwatch.Frequency);
    }

    /// <summary>
    /// Compares two already-verified devices on the same physical GPU using shared warm-up batch
    /// sizing and symmetric ABBA interleaved timing blocks so cold-clock ramp-up or transient
    /// desktop bursts cannot bias backend selection toward the second-probed backend.
    /// </summary>
    internal static (double FirstRate, double SecondRate) MeasurePairSymmetric(
        IGpuSearchDevice first,
        IGpuSearchDevice second,
        KeyIdPattern pattern)
    {
        if (first.KeysPerBatch != 4 || second.KeysPerBatch != 4)
        {
            throw new NotSupportedException("Portable GPU selection requires four-key batches.");
        }

        long sharedMaxCandidates = Math.Min(first.MaxCandidatesPerBatch, second.MaxCandidatesPerBatch);
        if (sharedMaxCandidates < InitialCount * 4L)
        {
            throw new NotSupportedException("GPU batch ceiling is below the selection workload.");
        }

        byte[][] keys = CreateDeterministicProbeKeys();
        uint maxCount = pattern.MinFixedHexLength <= 4
            ? InitialCount
            : (uint)Math.Min(sharedMaxCandidates / 4L, PairMaxTimedCount);

        // Interleaved warmup brings GPU boost clocks up equally for both backends and scales up to
        // a realistic compute-bound batch (~12 ms) so small-dispatch OS wait overhead cannot skew
        // backend selection against low-CPU kernel-wait backends.
        uint count = InitialCount;
        int steadyWarmups = 0;
        for (int i = 0; i < WarmupDispatches; i++)
        {
            long tFirst = Stopwatch.GetTimestamp();
            DispatchProbeBatch(first, keys, pattern, count);
            double firstSec = Stopwatch.GetElapsedTime(tFirst).TotalSeconds;

            long tSecond = Stopwatch.GetTimestamp();
            DispatchProbeBatch(second, keys, pattern, count);
            double secondSec = Stopwatch.GetElapsedTime(tSecond).TotalSeconds;

            if (count < maxCount && Math.Min(firstSec, secondSec) < PairTargetDispatchSeconds)
            {
                count = (uint)Math.Min((ulong)maxCount, (ulong)count * 2UL);
                steadyWarmups = 0;
            }
            else if (++steadyWarmups >= PairSteadyWarmups)
            {
                break;
            }
        }

        int totalSamples = SymmetricBlocks * SymmetricRunsPerLeg * 2; // 12 per backend
        var firstSamples = new double[totalSamples];
        var secondSamples = new double[totalSamples];
        int firstIdx = 0;
        int secondIdx = 0;

        for (int block = 0; block < SymmetricBlocks; block++)
        {
            for (int r = 0; r < SymmetricRunsPerLeg; r++)
            {
                firstSamples[firstIdx++] = TimeDispatch(first, keys, pattern, count);
            }
            for (int r = 0; r < SymmetricRunsPerLeg; r++)
            {
                secondSamples[secondIdx++] = TimeDispatch(second, keys, pattern, count);
            }
            for (int r = 0; r < SymmetricRunsPerLeg; r++)
            {
                secondSamples[secondIdx++] = TimeDispatch(second, keys, pattern, count);
            }
            for (int r = 0; r < SymmetricRunsPerLeg; r++)
            {
                firstSamples[firstIdx++] = TimeDispatch(first, keys, pattern, count);
            }
        }

        Array.Sort(firstSamples);
        Array.Sort(secondSamples);
        double minTick = 1.0 / Stopwatch.Frequency;
        double firstMedian = 0.5 * (firstSamples[totalSamples / 2 - 1] + firstSamples[totalSamples / 2]);
        double secondMedian = 0.5 * (secondSamples[totalSamples / 2 - 1] + secondSamples[totalSamples / 2]);
        double candidates = (double)count * 4.0;
        return (candidates / Math.Max(firstMedian, minTick), candidates / Math.Max(secondMedian, minTick));
    }

    private static byte[][] CreateDeterministicProbeKeys() =>
        Enumerable.Range(0, 4).Select(lane => Enumerable.Range(0, 32)
            .Select(i => (byte)(i + lane * 32)).ToArray()).ToArray();

    private static void VerifyOracleWithKeys(IGpuSearchDevice device, KeyIdPattern pattern, byte[][] keys)
    {
        const uint first = uint.MaxValue - 127;
        Verify(KeyIdPattern.Parse("0"), 1);
        Verify(KeyIdPattern.Parse(OpenPgpV4Packet.ComputeKeyId(keys[2], uint.MaxValue)), 128);
        Verify(pattern, 128);

        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            SearchBatchResult cancelled = device.ScanBatch(keys, first, 128, pattern, cancellationToken: cancellation.Token);
            if (!cancelled.WasCancelled || cancelled.UniqueCandidatesCompleted != 0 || cancelled.ReturnedHits != 0)
                throw new InvalidOperationException("GPU oracle: cancellation contract mismatch.");
        }

        void Verify(KeyIdPattern oraclePattern, int capacity)
        {
            SearchBatchResult result = device.ScanBatch(keys, first, 128, oraclePattern, capacity);
            RequireComplete(result, 128);
            for (int lane = 0; lane < 4; lane++)
            {
                uint[] expected = Enumerable.Range(0, 128).Select(i => first + (uint)i)
                    .Where(ts => oraclePattern.Matches(OpenPgpV4Packet.ComputeKeyIdUInt64(keys[lane], ts))).ToArray();
                if (!expected.SequenceEqual(result.Hits[lane].Order()))
                    throw new InvalidOperationException($"GPU oracle: full CPU hit set mismatch on lane {lane}.");
            }
        }
    }

    private static double TimeDispatch(IGpuSearchDevice device, byte[][] keys, KeyIdPattern pattern, uint batchCount)
    {
        long start = Stopwatch.GetTimestamp();
        DispatchProbeBatch(device, keys, pattern, batchCount);
        return Stopwatch.GetElapsedTime(start).TotalSeconds;
    }

    private static void DispatchProbeBatch(IGpuSearchDevice device, byte[][] keys, KeyIdPattern pattern, uint batchCount) =>
        RequireComplete(device.ScanBatch(keys, 1700000000, batchCount, pattern, 1, SearchResultMode.FindOne), batchCount);

    private static void RequireComplete(SearchBatchResult result, uint count)
    {
        if (result.Hits.Length != 4 || !result.HashRangeFullyProcessed || !result.ResultsComplete || result.WasCancelled ||
            result.UniqueCandidatesCompleted != count * 4L || !result.HashEvaluations.HasValue || result.HashEvaluations < count * 4L)
            throw new InvalidOperationException("GPU oracle: incomplete or invalid batch metrics.");
    }
}
