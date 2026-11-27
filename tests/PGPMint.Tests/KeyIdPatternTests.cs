using PGPMint.Core.Search;
using Xunit;

namespace PGPMint.Tests;

public class KeyIdPatternTests
{
    [Fact]
    public void SuffixPatternCompilesMaskTargetAndDisplay()
    {
        KeyIdPattern pattern = KeyIdPattern.Parse("1145141919810");

        Assert.Equal("1145141919810", pattern.Suffix);
        Assert.Equal("***1145141919810", pattern.CanonicalMask);
        Assert.Equal("***1 1451 4191 9810", pattern.FormattedDisplay);
        Assert.Equal(13, pattern.FixedHexLength);
        Assert.Equal(0x000FFFFFFFFFFFFFul, pattern.Mask);
        Assert.Equal(0x0001145141919810ul, pattern.Target);
        Assert.Equal(0xFFFFFFFFu, pattern.MaskLow);
        Assert.Equal(0x41919810u, pattern.TargetLow);
        Assert.Equal(0x000FFFFFu, pattern.MaskHigh);
        Assert.Equal(0x00011451u, pattern.TargetHigh);

        Assert.True(pattern.Matches(0xABC1145141919810ul));
        Assert.False(pattern.Matches(0xABC1145141919811ul));
    }

    [Fact]
    public void Full16CharAndSpacedSuffixPatternsParseCleanly()
    {
        KeyIdPattern spaced = KeyIdPattern.Parse("dead beef");
        Assert.Equal("DEADBEEF", spaced.Suffix);
        Assert.Equal("********DEADBEEF", spaced.CanonicalMask);
        Assert.Equal("**** **** DEAD BEEF", spaced.FormattedDisplay);
        Assert.Equal(8, spaced.FixedHexLength);
        Assert.True(spaced.Matches(0x12345678DEADBEEFul));
        Assert.False(spaced.Matches(0xDEADBEEF12345678ul));

        KeyIdPattern full16 = KeyIdPattern.Parse("0123 4567 89AB CDEF");
        Assert.Equal(16, full16.FixedHexLength);
        Assert.Equal(ulong.MaxValue, full16.Mask);
        Assert.Equal(0x0123456789ABCDEFul, full16.Target);
        Assert.True(full16.Matches(0x0123456789ABCDEFul));
    }

    [Theory]
    [InlineData("", KeyIdValidationError.Empty)]
    [InlineData("   ", KeyIdValidationError.Empty)]
    [InlineData("---", KeyIdValidationError.InvalidCharacters)]
    [InlineData("___", KeyIdValidationError.InvalidCharacters)]
    [InlineData("*", KeyIdValidationError.InvalidCharacters)]
    [InlineData("****", KeyIdValidationError.InvalidCharacters)]
    [InlineData("1234567890ABCDEF0", KeyIdValidationError.TooLong)]
    [InlineData("GHIJ", KeyIdValidationError.InvalidCharacters)]
    [InlineData("1145@14", KeyIdValidationError.InvalidCharacters)]
    public void InvalidSuffixPatternsReportExactValidationError(string raw, KeyIdValidationError expectedError)
    {
        Assert.False(KeyIdPattern.TryParse(raw, out KeyIdPattern? parsed, out KeyIdValidationError actualError));
        Assert.Null(parsed);
        Assert.Equal(expectedError, actualError);
    }

