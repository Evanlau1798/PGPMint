import Foundation

public enum KeyIdValidationStatus: Equatable {
    case valid(suffix: String, canonicalMask: String, formattedDisplay: String, fixedHexLength: Int)
    case empty
    case invalidCharacters
    case tooLong
}

public struct KeyIdRuleSpec: Equatable, Sendable {
    public let canonicalMask: String
    public let fixedHexLength: Int
    public let mask: UInt64
    public let target: UInt64

    public init(canonicalMask: String, fixedHexLength: Int, mask: UInt64, target: UInt64) {
        self.canonicalMask = canonicalMask
        self.fixedHexLength = fixedHexLength
        self.mask = mask
        self.target = target
    }

    public func matchesKeyIdHex(_ keyIdHex: String) -> Bool {
        let trimmed = keyIdHex.trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmed.count == 16, let val = UInt64(trimmed, radix: 16) else { return false }
        return (val & mask) == target
    }

    internal func subsumes(_ other: KeyIdRuleSpec) -> Bool {
        (other.mask & mask) == mask && (other.target & mask) == target
    }
}

public struct ParsedTargetPattern: Equatable, Sendable {
    public let serializedInput: String
    public let canonicalMask: String
    public let formattedDisplay: String
    public let fullSummaryDisplay: String
    public let fixedHexLength: Int
    public let effectiveRuleCount: Int
    public let matchAnywhereInKeyId: Bool
    public let hitProbabilityPerCandidate: Double
    public let rules: [KeyIdRuleSpec]

    public func matchesKeyIdHex(_ keyIdHex: String) -> Bool {
        rules.contains { $0.matchesKeyIdHex(keyIdHex) }
    }
}

public enum MultiTargetValidationStatus: Equatable, Sendable {
    case valid(ParsedTargetPattern)
    case empty
    case invalidCharacters
    case tooLong
    case tooManyRules
}

public struct EtaFormatStrings: Equatable, Sendable {
    public let lessThanTenthSec: String
    public let secondsFormat: String
    public let minutesFormat: String
    public let hoursFormat: String
    public let daysFormat: String
    public let yearsFormat: String
    public let kiloYearsFormat: String
    public let overMillionYears: String

    public init(
        lessThanTenthSec: String,
        secondsFormat: String,
        minutesFormat: String,
        hoursFormat: String,
        daysFormat: String,
        yearsFormat: String,
        kiloYearsFormat: String,
        overMillionYears: String
    ) {
        self.lessThanTenthSec = lessThanTenthSec
        self.secondsFormat = secondsFormat
        self.minutesFormat = minutesFormat
        self.hoursFormat = hoursFormat
        self.daysFormat = daysFormat
        self.yearsFormat = yearsFormat
        self.kiloYearsFormat = kiloYearsFormat
        self.overMillionYears = overMillionYears
    }

    public static let english = EtaFormatStrings(
        lessThanTenthSec: "<0.1s",
        secondsFormat: "~{0}s",
        minutesFormat: "~{0}m",
        hoursFormat: "~{0}h",
        daysFormat: "~{0}d",
        yearsFormat: "~{0}y",
        kiloYearsFormat: "~{0}ky",
        overMillionYears: ">1My"
    )

    public static let traditionalChinese = EtaFormatStrings(
        lessThanTenthSec: "<0.1 \u{79D2}",
        secondsFormat: "~{0} \u{79D2}",
        minutesFormat: "~{0} \u{5206}",
        hoursFormat: "~{0} \u{5C0F}\u{6642}",
        daysFormat: "~{0} \u{5929}",
        yearsFormat: "~{0} \u{5E74}",
        kiloYearsFormat: "~{0} \u{5343}\u{5E74}",
        overMillionYears: ">100 \u{842C}\u{5E74}"
    )
}

public struct EtaTooltipStrings: Equatable, Sendable {
    public let milestoneFormat: String
    public let meanFallbackFormat: String
    public let medianFormat: String
    public let meanFormat: String
    public let p90Format: String
    public let p99Format: String
    public let effectiveRateFormat: String
    public let memorylessNote: String

