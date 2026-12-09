import crypto from 'node:crypto';

export const SCHEMA_VERSION = 1;
export const CANONICAL_PATTERN_MASK = '1145141919810114';
export const EXPECTED_LOAD_STEPS = [
  0, 100, 95, 90, 85, 80, 75, 70, 65, 60, 55, 50, 45, 40, 35, 30, 25, 20, 15, 10, 5
];

const PII_PATTERNS = [
  /[A-Za-z]:\\+Users\\+/i,
  /\/Users\/[A-Za-z0-9._-]+\//,
  /\/home\/[A-Za-z0-9._-]+\//,
  /GPU-[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/i,
  /\b0000:[0-9a-f]{2}:[0-9a-f]{2}\.\d\b/i,
  /BEGIN PGP PRIVATE KEY BLOCK/i
];

function fmtFixed(n, digits) {
  return Number(n).toFixed(digits);
}

/**
 * Bit-for-bit identical canonical digest payload matching
 * PGPMint.Core.Search.CurveSubmissionDocument.BuildCanonicalDigestPayload.
 */
export function buildCanonicalDigestPayload(doc) {
  const lines = [];
  lines.push(
    `v${doc.schemaVersion}|${doc.appVersion}|${doc.measuredAtUtc}|` +
    `${doc.environment.osFamily}|${doc.environment.osVersion}|${doc.environment.arch}`
  );
  lines.push(
    `${doc.gpu.model}|${doc.gpu.slug}|${doc.gpu.vendor}|${doc.gpu.count}|` +
    `${doc.gpu.backend}|${doc.gpu.kernelVersion}|${doc.gpu.driverVersion}|` +
    `${doc.gpu.vramMiB}|${fmtFixed(doc.gpu.powerLimitEnforcedW, 1)}|` +
    `${fmtFixed(doc.gpu.powerLimitDefaultW, 1)}|${doc.gpu.powerCapBucket}`
  );
  lines.push(
    `${doc.workload.patternMask}|${doc.workload.sliding ? '1' : '0'}|` +
    `${doc.workload.settleSeconds}|${doc.workload.measureSeconds}|${doc.workload.stabilitySeconds}|` +
    `${doc.contentionAudit.preflightClean ? '1' : '0'}|` +
    `${doc.contentionAudit.midrunClean ? '1' : '0'}|` +
    `${doc.contentionAudit.uiIsolated ? '1' : '0'}`
  );

  for (const pt of doc.curve) {
    lines.push(
      `${pt.targetPct}|${fmtFixed(pt.actualGhps, 3)}|${fmtFixed(pt.powerMedianW, 2)}|` +
      `${fmtFixed(pt.mhpw, 2)}|${fmtFixed(pt.gpuUtilPct, 1)}|` +
      `${pt.grClockMhz ?? '-'}|${pt.memClockMhz ?? '-'}|` +
      `${pt.tempC ?? '-'}|${pt.pState ?? pt.pstate ?? '-'}`
    );
  }

  const st = doc.stability60s;
  lines.push(
    `stab|${st.durationSeconds}|${fmtFixed(st.meanGhps, 3)}|${fmtFixed(st.medianGhps, 3)}|` +
    `${fmtFixed(st.cvPercent, 2)}|${fmtFixed(st.meanPowerW, 2)}|` +
    `${st.thermalThrottleSamples}|${st.powerCapSamples}`
  );

  return lines.join('\n');
}

export function computeCanonicalDigest(doc) {
  const payload = buildCanonicalDigestPayload(doc);
  return crypto.createHash('sha256').update(payload, 'utf8').digest('hex');
}

export function computeBucketKey(doc) {
  const slug = String(doc.gpu.slug || 'unknown').toLowerCase();
  const count = Number(doc.gpu.count || 1);
  const backend = String(doc.gpu.backend || 'unknown').toLowerCase();
  const cap = String(doc.gpu.powerCapBucket || 'stock').toLowerCase();
  return `${slug}-x${count}-${backend}-${cap}`;
}

export function parseSemVerParts(v) {
  const m = String(v || '0.0.0').match(/^(\d+)\.(\d+)\.(\d+)/);
  if (!m) return [0, 0, 0];
  return [Number(m[1]), Number(m[2]), Number(m[3])];
}

export function validateSubmission(doc, rawJsonText = '') {
  const errors = [];
  const warnings = [];

  if (!doc || typeof doc !== 'object') {
    return { valid: false, errors: ['Root JSON must be an object.'], warnings };
  }

  const textToScan = rawJsonText || JSON.stringify(doc);
  if (Buffer.byteLength(textToScan, 'utf8') > 32768) {
    errors.push('Payload exceeds 32 KiB limit.');
  }
  for (const re of PII_PATTERNS) {
    if (re.test(textToScan)) {
      errors.push(`Sanitization check failed: matched forbidden PII/hardware-ID pattern ${re}.`);
    }
  }

  if (doc.schemaVersion !== SCHEMA_VERSION) {
    errors.push(`Unsupported schemaVersion: ${doc.schemaVersion} (expected ${SCHEMA_VERSION}).`);
  }
  if (!doc.appVersion || typeof doc.appVersion !== 'string') {
    errors.push('Missing appVersion.');
  }
  if (!doc.measuredAtUtc || Number.isNaN(Date.parse(doc.measuredAtUtc))) {
    errors.push('Invalid measuredAtUtc timestamp.');
  }

  if (!doc.environment || !['Windows', 'Linux', 'macOS', 'Other'].includes(doc.environment.osFamily)) {
    errors.push('Invalid environment.osFamily.');
  }

  const gpu = doc.gpu;
  if (!gpu || typeof gpu.model !== 'string' || gpu.model.trim().length < 2) {
    errors.push('Missing gpu.model.');
  } else {
    if (!/^[a-z0-9-]+$/.test(gpu.slug || '')) {
      errors.push(`Invalid gpu.slug: ${gpu.slug}`);
    }
    if (!Number.isInteger(gpu.count) || gpu.count < 1 || gpu.count > 16) {
      errors.push(`Invalid gpu.count: ${gpu.count}`);
    }
    if (!['Vulkan', 'OpenCL', 'Metal', 'DirectCompute'].includes(gpu.backend)) {
      errors.push(`Unsupported gpu.backend: ${gpu.backend}`);
    }
    if (!/^(stock|cap-\d+w|oc-\d+w)$/.test(gpu.powerCapBucket || '')) {
      errors.push(`Invalid gpu.powerCapBucket: ${gpu.powerCapBucket}`);
    }
  }

  const wl = doc.workload;
  if (!wl || wl.patternMask !== CANONICAL_PATTERN_MASK || wl.sliding !== false) {
    errors.push(`Workload must be canonical single non-sliding target (${CANONICAL_PATTERN_MASK}, sliding=false).`);
  }

  const audit = doc.contentionAudit;
  if (!audit || audit.preflightClean !== true || audit.midrunClean !== true) {
    errors.push('Contention audit failed: preflightClean and midrunClean must both be true.');
  }
  if (audit && audit.uiIsolated !== true) {
    warnings.push('UI isolation flag is false; submission will be ranked below UI-isolated runs.');
  }

  if (!Array.isArray(doc.curve) || doc.curve.length !== EXPECTED_LOAD_STEPS.length) {
    errors.push(`Curve must contain exactly ${EXPECTED_LOAD_STEPS.length} points (got ${doc.curve?.length ?? 0}).`);
  } else {
    for (let i = 0; i < EXPECTED_LOAD_STEPS.length; i++) {
      const pt = doc.curve[i];
      if (!pt || pt.targetPct !== EXPECTED_LOAD_STEPS[i]) {
        errors.push(`Curve index ${i} must have targetPct=${EXPECTED_LOAD_STEPS[i]} (got ${pt?.targetPct}).`);
        break;
      }
      if (!Number.isFinite(pt.actualGhps) || pt.actualGhps < 0 || pt.actualGhps > 5000) {
        errors.push(`Curve step ${pt.targetPct}% has invalid actualGhps=${pt.actualGhps}.`);
      }
      if (!Number.isFinite(pt.powerMedianW) || pt.powerMedianW < 0 || pt.powerMedianW > 5000) {
        errors.push(`Curve step ${pt.targetPct}% has invalid powerMedianW=${pt.powerMedianW}.`);
      }
      if (pt.targetPct > 0 && pt.powerMedianW > 1 && pt.actualGhps > 0) {
        const expectedMhpw = (pt.actualGhps * 1000) / pt.powerMedianW;
        const diffRatio = Math.abs(pt.mhpw - expectedMhpw) / Math.max(0.1, expectedMhpw);
        if (diffRatio > 0.05) {
          errors.push(`Curve step ${pt.targetPct}% mhpw (${pt.mhpw}) inconsistent with GH/s / W (${expectedMhpw.toFixed(2)}).`);
        }
      }
    }

    const fullPt = doc.curve.find((p) => p.targetPct === 100);
    if (!fullPt || fullPt.actualGhps <= 0) {
      errors.push('100% load step must have actualGhps > 0.');
    } else {
      // Physics monotonicity check across descending steps 100% -> 5%:
      // authoritative runs must not exhibit throughput regressions as target load rises.
      const inversions = [];
      for (let i = 1; i < doc.curve.length - 1; i++) {
        const hi = doc.curve[i];
        const lo = doc.curve[i + 1];
        if (lo.actualGhps > hi.actualGhps * 1.03 + 0.05) {
          inversions.push(`${hi.targetPct}% (${hi.actualGhps} GH/s) < ${lo.targetPct}% (${lo.actualGhps} GH/s)`);
        }
      }
      if (inversions.length > 0) {
        errors.push(`Throughput failed monotonicity physics check (${inversions.join('; ')}).`);
      }
    }
  }

  const st = doc.stability60s;
  if (!st || st.durationSeconds < 30 || !Number.isFinite(st.meanGhps) || st.meanGhps <= 0) {
    errors.push('Invalid stability60s summary (requires durationSeconds >= 30 and meanGhps > 0).');
  } else {
    if (!Number.isFinite(st.cvPercent) || st.cvPercent < 0 || st.cvPercent > 35) {
      errors.push(`stability60s.cvPercent out of valid range [0, 35]: ${st.cvPercent}`);
    }
    const fullPt = Array.isArray(doc.curve) ? doc.curve.find((p) => p.targetPct === 100) : null;
    if (fullPt && fullPt.actualGhps > 0) {
      const ratio = st.meanGhps / fullPt.actualGhps;
      if (ratio < 0.65 || ratio > 1.25) {
        errors.push(`60s mean (${st.meanGhps}) diverges unreasonably from 100% curve (${fullPt.actualGhps}).`);
      }
    }
    if (st.thermalThrottleSamples > 0) {
      warnings.push(`Thermal throttling observed on ${st.thermalThrottleSamples}/${st.durationSeconds}s samples.`);
    }
  }

  if (errors.length === 0) {
    const expectedDigest = computeCanonicalDigest(doc);
    if (String(doc.contentSha256 || '').toLowerCase() !== expectedDigest) {
      errors.push(`contentSha256 mismatch (got ${doc.contentSha256}, expected ${expectedDigest}).`);
    }
  }

  return { valid: errors.length === 0, errors, warnings };
}

/**
 * Computes a deterministic quality score inside the same GPU bucket so aggregation
 * always selects the most stable, unthrottled, highest-reference-value curve.
 */
export function scoreSubmission(doc, bucketStats) {
  const [maj, min] = parseSemVerParts(doc.appVersion);
  const st = doc.stability60s;
  const full = doc.curve.find((p) => p.targetPct === 100) ?? doc.curve[doc.curve.length - 1];

  // 1. Cleanliness & thermal steadiness tier
  const thermalPenalty = st.thermalThrottleSamples === 0 ? 1.0 : Math.max(0.55, 1.0 - (st.thermalThrottleSamples / Math.max(1, st.durationSeconds)) * 0.45);
  const uiBonus = doc.contentionAudit.uiIsolated ? 1.03 : 0.95;

  // 2. Stability reward: lower CV% is strongly preferred (CV <= 1% near 1.0, CV 5% ~ 0.80)
  const stabilityFactor = 1.0 / (1.0 + Math.max(0, st.cvPercent) * 0.06);

  // 3. Relative performance & efficiency within bucket (normalized so no single unit dominates)
  const normGhps = bucketStats.maxMeanGhps > 0 ? st.meanGhps / bucketStats.maxMeanGhps : 1.0;
  const normMhpw = bucketStats.maxMhpw > 0 && full.mhpw > 0 ? full.mhpw / bucketStats.maxMhpw : 1.0;
  const perfFactor = 0.65 * normGhps + 0.35 * normMhpw;

  // 4. Slight preference for newer major.minor kernel generations
  const versionBonus = 1.0 + Math.min(0.15, (maj * 10 + min) * 0.005);

  return Number((100.0 * thermalPenalty * uiBonus * (0.55 * stabilityFactor + 0.45 * perfFactor) * versionBonus).toFixed(4));
}