    [Fact]
    public void ArbitraryPositionWildcardAndPrefixPatternsParseAndMatchCorrectly()
    {
        KeyIdPattern prefix = KeyIdPattern.Parse("DEAD************");
        Assert.Equal("DEAD************", prefix.CanonicalMask);
        Assert.Equal("DEAD************", prefix.Suffix);
        Assert.Equal("DEAD **** **** ****", prefix.FormattedDisplay);
        Assert.Equal(4, prefix.FixedHexLength);
        Assert.Equal(0xFFFF0000u, prefix.MaskHigh);
        Assert.Equal(0xDEAD0000u, prefix.TargetHigh);
        Assert.Equal(0u, prefix.MaskLow);
        Assert.Equal(0u, prefix.TargetLow);
        Assert.True(prefix.Matches(0xDEAD123456789ABCul));
        Assert.False(prefix.Matches(0x123456789ABCDEADul));

        KeyIdPattern middle = KeyIdPattern.Parse("CAFE*123");
        Assert.Equal("********CAFE*123", middle.CanonicalMask);
        Assert.Equal("CAFE*123", middle.Suffix);
        Assert.Equal(7, middle.FixedHexLength);
        Assert.Equal(0xFFFF0FFFu, middle.MaskLow);
        Assert.Equal(0xCAFE0123u, middle.TargetLow);
        Assert.True(middle.Matches(0x99998888CAFEF123ul));
        Assert.False(middle.Matches(0x99998888CAFE1124ul));

        KeyIdPattern cross = KeyIdPattern.Parse("A*******B*******");
        Assert.Equal("A*******B*******", cross.CanonicalMask);
        Assert.Equal(2, cross.FixedHexLength);
        Assert.Equal(0xF0000000u, cross.MaskHigh);
        Assert.Equal(0xA0000000u, cross.TargetHigh);
        Assert.Equal(0xF0000000u, cross.MaskLow);
        Assert.Equal(0xB0000000u, cross.TargetLow);
        Assert.True(cross.Matches(0xA1234567B89ABCDEul));
        Assert.False(cross.Matches(0xA1234567C89ABCDEul));

        // CanonicalMask round-trips cleanly.
        Assert.Equal(middle, KeyIdPattern.Parse(middle.CanonicalMask));
    }

    [Fact]
    public void ProbabilityAndEtaMathMatchAnalyticalFormula()
    {
        KeyIdPattern pattern = KeyIdPattern.Parse("1145141919810");

        Assert.Equal(0.0, pattern.ComputeCumulativeProbability(0));
        double probAtMean = pattern.ComputeCumulativeProbability(1UL << 52);
        Assert.InRange(probAtMean, 0.63212, 0.63213);

        TimeSpan? eta = pattern.EstimateMeanWait(20_000_000_000.0);
        Assert.NotNull(eta);
        Assert.InRange(eta.Value.TotalSeconds, 225_179.0, 225_181.0);
        Assert.Null(pattern.EstimateMeanWait(0));
    }

    [Fact]
    public void ScientificNotationAndProbabilityFormattingMatchSpecification()
    {
        // Under 10,000 shows exact integer with commas
        Assert.Equal("0 H", FormattingHelpers.FormatCheckedCount(0));
        Assert.Equal("8,192 H", FormattingHelpers.FormatCheckedCount(8192));

        // 10,000 and above uses ^ scientific notation for crisp monospace rendering on Main Dashboard
        Assert.Equal("1.00 \u00D7 10^4 H", FormattingHelpers.FormatCheckedCount(10_000));
        Assert.Equal("1.23 \u00D7 10^11 H", FormattingHelpers.FormatCheckedCount(123_456_789_012UL));
        Assert.Equal("123,456,789,012 H", FormattingHelpers.FormatCheckedCountExact(123_456_789_012UL));

        // Probability formatting across scales + labeled prefix
        Assert.Equal("0.00%", FormattingHelpers.FormatProbability(0.0));
        Assert.Equal("63.21%", FormattingHelpers.FormatProbability(0.63212));
        Assert.Equal("0.125%", FormattingHelpers.FormatProbability(0.00125));
        Assert.Equal("機率 63.21%", FormattingHelpers.FormatLabeledProbability(0.63212, "機率"));
        Assert.Equal("Prob 63.21%", FormattingHelpers.FormatLabeledProbability(0.63212, "Prob"));

        // Very small non-zero probability uses ^ scientific notation instead of sticking at 0.000%
        string tiny = FormattingHelpers.FormatProbability(2.328e-10);
        Assert.Contains("\u00D710^-8%", tiny);

        // Single-hash probability hover detail keeps Unicode superscripts for UI tooltip font
        string single8 = FormattingHelpers.FormatSingleHashProbabilityDetail(8);
        Assert.Equal("1 / 16\u2078 (\u2248 2.33 \u00D7 10\u207B\u00B9\u2070)", single8);
    }