    public init(
        milestoneFormat: String,
        meanFallbackFormat: String,
        medianFormat: String,
        meanFormat: String,
        p90Format: String,
        p99Format: String,
        effectiveRateFormat: String,
        memorylessNote: String
    ) {
        self.milestoneFormat = milestoneFormat
        self.meanFallbackFormat = meanFallbackFormat
        self.medianFormat = medianFormat
        self.meanFormat = meanFormat
        self.p90Format = p90Format
        self.p99Format = p99Format
        self.effectiveRateFormat = effectiveRateFormat
        self.memorylessNote = memorylessNote
    }

    public static let english = EtaTooltipStrings(
        milestoneFormat: "To reach {0}% cumulative chance: {1}",
        meanFallbackFormat: "Expected average wait: {0}",
        medianFormat: "50% median: {0}",
        meanFormat: "Average (63.2%): {0}",
        p90Format: "90% conservative: {0}",
        p99Format: "99% upper bound: {0}",
        effectiveRateFormat: "Effective rate: {0}",
        memorylessNote: "Each hash is an independent random trial (memoryless)."
    )
}

public enum Formatting {
    public static let maxInputEntries = 16
    public static let maxExpandedRules = 64

    private static let superscriptDigits: [Character] = [
        "\u{2070}", "\u{00B9}", "\u{00B2}", "\u{00B3}", "\u{2074}",
        "\u{2075}", "\u{2076}", "\u{2077}", "\u{2078}", "\u{2079}"
    ]

    public static func toSuperscript(_ value: Int) -> String {
        let raw = String(value)
        var result = ""
        for ch in raw {
            if ch == "-" {
                result.append("\u{207B}")
            } else if let digit = ch.wholeNumberValue, digit >= 0, digit <= 9 {
                result.append(superscriptDigits[digit])
            }
        }
        return result
    }

