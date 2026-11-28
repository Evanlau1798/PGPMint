using System.Numerics;
using PGPMint.Core.Crypto;
using PGPMint.Core.Search;
using Xunit;

namespace PGPMint.Tests;

public sealed class PatternPlanTests
{
    [Fact]
    public void InversePredicateAndRawMasksMatchOutputAtEverySuffixLengthAndWildcards()
    {
        const uint ivLow = 0xC3D2E1F0u;
        const uint ivHigh = 0x10325476u;
        uint k3 = Sha1ScheduleHelper.PhaseConstants[3];
        var rng = new Random(0x50474D);
        ulong[] edges =
        [
            0, ulong.MaxValue, ((ulong)ivHigh << 32) | ivLow,
            ((ulong)(ivHigh - 1u) << 32) | (ivLow - 1u),
            ((ulong)(ivHigh + 1u) << 32) | (ivLow + 1u),
            0x8000_0000_7FFF_FFFF, 0x7FFF_FFFF_8000_0000
        ];

        for (int length = 1; length <= 16; length++)
        {
            foreach (ulong keyId in edges)
            {
                Check(KeyIdPattern.Parse(keyId.ToString("X16")[^length..]), keyId);
            }

            for (int i = 0; i < 64; i++)
            {
                ulong keyId = ((ulong)rng.NextInt64(1L << 32) << 32) | (uint)rng.NextInt64(1L << 32);
                Check(KeyIdPattern.Parse(keyId.ToString("X16")[^length..]), keyId);
            }
        }

        // Exercise prefix and arbitrary wildcard positions across both 32-bit halves.
        Check(KeyIdPattern.Parse("DEAD************"), 0xDEAD123456789ABCul);
        Check(KeyIdPattern.Parse("CAFE*123"), 0x12345678CAFE0123ul);
        Check(KeyIdPattern.Parse("A*******B*******"), 0xA0001111B2223333ul);
        Check(KeyIdPattern.Parse("*1*2*3*4*5*6*7*8"), 0x0102030405060708ul);

        void Check(KeyIdPattern pattern, ulong keyId)
        {
            PatternPlan plan = PatternPlan.From(pattern);
            uint a76Nk = unchecked(BitOperations.RotateLeft(unchecked((uint)keyId - ivLow), 2) - k3);
            uint a76 = unchecked(a76Nk + k3);
            uint a77 = BitOperations.RotateLeft(unchecked((uint)(keyId >> 32) - ivHigh), 2);
            uint a77Nk = unchecked(a77 - k3);
            Assert.True(ShaderMatches(plan, a76Nk, a76, a77Nk, a77));

            for (int bit = 0; bit < 32; bit++)
            {
                uint flipA76Nk = a76Nk ^ (1u << bit);
                Compare(flipA76Nk, unchecked(flipA76Nk + k3), a77Nk, a77);
                uint flipA77Nk = a77Nk ^ (1u << bit);
                Compare(a76Nk, a76, flipA77Nk, unchecked(flipA77Nk + k3));
            }

            void Compare(uint testA76Nk, uint testA76, uint testA77Nk, uint testA77)
            {
                ulong output = ((ulong)unchecked(BitOperations.RotateLeft(testA77, 30) + ivHigh) << 32)
                    | unchecked(BitOperations.RotateLeft(testA76, 30) + ivLow);
                Assert.Equal(pattern.Matches(output), ShaderMatches(plan, testA76Nk, testA76, testA77Nk, testA77));
            }
        }

        bool ShaderMatches(PatternPlan plan, uint a76Nk, uint a76, uint a77Nk, uint a77)
        {
            bool lowOk = plan.LowMask == 0xFFFFFFFFu
                ? a76Nk == plan.LowTargetExactNoK3
                : (plan.LowMask == 0u || ((unchecked(BitOperations.RotateLeft(a76, 30) + ivLow) & plan.LowMask) == plan.LowTarget));
            if (!lowOk)
            {
                return false;
            }

            return plan.HighMask == 0xFFFFFFFFu
                ? a77Nk == plan.HighTargetExactNoK3
                : (plan.HighMask == 0u || ((unchecked(BitOperations.RotateLeft(a77, 30) + ivHigh) & plan.HighMask) == plan.HighTarget));
        }
    }

    [Fact]
    public void InversePredicateRejectsNoncanonicalMasksAndTargets()
    {
        KeyIdPattern pattern = KeyIdPattern.Parse("ABC");
        Assert.Throws<ArgumentException>(() => PatternPlan.From(pattern with { Mask = 0xF0Fu }));
        Assert.Throws<ArgumentException>(() => PatternPlan.From(pattern with { Mask = 0xFFEu, FixedHexLength = 3 }));
        Assert.Throws<ArgumentException>(() => PatternPlan.From(pattern with { Target = 0x1ABCu }));
        Assert.Throws<ArgumentOutOfRangeException>(() => PatternPlan.From(pattern with { FixedHexLength = 17 }));
    }