    [Fact]
    public void MatchesKeyIdHexValidatesActiveSuffixAgainstStoredKeyIds()
    {
        KeyIdPattern target = KeyIdPattern.Parse("7767 6767 6767");

        Assert.True(target.MatchesKeyIdHex("8578776767676767"));
        Assert.True(target.MatchesKeyIdHex("8578776767676767 "));
        Assert.True(target.MatchesKeyIdHex("abcd776767676767"));
        Assert.False(target.MatchesKeyIdHex("8578776767676768"));
        Assert.False(target.MatchesKeyIdHex("776767676767")); // not 16-hex Key ID
        Assert.False(target.MatchesKeyIdHex("ZZZZ776767676767"));
        Assert.False(target.MatchesKeyIdHex(null));
        Assert.False(target.MatchesKeyIdHex(""));

        KeyIdPattern full16LeadingZero = KeyIdPattern.Parse("0000 1234 5678 9ABC");
        Assert.True(full16LeadingZero.MatchesKeyIdHex("0000123456789ABC"));
        Assert.True(full16LeadingZero.MatchesKeyIdHex("0000123456789abc"));
        Assert.False(full16LeadingZero.MatchesKeyIdHex("1000123456789ABC"));
    }

    [Fact]
    public void Sliding16HexKeyIdExpandsAllPositionsWithExactUnionProbability()
    {
        KeyIdPattern sliding13 = KeyIdPattern.Parse("1145141919810", matchAnywhere: true);
        Assert.True(sliding13.MatchAnywhereInKeyId);
        Assert.True(sliding13.IsMultiRule);
        Assert.Equal(4, sliding13.EffectiveRuleCount);
        Assert.Equal("~1145141919810", sliding13.Suffix);
        Assert.Equal("~1145141919810 (4x)", sliding13.FormattedDisplay);

        // All 4 positions match; shifted or altered fails.
        Assert.True(sliding13.MatchesKeyIdHex("1145141919810AAA"));
        Assert.True(sliding13.MatchesKeyIdHex("B1145141919810CC"));
        Assert.True(sliding13.MatchesKeyIdHex("DE1145141919810F"));
        Assert.True(sliding13.MatchesKeyIdHex("ABC1145141919810"));
        Assert.False(sliding13.MatchesKeyIdHex("ABC1145141919811"));

        Assert.Equal("1145141919810***", sliding13.FindMatchingRule(0x1145141919810AAAul)?.CanonicalMask);
        Assert.Equal("***1145141919810", sliding13.FindMatchingRule(0xABC1145141919810ul)?.CanonicalMask);

        // 4 disjoint positions => exact 4 * 16^-13.
        double expectedProb = 4.0 * Math.Pow(16.0, -13);
        Assert.Equal(expectedProb, sliding13.HitProbabilityPerCandidate, precision: 15);

        // Serialized ~ round-trips identically through single-string Parse.
        KeyIdPattern roundTripped = KeyIdPattern.Parse(sliding13.Suffix);
        Assert.Equal(sliding13, roundTripped);

        // 16-hex full pattern with sliding collapses to a single exact rule (0-overhead fast path).
        KeyIdPattern full16Slide = KeyIdPattern.Parse("0123456789ABCDEF", matchAnywhere: true);
        Assert.False(full16Slide.IsMultiRule);
        Assert.Equal(1, full16Slide.EffectiveRuleCount);
        Assert.Equal("0123456789ABCDEF", full16Slide.CanonicalMask);
    }

