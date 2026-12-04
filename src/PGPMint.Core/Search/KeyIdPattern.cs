using System.Numerics;
using System.Text;

namespace PGPMint.Core.Search;

public enum KeyIdValidationError
{
    None,
    Empty,
    InvalidCharacters,
    TooLong,
    TooManyRules,
    Unsatisfiable
}

public enum KeyIdStructureMode
{
    None = 0,
    Twin = 1,
    Palindrome = 2
}

public readonly record struct KeyIdRule
{
    private readonly ushort[]? _nibbleMasks; // 16 entries, left-to-right (pos 0 = H3>>28, pos 15 = H4&0xF)
    private readonly uint[]? _packedLutLow;  // 4 uints: lutLow[k] low16 = H4 nib 2k, high16 = H4 nib 2k+1
    private readonly uint[]? _packedLutHigh; // 4 uints: lutHigh[k] low16 = H3 nib 2k, high16 = H3 nib 2k+1

    public string CanonicalMask { get; init; }
    public int FixedHexLength { get; init; }
    public ulong Mask { get; init; }
    public ulong Target { get; init; }
    public KeyIdStructureMode StructureMode { get; }
    public uint DecLowMask88 { get; }
    public uint AlphaLowMask88 { get; }
    public uint DecHighMask88 { get; }
    public uint AlphaHighMask88 { get; }
    public bool HasCustomLutLow { get; }
    public bool HasCustomLutHigh { get; }

    public KeyIdRule(string CanonicalMask, int FixedHexLength, ulong Mask, ulong Target)
        : this(CanonicalMask, FixedHexLength, Mask, Target, KeyIdStructureMode.None, BuildMasksFromFixed(Mask, Target))
    {
    }

    internal KeyIdRule(
        string canonicalMask,
        int fixedHexLength,
        ulong mask,
        ulong target,
        KeyIdStructureMode structureMode,
        ushort[] nibbleMasks)
    {
        CanonicalMask = canonicalMask;
        FixedHexLength = fixedHexLength;
        Mask = mask;
        Target = target;
        StructureMode = structureMode;
        _nibbleMasks = nibbleMasks;

        ClassifyHalf(nibbleMasks, posStart: 8, structureMode != KeyIdStructureMode.None ? false : false,
            out uint decLow, out uint alphaLow, out bool hasLutLow, out uint[]? lutLow);
        DecLowMask88 = decLow;
        AlphaLowMask88 = alphaLow;
        HasCustomLutLow = hasLutLow;
        _packedLutLow = lutLow;

        if (structureMode == KeyIdStructureMode.None)
        {
            ClassifyHalf(nibbleMasks, posStart: 0, false,
                out uint decHigh, out uint alphaHigh, out bool hasLutHigh, out uint[]? lutHigh);
            DecHighMask88 = decHigh;
            AlphaHighMask88 = alphaHigh;
            HasCustomLutHigh = hasLutHigh;
            _packedLutHigh = lutHigh;
        }
        else
        {
            // Symmetric modes fold all pos 0..7 constraints into pos 8..15; H3 equality verifies them.
            DecHighMask88 = 0u;
            AlphaHighMask88 = 0u;
            HasCustomLutHigh = false;
            _packedLutHigh = null;
        }
    }

    public uint MaskLow => (uint)(Mask & 0xFFFFFFFFul);
    public uint TargetLow => (uint)(Target & 0xFFFFFFFFul);
    public uint MaskHigh => (uint)(Mask >> 32);
    public uint TargetHigh => (uint)(Target >> 32);

    public bool IsExtended =>
        StructureMode != KeyIdStructureMode.None ||
        DecLowMask88 != 0u || AlphaLowMask88 != 0u || HasCustomLutLow ||
        DecHighMask88 != 0u || AlphaHighMask88 != 0u || HasCustomLutHigh;

    public bool NeedsHighHalfCheck =>
        StructureMode != KeyIdStructureMode.None ||
        MaskHigh != 0u ||
        DecHighMask88 != 0u || AlphaHighMask88 != 0u || HasCustomLutHigh;

    internal ReadOnlySpan<ushort> NibbleMasksSpan => _nibbleMasks is { Length: 16 } ? _nibbleMasks : BuildMasksFromFixed(Mask, Target);

    internal void CopyPackedLutLowTo(Span<uint> dest)
    {
        if (_packedLutLow is { Length: 4 })
        {
            _packedLutLow.AsSpan().CopyTo(dest);
        }
        else
        {
            dest[..4].Fill(0xFFFFFFFFu);
        }
    }

    internal void CopyPackedLutHighTo(Span<uint> dest)
    {
        if (_packedLutHigh is { Length: 4 })
        {
            _packedLutHigh.AsSpan().CopyTo(dest);
        }
        else
        {
            dest[..4].Fill(0xFFFFFFFFu);
        }
    }

    internal uint GetExtFlags()
    {
        uint flags = (uint)StructureMode & 3u;
        if (MaskLow != 0u) flags |= 1u << 2;
        if (DecLowMask88 != 0u || AlphaLowMask88 != 0u) flags |= 1u << 3;
        if (HasCustomLutLow) flags |= 1u << 4;
        if (StructureMode == KeyIdStructureMode.None)
        {
            if (MaskHigh != 0u) flags |= 1u << 5;
            if (DecHighMask88 != 0u || AlphaHighMask88 != 0u) flags |= 1u << 6;
            if (HasCustomLutHigh) flags |= 1u << 7;
        }
        if (NeedsHighHalfCheck) flags |= 1u << 8;
        return flags;
    }

    public bool Matches(ulong keyId)
    {
        if ((keyId & Mask) != Target)
        {
            return false;
        }

        if (!IsExtended)
        {
            return true;
        }

        uint h4 = (uint)(keyId & 0xFFFFFFFFul);
        if (!MatchesSwarAndLut(h4, DecLowMask88, AlphaLowMask88, HasCustomLutLow, _packedLutLow))
        {
            return false;
        }

        uint h3 = (uint)(keyId >> 32);
        return StructureMode switch
        {
            KeyIdStructureMode.Twin => h3 == h4,
            KeyIdStructureMode.Palindrome => h3 == ReverseNibbles(h4),
            _ => MatchesSwarAndLut(h3, DecHighMask88, AlphaHighMask88, HasCustomLutHigh, _packedLutHigh)
        };
    }

    internal static uint ReverseNibbles(uint v)
    {
        uint bs = ((v & 0x000000FFu) << 24)
                | ((v & 0x0000FF00u) << 8)
                | ((v & 0x00FF0000u) >> 8)
                | ((v & 0xFF000000u) >> 24);
        return ((bs & 0x0F0F0F0Fu) << 4) | ((bs & 0xF0F0F0F0u) >> 4);
    }

    private static bool MatchesSwarAndLut(uint word, uint decMask88, uint alphaMask88, bool hasLut, uint[]? lut)
    {
        if ((decMask88 | alphaMask88) != 0u)
        {
            uint ge10 = word & ((word << 1) | (word << 2));
            if ((ge10 & decMask88) != 0u || (ge10 & alphaMask88) != alphaMask88)
            {
                return false;
            }
        }

        if (hasLut && lut is { Length: 4 })
        {
            for (int k = 0; k < 4; k++)
            {
                uint entry = lut[k];
                if (entry == 0xFFFFFFFFu)
                {
                    continue;
                }

                int nibEven = (int)((word >> (k * 8)) & 0xFu);
                if (((entry >> nibEven) & 1u) == 0u)
                {
                    return false;
                }

                int nibOdd = (int)((word >> (k * 8 + 4)) & 0xFu);
                if (((entry >> (16 + nibOdd)) & 1u) == 0u)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void ClassifyHalf(
        ushort[] masks,
        int posStart,
        bool unused,
        out uint decMask88,
        out uint alphaMask88,
        out bool hasCustomLut,
        out uint[]? packedLut)
    {
        _ = unused;
        decMask88 = 0u;
        alphaMask88 = 0u;
        hasCustomLut = false;
        uint[] lut = [0xFFFFFFFFu, 0xFFFFFFFFu, 0xFFFFFFFFu, 0xFFFFFFFFu];

        // pos = posStart .. posStart+7 (MSB->LSB), corresponding to 32-bit nibble nib = 7..0 (LSB->MSB)
        for (int offset = 0; offset < 8; offset++)
        {
            ushort allowed = masks[posStart + offset];
            int nib = 7 - offset;
            if (allowed == 0xFFFF || BitOperations.PopCount(allowed) == 1)
            {
                continue;
            }

            if (allowed == 0x03FF)
            {
                decMask88 |= 0x8u << (nib * 4);
            }
            else if (allowed == 0xFC00)
            {
                alphaMask88 |= 0x8u << (nib * 4);
            }
            else
            {
                hasCustomLut = true;
                int wordIdx = nib >> 1;
                if ((nib & 1) == 0)
                {
                    lut[wordIdx] = (lut[wordIdx] & 0xFFFF0000u) | allowed;
                }
                else
                {
                    lut[wordIdx] = (lut[wordIdx] & 0x0000FFFFu) | ((uint)allowed << 16);
                }
            }
        }

        packedLut = hasCustomLut ? lut : null;
    }

    private static ushort[] BuildMasksFromFixed(ulong mask, ulong target)
    {
        var arr = new ushort[16];
        for (int pos = 0; pos < 16; pos++)
        {
            int shift = (15 - pos) * 4;
            uint m = (uint)((mask >> shift) & 0xFUL);
            if (m == 0u)
            {
                arr[pos] = 0xFFFF;
            }
            else
            {
                int t = (int)((target >> shift) & 0xFUL);
                arr[pos] = (ushort)(1u << t);
            }
        }

        return arr;
    }

    internal bool Subsumes(KeyIdRule other)
    {
        if (!IsExtended && !other.IsExtended)
        {
            return (other.Mask & Mask) == Mask && (other.Target & Mask) == Target;
        }

        // If `this` requires a symmetry constraint, `other` must satisfy at least that same symmetry constraint
        // unless `other`'s nibble masks already force every position to a single value satisfying it.
        if (StructureMode == KeyIdStructureMode.Twin && other.StructureMode != KeyIdStructureMode.Twin)
        {
            ReadOnlySpan<ushort> om = other.NibbleMasksSpan;
            for (int i = 0; i < 8; i++)
            {
                if (BitOperations.PopCount(om[i]) != 1 || om[i] != om[i + 8])
                {
                    return false;
                }
            }
        }
        else if (StructureMode == KeyIdStructureMode.Palindrome && other.StructureMode != KeyIdStructureMode.Palindrome)
        {
            ReadOnlySpan<ushort> om = other.NibbleMasksSpan;
            for (int i = 0; i < 8; i++)
            {
                if (BitOperations.PopCount(om[i]) != 1 || om[i] != om[15 - i])
                {
                    return false;
                }
            }
        }

        ReadOnlySpan<ushort> a = NibbleMasksSpan;
        ReadOnlySpan<ushort> b = other.NibbleMasksSpan;
        for (int i = 0; i < 16; i++)
        {
            if ((b[i] & a[i]) != b[i])
            {
                return false;
            }
        }

        return true;
    }

    internal bool Intersects(KeyIdRule other)
    {
        if (!IsExtended && !other.IsExtended)
        {
            return ((Target ^ other.Target) & (Mask & other.Mask)) == 0UL;
        }

        ReadOnlySpan<ushort> a = NibbleMasksSpan;
        ReadOnlySpan<ushort> b = other.NibbleMasksSpan;
        uint structMask = ((StructureMode == KeyIdStructureMode.Twin || other.StructureMode == KeyIdStructureMode.Twin) ? 1u : 0u)
                        | ((StructureMode == KeyIdStructureMode.Palindrome || other.StructureMode == KeyIdStructureMode.Palindrome) ? 2u : 0u);

        return TryIntersectNibbleMasks(a, b, structMask, out _);
    }

    internal KeyIdRule Intersect(KeyIdRule other)
    {
        if (!IsExtended && !other.IsExtended)
        {
            ulong combinedMask = Mask | other.Mask;
            ulong combinedTarget = Target | other.Target;
            int fixedHex = BitOperations.PopCount(combinedMask) / 4;
            return new KeyIdRule(string.Empty, fixedHex, combinedMask, combinedTarget);
        }

        ReadOnlySpan<ushort> a = NibbleMasksSpan;
        ReadOnlySpan<ushort> b = other.NibbleMasksSpan;
        var merged = new ushort[16];
        for (int i = 0; i < 16; i++)
        {
            merged[i] = (ushort)(a[i] & b[i]);
        }

        KeyIdStructureMode mode = StructureMode != KeyIdStructureMode.None ? StructureMode : other.StructureMode;
        if (StructureMode == KeyIdStructureMode.Twin && other.StructureMode == KeyIdStructureMode.Palindrome ||
            StructureMode == KeyIdStructureMode.Palindrome && other.StructureMode == KeyIdStructureMode.Twin)
        {
            FoldMasksForMode(merged, 3u);
        }
        else if (mode != KeyIdStructureMode.None)
        {
            FoldMasksForMode(merged, mode == KeyIdStructureMode.Twin ? 1u : 2u);
        }

        BuildFixedFromMasks(merged, out ulong mask, out ulong target, out int fixedCount);
        return new KeyIdRule(string.Empty, fixedCount, mask, target, mode, merged);
    }

    internal static bool FoldMasksForMode(Span<ushort> masks, uint structMask)
    {
        if (structMask == 1u)
        {
            for (int i = 0; i < 8; i++)
            {
                ushort combined = (ushort)(masks[i] & masks[i + 8]);
                if (combined == 0) return false;
                masks[i] = combined;
                masks[i + 8] = combined;
            }
        }
        else if (structMask == 2u)
        {
            for (int i = 0; i < 8; i++)
            {
                ushort combined = (ushort)(masks[i] & masks[15 - i]);
                if (combined == 0) return false;
                masks[i] = combined;
                masks[15 - i] = combined;
            }
        }
        else if (structMask == 3u)
        {
            for (int i = 0; i < 4; i++)
            {
                ushort combined = (ushort)(masks[i] & masks[7 - i] & masks[8 + i] & masks[15 - i]);
                if (combined == 0) return false;
                masks[i] = combined;
                masks[7 - i] = combined;
                masks[8 + i] = combined;
                masks[15 - i] = combined;
            }
        }

        return true;
    }

    internal static bool TryIntersectNibbleMasks(ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b, uint structMask, out ushort[] merged)
    {
        merged = new ushort[16];
        for (int i = 0; i < 16; i++)
        {
            merged[i] = (ushort)(a[i] & b[i]);
            if (merged[i] == 0) return false;
        }

        return FoldMasksForMode(merged, structMask);
    }

    internal static void BuildFixedFromMasks(ReadOnlySpan<ushort> masks, out ulong mask, out ulong target, out int fixedCount)
    {
        mask = 0UL;
        target = 0UL;
        fixedCount = 0;
        for (int pos = 0; pos < 16; pos++)
        {
            mask <<= 4;
            target <<= 4;
            ushort m = masks[pos];
            if (BitOperations.PopCount(m) == 1)
            {
                uint nibbleVal = (uint)BitOperations.TrailingZeroCount(m);
                mask |= 0xFUL;
                target |= nibbleVal;
                fixedCount++;
            }
        }
    }

    public bool Equals(KeyIdRule other) =>
        string.Equals(CanonicalMask, other.CanonicalMask, StringComparison.Ordinal) &&
        FixedHexLength == other.FixedHexLength &&
        Mask == other.Mask &&
        Target == other.Target &&
        StructureMode == other.StructureMode &&
        NibbleMasksSpan.SequenceEqual(other.NibbleMasksSpan);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(CanonicalMask, StringComparer.Ordinal);
        hc.Add(FixedHexLength);
        hc.Add(Mask);
        hc.Add(Target);
        hc.Add(StructureMode);
        ReadOnlySpan<ushort> nm = NibbleMasksSpan;
        for (int i = 0; i < nm.Length; i++)
        {
            hc.Add(nm[i]);
        }
        return hc.ToHashCode();
    }
}

public sealed record KeyIdPattern(
    string Suffix,
    string CanonicalMask,
    string FormattedDisplay,
    int FixedHexLength,
    ulong Mask,
    ulong Target)
{
    public const int KeyIdHexLength = 16;
    public const int MaxInputEntries = 16;
    public const int MaxExpandedRules = 64;
    public const int MaxExtendedRules = 16;

    private readonly KeyIdRule[]? _rules;
    private readonly string[]? _sourceInputs;
    private readonly double? _cachedHitProbability;

    public bool MatchAnywhereInKeyId { get; init; }
    public KeyIdStructureMode PrimaryStructureMode { get; init; }

    public IReadOnlyList<KeyIdRule> Rules =>
        _rules is { Length: > 0 }
            ? _rules
            : [new KeyIdRule(CanonicalMask, FixedHexLength, Mask, Target)];

    public IReadOnlyList<string> SourceInputs =>
        _sourceInputs is { Length: > 0 }
            ? _sourceInputs
            : [Suffix];

    public bool IsMultiRule => _rules is { Length: > 1 };
    public bool HasExtendedPredicates => Rules.Any(static r => r.IsExtended);
    public int EffectiveRuleCount => _rules is { Length: > 1 } ? _rules.Length : 1;
    public int MinFixedHexLength => _rules is { Length: > 1 } ? _rules.Min(r => r.FixedHexLength) : FixedHexLength;

    public uint MaskLow => (uint)(Mask & 0xFFFFFFFFul);
    public uint TargetLow => (uint)(Target & 0xFFFFFFFFul);
    public uint MaskHigh => (uint)(Mask >> 32);
    public uint TargetHigh => (uint)(Target >> 32);

    public double HitProbabilityPerCandidate =>
        _cachedHitProbability ?? ComputeUnionHitProbability(Rules);

    public string FullSummaryDisplay
    {
        get
        {
            string joined = string.Join(", ", SourceInputs);
            if (MatchAnywhereInKeyId)
            {
                return $"~{joined} ({EffectiveRuleCount}x)";
            }

            return SourceInputs.Count > 1
                ? $"{joined} ({EffectiveRuleCount})"
                : FormattedDisplay;
        }
    }

    private KeyIdPattern(
        string suffix,
        string canonicalMask,
        string formattedDisplay,
        int fixedHexLength,
        ulong mask,
        ulong target,
        KeyIdRule[]? rules,
        string[] sourceInputs,
        bool matchAnywhere,
        KeyIdStructureMode primaryStructureMode,
        double hitProbability)
        : this(suffix, canonicalMask, formattedDisplay, fixedHexLength, mask, target)
    {
        _rules = rules;
        _sourceInputs = sourceInputs;
        MatchAnywhereInKeyId = matchAnywhere;
        PrimaryStructureMode = primaryStructureMode;
        _cachedHitProbability = hitProbability;
    }

    public bool Equals(KeyIdPattern? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return string.Equals(CanonicalMask, other.CanonicalMask, StringComparison.Ordinal) &&
               string.Equals(Suffix, other.Suffix, StringComparison.Ordinal) &&
               string.Equals(FormattedDisplay, other.FormattedDisplay, StringComparison.Ordinal) &&
               FixedHexLength == other.FixedHexLength &&
               Mask == other.Mask &&
               Target == other.Target &&
               MatchAnywhereInKeyId == other.MatchAnywhereInKeyId &&
               PrimaryStructureMode == other.PrimaryStructureMode;
    }

    public override int GetHashCode() =>
        HashCode.Combine(CanonicalMask, Suffix, FixedHexLength, Mask, Target, MatchAnywhereInKeyId, PrimaryStructureMode);

    public bool Matches(ulong keyId)
    {
        if (_rules is { Length: > 0 } rules)
        {
            for (int i = 0; i < rules.Length; i++)
            {
                if (rules[i].Matches(keyId))
                {
                    return true;
                }
            }

            return false;
        }

        return (keyId & Mask) == Target;
    }

    public KeyIdRule? FindMatchingRule(ulong keyId)
    {
        if (_rules is { Length: > 0 } rules)
        {
            for (int i = 0; i < rules.Length; i++)
            {
                if (rules[i].Matches(keyId))
                {
                    return rules[i];
                }
            }

            return null;
        }

        return (keyId & Mask) == Target
            ? new KeyIdRule(CanonicalMask, FixedHexLength, Mask, Target)
            : null;
    }

    public bool MatchesKeyIdHex(string? keyIdHex)
    {
        if (string.IsNullOrWhiteSpace(keyIdHex))
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = keyIdHex.AsSpan().Trim();
        if (trimmed.Length != KeyIdHexLength)
        {
            return false;
        }

        return ulong.TryParse(
            trimmed,
            System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture,
            out ulong keyIdValue) && Matches(keyIdValue);
    }

    public double ComputeCumulativeProbability(ulong checkedCandidates)
    {
        if (checkedCandidates == 0)
        {
            return 0.0;
        }

        double q = Math.Clamp(HitProbabilityPerCandidate, 0.0, 1.0);
        if (q <= 0.0) return 0.0;
        if (q >= 1.0) return 1.0;

        double log1mQ = Log1p(-q);
        double exponent = checkedCandidates * log1mQ;
        return Math.Clamp(-Expm1(exponent), 0.0, 1.0);
    }

    public TimeSpan? EstimateMeanWait(double hashesPerSecond)
    {
        if (hashesPerSecond <= 0.0 || double.IsNaN(hashesPerSecond) || double.IsInfinity(hashesPerSecond))
        {
            return null;
        }

        double q = HitProbabilityPerCandidate;
        if (q <= 0.0 || double.IsNaN(q))
        {
            return TimeSpan.MaxValue;
        }

        return SecondsToSafeTimeSpan(1.0 / (q * hashesPerSecond));
    }

    public double ComputeRequiredCandidatesForProbability(double targetProbability)
    {
        if (double.IsNaN(targetProbability) || targetProbability <= 0.0)
        {
            return 0.0;
        }

        if (targetProbability >= 1.0)
        {
            return double.PositiveInfinity;
        }

        double q = HitProbabilityPerCandidate;
        if (q <= 0.0 || double.IsNaN(q))
        {
            return double.PositiveInfinity;
        }

        if (q >= 1.0)
        {
            return 1.0;
        }

        double log1mQ = Log1p(-q);
        if (log1mQ >= 0.0 || double.IsNaN(log1mQ))
        {
            return double.PositiveInfinity;
        }

        double required = Math.Log(1.0 - targetProbability) / log1mQ;
        return double.IsNaN(required) ? double.PositiveInfinity : Math.Max(0.0, required);
    }

    public TimeSpan? EstimateQuantileWait(double targetProbability, double hashesPerSecond)
    {
        if (hashesPerSecond <= 0.0 || double.IsNaN(hashesPerSecond) || double.IsInfinity(hashesPerSecond))
        {
            return null;
        }

        double required = ComputeRequiredCandidatesForProbability(targetProbability);
        return SecondsToSafeTimeSpan(required / hashesPerSecond);
    }

    public (double? MilestoneProbability, double RemainingCandidates) ComputeNextMilestoneRemaining(ulong checkedCandidates)
    {
        double checkedDouble = checkedCandidates;
        foreach (double milestone in SearchTimePrediction.Milestones)
        {
            double required = ComputeRequiredCandidatesForProbability(milestone);
            if (double.IsPositiveInfinity(required))
            {
                return (milestone, double.PositiveInfinity);
            }

            if (required > checkedDouble)
            {
                return (milestone, required - checkedDouble);
            }
        }

        return (null, 0.0);
    }

    public SearchTimePrediction? EstimateTimePrediction(ulong checkedCandidates, double effectiveHashesPerSecond)
    {
        if (effectiveHashesPerSecond <= 0.0 || double.IsNaN(effectiveHashesPerSecond) || double.IsInfinity(effectiveHashesPerSecond))
        {
            return null;
        }

        TimeSpan? meanWait = EstimateMeanWait(effectiveHashesPerSecond);
        TimeSpan? medianWait = EstimateQuantileWait(0.50, effectiveHashesPerSecond);
        TimeSpan? p90Wait = EstimateQuantileWait(0.90, effectiveHashesPerSecond);
        TimeSpan? p99Wait = EstimateQuantileWait(0.99, effectiveHashesPerSecond);

        (double? nextMilestone, double remainingCandidates) = ComputeNextMilestoneRemaining(checkedCandidates);
        TimeSpan? remainingToMilestone = nextMilestone.HasValue
            ? SecondsToSafeTimeSpan(remainingCandidates / effectiveHashesPerSecond)
            : null;
        TimeSpan? displayWait = remainingToMilestone ?? meanWait;

        return new SearchTimePrediction(
            EffectiveHps: effectiveHashesPerSecond,
            NextMilestoneProbability: nextMilestone,
            RemainingToMilestone: remainingToMilestone,
            DisplayWait: displayWait,
            MedianWait: medianWait,
            MeanWait: meanWait,
            P90Wait: p90Wait,
            P99Wait: p99Wait);
    }

    private static TimeSpan SecondsToSafeTimeSpan(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return TimeSpan.MaxValue;
        }

        if (seconds <= 0.0)
        {
            return TimeSpan.Zero;
        }

        double maxSeconds = TimeSpan.MaxValue.TotalSeconds - 1.0;
        return seconds >= maxSeconds ? TimeSpan.MaxValue : TimeSpan.FromSeconds(seconds);
    }

    public static KeyIdPattern Parse(string input) => Parse(input, matchAnywhere: false, KeyIdStructureMode.None);

    public static KeyIdPattern Parse(string input, bool matchAnywhere) =>
        Parse(input, matchAnywhere, KeyIdStructureMode.None);

    public static KeyIdPattern Parse(string input, bool matchAnywhere, KeyIdStructureMode structureMode)
    {
        if (!TryParse(input, matchAnywhere, structureMode, out KeyIdPattern? pattern, out KeyIdValidationError error))
        {
            throw new ArgumentException($"Invalid Key ID pattern ({error}).", nameof(input));
        }

        return pattern!;
    }

    public static KeyIdPattern Parse(IReadOnlyList<string> inputs, bool matchAnywhere = false) =>
        Parse(inputs, matchAnywhere, KeyIdStructureMode.None);

    public static KeyIdPattern Parse(IReadOnlyList<string> inputs, bool matchAnywhere, KeyIdStructureMode structureMode)
    {
        if (!TryParse(inputs, matchAnywhere, structureMode, out KeyIdPattern? pattern, out KeyIdValidationError error))
        {
            throw new ArgumentException($"Invalid Key ID pattern ({error}).", nameof(inputs));
        }

        return pattern!;
    }

    public static string SerializeInputs(IReadOnlyList<string> entries, bool matchAnywhere) =>
        SerializeInputs(entries, matchAnywhere, KeyIdStructureMode.None);

    public static string SerializeInputs(IReadOnlyList<string> entries, bool matchAnywhere, KeyIdStructureMode defaultStructureMode)
    {
        var nonEmpty = new List<string>(entries.Count);
        foreach (string entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            string trimmed = entry.Trim();
            if (trimmed.StartsWith('~'))
            {
                trimmed = trimmed[1..].Trim();
            }

            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            if (defaultStructureMode != KeyIdStructureMode.None &&
                !TryExtractInlineStructurePrefix(trimmed, out _, out _))
            {
                string prefix = defaultStructureMode == KeyIdStructureMode.Twin ? "twin:" : "pal:";
                trimmed = prefix + trimmed;
            }

            nonEmpty.Add(trimmed);
        }

        if (nonEmpty.Count == 0 && defaultStructureMode != KeyIdStructureMode.None)
        {
            nonEmpty.Add(defaultStructureMode == KeyIdStructureMode.Twin ? "twin" : "pal");
        }

        string joined = string.Join(",", nonEmpty);
        if (string.IsNullOrEmpty(joined))
        {
            return string.Empty;
        }

        return matchAnywhere ? "~" + joined : joined;
    }

    public static (string[] Entries, bool MatchAnywhere) SplitSerializedInput(string? raw)
    {
        (string[] entries, bool matchAnywhere, KeyIdStructureMode _) = SplitSerializedInputWithStructure(raw);
        return (entries, matchAnywhere);
    }

    public static (string[] Entries, bool MatchAnywhere, KeyIdStructureMode StructureMode) SplitSerializedInputWithStructure(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ([string.Empty], false, KeyIdStructureMode.None);
        }

        string trimmed = raw.Trim();
        bool matchAnywhere = false;
        if (trimmed.StartsWith('~'))
        {
            matchAnywhere = true;
            trimmed = trimmed[1..].Trim();
        }

        string[] parts = trimmed.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return ([string.Empty], matchAnywhere, KeyIdStructureMode.None);
        }

        var modes = new KeyIdStructureMode[parts.Length];
        var stripped = new string[parts.Length];
        int validCount = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            if (p.StartsWith('~'))
            {
                matchAnywhere = true;
                p = p[1..].Trim();
            }

            if (string.IsNullOrEmpty(p))
            {
                continue;
            }

            if (TryExtractInlineStructurePrefix(p, out KeyIdStructureMode entryMode, out string body))
            {
                modes[validCount] = entryMode;
                stripped[validCount] = string.IsNullOrEmpty(body) ? "*" : body;
            }
            else
            {
                modes[validCount] = KeyIdStructureMode.None;
                stripped[validCount] = p;
            }

            validCount++;
        }

        if (validCount == 0)
        {
            return ([string.Empty], matchAnywhere, KeyIdStructureMode.None);
        }

        KeyIdStructureMode commonMode = modes[0];
        if (commonMode != KeyIdStructureMode.None)
        {
            for (int i = 1; i < validCount; i++)
            {
                if (modes[i] != commonMode)
                {
                    commonMode = KeyIdStructureMode.None;
                    break;
                }
            }
        }

        if (commonMode != KeyIdStructureMode.None)
        {
            return (stripped[..validCount], matchAnywhere, commonMode);
        }

        string[] unstripped = parts
            .Select(p => p.StartsWith('~') ? p[1..].Trim() : p)
            .Where(p => !string.IsNullOrEmpty(p))
            .ToArray();
        return (unstripped.Length > 0 ? unstripped : [string.Empty], matchAnywhere, KeyIdStructureMode.None);
    }

    public static bool TryParse(string? input, out KeyIdPattern? pattern, out KeyIdValidationError error) =>
        TryParse(input, matchAnywhere: false, KeyIdStructureMode.None, out pattern, out error);

    public static bool TryParse(string? input, bool matchAnywhere, out KeyIdPattern? pattern, out KeyIdValidationError error) =>
        TryParse(input, matchAnywhere, KeyIdStructureMode.None, out pattern, out error);

    public static bool TryParse(
        string? input,
        bool matchAnywhere,
        KeyIdStructureMode structureMode,
        out KeyIdPattern? pattern,
        out KeyIdValidationError error)
    {
        pattern = null;

        if (string.IsNullOrWhiteSpace(input))
        {
            if (structureMode == KeyIdStructureMode.None)
            {
                error = KeyIdValidationError.Empty;
                return false;
            }

            return TryParseEntries(["*"], matchAnywhere, structureMode, out pattern, out error);
        }

        string trimmed = input.Trim();
        bool effectiveAnywhere = matchAnywhere;
        if (trimmed.StartsWith('~'))
        {
            effectiveAnywhere = true;
            trimmed = trimmed[1..].Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                error = KeyIdValidationError.Empty;
                return false;
            }
        }

        string[] rawParts = trimmed.Split([',', ';', '\r', '\n']);
        if (rawParts.Length == 1)
        {
            return TryParseEntries(rawParts, effectiveAnywhere, structureMode, out pattern, out error);
        }

        var parts = new List<string>(rawParts.Length);
        foreach (string part in rawParts)
        {
            string p = part.Trim();
            if (p.Length == 0)
            {
                continue;
            }

            if (p.StartsWith('~'))
            {
                effectiveAnywhere = true;
                p = p[1..].Trim();
            }

            if (p.Length > 0)
            {
                parts.Add(p);
            }
        }

        if (parts.Count == 0)
        {
            error = KeyIdValidationError.Empty;
            return false;
        }

        return TryParseEntries(parts, effectiveAnywhere, structureMode, out pattern, out error);
    }

    public static bool TryParse(IReadOnlyList<string>? inputs, bool matchAnywhere, out KeyIdPattern? pattern, out KeyIdValidationError error) =>
        TryParse(inputs, matchAnywhere, KeyIdStructureMode.None, out pattern, out error);

    public static bool TryParse(
        IReadOnlyList<string>? inputs,
        bool matchAnywhere,
        KeyIdStructureMode structureMode,
        out KeyIdPattern? pattern,
        out KeyIdValidationError error)
    {
        pattern = null;
        if (inputs is null || inputs.Count == 0)
        {
            if (structureMode == KeyIdStructureMode.None)
            {
                error = KeyIdValidationError.Empty;
                return false;
            }

            return TryParseEntries(["*"], matchAnywhere, structureMode, out pattern, out error);
        }

        var nonEmpty = new List<string>(inputs.Count);
        bool effectiveAnywhere = matchAnywhere;
        foreach (string raw in inputs)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string part = raw.Trim();
            if (part.StartsWith('~'))
            {
                effectiveAnywhere = true;
                part = part[1..].Trim();
            }

            string[] split = part.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string sub in split)
            {
                string cleanedSub = sub.StartsWith('~') ? sub[1..].Trim() : sub;
                if (sub.StartsWith('~'))
                {
                    effectiveAnywhere = true;
                }

                if (!string.IsNullOrEmpty(cleanedSub))
                {
                    nonEmpty.Add(cleanedSub);
                }
            }
        }

        if (nonEmpty.Count == 0)
        {
            if (structureMode == KeyIdStructureMode.None)
            {
                error = KeyIdValidationError.Empty;
                return false;
            }

            return TryParseEntries(["*"], matchAnywhere, structureMode, out pattern, out error);
        }

        return TryParseEntries(nonEmpty, effectiveAnywhere, structureMode, out pattern, out error);
    }

    private static bool TryExtractInlineStructurePrefix(string raw, out KeyIdStructureMode mode, out string body)
    {
        string t = raw.Trim();
        if (t.Equals("twin", StringComparison.OrdinalIgnoreCase))
        {
            mode = KeyIdStructureMode.Twin;
            body = string.Empty;
            return true;
        }

        if (t.Equals("pal", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("palindrome", StringComparison.OrdinalIgnoreCase))
        {
            mode = KeyIdStructureMode.Palindrome;
            body = string.Empty;
            return true;
        }

        if (t.StartsWith("twin:", StringComparison.OrdinalIgnoreCase))
        {
            mode = KeyIdStructureMode.Twin;
            body = t[5..].Trim();
            return true;
        }

        if (t.StartsWith("palindrome:", StringComparison.OrdinalIgnoreCase))
        {
            mode = KeyIdStructureMode.Palindrome;
            body = t[11..].Trim();
            return true;
        }

        if (t.StartsWith("pal:", StringComparison.OrdinalIgnoreCase))
        {
            mode = KeyIdStructureMode.Palindrome;
            body = t[4..].Trim();
            return true;
        }

        mode = KeyIdStructureMode.None;
        body = t;
        return false;
    }

    private static bool TryParseEntries(
        IReadOnlyList<string> rawEntries,
        bool matchAnywhere,
        KeyIdStructureMode defaultStructureMode,
        out KeyIdPattern? pattern,
        out KeyIdValidationError error)
    {
        pattern = null;

        if (rawEntries.Count == 0)
        {
            error = KeyIdValidationError.Empty;
            return false;
        }

        if (rawEntries.Count > MaxInputEntries)
        {
            error = KeyIdValidationError.TooManyRules;
            return false;
        }

        var normalizedInputs = new List<string>(rawEntries.Count);
        var expandedRules = new List<KeyIdRule>(rawEntries.Count * (matchAnywhere ? 8 : 1));
        bool sawInvalid = false;

        foreach (string raw in rawEntries)
        {
            bool hasPrefix = TryExtractInlineStructurePrefix(raw, out KeyIdStructureMode entryMode, out string body);
            KeyIdStructureMode effectiveMode = hasPrefix ? entryMode : defaultStructureMode;
            string effectiveBody = hasPrefix && string.IsNullOrEmpty(body) ? "****************" : body;

            if (!TryTokenizeEntry(effectiveBody, out ushort[] tokens, out KeyIdValidationError tokenError))
            {
                error = tokenError;
                return false;
            }

            if (matchAnywhere)
            {
                int firstNonWild = 0;
                while (firstNonWild < tokens.Length && tokens[firstNonWild] == 0xFFFF) firstNonWild++;
                int lastNonWild = tokens.Length - 1;
                while (lastNonWild >= firstNonWild && tokens[lastNonWild] == 0xFFFF) lastNonWild--;

                if (firstNonWild > lastNonWild)
                {
                    if (effectiveMode == KeyIdStructureMode.None)
                    {
                        error = KeyIdValidationError.InvalidCharacters;
                        return false;
                    }

                    // Sliding an unconstrained symmetric rule (`~twin` / `~pal`) reduces to the 16-hex symmetric rule.
                    ushort[] full = Enumerable.Repeat((ushort)0xFFFF, KeyIdHexLength).ToArray();
                    if (TryCompileRuleFromTokens(full, effectiveMode, out KeyIdRule symOnly))
                    {
                        normalizedInputs.Add(effectiveMode != KeyIdStructureMode.None
                            ? (effectiveMode == KeyIdStructureMode.Twin ? "twin" : "pal")
                            : "*");
                        expandedRules.Add(symOnly);
                        continue;
                    }

                    error = KeyIdValidationError.Unsatisfiable;
                    return false;
                }

                ushort[] core = tokens[firstNonWild..(lastNonWild + 1)];
                string coreDisplay = FormatTokensString(core);
                normalizedInputs.Add(effectiveMode != KeyIdStructureMode.None
                    ? FormatPrefixedEntry(effectiveMode, coreDisplay)
                    : coreDisplay);

                int positions = KeyIdHexLength - core.Length + 1;
                bool anyValidOffset = false;
                for (int offset = 0; offset < positions; offset++)
                {
                    var full = new ushort[KeyIdHexLength];
                    Array.Fill(full, (ushort)0xFFFF);
                    Array.Copy(core, 0, full, offset, core.Length);
                    if (TryCompileRuleFromTokens(full, effectiveMode, out KeyIdRule rule))
                    {
                        expandedRules.Add(rule);
                        anyValidOffset = true;
                    }
                }

                if (!anyValidOffset)
                {
                    error = KeyIdValidationError.Unsatisfiable;
                    return false;
                }
            }
            else
            {
                var full = new ushort[KeyIdHexLength];
                Array.Fill(full, (ushort)0xFFFF);
                int pad = KeyIdHexLength - tokens.Length;
                Array.Copy(tokens, 0, full, pad, tokens.Length);

                bool allWild = full.All(static t => t == 0xFFFF);
                if (allWild && effectiveMode == KeyIdStructureMode.None)
                {
                    sawInvalid = true;
                    error = KeyIdValidationError.InvalidCharacters;
                    return false;
                }

                if (!TryCompileRuleFromTokens(full, effectiveMode, out KeyIdRule rule))
                {
                    error = KeyIdValidationError.Unsatisfiable;
                    return false;
                }

                string entryNorm = effectiveMode == KeyIdStructureMode.None && !rule.IsExtended
                    ? rule.CanonicalMask.TrimStart('*')
                    : FormatTokensString(tokens);
                normalizedInputs.Add(effectiveMode != KeyIdStructureMode.None
                    ? FormatPrefixedEntry(effectiveMode, allWild ? string.Empty : entryNorm)
                    : entryNorm);
                expandedRules.Add(rule);
            }
        }

        _ = sawInvalid;
        KeyIdRule[] reduced = DeduplicateAndReduce(expandedRules);
        if (reduced.Length == 0)
        {
            error = KeyIdValidationError.Unsatisfiable;
            return false;
        }

        bool anyExtended = reduced.Any(static r => r.IsExtended);
        int ruleLimit = anyExtended ? MaxExtendedRules : MaxExpandedRules;
        if (reduced.Length > ruleLimit)
        {
            error = KeyIdValidationError.TooManyRules;
            return false;
        }

        string[] uniqueSources = normalizedInputs.Distinct(StringComparer.Ordinal).ToArray();
        KeyIdStructureMode primaryMode = ComputePrimaryStructureMode(reduced);

        if (reduced.Length == 1 && !matchAnywhere && uniqueSources.Length == 1 && !reduced[0].IsExtended)
        {
            KeyIdRule only = reduced[0];
            string suffix = only.CanonicalMask.TrimStart('*');
            string formatted = Format16Spaced(only.CanonicalMask);
            pattern = new KeyIdPattern(
                suffix,
                only.CanonicalMask,
                formatted,
                only.FixedHexLength,
                only.Mask,
                only.Target,
                rules: null,
                sourceInputs: [suffix],
                matchAnywhere: false,
                primaryStructureMode: KeyIdStructureMode.None,
                hitProbability: Math.Pow(16.0, -only.FixedHexLength));
            error = KeyIdValidationError.None;
            return true;
        }

        string combinedCanonical = reduced.Length == 1
            ? reduced[0].CanonicalMask
            : string.Join(",", reduced.Select(r => r.CanonicalMask));

        string serializedInput = SerializeInputs(uniqueSources, matchAnywhere, KeyIdStructureMode.None);
        KeyIdRule lead = reduced[0];
        int minFixed = reduced.Min(r => r.FixedHexLength);
        string display = BuildFormattedDisplay(uniqueSources, reduced, matchAnywhere);
        double unionProb = ComputeUnionHitProbability(reduced);

        pattern = new KeyIdPattern(
            serializedInput,
            combinedCanonical,
            display,
            reduced.Length == 1 ? lead.FixedHexLength : minFixed,
            lead.Mask,
            lead.Target,
            rules: reduced.Length > 1 || anyExtended ? reduced : null,
            sourceInputs: uniqueSources,
            matchAnywhere: matchAnywhere,
            primaryStructureMode: primaryMode,
            hitProbability: unionProb);
        error = KeyIdValidationError.None;
        return true;
    }

    private static KeyIdStructureMode ComputePrimaryStructureMode(KeyIdRule[] reduced)
    {
        KeyIdStructureMode mode = reduced[0].StructureMode;
        for (int i = 1; i < reduced.Length; i++)
        {
            if (reduced[i].StructureMode != mode)
            {
                return KeyIdStructureMode.None;
            }
        }

        return mode;
    }

    private static string FormatPrefixedEntry(KeyIdStructureMode mode, string body) => mode switch
    {
        KeyIdStructureMode.Twin => string.IsNullOrEmpty(body) ? "twin" : $"twin:{body}",
        KeyIdStructureMode.Palindrome => string.IsNullOrEmpty(body) ? "pal" : $"pal:{body}",
        _ => body
    };

    private static bool TryTokenizeEntry(string raw, out ushort[] tokens, out KeyIdValidationError error)
    {
        tokens = [];
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = KeyIdValidationError.Empty;
            return false;
        }

        var list = new List<ushort>(KeyIdHexLength);
        bool hasSeparatorOnly = false;
        int i = 0;
        while (i < raw.Length)
        {
            char ch = raw[i];
            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            if (ch is '-' or '_')
            {
                hasSeparatorOnly = true;
                i++;
                continue;
            }

            ushort atomMask;
            if (ch == '*')
            {
                atomMask = 0xFFFF;
                i++;
            }
            else if (ch == '[')
            {
                int closeIdx = raw.IndexOf(']', i + 1);
                if (closeIdx < 0 || closeIdx == i + 1)
                {
                    error = KeyIdValidationError.InvalidCharacters;
                    return false;
                }

                if (!TryParseCharClass(raw.AsSpan(i + 1, closeIdx - i - 1), out atomMask))
                {
                    error = KeyIdValidationError.InvalidCharacters;
                    return false;
                }

                i = closeIdx + 1;
            }
            else
            {
                int hex = HexValue(char.ToUpperInvariant(ch));
                if (hex < 0)
                {
                    error = KeyIdValidationError.InvalidCharacters;
                    return false;
                }

                atomMask = (ushort)(1u << hex);
                i++;
            }

            int repeat = 1;
            int afterAtom = i;
            while (afterAtom < raw.Length && char.IsWhiteSpace(raw[afterAtom]))
            {
                afterAtom++;
            }

            if (afterAtom < raw.Length && raw[afterAtom] == '{')
            {
                int closeBrace = raw.IndexOf('}', afterAtom + 1);
                if (closeBrace < 0)
                {
                    error = KeyIdValidationError.InvalidCharacters;
                    return false;
                }

                ReadOnlySpan<char> countSpan = raw.AsSpan(afterAtom + 1, closeBrace - afterAtom - 1).Trim();
                if (!int.TryParse(countSpan, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out repeat) ||
                    repeat < 1)
                {
                    error = KeyIdValidationError.InvalidCharacters;
                    return false;
                }

                if (repeat > KeyIdHexLength || list.Count + repeat > KeyIdHexLength)
                {
                    error = KeyIdValidationError.TooLong;
                    return false;
                }

                i = closeBrace + 1;
            }

            if (list.Count + repeat > KeyIdHexLength)
            {
                error = KeyIdValidationError.TooLong;
                return false;
            }

            for (int r = 0; r < repeat; r++)
            {
                list.Add(atomMask);
            }
        }

        if (list.Count == 0)
        {
            error = hasSeparatorOnly ? KeyIdValidationError.InvalidCharacters : KeyIdValidationError.Empty;
            return false;
        }

        tokens = list.ToArray();
        error = KeyIdValidationError.None;
        return true;
    }

    private static bool TryParseCharClass(ReadOnlySpan<char> content, out ushort mask)
    {
        mask = 0;
        if (content.IsEmpty)
        {
            return false;
        }

        int i = 0;
        while (i < content.Length)
        {
            char c = content[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            int startHex = HexValue(char.ToUpperInvariant(c));
            if (startHex < 0)
            {
                return false;
            }

            if (i + 2 < content.Length && content[i + 1] == '-')
            {
                int endHex = HexValue(char.ToUpperInvariant(content[i + 2]));
                if (endHex < startHex)
                {
                    return false;
                }

                for (int d = startHex; d <= endHex; d++)
                {
                    mask |= (ushort)(1u << d);
                }

                i += 3;
            }
            else
            {
                mask |= (ushort)(1u << startHex);
                i++;
            }
        }

        return mask != 0;
    }

    private static bool TryCompileRuleFromTokens(ushort[] rawMasks16, KeyIdStructureMode mode, out KeyIdRule rule)
    {
        rule = default;
        var folded = (ushort[])rawMasks16.Clone();
        if (mode != KeyIdStructureMode.None)
        {
            uint sMask = mode == KeyIdStructureMode.Twin ? 1u : 2u;
            if (!KeyIdRule.FoldMasksForMode(folded, sMask))
            {
                return false;
            }
        }

        KeyIdRule.BuildFixedFromMasks(folded, out ulong fixedMask, out ulong fixedTarget, out int fixedCount);
        string canonical = FormatCanonicalRuleMask(folded, mode);
        rule = new KeyIdRule(canonical, fixedCount, fixedMask, fixedTarget, mode, folded);
        return true;
    }

    private static string FormatCanonicalRuleMask(ushort[] masks, KeyIdStructureMode mode)
    {
        string body = FormatTokensString(masks);
        return mode switch
        {
            KeyIdStructureMode.Twin => $"twin:{body}",
            KeyIdStructureMode.Palindrome => $"pal:{body}",
            _ => body
        };
    }

    private static string FormatTokensString(ReadOnlySpan<ushort> tokens)
    {
        bool anyClass = false;
        for (int i = 0; i < tokens.Length; i++)
        {
            ushort m = tokens[i];
            if (m != 0xFFFF && BitOperations.PopCount(m) != 1)
            {
                anyClass = true;
                break;
            }
        }

        var sb = new StringBuilder(32);
        if (!anyClass)
        {
            for (int i = 0; i < tokens.Length; i++)
            {
                sb.Append(FormatSingleToken(tokens[i]));
            }

            return sb.ToString();
        }

        int idx = 0;
        while (idx < tokens.Length)
        {
            ushort tok = tokens[idx];
            int run = 1;
            while (idx + run < tokens.Length && tokens[idx + run] == tok)
            {
                run++;
            }

            string atom = FormatSingleToken(tok);
            if (run >= 3 && (tok == 0xFFFF || BitOperations.PopCount(tok) > 1))
            {
                sb.Append(atom).Append('{').Append(run).Append('}');
            }
            else
            {
                for (int r = 0; r < run; r++)
                {
                    sb.Append(atom);
                }
            }

            idx += run;
        }

        return sb.ToString();
    }

    private static string FormatSingleToken(ushort mask)
    {
        if (mask == 0xFFFF) return "*";
        if (BitOperations.PopCount(mask) == 1)
        {
            return "0123456789ABCDEF"[BitOperations.TrailingZeroCount(mask)].ToString();
        }

        if (mask == 0x03FF) return "[0-9]";
        if (mask == 0xFC00) return "[A-F]";

        var sb = new StringBuilder(18);
        sb.Append('[');
        for (int d = 0; d < 16; d++)
        {
            if ((mask & (1u << d)) != 0)
            {
                sb.Append("0123456789ABCDEF"[d]);
            }
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static KeyIdRule[] DeduplicateAndReduce(List<KeyIdRule> rules)
    {
        // Broadest rules first (lower fixed length and no symmetry constraint first).
        var ordered = rules
            .OrderBy(r => r.StructureMode == KeyIdStructureMode.None ? 0 : 1)
            .ThenBy(r => r.FixedHexLength)
            .ThenBy(r => r.CanonicalMask, StringComparer.Ordinal)
            .ToList();

        var kept = new List<KeyIdRule>(ordered.Count);
        foreach (KeyIdRule candidate in ordered)
        {
            bool subsumed = false;
            for (int i = 0; i < kept.Count; i++)
            {
                if (kept[i].Subsumes(candidate))
                {
                    subsumed = true;
                    break;
                }
            }

            if (!subsumed)
            {
                kept.Add(candidate);
            }
        }

        kept.Sort((a, b) => string.CompareOrdinal(a.CanonicalMask, b.CanonicalMask));
        return kept.ToArray();
    }

    private static string Format16Spaced(string canonical16) =>
        $"{canonical16[..4]} {canonical16[4..8]} {canonical16[8..12]} {canonical16[12..16]}";

    private static string BuildFormattedDisplay(string[] sources, KeyIdRule[] reduced, bool matchAnywhere)
    {
        if (sources.Length == 1)
        {
            if (matchAnywhere)
            {
                return reduced.Length > 1
                    ? $"~{sources[0]} ({reduced.Length}x)"
                    : reduced[0].CanonicalMask.Length == 16 && !reduced[0].IsExtended
                        ? Format16Spaced(reduced[0].CanonicalMask)
                        : $"~{sources[0]}";
            }

            return !reduced[0].IsExtended && reduced[0].CanonicalMask.Length == 16
                ? Format16Spaced(reduced[0].CanonicalMask)
                : reduced[0].CanonicalMask;
        }

        string lead = sources[0];
        string prefix = matchAnywhere ? "~" : string.Empty;
        return $"{prefix}{lead} (+{sources.Length - 1})";
    }

    internal static double ComputeSingleRuleProbability(in KeyIdRule rule)
    {
        if (!rule.IsExtended)
        {
            return Math.Pow(16.0, -rule.FixedHexLength);
        }

        ReadOnlySpan<ushort> m = rule.NibbleMasksSpan;
        if (rule.StructureMode == KeyIdStructureMode.None)
        {
            double p = 1.0;
            for (int i = 0; i < 16; i++)
            {
                p *= BitOperations.PopCount(m[i]) / 16.0;
            }
            return p;
        }

        // Twin / Palindrome already folded into m[8..15]; 8 pairs each impose equality (1/16) and allowed subset (|m|/16).
        double pSym = 1.0;
        for (int i = 8; i < 16; i++)
        {
            pSym *= BitOperations.PopCount(m[i]) / 256.0;
        }
        return pSym;
    }

    internal static double ComputeUnionHitProbability(IReadOnlyList<KeyIdRule> rules)
    {
        if (rules.Count == 0) return 0.0;
        if (rules.Count == 1) return ComputeSingleRuleProbability(rules[0]);

        if (rules.Any(static r => r.IsExtended))
        {
            return ComputeExtendedUnionProbability(rules);
        }

        // Fast exact path for pure fixed hex rules.
        int n = rules.Count;
        bool[] visited = new bool[n];
        double total = 0.0;

        for (int i = 0; i < n; i++)
        {
            if (visited[i]) continue;
            var component = new List<KeyIdRule>();
            var queue = new Queue<int>();
            visited[i] = true;
            queue.Enqueue(i);

            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                component.Add(rules[cur]);
                for (int j = 0; j < n; j++)
                {
                    if (!visited[j] && rules[cur].Intersects(rules[j]))
                    {
                        visited[j] = true;
                        queue.Enqueue(j);
                    }
                }
            }

            total += ComputeComponentUnionProbability(component);
        }

        return Math.Clamp(total, 0.0, 1.0);
    }

    private readonly record struct ExtProbTerm(ushort[] Masks, uint StructMask)
    {
        internal double ExactProbability()
        {
            double p = 1.0;
            switch (StructMask)
            {
                case 0u:
                    for (int i = 0; i < 16; i++) p *= BitOperations.PopCount(Masks[i]) / 16.0;
                    return p;
                case 1u:
                    for (int i = 0; i < 8; i++) p *= BitOperations.PopCount(Masks[i]) / 256.0;
                    return p;
                case 2u:
                    for (int i = 0; i < 8; i++) p *= BitOperations.PopCount(Masks[i]) / 256.0;
                    return p;
                default: // 3u = Twin & Palindrome: 4 orbits of 4 nibbles
                    for (int i = 0; i < 4; i++) p *= BitOperations.PopCount(Masks[i]) / 65536.0;
                    return p;
            }
        }
    }

    private static double ComputeExtendedUnionProbability(IReadOnlyList<KeyIdRule> rules)
    {
        var terms = new ExtProbTerm[rules.Count];
        bool allZeroStruct = true;
        for (int i = 0; i < rules.Count; i++)
        {
            uint sm = rules[i].StructureMode switch
            {
                KeyIdStructureMode.Twin => 1u,
                KeyIdStructureMode.Palindrome => 2u,
                _ => 0u
            };
            if (sm != 0u) allZeroStruct = false;
            terms[i] = new ExtProbTerm(rules[i].NibbleMasksSpan.ToArray(), sm);
        }

        // Partition into connected components of the intersection graph
        int n = terms.Length;
        bool[] visited = new bool[n];
        double total = 0.0;
        for (int i = 0; i < n; i++)
        {
            if (visited[i]) continue;
            var comp = new List<ExtProbTerm>();
            var queue = new Queue<int>();
            visited[i] = true;
            queue.Enqueue(i);
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                comp.Add(terms[cur]);
                for (int j = 0; j < n; j++)
                {
                    if (!visited[j] && TryIntersectTerms(terms[cur], terms[j], out _))
                    {
                        visited[j] = true;
                        queue.Enqueue(j);
                    }
                }
            }

            total += allZeroStruct && comp.Count > 8
                ? ComputeExtendedShannon(comp)
                : ComputeExtendedInclusionExclusion(comp);
        }

        return Math.Clamp(total, 0.0, 1.0);
    }

    private static bool TryIntersectTerms(in ExtProbTerm a, in ExtProbTerm b, out ExtProbTerm merged)
    {
        uint sm = a.StructMask | b.StructMask;
        if (KeyIdRule.TryIntersectNibbleMasks(a.Masks, b.Masks, sm, out ushort[] mm))
        {
            merged = new ExtProbTerm(mm, sm);
            return true;
        }

        merged = default;
        return false;
    }

    private static double ComputeExtendedInclusionExclusion(List<ExtProbTerm> terms)
    {
        if (terms.Count == 1) return terms[0].ExactProbability();
        double sum = 0.0;

        void Recurse(int start, in ExtProbTerm cur, int sign)
        {
            for (int i = start; i < terms.Count; i++)
            {
                if (!TryIntersectTerms(cur, terms[i], out ExtProbTerm next))
                {
                    continue;
                }

                sum += sign * next.ExactProbability();
                Recurse(i + 1, next, -sign);
            }
        }

        for (int i = 0; i < terms.Count; i++)
        {
            sum += terms[i].ExactProbability();
            Recurse(i + 1, terms[i], -1);
        }

        return Math.Clamp(sum, 0.0, 1.0);
    }

    private static double ComputeExtendedShannon(List<ExtProbTerm> terms)
    {
        if (terms.Count == 0) return 0.0;
        for (int i = 0; i < terms.Count; i++)
        {
            bool unconstrained = true;
            for (int p = 0; p < 16; p++)
            {
                if (terms[i].Masks[p] != 0xFFFF)
                {
                    unconstrained = false;
                    break;
                }
            }
            if (unconstrained) return 1.0;
        }

        if (terms.Count <= 8) return ComputeExtendedInclusionExclusion(terms);

        int bestPos = -1;
        int bestCount = 0;
        for (int p = 0; p < 16; p++)
        {
            int c = 0;
            for (int i = 0; i < terms.Count; i++)
            {
                if (terms[i].Masks[p] != 0xFFFF) c++;
            }
            if (c > bestCount)
            {
                bestCount = c;
                bestPos = p;
            }
        }

        if (bestPos < 0) return 1.0;

        // Partition digits 0..15 into equivalence classes sharing identical rule satisfaction vectors at bestPos
        var buckets = new Dictionary<uint, int>(16);
        for (int d = 0; d < 16; d++)
        {
            uint sig = 0u;
            ushort bit = (ushort)(1u << d);
            for (int i = 0; i < terms.Count; i++)
            {
                if ((terms[i].Masks[bestPos] & bit) != 0)
                {
                    sig |= 1u << i;
                }
            }
            buckets[sig] = buckets.GetValueOrDefault(sig) + 1;
        }

        double total = 0.0;
        foreach ((uint sig, int multiplicity) in buckets)
        {
            if (sig == 0u) continue;
            var sub = new List<ExtProbTerm>(terms.Count);
            bool satisfied = false;
            for (int i = 0; i < terms.Count; i++)
            {
                if ((sig & (1u << i)) == 0u) continue;
                ushort[] nextMasks = (ushort[])terms[i].Masks.Clone();
                nextMasks[bestPos] = 0xFFFF;
                if (nextMasks.All(static m => m == 0xFFFF))
                {
                    satisfied = true;
                    break;
                }
                sub.Add(new ExtProbTerm(nextMasks, 0u));
            }

            double branchP = satisfied ? 1.0 : ComputeExtendedShannon(sub);
            total += branchP * (multiplicity / 16.0);
        }

        return Math.Clamp(total, 0.0, 1.0);
    }

    private static double ComputeComponentUnionProbability(List<KeyIdRule> component)
    {
        if (component.Count == 1)
        {
            return Math.Pow(16.0, -component[0].FixedHexLength);
        }

        int n = component.Count;
        bool[] visited = new bool[n];
        var independentGroups = new List<List<KeyIdRule>>();

        for (int i = 0; i < n; i++)
        {
            if (visited[i]) continue;
            var group = new List<KeyIdRule>();
            var queue = new Queue<int>();
            visited[i] = true;
            queue.Enqueue(i);
            ulong groupMask = component[i].Mask;

            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                group.Add(component[cur]);
                groupMask |= component[cur].Mask;
                for (int j = 0; j < n; j++)
                {
                    if (!visited[j] && (component[j].Mask & groupMask) != 0UL)
                    {
                        visited[j] = true;
                        queue.Enqueue(j);
                    }
                }
            }

            independentGroups.Add(group);
        }

        if (independentGroups.Count > 1)
        {
            double logComplement = 0.0;
            foreach (List<KeyIdRule> grp in independentGroups)
            {
                double p = ComputeDependentClusterProbability(grp);
                if (p >= 1.0) return 1.0;
                logComplement += Log1p(-p);
            }

            return Math.Clamp(-Expm1(logComplement), 0.0, 1.0);
        }

        return ComputeDependentClusterProbability(independentGroups[0]);
    }

    private static double ComputeDependentClusterProbability(List<KeyIdRule> cluster)
    {
        if (cluster.Count == 0) return 0.0;
        if (cluster.Count == 1) return Math.Pow(16.0, -cluster[0].FixedHexLength);

        if (cluster.Count <= 8)
        {
            return ComputeInclusionExclusionPruned(cluster);
        }

        return ComputeShannonDecomposition(cluster);
    }

    private static double ComputeInclusionExclusionPruned(List<KeyIdRule> rules)
    {
        double sum = 0.0;

        void Recurse(int startIndex, KeyIdRule current, int sign)
        {
            for (int i = startIndex; i < rules.Count; i++)
            {
                KeyIdRule next = rules[i];
                if (!current.Intersects(next))
                {
                    continue;
                }

                KeyIdRule merged = current.Intersect(next);
                sum += sign * Math.Pow(16.0, -merged.FixedHexLength);
                Recurse(i + 1, merged, -sign);
            }
        }

        for (int i = 0; i < rules.Count; i++)
        {
            sum += Math.Pow(16.0, -rules[i].FixedHexLength);
            Recurse(i + 1, rules[i], -1);
        }

        return Math.Clamp(sum, 0.0, 1.0);
    }

    private static double ComputeShannonDecomposition(List<KeyIdRule> rules)
    {
        if (rules.Count == 0) return 0.0;
        for (int i = 0; i < rules.Count; i++)
        {
            if (rules[i].Mask == 0UL) return 1.0;
        }

        if (rules.Count == 1)
        {
            return Math.Pow(16.0, -rules[0].FixedHexLength);
        }

        if (rules.Count <= 6)
        {
            return ComputeInclusionExclusionPruned(rules);
        }

        bool anyOverlap = false;
        for (int i = 0; i < rules.Count && !anyOverlap; i++)
        {
            for (int j = i + 1; j < rules.Count; j++)
            {
                if (rules[i].Intersects(rules[j]))
                {
                    anyOverlap = true;
                    break;
                }
            }
        }

        if (!anyOverlap)
        {
            double disjointSum = 0.0;
            for (int i = 0; i < rules.Count; i++)
            {
                disjointSum += Math.Pow(16.0, -rules[i].FixedHexLength);
            }
            return Math.Clamp(disjointSum, 0.0, 1.0);
        }

        int bestNibble = -1;
        int bestCount = 0;
        for (int nib = 0; nib < KeyIdHexLength; nib++)
        {
            ulong nibMask = 0xFUL << (nib * 4);
            int count = 0;
            for (int i = 0; i < rules.Count; i++)
            {
                if ((rules[i].Mask & nibMask) != 0UL) count++;
            }

            if (count > bestCount)
            {
                bestCount = count;
                bestNibble = nib;
            }
        }

        if (bestNibble < 0)
        {
            return 1.0;
        }

        ulong splitMask = 0xFUL << (bestNibble * 4);
        ulong clearMask = ~splitMask;
        int shift = bestNibble * 4;

        var usedValues = new HashSet<uint>();
        for (int i = 0; i < rules.Count; i++)
        {
            if ((rules[i].Mask & splitMask) != 0UL)
            {
                usedValues.Add((uint)((rules[i].Target >> shift) & 0xFUL));
            }
        }

        double total = 0.0;
        foreach (uint val in usedValues)
        {
            var sub = new List<KeyIdRule>(rules.Count);
            bool satisfied = false;
            for (int i = 0; i < rules.Count; i++)
            {
                KeyIdRule r = rules[i];
                if ((r.Mask & splitMask) != 0UL)
                {
                    uint required = (uint)((r.Target >> shift) & 0xFUL);
                    if (required != val)
                    {
                        continue;
                    }

                    ulong nm = r.Mask & clearMask;
                    if (nm == 0UL)
                    {
                        satisfied = true;
                        break;
                    }

                    sub.Add(new KeyIdRule(string.Empty, r.FixedHexLength - 1, nm, r.Target & clearMask));
                }
                else
                {
                    sub.Add(r);
                }
            }

            double branchProb = satisfied ? 1.0 : ComputeUnionHitProbability(ReduceMasksOnly(sub));
            total += branchProb / 16.0;
        }

        int otherCount = 16 - usedValues.Count;
        if (otherCount > 0)
        {
            var otherSub = new List<KeyIdRule>(rules.Count);
            for (int i = 0; i < rules.Count; i++)
            {
                if ((rules[i].Mask & splitMask) == 0UL)
                {
                    otherSub.Add(rules[i]);
                }
            }

            if (otherSub.Count > 0)
            {
                total += ComputeUnionHitProbability(ReduceMasksOnly(otherSub)) * (otherCount / 16.0);
            }
        }

        return Math.Clamp(total, 0.0, 1.0);
    }

    private static List<KeyIdRule> ReduceMasksOnly(List<KeyIdRule> rules)
    {
        if (rules.Count <= 1) return rules;
        rules.Sort((a, b) => a.FixedHexLength.CompareTo(b.FixedHexLength));
        var kept = new List<KeyIdRule>(rules.Count);
        for (int i = 0; i < rules.Count; i++)
        {
            KeyIdRule cand = rules[i];
            bool subsumed = false;
            for (int j = 0; j < kept.Count; j++)
            {
                if (kept[j].Subsumes(cand))
                {
                    subsumed = true;
                    break;
                }
            }

            if (!subsumed) kept.Add(cand);
        }

        return kept;
    }

    public static bool TryComputeProgressAdaptationScale(KeyIdPattern source, KeyIdPattern target, out double scale)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        if (string.Equals(source.CanonicalMask, target.CanonicalMask, StringComparison.Ordinal))
        {
            scale = 1.0;
            return true;
        }

        IReadOnlyList<KeyIdRule> srcRules = source.Rules;
        IReadOnlyList<KeyIdRule> dstRules = target.Rules;
        var covered = new List<KeyIdRule>(srcRules.Count + dstRules.Count);

        for (int i = 0; i < srcRules.Count; i++)
        {
            KeyIdRule s = srcRules[i];
            for (int j = 0; j < dstRules.Count; j++)
            {
                if (dstRules[j].Subsumes(s))
                {
                    covered.Add(s);
                    break;
                }
            }
        }

        for (int j = 0; j < dstRules.Count; j++)
        {
            KeyIdRule d = dstRules[j];
            for (int i = 0; i < srcRules.Count; i++)
            {
                if (srcRules[i].Subsumes(d))
                {
                    covered.Add(d);
                    break;
                }
            }
        }

        if (covered.Count == 0)
        {
            scale = 0.0;
            return false;
        }

        var distinctCovered = DeduplicateAndReduce(covered);
        double qCovered = ComputeUnionHitProbability(distinctCovered);
        double qTarget = target.HitProbabilityPerCandidate;

        if (qCovered <= 0.0 || qTarget <= 0.0)
        {
            scale = 0.0;
            return false;
        }

        if (qCovered >= qTarget || qTarget >= 1.0)
        {
            scale = 1.0;
            return true;
        }

        double logCovered = Log1p(-qCovered);
        double logTarget = Log1p(-qTarget);
        if (logTarget == 0.0 || double.IsNaN(logCovered) || double.IsNaN(logTarget))
        {
            scale = Math.Clamp(qCovered / qTarget, 0.0, 1.0);
            return true;
        }

        scale = Math.Clamp(logCovered / logTarget, 0.0, 1.0);
        return true;
    }

    public static ulong ScaleCandidateCount(ulong count, double scale)
    {
        if (count == 0UL || scale <= 0.0 || double.IsNaN(scale))
        {
            return 0UL;
        }

        if (scale >= 1.0)
        {
            return count;
        }

        double scaled = Math.Round(count * scale, MidpointRounding.AwayFromZero);
        if (scaled <= 0.0)
        {
            return 0UL;
        }

        return scaled >= count ? count : (ulong)scaled;
    }

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1
    };

    private static double Log1p(double x)
    {
        if (Math.Abs(x) < 1e-4)
        {
            return x - 0.5 * x * x + (x * x * x) / 3.0;
        }
        return Math.Log(1.0 + x);
    }

    private static double Expm1(double x)
    {
        if (Math.Abs(x) < 1e-5)
        {
            return x + 0.5 * x * x + (x * x * x) / 6.0;
        }
        return Math.Exp(x) - 1.0;
    }
}