    public static func validateKeyIdSuffix(_ input: String) -> KeyIdValidationStatus {
        if input.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            return .empty
        }
        var cleaned = ""
        var hasInvalid = false
        var hasSeparatorOnly = false
        var fixedCount = 0
        for scalar in input.unicodeScalars {
            if CharacterSet.whitespacesAndNewlines.contains(scalar) {
                continue
            }
            let ch = Character(scalar)
            if ch == "-" || ch == "_" {
                hasSeparatorOnly = true
                continue
            }
            let upper = Character(String(ch).uppercased())
            if upper == "*" {
                cleaned.append("*")
            } else if isHex(upper) {
                cleaned.append(upper)
                fixedCount += 1
            } else {
                hasInvalid = true
                cleaned.append(upper)
            }
        }
        if cleaned.isEmpty {
            return hasSeparatorOnly ? .invalidCharacters : .empty
        }
        if hasInvalid || fixedCount == 0 {
            return .invalidCharacters
        }
        if cleaned.count > 16 {
            return .tooLong
        }
        let padCount = max(0, 16 - cleaned.count)
        let canonical = String(repeating: "*", count: padCount) + cleaned
        let suffix = String(canonical.drop(while: { $0 == "*" }))
        let formatted = formatSpaced16(canonical)
        return .valid(suffix: suffix, canonicalMask: canonical, formattedDisplay: formatted, fixedHexLength: fixedCount)
    }

    public static func splitSerializedInput(_ raw: String) -> (entries: [String], matchAnywhere: Bool) {
        var trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.isEmpty {
            return ([""], false)
        }
        var matchAnywhere = false
        if trimmed.hasPrefix("~") {
            matchAnywhere = true
            trimmed = String(trimmed.dropFirst()).trimmingCharacters(in: .whitespacesAndNewlines)
        }
        let separators = CharacterSet(charactersIn: ",;\r\n")
        var parts: [String] = []
        for rawPart in trimmed.components(separatedBy: separators) {
            var part = rawPart.trimmingCharacters(in: .whitespacesAndNewlines)
            if part.isEmpty { continue }
            if part.hasPrefix("~") {
                matchAnywhere = true
                part = String(part.dropFirst()).trimmingCharacters(in: .whitespacesAndNewlines)
            }
            if !part.isEmpty {
                parts.append(part)
            }
        }
        return (parts.isEmpty ? [""] : parts, matchAnywhere)
    }

    public static func serializeTargetInputs(_ entries: [String], matchAnywhere: Bool) -> String {
        var cleaned: [String] = []
        for entry in entries {
            var trimmed = entry.trimmingCharacters(in: .whitespacesAndNewlines)
            if trimmed.hasPrefix("~") {
                trimmed = String(trimmed.dropFirst()).trimmingCharacters(in: .whitespacesAndNewlines)
            }
            if !trimmed.isEmpty {
                cleaned.append(trimmed)
            }
        }
        let joined = cleaned.joined(separator: ",")
        if joined.isEmpty { return "" }
        return matchAnywhere ? "~\(joined)" : joined
    }

    public static func validateTargetPatterns(_ inputs: [String], matchAnywhere: Bool) -> MultiTargetValidationStatus {
        var effectiveAnywhere = matchAnywhere
        var rawEntries: [String] = []
        let separators = CharacterSet(charactersIn: ",;\r\n")

        for input in inputs {
            var trimmed = input.trimmingCharacters(in: .whitespacesAndNewlines)
            if trimmed.isEmpty { continue }
            if trimmed.hasPrefix("~") {
                effectiveAnywhere = true
                trimmed = String(trimmed.dropFirst()).trimmingCharacters(in: .whitespacesAndNewlines)
            }
            for sub in trimmed.components(separatedBy: separators) {
                var part = sub.trimmingCharacters(in: .whitespacesAndNewlines)
                if part.isEmpty { continue }
                if part.hasPrefix("~") {
                    effectiveAnywhere = true
                    part = String(part.dropFirst()).trimmingCharacters(in: .whitespacesAndNewlines)
                }
                if !part.isEmpty {
                    rawEntries.append(part)
                }
            }
        }

        if rawEntries.isEmpty {
            return .empty
        }
        if rawEntries.count > maxInputEntries {
            return .tooManyRules
        }

        var normalizedInputs: [String] = []
        var expandedRules: [KeyIdRuleSpec] = []

        for raw in rawEntries {
            switch cleanSingleEntry(raw) {
            case .empty:
                return .empty
            case .invalidCharacters:
                return .invalidCharacters
            case .tooLong:
                return .tooLong
            case .cleaned(let cleaned):
                if effectiveAnywhere {
                    let core = cleaned.trimmingCharacters(in: CharacterSet(charactersIn: "*"))
                    if core.isEmpty {
                        return .invalidCharacters
                    }
                    normalizedInputs.append(core)
                    let positions = 16 - core.count + 1
                    for offset in 0..<positions {
                        let canonical = String(repeating: "*", count: offset) + core + String(repeating: "*", count: 16 - offset - core.count)
                        expandedRules.append(compileRule(canonical))
                    }
                } else {
                    let canonical = String(repeating: "*", count: max(0, 16 - cleaned.count)) + cleaned
                    let rule = compileRule(canonical)
                    if rule.fixedHexLength == 0 {
                        return .invalidCharacters
                    }
                    normalizedInputs.append(String(canonical.drop(while: { $0 == "*" })))
                    expandedRules.append(rule)
                }
            }
        }

        let ordered = expandedRules.sorted { a, b in
            if a.fixedHexLength != b.fixedHexLength { return a.fixedHexLength < b.fixedHexLength }
            return a.canonicalMask < b.canonicalMask
        }
        var kept: [KeyIdRuleSpec] = []
        for candidate in ordered {
            if !kept.contains(where: { $0.subsumes(candidate) }) {
                kept.append(candidate)
            }
        }
        kept.sort { $0.canonicalMask < $1.canonicalMask }

        if kept.isEmpty {
            return .invalidCharacters
        }
        if kept.count > maxExpandedRules {
            return .tooManyRules
        }

        var uniqueSources: [String] = []
        for src in normalizedInputs where !uniqueSources.contains(src) {
            uniqueSources.append(src)
        }

        let serialized = serializeTargetInputs(uniqueSources, matchAnywhere: effectiveAnywhere)
        let combinedCanonical = kept.count == 1 ? kept[0].canonicalMask : kept.map(\.canonicalMask).joined(separator: ",")
        let minFixed = kept.map(\.fixedHexLength).min() ?? kept[0].fixedHexLength

        let display: String
        if uniqueSources.count == 1 {
            if effectiveAnywhere && kept.count > 1 {
                display = "~\(uniqueSources[0]) (\(kept.count)x)"
            } else {
                display = formatSpaced16(kept[0].canonicalMask)
            }
        } else if effectiveAnywhere {
            display = "~\(uniqueSources[0]) +\(uniqueSources.count - 1) (\(kept.count)x)"
        } else {
            display = "\(uniqueSources[0]) +\(uniqueSources.count - 1)"
        }

        let fullSummary: String
        let joinedSources = uniqueSources.joined(separator: ", ")
        if effectiveAnywhere {
            fullSummary = "~\(joinedSources) (\(kept.count)x)"
        } else if uniqueSources.count > 1 {
            fullSummary = "\(joinedSources) (\(kept.count))"
        } else {
            fullSummary = display
        }

        let hitProb: Double
        if kept.count == 1 {
            hitProb = pow(16.0, Double(-kept[0].fixedHexLength))
        } else {
            var complement = 1.0
            for r in kept {
                complement *= (1.0 - pow(16.0, Double(-r.fixedHexLength)))
            }
            hitProb = min(max(1.0 - complement, 0.0), 1.0)
        }

        return .valid(ParsedTargetPattern(
            serializedInput: serialized,
            canonicalMask: combinedCanonical,
            formattedDisplay: display,
            fullSummaryDisplay: fullSummary,
            fixedHexLength: kept.count == 1 ? kept[0].fixedHexLength : minFixed,
            effectiveRuleCount: kept.count,
            matchAnywhereInKeyId: effectiveAnywhere,
            hitProbabilityPerCandidate: hitProb,
            rules: kept
        ))
    }

    private enum CleanSingleEntryResult {
        case cleaned(String)
        case empty
        case invalidCharacters
        case tooLong
    }

    private static func cleanSingleEntry(_ input: String) -> CleanSingleEntryResult {
        if input.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            return .empty
        }
        var cleaned = ""
        var hasInvalid = false
        var hasSeparatorOnly = false
        var fixedCount = 0
        for scalar in input.unicodeScalars {
            if CharacterSet.whitespacesAndNewlines.contains(scalar) { continue }
            let ch = Character(scalar)
            if ch == "-" || ch == "_" {
                hasSeparatorOnly = true
                continue
            }
            let upper = Character(String(ch).uppercased())
            if upper == "*" {
                cleaned.append("*")
            } else if isHex(upper) {
                cleaned.append(upper)
                fixedCount += 1
            } else {
                hasInvalid = true
                cleaned.append(upper)
            }
        }
        if cleaned.isEmpty {
            return hasSeparatorOnly ? .invalidCharacters : .empty
        }
        if hasInvalid || fixedCount == 0 {
            return .invalidCharacters
        }
        if cleaned.count > 16 {
            return .tooLong
        }
        return .cleaned(cleaned)
    }

    private static func compileRule(_ canonical16: String) -> KeyIdRuleSpec {
        var mask: UInt64 = 0
        var target: UInt64 = 0
        var fixedCount = 0
        for ch in canonical16 {
            mask <<= 4
            target <<= 4
            if let hexVal = UInt64(String(ch), radix: 16) {
                mask |= 0xF
                target |= hexVal
                fixedCount += 1
            }
        }
        return KeyIdRuleSpec(canonicalMask: canonical16, fixedHexLength: fixedCount, mask: mask, target: target)
    }

    public static func previewForDraft(_ input: String) -> String {
        switch validateKeyIdSuffix(input) {
        case .valid(_, _, let formatted, _):
            return formatted
        default:
            return "**** **** **** ****"
        }
    }

    public static func formatKeyIdSpaced(_ keyId16: String) -> String {
        guard keyId16.count == 16 else { return keyId16 }
        return formatSpaced16(keyId16)
    }

    private static func formatSpaced16(_ s: String) -> String {
        let chars = Array(s)
        guard chars.count == 16 else { return s }
        return "\(String(chars[0..<4])) \(String(chars[4..<8])) \(String(chars[8..<12])) \(String(chars[12..<16]))"
    }

    private static func isHex(_ ch: Character) -> Bool {
        ("0"..."9").contains(ch) || ("A"..."F").contains(ch)
    }

    public static func formatHashRateValue(_ hps: Double) -> String {
        if !hps.isFinite || hps <= 0 { return "0.00" }
        let ghs = hps / 1_000_000_000.0
        if ghs >= 100.0 { return String(format: "%.1f", ghs) }
        if ghs >= 1.0 { return String(format: "%.2f", ghs) }
        if ghs >= 0.01 { return String(format: "%.3f", ghs) }
        return String(format: "%.1f", hps / 1_000_000.0)
    }

    public static func formatHashRateUnit(_ hps: Double) -> String {
        (hps > 0 && hps < 10_000_000.0) ? "MH/s" : "GH/s"
    }

    public static func formatHashRateCompact(_ hps: Double) -> String {
        if !hps.isFinite || hps <= 0 { return "0.00 GH/s" }
        if hps < 10_000_000.0 {
            return String(format: "%.1f MH/s", hps / 1_000_000.0)
        }
        let ghs = hps / 1_000_000_000.0
        return ghs >= 100.0 ? String(format: "%.1f GH/s", ghs) : String(format: "%.2f GH/s", ghs)
    }

    public static func formatWatts(_ watts: Double) -> String {
        if !watts.isFinite || watts <= 0 { return "0 W" }
        return watts >= 100.0 ? String(format: "%.0f W", watts) : String(format: "%.1f W", watts)
    }

    public static func formatEfficiencyPerWatt(_ hashesPerWatt: Double) -> String {
        if !hashesPerWatt.isFinite || hashesPerWatt <= 0 { return "0.0 MH/W" }
        let mhpw = hashesPerWatt / 1_000_000.0
        if (mhpw * 10.0).rounded() / 10.0 >= 100.0 {
            let ghpw = hashesPerWatt / 1_000_000_000.0
            if (ghpw * 100.0).rounded() / 100.0 >= 100.0 {
                return String(format: "%.1f GH/W", ghpw)
            }
            return String(format: "%.2f GH/W", ghpw)
        }
        if (mhpw * 100.0).rounded() / 100.0 >= 1.0 {
            return String(format: "%.1f MH/W", mhpw)
        }
        return String(format: "%.2f MH/W", mhpw)
    }

    public static func formatCheckedCount(_ count: UInt64) -> String {
        if count < 10_000 {
            return "\(formatDecimalInteger(count)) H"
        }
        var exp = Int(floor(log10(Double(count))))
        var mantissa = Double(count) / pow(10.0, Double(exp))
        if (mantissa * 100.0).rounded() / 100.0 >= 10.0 {
            exp += 1
            mantissa = 1.0
        }
        return String(format: "%.2f \u{00D7} 10^%d H", mantissa, exp)
    }

    public static func formatCheckedCountExact(_ count: UInt64) -> String {
        "\(formatDecimalInteger(count)) H"
    }

    private static func formatDecimalInteger(_ count: UInt64) -> String {
        let formatter = NumberFormatter()
        formatter.numberStyle = .decimal
        formatter.usesGroupingSeparator = true
        formatter.groupingSeparator = ","
        formatter.groupingSize = 3
        formatter.locale = Locale(identifier: "en_US")
        return formatter.string(from: NSNumber(value: count)) ?? "\(count)"
    }

    public static func formatProbability(_ probability: Double) -> String {
        if !probability.isFinite || probability <= 0 { return "0.00%" }
        let pct = min(max(probability, 0.0), 1.0) * 100.0
        if pct >= 99.995 { return "99.99%" }
        if pct >= 10.0 { return String(format: "%.2f%%", pct) }
        if pct >= 0.01 { return String(format: "%.3f%%", pct) }
        if pct >= 0.0001 { return String(format: "%.4f%%", pct) }
        var exp = Int(floor(log10(pct)))
        var mantissa = exp < -300
            ? (pct * 1e20) / pow(10.0, Double(exp + 20))
            : pct / pow(10.0, Double(exp))
        if (mantissa * 100.0).rounded() / 100.0 >= 10.0 {
            exp += 1
            mantissa = 1.0
        }
        return String(format: "%.2f\u{00D7}10^%d%%", mantissa, exp)
    }

    public static func formatLabeledProbability(_ probability: Double, prefix: String) -> String {
        let value = formatProbability(probability)
        let trimmed = prefix.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed.isEmpty ? value : "\(trimmed) \(value)"
    }

    public static func formatSingleHashProbabilityDetail(_ fixedHexLength: Int) -> String {
        let k = min(max(fixedHexLength, 1), 16)
        let singleProb = pow(16.0, Double(-k))
        var exp = Int(floor(log10(singleProb)))
        var mantissa = singleProb / pow(10.0, Double(exp))
        if (mantissa * 100.0).rounded() / 100.0 >= 10.0 {
            exp += 1
            mantissa = 1.0
        }
        return String(format: "1 / 16%@ (\u{2248} %.2f \u{00D7} 10%@)", toSuperscript(k), mantissa, toSuperscript(exp))
    }

    public static func formatSingleHashProbabilityDetail(_ pattern: ParsedTargetPattern) -> String {
        if pattern.effectiveRuleCount <= 1 {
            return formatSingleHashProbabilityDetail(pattern.fixedHexLength)
        }
        let singleProb = min(max(pattern.hitProbabilityPerCandidate, Double.leastNormalMagnitude), 1.0)
        var exp = Int(floor(log10(singleProb)))
        var mantissa = singleProb / pow(10.0, Double(exp))
        if (mantissa * 100.0).rounded() / 100.0 >= 10.0 {
            exp += 1
            mantissa = 1.0
        }
        return String(format: "%dx (\u{2248} %.2f \u{00D7} 10%@)", pattern.effectiveRuleCount, mantissa, toSuperscript(exp))
    }

    public static func formatEta(seconds: Double?, isChinese: Bool) -> String {
        formatEta(seconds: seconds, formats: isChinese ? .traditionalChinese : .english)
    }

    public static func formatEta(seconds: Double?, formats: EtaFormatStrings) -> String {
        guard let seconds, seconds.isFinite, seconds >= 0 else { return "\u{2014}" }
        if seconds < 0.1 { return formats.lessThanTenthSec }
        if seconds < 60.0 { return formatEtaNumber(formats.secondsFormat, value: seconds) }
        let minutes = seconds / 60.0
        if minutes < 60.0 { return formatEtaNumber(formats.minutesFormat, value: minutes) }
        let hours = minutes / 60.0
        if hours < 24.0 { return formatEtaNumber(formats.hoursFormat, value: hours) }
        let days = hours / 24.0
        if days < 365.25 { return formatEtaNumber(formats.daysFormat, value: days) }
        let years = days / 365.25
        if years < 1_000.0 { return formatEtaNumber(formats.yearsFormat, value: years) }
        if years < 1_000_000.0 { return formatEtaNumber(formats.kiloYearsFormat, value: years / 1_000.0) }
        return formats.overMillionYears
    }

    private static func formatEtaNumber(_ template: String, value: Double) -> String {
        let num = String(format: "%.1f", locale: Locale(identifier: "en_US_POSIX"), value)
        return template.replacingOccurrences(of: "{0}", with: num)
    }

    public static func formatEtaCompact(seconds: Double?) -> String {
        guard let seconds, !seconds.isNaN, seconds >= 0 else { return "\u{2014}" }
        if !seconds.isFinite { return ">1My" }
        if seconds < 1.0 { return "<1s" }

        if seconds < 3600.0 {
            let totalSec = Int64(seconds.rounded())
            if totalSec < 60 {
                return "~\(totalSec)s"
            }
            if totalSec < 3600 {
                let m = totalSec / 60
                let s = totalSec % 60
                return String(format: "~%lldm%02llds", locale: Locale(identifier: "en_US_POSIX"), m, s)
            }
            return "~1h00m"
        }

        if seconds < 86_400.0 {
            let totalMin = Int64((seconds / 60.0).rounded())
            if totalMin < 1440 {
                let h = totalMin / 60
                let m = totalMin % 60
                return String(format: "~%lldh%02lldm", locale: Locale(identifier: "en_US_POSIX"), h, m)
            }
            return "~1d00h"
        }

        let secondsPerYear = 365.25 * 86_400.0
        if seconds < secondsPerYear {
            let totalHours = Int64((seconds / 3600.0).rounded())
            let d = totalHours / 24
            let h = totalHours % 24
            if d < 365 {
                return String(format: "~%lldd%02lldh", locale: Locale(identifier: "en_US_POSIX"), d, h)
            }
            return "~1y00d"
        }

        let years = seconds / secondsPerYear
        if years < 100.0 {
            let exactDays = seconds / 86_400.0
            var y = Int64(floor(exactDays / 365.25))
            var remDays = Int64((exactDays - (Double(y) * 365.25)).rounded())
            if remDays < 0 { remDays = 0 }
            if remDays >= 365 {
                y += 1
                remDays = 0
            }
            if y < 100 {
                return String(format: "~%lldy%02lldd", locale: Locale(identifier: "en_US_POSIX"), y, remDays)
            }
        }

        if years < 1_000.0 {
            let roundedYears = (years * 10.0).rounded() / 10.0
            if roundedYears < 1_000.0 {
                return String(format: "~%.1fy", locale: Locale(identifier: "en_US_POSIX"), roundedYears)
            }
        }

        if years < 1_000_000.0 {
            let ky = ((years / 1_000.0) * 10.0).rounded() / 10.0
            if ky < 1_000.0 {
                return String(format: "~%.1fky", locale: Locale(identifier: "en_US_POSIX"), ky)
            }
        }

        return ">1My"
    }

    public static func buildEtaTooltip(_ prediction: HostTimePredictionDto?, strings: EtaTooltipStrings) -> String? {
        guard let prediction, prediction.displayWaitSeconds != nil else { return nil }
        var lines: [String] = []
        lines.reserveCapacity(7)

        if let milestone = prediction.nextMilestoneProbability,
           milestone.isFinite,
           milestone > 0.0,
           milestone < 1.0,
           let remaining = prediction.remainingToMilestoneSeconds {
            let pct = Int((milestone * 100.0).rounded())
            lines.append(replacePlaceholders(strings.milestoneFormat, "\(pct)", formatEtaCompact(seconds: remaining)))
            lines.append(replacePlaceholders(strings.medianFormat, formatEtaCompact(seconds: prediction.medianWaitSeconds)))
            lines.append(replacePlaceholders(strings.meanFormat, formatEtaCompact(seconds: prediction.meanWaitSeconds)))
        } else {
            lines.append(replacePlaceholders(
                strings.meanFallbackFormat,
                formatEtaCompact(seconds: prediction.meanWaitSeconds ?? prediction.displayWaitSeconds)
            ))
            lines.append(replacePlaceholders(strings.medianFormat, formatEtaCompact(seconds: prediction.medianWaitSeconds)))
        }

        lines.append(replacePlaceholders(strings.p90Format, formatEtaCompact(seconds: prediction.p90WaitSeconds)))
        lines.append(replacePlaceholders(strings.p99Format, formatEtaCompact(seconds: prediction.p99WaitSeconds)))
        lines.append(replacePlaceholders(strings.effectiveRateFormat, formatHashRateCompact(prediction.effectiveHps)))

        if !strings.memorylessNote.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            lines.append(strings.memorylessNote)
        }

        return lines.joined(separator: "\n")
    }

    private static func replacePlaceholders(_ template: String, _ args: String...) -> String {
        var result = template
        for (index, arg) in args.enumerated() {
            result = result.replacingOccurrences(of: "{\(index)}", with: arg)
        }
        return result
    }
}