    [Fact]
    public void MultiRulePatternPlanPacksBloomAndRuleTableWithoutFalseNegatives()
    {
        KeyIdPattern sliding = KeyIdPattern.Parse("1145141919810", matchAnywhere: true);
        PatternPlan plan = PatternPlan.From(sliding);
        Assert.Equal(4, plan.RuleCount);
        Assert.True(plan.UseBloom);
        Assert.False(plan.HasAnyZeroLowMask);
        Assert.Equal(0xFFFFF000u, plan.CommonLowMask);

        uint[] table = new uint[PatternPlan.RuleTableUints];
        plan.WriteRuleTable(table);
        Assert.Equal(4u, table[0]);
        Assert.Equal(0xFFFFF000u, table[1]);
        Assert.Equal(PatternPlan.FlagUseBloom, table[2]);

        // Verify Bloom accepts every rule's targetLow without false negatives.
        foreach (KeyIdRule rule in sliding.Rules)
        {
            uint key = rule.TargetLow & plan.CommonLowMask;
            uint h1 = (unchecked(key * PatternPlan.BloomHashMul1) >> 22) & 1023u;
            uint h2 = (unchecked(key * PatternPlan.BloomHashMul2) >> 22) & 1023u;
            uint b1 = (table[4 + (int)(h1 >> 5)] >> (int)(h1 & 31u)) & 1u;
            uint b2 = (table[4 + (int)(h2 >> 5)] >> (int)(h2 & 31u)) & 1u;
            Assert.Equal(1u, b1);
            Assert.Equal(1u, b2);
        }

        // Prefix + suffix mixed list disables Bloom (only 1 narrow rule) and marks HasAnyZeroLowMask.
        KeyIdPattern mixed = KeyIdPattern.Parse("DEAD************,********CAFEBABE");
        PatternPlan mixedPlan = PatternPlan.From(mixed);
        Assert.Equal(2, mixedPlan.RuleCount);
        Assert.False(mixedPlan.UseBloom);
        Assert.True(mixedPlan.HasAnyZeroLowMask);
        Assert.Equal(0u, mixedPlan.CommonLowMask);
        Assert.Equal(1, mixedPlan.PureHighEnd);
        Assert.Equal(1, mixedPlan.BroadEnd);

        // 8-hex sliding (~DEADBEEF -> 9 rules): partitions into 1 pureHigh + 2 broad + 6 narrow with Narrow-Slice Bloom ON!
        KeyIdPattern slide8 = KeyIdPattern.Parse("DEADBEEF", matchAnywhere: true);
        PatternPlan slide8Plan = PatternPlan.From(slide8);
        Assert.Equal(9, slide8Plan.RuleCount);
        Assert.Equal(1, slide8Plan.PureHighEnd);
        Assert.Equal(3, slide8Plan.BroadEnd);
        Assert.True(slide8Plan.HasAnyZeroLowMask);
        Assert.True(slide8Plan.UseBloom);
        Assert.True(slide8Plan.UseBroadNibbleMask);
        Assert.True(slide8Plan.UsePureHighNibbleMask);
        Assert.Equal(0xFFF00000u, slide8Plan.NarrowCommonLowMask);

        // 9-hex sliding (~114514191 -> 8 rules): 0 pureHigh + 2 broad + 6 narrow with 12-bit NarrowCommonLowMask!
        KeyIdPattern slide9 = KeyIdPattern.Parse("114514191", matchAnywhere: true);
        PatternPlan slide9Plan = PatternPlan.From(slide9);
        Assert.Equal(8, slide9Plan.RuleCount);
        Assert.Equal(0, slide9Plan.PureHighEnd);
        Assert.Equal(2, slide9Plan.BroadEnd);
        Assert.True(slide9Plan.UseBloom);
        Assert.True(slide9Plan.UseBroadNibbleMask);
        Assert.Equal(0xFFF00000u, slide9Plan.NarrowCommonLowMask);
    }

