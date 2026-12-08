#!/usr/bin/env node
import fs from 'node:fs';
import path from 'node:path';
import { computeBucketKey, scoreSubmission, validateSubmission } from './curve-schema.mjs';

const args = process.argv.slice(2);
const files = [];
let existingCurvesPath = null;
let markdownOutPath = null;

for (let i = 0; i < args.length; i++) {
  if (args[i] === '--existing-curves' && i + 1 < args.length) {
    existingCurvesPath = args[++i];
  } else if (args[i] === '--markdown-out' && i + 1 < args.length) {
    markdownOutPath = args[++i];
  } else {
    files.push(args[i]);
  }
}

if (files.length === 0) {
  console.error('Usage: node validate-submission.mjs [--existing-curves PATH] [--markdown-out PATH] <file1.json> [...]');
  process.exit(1);
}

let existingByBucket = new Map();
if (existingCurvesPath && fs.existsSync(existingCurvesPath)) {
  try {
    const agg = JSON.parse(fs.readFileSync(existingCurvesPath, 'utf8'));
    for (const entry of agg.entries || []) {
      existingByBucket.set(entry.bucketKey, entry);
    }
  } catch (err) {
    console.warn(`Warning: unable to parse existing curves file: ${err.message}`);
  }
}

let allValid = true;
const mdLines = ['## PGPMint Zero-Trust Curve Verification Report', ''];

for (const filePath of files) {
  const normalized = filePath.replace(/\\/g, '/');
  if (!/^submissions\/[a-z0-9-]+\/[a-z0-9._-]+\.json$/i.test(normalized)) {
    allValid = false;
    mdLines.push(`- **FAIL** \`${normalized}\`: Path must match \`submissions/<gpu-slug>/<file>.json\`.`);
    console.error(`FAIL ${normalized}: invalid submission path`);
    continue;
  }

  let raw;
  let doc;
  try {
    raw = fs.readFileSync(filePath, 'utf8');
    doc = JSON.parse(raw);
  } catch (err) {
    allValid = false;
    mdLines.push(`- **FAIL** \`${normalized}\`: Invalid JSON (${err.message}).`);
    console.error(`FAIL ${normalized}: ${err.message}`);
    continue;
  }

  const res = validateSubmission(doc, raw);
  if (!res.valid) {
    allValid = false;
    mdLines.push(`- **FAIL** \`${normalized}\`:`);
    for (const e of res.errors) {
      mdLines.push(`  - ${e}`);
      console.error(`FAIL ${normalized}: ${e}`);
    }
    continue;
  }

  const bucketKey = computeBucketKey(doc);
  const full = doc.curve.find((p) => p.targetPct === 100);
  const existing = existingByBucket.get(bucketKey);
  let comparison = 'New GPU bucket (will become first canonical curve).';
  if (existing) {
    const maxMeanGhps = Math.max(existing.stability60s.meanGhps, doc.stability60s.meanGhps);
    const maxMhpw = Math.max(existing.peakMhpw || 0, full?.mhpw || 0);
    const newScore = scoreSubmission(doc, { maxMeanGhps, maxMhpw });
    const oldScore = scoreSubmission(existing, { maxMeanGhps, maxMhpw });
    const deltaGhps = (doc.stability60s.meanGhps - existing.stability60s.meanGhps).toFixed(3);
    comparison = newScore >= oldScore
      ? `Beats current champion (${existing.stability60s.meanGhps} GH/s, CV ${existing.stability60s.cvPercent}% -> delta ${deltaGhps} GH/s; score ${oldScore} -> ${newScore}).`
      : `Valid supporting sample (current champion retains rank: ${existing.stability60s.meanGhps} GH/s CV ${existing.stability60s.cvPercent}% vs ${doc.stability60s.meanGhps} GH/s CV ${doc.stability60s.cvPercent}%).`;
  }

  mdLines.push(`- **PASS** \`${normalized}\` (\`${bucketKey}\`)`);
  mdLines.push(`  - GPU: \`${doc.gpu.model}\` x${doc.gpu.count} | Backend: \`${doc.gpu.backend}\` | Power Cap: \`${doc.gpu.powerCapBucket}\``);
  mdLines.push(`  - 100% Settled: \`${full?.actualGhps ?? 0} GH/s\` @ \`${full?.powerMedianW ?? 0} W\` (\`${full?.mhpw ?? 0} MH/W\`)`);
  mdLines.push(`  - 60s Stability: \`${doc.stability60s.meanGhps} GH/s\` (CV \`${doc.stability60s.cvPercent}%\`, thermal throttles \`${doc.stability60s.thermalThrottleSamples}/${doc.stability60s.durationSeconds}\`)`);
  mdLines.push(`  - Ranking Preview: ${comparison}`);
  for (const w of res.warnings) {
    mdLines.push(`  - Note: ${w}`);
  }
  console.log(`PASS ${normalized} [${bucketKey}] -> ${doc.stability60s.meanGhps} GH/s (CV ${doc.stability60s.cvPercent}%)`);
}

if (markdownOutPath) {
  fs.mkdirSync(path.dirname(path.resolve(markdownOutPath)), { recursive: true });
  fs.writeFileSync(markdownOutPath, mdLines.join('\n') + '\n', 'utf8');
}

process.exit(allValid ? 0 : 1);
