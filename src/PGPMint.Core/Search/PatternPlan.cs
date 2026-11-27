using System.Numerics;
using PGPMint.Core.Crypto;

namespace PGPMint.Core.Search;

internal readonly record struct PatternPlan(
    uint LowMask,
    uint LowTarget,
    uint HighMask,
    uint HighTarget,
    uint LowTargetExactNoK3,
    int RuleCount,
    uint CommonLowMask,
    uint FilterFlags,
    uint[] BloomWords,
    KeyIdRule[] Rules)
{
    public const int MaxRules = KeyIdPattern.MaxExpandedRules; // 64
    public const int BloomWordCount = 32; // 1024-bit Bloom filter (8 uvec4)
    public const int RuleTableHeaderUints = 4; // 1 uvec4: ruleCount, commonLowMask, filterFlags, reserved
    public const int RuleTableUints = RuleTableHeaderUints + BloomWordCount + MaxRules * 4; // 292 uints = 73 uvec4 = 1,168 bytes
    public const int RuleTableVec4Count = RuleTableUints / 4; // 73
    public const uint BloomHashMul1 = 0x9E3779B1u;
    public const uint BloomHashMul2 = 0x85EBCA77u;
    public const uint FlagHasZeroLowMask = 1u;
    public const uint FlagUseBloom = 2u;

    private const uint LowInitialWord = 0xC3D2E1F0u;

    internal bool IsMultiRule => RuleCount > 1;
    internal bool HasAnyZeroLowMask => (FilterFlags & FlagHasZeroLowMask) != 0u;
    internal bool UseBloom => (FilterFlags & FlagUseBloom) != 0u;

    internal static PatternPlan From(KeyIdPattern pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        IReadOnlyList<KeyIdRule> sourceRules = pattern.Rules;
        int ruleCount = sourceRules.Count;
        ArgumentOutOfRangeException.ThrowIfLessThan(ruleCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ruleCount, MaxRules);

        var rules = new KeyIdRule[ruleCount];
        uint commonLowMask = 0xFFFFFFFFu;
        bool hasAnyZeroLow = false;

        for (int i = 0; i < ruleCount; i++)
        {
            KeyIdRule r = sourceRules[i];
            ValidateRule(r);
            rules[i] = r;
            if (r.MaskLow == 0u)
            {
                hasAnyZeroLow = true;
            }
            commonLowMask &= r.MaskLow;
        }

        uint[] bloom = new uint[BloomWordCount];
        uint flags = hasAnyZeroLow ? FlagHasZeroLowMask : 0u;

        // Enable the 1024-bit Round-75 Bloom filter when all rules share at least 1 common nibble in H4.
        if (ruleCount > 1 && !hasAnyZeroLow && commonLowMask != 0u)
        {
            flags |= FlagUseBloom;
            for (int i = 0; i < ruleCount; i++)
            {
                uint key = rules[i].TargetLow & commonLowMask;
                uint h1 = (unchecked(key * BloomHashMul1) >> 22) & 1023u;
                uint h2 = (unchecked(key * BloomHashMul2) >> 22) & 1023u;
                bloom[h1 >> 5] |= 1u << (int)(h1 & 31u);
                bloom[h2 >> 5] |= 1u << (int)(h2 & 31u);
            }
        }

        KeyIdRule first = rules[0];
        uint exactLowTargetNoK3 = unchecked(
            BitOperations.RotateLeft(unchecked(first.TargetLow - LowInitialWord), 2)
            - Sha1ScheduleHelper.PhaseConstants[3]);

        return new PatternPlan(
            LowMask: first.MaskLow,
            LowTarget: first.TargetLow,
            HighMask: first.MaskHigh,
            HighTarget: first.TargetHigh,
            LowTargetExactNoK3: exactLowTargetNoK3,
            RuleCount: ruleCount,
            CommonLowMask: commonLowMask,
            FilterFlags: flags,
            BloomWords: bloom,
            Rules: rules);
    }

    internal void WriteRuleTable(Span<uint> destination)
    {
        if (destination.Length < RuleTableUints)
        {
            throw new ArgumentException($"Rule table requires at least {RuleTableUints} uint32 words.", nameof(destination));
        }

        destination[..RuleTableUints].Clear();
        destination[0] = (uint)RuleCount;
        destination[1] = CommonLowMask;
        destination[2] = FilterFlags;
        destination[3] = 0u;

        BloomWords.AsSpan().CopyTo(destination.Slice(RuleTableHeaderUints, BloomWordCount));

        int rulesOffset = RuleTableHeaderUints + BloomWordCount;
        for (int i = 0; i < RuleCount; i++)
        {
            KeyIdRule r = Rules[i];
            int idx = rulesOffset + i * 4;
            destination[idx] = r.MaskLow;
            destination[idx + 1] = r.TargetLow;
            destination[idx + 2] = r.MaskHigh;
            destination[idx + 3] = r.TargetHigh;
        }
    }

    private static void ValidateRule(KeyIdRule rule)
    {
        int length = rule.FixedHexLength;
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, KeyIdPattern.KeyIdHexLength);
        if (rule.Mask == 0 ||
            BitOperations.PopCount(rule.Mask) != length * 4 ||
            (rule.Target & ~rule.Mask) != 0)
        {
            throw new ArgumentException("Expected a canonical nibble-aligned hexadecimal mask and target.");
        }

        for (int nibble = 0; nibble < KeyIdPattern.KeyIdHexLength; nibble++)
        {
            ulong nibbleMask = (rule.Mask >> (nibble * 4)) & 0xFUL;
            if (nibbleMask != 0UL && nibbleMask != 0xFUL)
            {
                throw new ArgumentException("Mask bits must be nibble-aligned.");
            }
        }
    }
}
