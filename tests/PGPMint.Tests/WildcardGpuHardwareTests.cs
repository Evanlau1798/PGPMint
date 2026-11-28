using PGPMint.Core.Crypto;
using PGPMint.Core.Gpu;
using PGPMint.Core.Search;
using Xunit;
using Xunit.Abstractions;

namespace PGPMint.Tests;

[Collection("Hardware GPU")]
[Trait("Category", "HardwareGpu")]
public sealed class WildcardGpuHardwareTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("Vulkan")]
    [InlineData("OpenCL")]
#if WINDOWS
    [InlineData("DirectCompute")]
#endif
    public void BackendMatchesCpuOracleOnPrefixMiddleWildcardCrossHalfAndExactLow(string backendKind)
    {
        IGpuBackend backend = backendKind switch
        {
            "Vulkan" => new VulkanBackend(),
            "OpenCL" => new OpenClBackend(),
#if WINDOWS
            "DirectCompute" => new DirectComputeBackend(),
#endif
            _ => throw new ArgumentOutOfRangeException(nameof(backendKind))
        };

        GpuDeviceInfo info = backend.EnumerateHardwareGpus().First();
        using IGpuSearchDevice device = backend.CreateDevice(info);

        byte[][] keys = Enumerable.Range(0, 4)
            .Select(lane => Enumerable.Range(0, 32).Select(i => (byte)(0x40 + i + lane * 37)).ToArray())
            .ToArray();

        const uint first = 1_700_000_000u;
        const uint count = 4096u;
        const uint plantedTs = first + 1337u;

        ulong plantedKeyId = OpenPgpV4Packet.ComputeKeyIdUInt64(keys[2], plantedTs);
        string hex = plantedKeyId.ToString("X16");

        KeyIdPattern[] patterns =
        [
            KeyIdPattern.Parse($"{hex[0]}{hex[1]}**************"),              // Pure prefix (MaskLow == 0)
            KeyIdPattern.Parse($"{hex[8]}*{hex[10]}****{hex[15]}"),          // Wildcards inside low half
            KeyIdPattern.Parse($"{hex[0]}*{hex[2]}*****{hex[8]}*******"),    // Cross-half sparse wildcard
            KeyIdPattern.Parse(hex[8..]),                                    // Exact 8-hex low half (MaskLow == 0xffffffff)
            KeyIdPattern.Parse(hex)                                          // Full 16-hex exact match
        ];

        foreach (KeyIdPattern pattern in patterns)
        {
            SearchBatchResult res = device.ScanBatch(
                keys,
                first,
                count,
                pattern,
                capacity: 512,
                resultMode: SearchResultMode.EnumerateAll);

            Assert.True(res.ResultsComplete, $"{backendKind} incomplete for {pattern.CanonicalMask}");
            Assert.True(res.HashRangeFullyProcessed, $"{backendKind} truncated range for {pattern.CanonicalMask}");

            bool sawPlantedOnLane2 = false;
            for (int lane = 0; lane < 4; lane++)
            {
                var expected = new List<uint>();
                for (uint i = 0; i < count; i++)
                {
                    uint ts = first + i;
                    if (pattern.Matches(OpenPgpV4Packet.ComputeKeyIdUInt64(keys[lane], ts)))
                    {
                        expected.Add(ts);
                    }
                }

                uint[] actual = res.Hits[lane].Order().ToArray();
                Assert.Equal(expected.ToArray(), actual);
                if (lane == 2 && actual.Contains(plantedTs))
                {
                    sawPlantedOnLane2 = true;
                }
            }

            Assert.True(sawPlantedOnLane2, $"{backendKind} missed planted hit {plantedTs} on lane 2 for {pattern.CanonicalMask}");
            output.WriteLine($"{backendKind} ({info.Name}) verified {pattern.CanonicalMask} across {count * 4} candidates.");
        }
    }

    [Theory]
    [InlineData("Vulkan")]
    [InlineData("OpenCL")]
#if WINDOWS
    [InlineData("DirectCompute")]
