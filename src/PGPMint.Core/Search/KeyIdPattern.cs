using System.Numerics;
using System.Text;

namespace PGPMint.Core.Search;

public enum KeyIdValidationError
{
    None,
    Empty,
    InvalidCharacters,
    TooLong,
    TooManyRules
}

public readonly record struct KeyIdRule(
    string CanonicalMask,
    int FixedHexLength,
    ulong Mask,
    ulong Target)
{
    public uint MaskLow => (uint)(Mask & 0xFFFFFFFFul);
    public uint TargetLow => (uint)(Target & 0xFFFFFFFFul);
    public uint MaskHigh => (uint)(Mask >> 32);
    public uint TargetHigh => (uint)(Target >> 32);

    public bool Matches(ulong keyId) => (keyId & Mask) == Target;

    internal bool Subsumes(KeyIdRule other) =>
        (other.Mask & Mask) == Mask && (other.Target & Mask) == Target;

    internal bool Intersects(KeyIdRule other) =>
        ((Target ^ other.Target) & (Mask & other.Mask)) == 0UL;

    internal KeyIdRule Intersect(KeyIdRule other)
    {
        ulong combinedMask = Mask | other.Mask;
        ulong combinedTarget = Target | other.Target;
        int fixedHex = BitOperations.PopCount(combinedMask) / 4;
        return new KeyIdRule(string.Empty, fixedHex, combinedMask, combinedTarget);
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

    private readonly KeyIdRule[]? _rules;
    private readonly string[]? _sourceInputs;
    private readonly double? _cachedHitProbability;

    public bool MatchAnywhereInKeyId { get; init; }

    public IReadOnlyList<KeyIdRule> Rules =>
        _rules is { Length: > 1 }
            ? _rules
            : [new KeyIdRule(CanonicalMask, FixedHexLength, Mask, Target)];

    public IReadOnlyList<string> SourceInputs =>
        _sourceInputs is { Length: > 0 }
            ? _sourceInputs
            : [Suffix];

    public bool IsMultiRule => _rules is { Length: > 1 };
    public int EffectiveRuleCount => _rules is { Length: > 1 } ? _rules.Length : 1;
    public int MinFixedHexLength => _rules is { Length: > 1 } ? _rules.Min(r => r.FixedHexLength) : FixedHexLength;

    public uint MaskLow => (uint)(Mask & 0xFFFFFFFFul);
    public uint TargetLow => (uint)(Target & 0xFFFFFFFFul);
    public uint MaskHigh => (uint)(Mask >> 32);
    public uint TargetHigh => (uint)(Target >> 32);

    public double HitProbabilityPerCandidate =>
        _cachedHitProbability ?? (_rules is { Length: > 1 }
            ? ComputeUnionHitProbability(_rules)
            : Math.Pow(16.0, -FixedHexLength));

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
        double hitProbability)
        : this(suffix, canonicalMask, formattedDisplay, fixedHexLength, mask, target)
    {
        _rules = rules;
        _sourceInputs = sourceInputs;
        MatchAnywhereInKeyId = matchAnywhere;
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
               MatchAnywhereInKeyId == other.MatchAnywhereInKeyId;
    }

    public override int GetHashCode() =>
        HashCode.Combine(CanonicalMask, Suffix, FixedHexLength, Mask, Target, MatchAnywhereInKeyId);

    public bool Matches(ulong keyId)
    {
        if (_rules is { Length: > 1 } rules)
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
        if (_rules is { Length: > 1 } rules)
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

        double seconds = 1.0 / (q * hashesPerSecond);
        if (double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return TimeSpan.MaxValue;
        }

        double maxSeconds = TimeSpan.MaxValue.TotalSeconds - 1.0;
        return seconds >= maxSeconds ? TimeSpan.MaxValue : TimeSpan.FromSeconds(seconds);
    }

    public static KeyIdPattern Parse(string input) => Parse(input, matchAnywhere: false);

    public static KeyIdPattern Parse(string input, bool matchAnywhere)
    {
        if (!TryParse(input, matchAnywhere, out KeyIdPattern? pattern, out KeyIdValidationError error))
        {
            throw new ArgumentException($"Invalid Key ID pattern ({error}).", nameof(input));
        }

        return pattern!;
    }

    public static KeyIdPattern Parse(IReadOnlyList<string> inputs, bool matchAnywhere = false)
    {
        if (!TryParse(inputs, matchAnywhere, out KeyIdPattern? pattern, out KeyIdValidationError error))
        {
            throw new ArgumentException($"Invalid Key ID pattern ({error}).", nameof(inputs));
        }

        return pattern!;
    }

    public static string SerializeInputs(IReadOnlyList<string> entries, bool matchAnywhere)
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

            if (!string.IsNullOrEmpty(trimmed))
            {
                nonEmpty.Add(trimmed);
            }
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
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ([string.Empty], false);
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
            return ([string.Empty], matchAnywhere);
        }

        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].StartsWith('~'))
            {
                matchAnywhere = true;
                parts[i] = parts[i][1..].Trim();
            }
        }

        string[] filtered = parts.Where(p => !string.IsNullOrEmpty(p)).ToArray();
        return (filtered.Length > 0 ? filtered : [string.Empty], matchAnywhere);
    }

    public static bool TryParse(string? input, out KeyIdPattern? pattern, out KeyIdValidationError error) =>
        TryParse(input, matchAnywhere: false, out pattern, out error);

    public static bool TryParse(string? input, bool matchAnywhere, out KeyIdPattern? pattern, out KeyIdValidationError error)
    {
        pattern = null;

        if (string.IsNullOrWhiteSpace(input))
        {
            error = KeyIdValidationError.Empty;
            return false;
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
            return TryParseEntries(rawParts, effectiveAnywhere, out pattern, out error);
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

        return TryParseEntries(parts, effectiveAnywhere, out pattern, out error);
    }

    public static bool TryParse(IReadOnlyList<string>? inputs, bool matchAnywhere, out KeyIdPattern? pattern, out KeyIdValidationError error)
    {
        pattern = null;
        if (inputs is null || inputs.Count == 0)
        {
            error = KeyIdValidationError.Empty;
            return false;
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

            // Also split if a user pasted comma-separated targets into a single row.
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
            error = KeyIdValidationError.Empty;
            return false;
        }

        return TryParseEntries(nonEmpty, effectiveAnywhere, out pattern, out error);
    }

    private static bool TryParseEntries(
        IReadOnlyList<string> rawEntries,
        bool matchAnywhere,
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

        foreach (string raw in rawEntries)
        {
            if (!TryCleanSingleEntry(raw, out string cleaned, out KeyIdValidationError entryError))
            {
                error = entryError;
                return false;
            }

            if (matchAnywhere)
            {
                string core = cleaned.Trim('*');
                if (core.Length == 0)
                {
                    error = KeyIdValidationError.InvalidCharacters;
                    return false;
                }

                normalizedInputs.Add(core);
                int positions = KeyIdHexLength - core.Length + 1;
                for (int offset = 0; offset < positions; offset++)
                {
                    string canonical = new string('*', offset) + core + new string('*', KeyIdHexLength - offset - core.Length);
                    expandedRules.Add(CompileRule(canonical));
                }
            }
            else
            {
                string canonical = cleaned.PadLeft(KeyIdHexLength, '*');
                KeyIdRule rule = CompileRule(canonical);
                if (rule.FixedHexLength == 0)
                {
                    error = KeyIdValidationError.InvalidCharacters;
                    return false;
                }

                normalizedInputs.Add(canonical.TrimStart('*'));
                expandedRules.Add(rule);
            }
        }

        KeyIdRule[] reduced = DeduplicateAndReduce(expandedRules);
        if (reduced.Length == 0)
        {
            error = KeyIdValidationError.InvalidCharacters;
            return false;
        }

        if (reduced.Length > MaxExpandedRules)
        {
            error = KeyIdValidationError.TooManyRules;
            return false;
        }

        string[] uniqueSources = normalizedInputs.Distinct(StringComparer.Ordinal).ToArray();

        if (reduced.Length == 1 && !matchAnywhere && uniqueSources.Length == 1)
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
                hitProbability: Math.Pow(16.0, -only.FixedHexLength));
            error = KeyIdValidationError.None;
            return true;
        }

        // Canonical mask: single 16-hex mask if reduced to 1 rule, otherwise sorted comma-joined canonical masks.
        string combinedCanonical = reduced.Length == 1
            ? reduced[0].CanonicalMask
            : string.Join(",", reduced.Select(r => r.CanonicalMask));

        string serializedInput = SerializeInputs(uniqueSources, matchAnywhere);
        KeyIdRule lead = reduced[0];
        int minFixed = reduced.Min(r => r.FixedHexLength);
        string display = BuildFormattedDisplay(uniqueSources, reduced, matchAnywhere);
        double unionProb = reduced.Length == 1
            ? Math.Pow(16.0, -lead.FixedHexLength)
            : ComputeUnionHitProbability(reduced);

        pattern = new KeyIdPattern(
            serializedInput,
            combinedCanonical,
            display,
            reduced.Length == 1 ? lead.FixedHexLength : minFixed,
            lead.Mask,
            lead.Target,
            rules: reduced.Length > 1 ? reduced : null,
            sourceInputs: uniqueSources,
            matchAnywhere: matchAnywhere,
            hitProbability: unionProb);
        error = KeyIdValidationError.None;
        return true;
    }

    private static bool TryCleanSingleEntry(string raw, out string cleaned, out KeyIdValidationError error)
    {
        cleaned = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = KeyIdValidationError.Empty;
            return false;
        }

        var sb = new StringBuilder(raw.Length);
        bool hasInvalidChar = false;
        bool hasSeparatorOnly = false;
        int fixedCount = 0;

        foreach (char ch in raw)
        {
            if (char.IsWhiteSpace(ch))
            {
                continue;
            }

            if (ch == '-' || ch == '_')
            {
                hasSeparatorOnly = true;
                continue;
            }

            char upper = char.ToUpperInvariant(ch);
            if (upper == '*')
            {
                sb.Append('*');
                continue;
            }

            if (HexValue(upper) < 0)
            {
                hasInvalidChar = true;
            }
            else
            {
                fixedCount++;
            }

            sb.Append(upper);
        }

        cleaned = sb.ToString();
        if (cleaned.Length == 0)
        {
            error = hasSeparatorOnly ? KeyIdValidationError.InvalidCharacters : KeyIdValidationError.Empty;
            return false;
        }

        if (hasInvalidChar)
        {
            error = KeyIdValidationError.InvalidCharacters;
            return false;
        }

        if (cleaned.Length > KeyIdHexLength)
        {
            error = KeyIdValidationError.TooLong;
            return false;
        }

        if (fixedCount == 0)
        {
            error = KeyIdValidationError.InvalidCharacters;
            return false;
        }

        error = KeyIdValidationError.None;
        return true;
    }

    private static KeyIdRule CompileRule(string canonical16)
    {
        ulong mask = 0UL;
        ulong target = 0UL;
        int fixedCount = 0;
        foreach (char ch in canonical16)
        {
            mask <<= 4;
            target <<= 4;
            int hex = HexValue(ch);
            if (hex >= 0)
            {
                mask |= 0xFUL;
                target |= (ulong)(uint)hex;
                fixedCount++;
            }
        }

        return new KeyIdRule(canonical16, fixedCount, mask, target);
    }

    private static KeyIdRule[] DeduplicateAndReduce(List<KeyIdRule> rules)
    {
        // Sort shortest FixedHexLength first so broader rules subsume narrower ones cleanly.
        var ordered = rules
            .OrderBy(r => r.FixedHexLength)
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
                    : Format16Spaced(reduced[0].CanonicalMask);
            }

            return Format16Spaced(reduced[0].CanonicalMask);
        }

        string lead = sources[0];
        string prefix = matchAnywhere ? "~" : string.Empty;
        return $"{prefix}{lead} (+{sources.Length - 1})";
    }

    internal static double ComputeUnionHitProbability(IReadOnlyList<KeyIdRule> rules)
    {
        if (rules.Count == 0) return 0.0;
        if (rules.Count == 1) return Math.Pow(16.0, -rules[0].FixedHexLength);

        // Partition into connected components of the intersection (non-conflict) graph.
        // Rules in different components are mutually disjoint, so their probabilities add exactly.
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

    private static double ComputeComponentUnionProbability(List<KeyIdRule> component)
    {
        if (component.Count == 1)
        {
            return Math.Pow(16.0, -component[0].FixedHexLength);
        }

        // Partition by shared nibble positions: rules touching disjoint nibble sets are statistically independent.
        // P(A U B) = 1 - (1 - P(A))(1 - P(B)).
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

        // Exact DNF Shannon decomposition: split on the nibble that participates in the most rules,
        // or use pruned inclusion-exclusion for tiny clusters.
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
        // Base cases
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

        // Check if all rules are mutually disjoint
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

        // Pick nibble (0..15) appearing in the largest number of rules; branch on each distinct value appearing there
        // plus one consolidated "other" branch for all remaining hex digits.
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

        List<KeyIdRule> reducedCovered = ReduceMasksOnly(covered);
        double qCovered = reducedCovered.Count == 1
            ? Math.Pow(16.0, -reducedCovered[0].FixedHexLength)
            : ComputeUnionHitProbability(reducedCovered);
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
