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
    KeyIdRule[] Rules,
    int PureHighEnd = 0,
    int BroadEnd = 0,
    uint NarrowCommonLowMask = 0u,
    ushort PureHighNibble15Mask = 0,
    ushort BroadNibble7Mask = 0,
    bool HasExtendedPredicates = false)
{
    public const int MaxRules = KeyIdPattern.MaxExpandedRules; // 64
    public const int MaxExtendedRules = KeyIdPattern.MaxExtendedRules; // 16
    public const int BloomWordCount = 32; // 1024-bit Bloom filter (8 uvec4)
    public const int RuleTableHeaderUints = 4; // 1 uvec4: ruleCount, effectiveBloomLowMask, flags|pureHighNibMask, sliceBounds|broadNibMask
    public const int RuleTableUints = RuleTableHeaderUints + BloomWordCount + MaxRules * 4; // 292 uints = 73 uvec4 = 1,168 bytes
    public const int RuleTableVec4Count = RuleTableUints / 4; // 73
    public const uint BloomHashMul1 = 0x9E3779B1u;
    public const uint BloomHashMul2 = 0x85EBCA77u;
    public const uint FlagHasZeroLowMask = 1u;
    public const uint FlagUseBloom = 2u;
    public const uint FlagUseBroadNibbleMask = 4u;
    public const uint FlagUsePureHighNibbleMask = 8u;
    public const uint FlagExtendedRules = 16u;

    private const uint LowInitialWord = 0xC3D2E1F0u;
    private const uint HighInitialWord = 0x10325476u;

    internal uint HighTargetExactNoK3 => unchecked(
        BitOperations.RotateLeft(unchecked(HighTarget - HighInitialWord), 2)
        - Sha1ScheduleHelper.PhaseConstants[3]);

    internal bool IsMultiRule => RuleCount > 1;
    internal bool HasAnyZeroLowMask => (FilterFlags & FlagHasZeroLowMask) != 0u;
    internal bool UseBloom => (FilterFlags & FlagUseBloom) != 0u;
    internal bool UseBroadNibbleMask => (FilterFlags & FlagUseBroadNibbleMask) != 0u;
    internal bool UsePureHighNibbleMask => (FilterFlags & FlagUsePureHighNibbleMask) != 0u;

    internal static PatternPlan From(KeyIdPattern pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        IReadOnlyList<KeyIdRule> sourceRules = pattern.Rules;
        int ruleCount = sourceRules.Count;
        ArgumentOutOfRangeException.ThrowIfLessThan(ruleCount, 1);

        if (pattern.HasExtendedPredicates)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(ruleCount, MaxExtendedRules);
            var extRules = sourceRules.ToArray();
            foreach (KeyIdRule r in extRules)
            {
                ValidateExtendedRule(r);
            }

            KeyIdRule extLead = extRules[0];
            uint extLowNoK3 = unchecked(
                BitOperations.RotateLeft(unchecked(extLead.TargetLow - LowInitialWord), 2)
                - Sha1ScheduleHelper.PhaseConstants[3]);

            return new PatternPlan(
                LowMask: extLead.MaskLow,
                LowTarget: extLead.TargetLow,
                HighMask: extLead.MaskHigh,
                HighTarget: extLead.TargetHigh,
                LowTargetExactNoK3: extLowNoK3,
                RuleCount: ruleCount,
                CommonLowMask: 0u,
                FilterFlags: FlagExtendedRules,
                BloomWords: new uint[BloomWordCount],
                Rules: extRules,
                PureHighEnd: 0,
                BroadEnd: 0,
                NarrowCommonLowMask: 0u,
                HasExtendedPredicates: true);
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(ruleCount, MaxRules);

        if (ruleCount == 1)
        {
            KeyIdRule single = sourceRules[0];
            ValidateRule(single);
            bool zeroLow = single.MaskLow == 0u;
            int pureEnd = zeroLow ? 1 : 0;
            int brdEnd = zeroLow || BitOperations.PopCount(single.MaskLow) <= 8 ? 1 : 0;
            uint singleNoK3 = unchecked(
                BitOperations.RotateLeft(unchecked(single.TargetLow - LowInitialWord), 2)
                - Sha1ScheduleHelper.PhaseConstants[3]);

            return new PatternPlan(
                LowMask: single.MaskLow,
                LowTarget: single.TargetLow,
                HighMask: single.MaskHigh,
                HighTarget: single.TargetHigh,
                LowTargetExactNoK3: singleNoK3,
                RuleCount: 1,
                CommonLowMask: single.MaskLow,
                FilterFlags: zeroLow ? FlagHasZeroLowMask : 0u,
                BloomWords: new uint[BloomWordCount],
                Rules: [single],
                PureHighEnd: pureEnd,
                BroadEnd: brdEnd,
                NarrowCommonLowMask: brdEnd == 0 ? single.MaskLow : 0u);
        }

        // Partition multi-rule tables into 3 contiguous slices:
        //   Slice 0 [0 .. PureHighEnd):          MaskLow == 0 (pure prefix rules)
        //   Slice 1 [PureHighEnd .. BroadEnd):   0 < PopCount(MaskLow) <= 8 (1..2 hex nibbles in H4)
        //   Slice 2 [BroadEnd .. RuleCount):     PopCount(MaskLow) >= 12 (>=3 hex nibbles in H4, Bloom-eligible)
        var slice0 = new List<KeyIdRule>();
        var slice1 = new List<KeyIdRule>();
        var slice2 = new List<KeyIdRule>();
        uint commonLowMask = 0xFFFFFFFFu;

        for (int i = 0; i < ruleCount; i++)
        {
            KeyIdRule r = sourceRules[i];
            ValidateRule(r);
            commonLowMask &= r.MaskLow;

            if (r.MaskLow == 0u)
            {
                slice0.Add(r);
            }
            else if (BitOperations.PopCount(r.MaskLow) <= 8)
            {
                slice1.Add(r);
            }
            else
            {
                slice2.Add(r);
            }
        }

        var rules = new KeyIdRule[ruleCount];
        slice0.CopyTo(rules, 0);
        slice1.CopyTo(rules, slice0.Count);
        slice2.CopyTo(rules, slice0.Count + slice1.Count);

        int pureHighEnd = slice0.Count;
        int broadEnd = slice0.Count + slice1.Count;
        bool hasAnyZeroLow = pureHighEnd > 0;
        uint flags = hasAnyZeroLow ? FlagHasZeroLowMask : 0u;

        ushort pureHighNibMask = 0;
        if (slice0.Count > 0 && slice0.All(static r => (r.MaskHigh & 0xF0000000u) == 0xF0000000u))
        {
            flags |= FlagUsePureHighNibbleMask;
            foreach (KeyIdRule r in slice0)
            {
                pureHighNibMask |= (ushort)(1u << (int)(r.TargetHigh >> 28));
            }
        }

        ushort broadNibMask = 0;
        if (slice1.Count > 0 && slice1.All(static r => (r.MaskLow & 0xF0000000u) == 0xF0000000u))
        {
            flags |= FlagUseBroadNibbleMask;
            foreach (KeyIdRule r in slice1)
            {
                broadNibMask |= (ushort)(1u << (int)(r.TargetLow >> 28));
            }
        }

        uint narrowCommonLowMask = 0u;
        if (slice2.Count > 0)
        {
            narrowCommonLowMask = 0xFFFFFFFFu;
            foreach (KeyIdRule r in slice2)
            {
                narrowCommonLowMask &= r.MaskLow;
            }
        }

        uint[] bloom = new uint[BloomWordCount];
        if (slice2.Count >= 2 && narrowCommonLowMask != 0u)
        {
            flags |= FlagUseBloom;
            foreach (KeyIdRule r in slice2)
            {
                uint key = r.TargetLow & narrowCommonLowMask;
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
            Rules: rules,
            PureHighEnd: pureHighEnd,
            BroadEnd: broadEnd,
            NarrowCommonLowMask: narrowCommonLowMask,
            PureHighNibble15Mask: pureHighNibMask,
            BroadNibble7Mask: broadNibMask);
    }

    internal void WriteRuleTable(Span<uint> destination)
    {
        if (destination.Length < RuleTableUints)
        {
            throw new ArgumentException($"Rule table requires at least {RuleTableUints} uint32 words.", nameof(destination));
        }

        destination[..RuleTableUints].Clear();
        destination[0] = (uint)RuleCount;

        if (HasExtendedPredicates)
        {
            destination[1] = 0u;
            destination[2] = FlagExtendedRules;
            destination[3] = 0u;

            int rulesOffsetExt = RuleTableHeaderUints + BloomWordCount;
            for (int r = 0; r < RuleCount; r++)
            {
                KeyIdRule rule = Rules[r];
                destination[RuleTableHeaderUints + r] = rule.GetExtFlags();
                int idx = rulesOffsetExt + r * 16;
                destination[idx + 0] = rule.MaskLow;
                destination[idx + 1] = rule.TargetLow;
                destination[idx + 2] = rule.DecLowMask88;
                destination[idx + 3] = rule.AlphaLowMask88;
                destination[idx + 4] = rule.MaskHigh;
                destination[idx + 5] = rule.TargetHigh;
                destination[idx + 6] = rule.DecHighMask88;
                destination[idx + 7] = rule.AlphaHighMask88;
                rule.CopyPackedLutLowTo(destination.Slice(idx + 8, 4));
                rule.CopyPackedLutHighTo(destination.Slice(idx + 12, 4));
            }

            return;
        }

        destination[1] = UseBloom ? NarrowCommonLowMask : CommonLowMask;
        destination[2] = FilterFlags | ((uint)PureHighNibble15Mask << 16);
        destination[3] = (uint)PureHighEnd | ((uint)BroadEnd << 8) | ((uint)BroadNibble7Mask << 16);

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

    private static void ValidateExtendedRule(KeyIdRule rule)
    {
        if (rule.FixedHexLength < 0 || rule.FixedHexLength > KeyIdPattern.KeyIdHexLength ||
            BitOperations.PopCount(rule.Mask) != rule.FixedHexLength * 4 ||
            (rule.Target & ~rule.Mask) != 0)
        {
            throw new ArgumentException("Extended rule fixed mask is invalid.");
        }

        ReadOnlySpan<ushort> nibbles = rule.NibbleMasksSpan;
        bool hasConstraint = rule.StructureMode != KeyIdStructureMode.None;
        for (int i = 0; i < KeyIdPattern.KeyIdHexLength; i++)
        {
            if (nibbles[i] == 0)
            {
                throw new ArgumentException("Extended rule contains an empty nibble mask.");
            }
            if (nibbles[i] != 0xFFFF)
            {
                hasConstraint = true;
            }
        }

        if (!hasConstraint)
        {
            throw new ArgumentException("Extended rule must constrain at least one nibble or structure.");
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