    [Fact]
    public void ExtendedCharacterClassAndStructurePatternsParseRoundTripAndComputeExactProbabilities()
    {
        // [0-9]{16}
        KeyIdPattern dec16 = KeyIdPattern.Parse("[0-9]{16}");
        Assert.True(dec16.HasExtendedPredicates);
        Assert.Equal(0, dec16.FixedHexLength);
        Assert.Equal(Math.Pow(10.0 / 16.0, 16), dec16.HitProbabilityPerCandidate, 12);
        Assert.Equal(dec16.CanonicalMask, KeyIdPattern.Parse(dec16.CanonicalMask).CanonicalMask);
        Assert.Equal(dec16.CanonicalMask, KeyIdPattern.Parse(dec16.Suffix).CanonicalMask);
        Assert.True(dec16.MatchesKeyIdHex("0123456789012345"));
        Assert.False(dec16.MatchesKeyIdHex("0123456789ABCDEF"));

        // Asymmetric nibble ordering check: pos 0 = [0-9] (MSB H3>>28), pos 15 = [0123] (LSB H4&0xF)
        KeyIdPattern asym = KeyIdPattern.Parse("[0-9]*{14}[0123]");
        Assert.True(asym.HasExtendedPredicates);
        Assert.True(asym.Matches(0x9000_0000_0000_0003ul));
        Assert.False(asym.Matches(0xA000_0000_0000_0003ul));
        Assert.False(asym.Matches(0x9000_0000_0000_0004ul));
        Assert.Equal((10.0 / 16.0) * (4.0 / 16.0), asym.HitProbabilityPerCandidate, 12);

        // Twin & Palindrome structures
        KeyIdPattern twin = KeyIdPattern.Parse("CAFE", matchAnywhere: false, KeyIdStructureMode.Twin);
        Assert.Equal(KeyIdStructureMode.Twin, twin.PrimaryStructureMode);
        Assert.StartsWith("twin:", twin.Suffix, StringComparison.Ordinal);
        Assert.Equal(twin.CanonicalMask, KeyIdPattern.Parse(twin.CanonicalMask).CanonicalMask);
        Assert.Equal(twin.CanonicalMask, KeyIdPattern.Parse(twin.Suffix).CanonicalMask);
        Assert.True(twin.Matches(0x1234CAFE_1234CAFEul));
        Assert.False(twin.Matches(0x1234CAFE_1234CAF0ul));
        Assert.InRange(Math.Abs(Math.Pow(16.0, -12) - twin.HitProbabilityPerCandidate) / Math.Pow(16.0, -12), 0.0, 1e-12);

        KeyIdPattern palDec = KeyIdPattern.Parse("pal:[0-9]{16}");
        Assert.Equal(KeyIdStructureMode.Palindrome, palDec.PrimaryStructureMode);
        double expectedPalDec = Math.Pow(10.0 / 256.0, 8);
        Assert.InRange(Math.Abs(expectedPalDec - palDec.HitProbabilityPerCandidate) / expectedPalDec, 0.0, 1e-12);
        Assert.True(palDec.MatchesKeyIdHex("0123456776543210"));
        Assert.False(palDec.MatchesKeyIdHex("0123456701234567"));
        Assert.False(palDec.MatchesKeyIdHex("ABCDEFFEDCBA1234"));

        // Union of intersecting Twin and Palindrome (4-way orbit intersection!)
        KeyIdPattern unionSym = KeyIdPattern.Parse("twin,pal");
        double pTwin = Math.Pow(16.0, -8);
        double pPal = Math.Pow(16.0, -8);
        double pBoth = Math.Pow(16.0, -12); // 4 orbits of size 4 => 16^(-12)
        double expectedUnionSym = pTwin + pPal - pBoth;
        Assert.InRange(Math.Abs(expectedUnionSym - unionSym.HitProbabilityPerCandidate) / expectedUnionSym, 0.0, 1e-12);

        // PatternPlan ABI invariant check (292 uints)
        PatternPlan symPlan = PatternPlan.From(palDec);
        Assert.Equal(PatternPlan.FlagExtendedRules, symPlan.FilterFlags);
        uint[] tbl = new uint[PatternPlan.RuleTableUints];
        symPlan.WriteRuleTable(tbl);
        Assert.Equal(1u, tbl[0]);
        Assert.Equal(PatternPlan.FlagExtendedRules, tbl[2]);

        // Unsatisfiable / invalid / unconstrained guards
        Assert.False(KeyIdPattern.TryParse("twin:CAFE0000DEAD0000", out _, out KeyIdValidationError unsatErr));
        Assert.Equal(KeyIdValidationError.Unsatisfiable, unsatErr);
        Assert.False(KeyIdPattern.TryParse("pal:[0-9]*{14}[A-F]", out _, out KeyIdValidationError unsatErr2));
        Assert.Equal(KeyIdValidationError.Unsatisfiable, unsatErr2);
        Assert.False(KeyIdPattern.TryParse("[0-9A-F]{16}", out _, out KeyIdValidationError unconstErr));
        Assert.Equal(KeyIdValidationError.InvalidCharacters, unconstErr);
        Assert.False(KeyIdPattern.TryParse("[]", out _, out KeyIdValidationError emptyClassErr));
        Assert.Equal(KeyIdValidationError.InvalidCharacters, emptyClassErr);

        // AdaptiveBatchSizer handles FixedHexLength == 0 cleanly via ForPattern
        AdaptiveBatchSizer sizer = AdaptiveBatchSizer.ForPattern(1L << 28, 4, dec16.HitProbabilityPerCandidate);
        Assert.True(sizer.NextCandidateLimit >= 512L && sizer.NextCandidateLimit < (1L << 20));
    }
}