    [Fact]
    public void MultiTargetDeduplicatesSubsumesAndComputesExactUnionProbability()
    {
        // Order-independent canonical mask for multi-target lists.
        KeyIdPattern ab = KeyIdPattern.Parse("DEADBEEF,CAFEBABE");
        KeyIdPattern ba = KeyIdPattern.Parse("CAFEBABE,DEADBEEF");
        Assert.Equal(ab.CanonicalMask, ba.CanonicalMask);
        Assert.Equal(2, ab.EffectiveRuleCount);
        Assert.True(ab.MatchesKeyIdHex("00000000DEADBEEF"));
        Assert.True(ab.MatchesKeyIdHex("12345678CAFEBABE"));
        Assert.False(ab.MatchesKeyIdHex("12345678FEEDFACE"));
        Assert.Equal(2.0 * Math.Pow(16.0, -8), ab.HitProbabilityPerCandidate, precision: 15);

        // Subsumption: BEEF subsumes DEADBEEF -> collapses to 1 rule!
        KeyIdPattern subsumed = KeyIdPattern.Parse("DEADBEEF,BEEF");
        Assert.False(subsumed.IsMultiRule);
        Assert.Equal("************BEEF", subsumed.CanonicalMask);
        Assert.Equal(Math.Pow(16.0, -4), subsumed.HitProbabilityPerCandidate, precision: 15);

        // Independent prefix + suffix: P(A U B) = 2*16^-8 - 16^-16
        KeyIdPattern indep = KeyIdPattern.Parse("DEAD************,************BEEF");
        double expectedIndep = 2.0 * Math.Pow(16.0, -4) - Math.Pow(16.0, -8);
        Assert.InRange(indep.HitProbabilityPerCandidate, expectedIndep - 1e-12, expectedIndep + 1e-12);

        // Single-nibble sliding across 16 positions: exact 1 - (15/16)^16
        KeyIdPattern singleNibSlide = KeyIdPattern.Parse("A", matchAnywhere: true);
        Assert.Equal(16, singleNibSlide.EffectiveRuleCount);
        double expectedSingleNib = 1.0 - Math.Pow(15.0 / 16.0, 16);
        Assert.InRange(singleNibSlide.HitProbabilityPerCandidate, expectedSingleNib - 1e-12, expectedSingleNib + 1e-12);

        // Overlapping sliding pattern "AAAA" across 16 nibbles verified against exact Markov DP.
        KeyIdPattern quadASlide = KeyIdPattern.Parse("AAAA", matchAnywhere: true);
        Assert.Equal(13, quadASlide.EffectiveRuleCount);
        // Exact DP: states 0..4 = consecutive trailing 'A's
        double[] dp = [1.0, 0.0, 0.0, 0.0, 0.0];
        for (int pos = 0; pos < 16; pos++)
        {
            double[] next = new double[5];
            next[4] = dp[4] + dp[3] / 16.0;
            next[3] = dp[2] / 16.0;
            next[2] = dp[1] / 16.0;
            next[1] = dp[0] / 16.0;
            next[0] = (dp[0] + dp[1] + dp[2] + dp[3]) * (15.0 / 16.0);
            dp = next;
        }
        Assert.InRange(quadASlide.HitProbabilityPerCandidate, dp[4] - 1e-12, dp[4] + 1e-12);

        // Exceeding 64 expanded rules is rejected cleanly.
        string[] fiveSlidingLen1 = ["1", "2", "3", "4", "5"]; // 5 * 16 = 80 > 64
        Assert.False(KeyIdPattern.TryParse(fiveSlidingLen1, matchAnywhere: true, out KeyIdPattern? tooMany, out KeyIdValidationError err));
        Assert.Null(tooMany);
        Assert.Equal(KeyIdValidationError.TooManyRules, err);
    }
}