#endif
    public void BackendMatchesCpuOracleOnMultiTargetAnd16HexSlidingPatterns(string backendKind)
    {
        IGpuBackend backend = backendKind switch
        {
            "Vulkan" => new VulkanBackend(),
            "OpenCL" => new OpenClBackend(),
#if WINDOWS
            "DirectCompute" => new DirectComputeBackend(),
#endif
            _ => throw new ArgumentOutOfRangeException(nameof(backendKind))
        };

        GpuDeviceInfo info = backend.EnumerateHardwareGpus().First();
        using IGpuSearchDevice device = backend.CreateDevice(info);

        byte[][] keys = Enumerable.Range(0, 4)
            .Select(lane => Enumerable.Range(0, 32).Select(i => (byte)(0x70 + i + lane * 41)).ToArray())
            .ToArray();

        const uint first = 1_700_050_000u;
        const uint count = 4096u;

        // Plant hits from different lanes and timestamps
        ulong k0 = OpenPgpV4Packet.ComputeKeyIdUInt64(keys[0], first + 77u);
        ulong k1 = OpenPgpV4Packet.ComputeKeyIdUInt64(keys[1], first + 1024u);
        ulong k2 = OpenPgpV4Packet.ComputeKeyIdUInt64(keys[2], first + 2500u);
        ulong k3 = OpenPgpV4Packet.ComputeKeyIdUInt64(keys[3], first + 4095u);
        string h0 = k0.ToString("X16");
        string h1 = k1.ToString("X16");
        string h2 = k2.ToString("X16");
        string h3 = k3.ToString("X16");

        // Build 64-rule full-capacity list containing planted 8-hex suffixes + 60 synthetic rules
        var sixtyFour = new List<string>(64) { h0[8..], h1[8..], h2[8..], h3[8..] };
        for (int i = 0; i < 60; i++)
        {
            sixtyFour.Add($"F00D{i:X4}");
        }

        KeyIdPattern[] patterns =
        [
            // 1. 16-hex sliding (13 hex at offset 0 of lane 1 -> 4 rules, Bloom ON, HasZeroLow OFF)
            KeyIdPattern.Parse(h1[..13], matchAnywhere: true),
            // 2. 16-hex sliding (10 hex in middle of lane 2 -> 7 rules, Bloom ON)
            KeyIdPattern.Parse(h2.Substring(3, 10), matchAnywhere: true),
            // 3. Multi-target suffix list across 4 lanes (Bloom ON, 4 rules)
            KeyIdPattern.Parse($"{h0[12..]},{h1[12..]},{h2[12..]},{h3[12..]}"),
            // 4. Mixed pure-prefix + pure-suffix (Bloom OFF, HasZeroLow ON)
            KeyIdPattern.Parse($"{h0[..4]}************,************{h3[12..]}"),
            // 5. Disjoint low-half nibbles (CommonLowMask == 0, Bloom OFF, HasZeroLow OFF)
            KeyIdPattern.Parse($"********{h0.Substring(8, 3)}*****,*************{h2[13..]}"),
            // 6. 2-hex sliding across all 15 positions (HasZeroLow ON, dense matches)
            KeyIdPattern.Parse(h1.Substring(5, 2), matchAnywhere: true),
            // 7. Full 64-rule capacity stress test via direct multi-entry parse (16 inputs x 4 sliding = 64 rules!)
            KeyIdPattern.Parse(
                [h0[..13], h1[1..14], h2[2..15], h3[3..16],
                 "1000000000001", "1000000000002", "1000000000003", "1000000000004",
                 "1000000000005", "1000000000006", "1000000000007", "1000000000008",
                 "1000000000009", "100000000000A", "100000000000B", "100000000000C"],
                matchAnywhere: true)
        ];

        Assert.Equal(64, patterns[^1].EffectiveRuleCount);

        foreach (KeyIdPattern pattern in patterns)
        {
            SearchBatchResult res = device.ScanBatch(
                keys,
                first,
                count,
                pattern,
                capacity: 512,
                resultMode: SearchResultMode.EnumerateAll);

            Assert.True(res.ResultsComplete, $"{backendKind} incomplete for {pattern.Suffix}");
            Assert.True(res.HashRangeFullyProcessed, $"{backendKind} truncated range for {pattern.Suffix}");

            int totalExpected = 0;
            for (int lane = 0; lane < 4; lane++)
            {
                var expected = new List<uint>();
                for (uint i = 0; i < count; i++)
                {
                    uint ts = first + i;
                    if (pattern.Matches(OpenPgpV4Packet.ComputeKeyIdUInt64(keys[lane], ts)))
                    {
                        expected.Add(ts);
                    }
                }

                totalExpected += expected.Count;
                uint[] actual = res.Hits[lane].Order().ToArray();
                Assert.Equal(expected.ToArray(), actual);
            }

            Assert.True(totalExpected >= 1, $"Expected at least one planted hit for {pattern.Suffix}");

            // Also verify FindOne returns a valid matching hit without rescan errors
            SearchBatchResult one = device.ScanBatch(keys, first, count, pattern, capacity: 1, resultMode: SearchResultMode.FindOne);
            Assert.True(one.ResultsComplete);
            Assert.Equal(1, one.ReturnedHits);
            for (int lane = 0; lane < 4; lane++)
            {
                foreach (uint hitTs in one.Hits[lane])
                {
                    Assert.True(pattern.Matches(OpenPgpV4Packet.ComputeKeyIdUInt64(keys[lane], hitTs)));
                }
            }

            output.WriteLine($"{backendKind} ({info.Name}) verified {pattern.Suffix} ({pattern.EffectiveRuleCount} rules): {totalExpected} exact hits.");
        }
    }

    [Theory]
    [InlineData("Vulkan")]
    [InlineData("OpenCL")]
    public void ColdOrMultiRuleJitPreservesUnionMatchAcrossPriorHitAndLaterGatePassHighFail(string backendKind)
    {
        IGpuBackend backend = backendKind switch
        {
            "Vulkan" => new VulkanBackend(),
            "OpenCL" => new OpenClBackend(),
            _ => throw new ArgumentOutOfRangeException(nameof(backendKind))
        };

        GpuDeviceInfo info = backend.EnumerateHardwareGpus().First();
        using IGpuSearchDevice device = backend.CreateDevice(info);

        byte[][] keys = Enumerable.Range(0, 4)
            .Select(lane => Enumerable.Range(0, 32).Select(i => (byte)(0x55 + i + lane * 29)).ToArray())
            .ToArray();

        const uint first = 1_700_120_000u;
        const uint count = 4096u;
        const uint plantedTs = first + 512u;
        ulong planted = OpenPgpV4Packet.ComputeKeyIdUInt64(keys[1], plantedTs);
        string hex = planted.ToString("X16");
        uint h3WrongTop = ((uint)(planted >> 32) ^ 0xF0000000u);
        string wrongH3Str = h3WrongTop.ToString("X8");

        // Group order in JIT: fullLow first -> partialLow high PopCount -> partialLow low PopCount -> pureHigh.
        // Case A: fullLow hits exact target (true); later partialLow group passes H4 gate (4 low nibbles match)
        //         but fails H3 high check (different top nibble). Cold-OR must NOT overwrite true -> false.
        // Case B: Both fullLow and partialLow match the planted key simultaneously (no duplicate count).
        KeyIdPattern[] patterns =
        [
            KeyIdPattern.Parse($"{hex},{wrongH3Str[0]}*******{hex[8..12]}****"),
            KeyIdPattern.Parse($"{hex[8..]},{hex[..4]}****{hex[8..12]}****")
        ];

        foreach (KeyIdPattern pattern in patterns)
        {
            SearchBatchResult res = device.ScanBatch(keys, first, count, pattern, capacity: 256, resultMode: SearchResultMode.EnumerateAll);
            Assert.True(res.ResultsComplete);
            Assert.True(res.HashRangeFullyProcessed);

            for (int lane = 0; lane < 4; lane++)
            {
                var expected = new List<uint>();
                for (uint i = 0; i < count; i++)
                {
                    uint ts = first + i;
                    if (pattern.Matches(OpenPgpV4Packet.ComputeKeyIdUInt64(keys[lane], ts)))
                    {
                        expected.Add(ts);
                    }
                }

                Assert.Equal(expected.ToArray(), res.Hits[lane].Order().ToArray());
            }

            Assert.Contains(plantedTs, res.Hits[1]);
            output.WriteLine($"{backendKind} Cold-OR verified {pattern.CanonicalMask}");
        }
    }

    [Theory]
    [InlineData("Vulkan")]
    [InlineData("OpenCL")]
