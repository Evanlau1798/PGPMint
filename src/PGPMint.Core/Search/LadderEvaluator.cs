using System.Numerics;

namespace PGPMint.Core.Search;

public static class LadderEvaluator
{
    public const int MinEligibleSuffixLength = 10;
    public const int MinMilestoneScore = 9;

    public static bool IsEligible(KeyIdPattern? pattern)
    {
        if (pattern is null || pattern.HasExtendedPredicates)
        {
            return false;
        }

        IReadOnlyList<KeyIdRule> rules = pattern.Rules;
        if (rules.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < rules.Count; i++)
        {
            KeyIdRule r = rules[i];
            if (r.FixedHexLength < MinEligibleSuffixLength || r.MaskLow != 0xFFFFFFFFu)
            {
                return false;
            }

            int q = r.FixedHexLength - 8;
            uint expectedMaskHigh = q == 8 ? 0xFFFFFFFFu : ((1u << (q * 4)) - 1u);
            if (r.MaskHigh != expectedMaskHigh)
            {
                return false;
            }
        }

        return true;
    }

    public static KeyIdPattern BuildPrefilterPattern(KeyIdPattern pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (!IsEligible(pattern))
        {
            throw new ArgumentException("Pattern is not eligible for progressive ladder prefiltering.", nameof(pattern));
        }

        string[] lowSuffixes = pattern.Rules
            .Select(static r => $"********{r.TargetLow:X8}")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static s => s, StringComparer.Ordinal)
            .ToArray();

        return KeyIdPattern.Parse(lowSuffixes, matchAnywhere: false);
    }

    public static int EvaluateContiguousSuffixScore(
        ulong keyId,
        KeyIdPattern pattern,
        out KeyIdRule bestRule,
        out int bestTargetLength)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        bestRule = default;
        bestTargetLength = 0;

        if (!IsEligible(pattern))
        {
            return 0;
        }

        uint h4 = (uint)(keyId & 0xFFFFFFFFul);
        uint h3 = (uint)(keyId >> 32);
        int bestScore = 0;

        IReadOnlyList<KeyIdRule> rules = pattern.Rules;
        for (int i = 0; i < rules.Count; i++)
        {
            KeyIdRule r = rules[i];
            if ((h4 & r.MaskLow) != r.TargetLow)
            {
                continue;
            }

            int q = r.FixedHexLength - 8;
            uint low4qMask = q == 8 ? 0xFFFFFFFFu : ((1u << (q * 4)) - 1u);
            uint diff = (h3 ^ r.TargetHigh) & low4qMask;
            int extra = diff == 0u ? q : Math.Min(q, BitOperations.TrailingZeroCount(diff) / 4);
            int score = 8 + extra;

            if (score > bestScore || (score == bestScore && r.FixedHexLength > bestTargetLength))
            {
                bestScore = score;
                bestRule = r;
                bestTargetLength = r.FixedHexLength;
            }
        }

        return bestScore;
    }
}