#if WINDOWS
    [InlineData("DirectCompute")]
#endif
    public void BackendMatchesCpuOracleOnExtendedSwarLutTwinAndPalindromePatterns(string backendKind)
    {
        IGpuBackend backend = backendKind switch
        {
            "Vulkan" => new VulkanBackend(),
            "OpenCL" => new OpenClBackend(),
#if WINDOWS
            "DirectCompute" => new DirectComputeBackend(),
#endif
            _ => throw new ArgumentOutOfRangeException(nameof(backendKind))
        };

        GpuDeviceInfo info = backend.EnumerateHardwareGpus().First();
        using IGpuSearchDevice device = backend.CreateDevice(info);

        byte[][] keys = Enumerable.Range(0, 4)
            .Select(lane => Enumerable.Range(0, 32).Select(i => (byte)(0x90 + i + lane * 19)).ToArray())
            .ToArray();

        const uint first = 1_700_200_000u;
        const uint count = 8192u;
        const uint plantedTs = first + 2026u;
        ulong planted = OpenPgpV4Packet.ComputeKeyIdUInt64(keys[0], plantedTs);
        string pHex = planted.ToString("X16");

        // Build custom character classes covering the planted key's characters to guarantee hits!
        string pos0Class = pHex[0] <= '9' ? "[0-9]" : "[A-F]";
        string pos15Class = $"[{pHex[15]}{((char)(pHex[15] == '0' ? '1' : '0'))}]";

        KeyIdPattern[] patterns =
        [
            KeyIdPattern.Parse("[0-9]{16}"),
            KeyIdPattern.Parse("[A-F]{16}"),
            KeyIdPattern.Parse($"{pHex[..4]}[0-9]{{4}}[A-F]{{4}}{pHex[12..]}"),
            KeyIdPattern.Parse($"{pos0Class}*{{14}}{pos15Class}"),
            KeyIdPattern.Parse($"[0123]{{4}}*{pHex[5..8]}********"),
            KeyIdPattern.Parse($"twin:{pHex[12..]}"),
            KeyIdPattern.Parse($"pal:{pHex[12..]}"),
            KeyIdPattern.Parse("twin:[0-9]{4}****"),
            KeyIdPattern.Parse($"[0-9]{{16}},twin:{pHex[12..]},{pHex[..4]}[A-F]{{4}}********")
        ];

        foreach (KeyIdPattern pattern in patterns)
        {
            SearchBatchResult res = device.ScanBatch(keys, first, count, pattern, capacity: 2048, resultMode: SearchResultMode.EnumerateAll);
            Assert.True(res.ResultsComplete, $"{backendKind} incomplete for {pattern.CanonicalMask}");
            Assert.True(res.HashRangeFullyProcessed, $"{backendKind} truncated for {pattern.CanonicalMask}");

            for (int lane = 0; lane < 4; lane++)
            {
                var expected = new List<uint>();
                for (uint i = 0; i < count; i++)
                {
                    uint ts = first + i;
                    if (pattern.Matches(OpenPgpV4Packet.ComputeKeyIdUInt64(keys[lane], ts)))
                    {
                        expected.Add(ts);
                    }
                }

                Assert.Equal(expected.ToArray(), res.Hits[lane].Order().ToArray());
            }

            output.WriteLine($"{backendKind} ({info.Name}) verified extended pattern {pattern.CanonicalMask}");
        }
    }
}
