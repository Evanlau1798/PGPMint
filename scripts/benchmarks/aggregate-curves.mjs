#!/usr/bin/env node
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { computeBucketKey, scoreSubmission, validateSubmission } from './curve-schema.mjs';

const submissionsDir = path.resolve(process.argv[2] || 'submissions');
const outPath = path.resolve(process.argv[3] || path.join('aggregated', 'curves.json'));

function walkJsonFiles(dir) {
  if (!fs.existsSync(dir)) return [];
  const results = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      results.push(...walkJsonFiles(full));
    } else if (entry.isFile() && entry.name.endsWith('.json')) {
      results.push(full);
    }
  }
  return results.sort();
}

const files = walkJsonFiles(submissionsDir);
const buckets = new Map();
let totalSubmissions = 0;

for (const file of files) {
  const rel = path.relative(path.dirname(submissionsDir), file).replace(/\\/g, '/');
  const raw = fs.readFileSync(file, 'utf8');
  const doc = JSON.parse(raw);
  const check = validateSubmission(doc, raw);
  if (!check.valid) {
    console.error(`Invalid submission detected during aggregation (${rel}):`);
    for (const err of check.errors) console.error(`  - ${err}`);
    process.exit(1);
  }

  totalSubmissions++;
  const bucketKey = computeBucketKey(doc);
  if (!buckets.has(bucketKey)) buckets.set(bucketKey, []);
  buckets.get(bucketKey).push({ rel, doc });
}

const canonicalEntries = [];

for (const [bucketKey, items] of buckets.entries()) {
  const maxMeanGhps = Math.max(...items.map((x) => x.doc.stability60s.meanGhps));
  const maxMhpw = Math.max(
    ...items.map((x) => (x.doc.curve.find((p) => p.targetPct === 100)?.mhpw ?? 0))
  );
  const stats = { maxMeanGhps, maxMhpw };

  const ranked = items
    .map((item) => ({
      ...item,
      qualityScore: scoreSubmission(item.doc, stats)
    }))
    .sort((a, b) => {
      if (b.qualityScore !== a.qualityScore) return b.qualityScore - a.qualityScore;
      if (a.doc.stability60s.cvPercent !== b.doc.stability60s.cvPercent) {
        return a.doc.stability60s.cvPercent - b.doc.stability60s.cvPercent;
      }
      return b.doc.stability60s.meanGhps - a.doc.stability60s.meanGhps;
    });

  const winner = ranked[0];
  const doc = winner.doc;
  const full = doc.curve.find((p) => p.targetPct === 100) ?? doc.curve[doc.curve.length - 1];
  const ghpsList = items.map((x) => x.doc.stability60s.meanGhps).sort((a, b) => a - b);
  const medianSteady = ghpsList[Math.floor(ghpsList.length / 2)];
  const displayName = buildDisplayLabel(doc.gpu);

  canonicalEntries.push({
    bucketKey,
    displayName,
    sourceFile: winner.rel,
    sampleCount: items.length,
    qualityScore: winner.qualityScore,
    peakGhps: full.actualGhps,
    peakPowerW: full.powerMedianW,
    peakMhpw: full.mhpw,
    steadyStats: {
      minGhps: ghpsList[0],
      medianGhps: medianSteady,
      maxGhps: ghpsList[ghpsList.length - 1]
    },
    schemaVersion: doc.schemaVersion,
    appVersion: doc.appVersion,
    measuredAtUtc: doc.measuredAtUtc,
    environment: doc.environment,
    gpu: doc.gpu,
    workload: doc.workload,
    contentionAudit: doc.contentionAudit,
    curve: doc.curve,
    stability60s: doc.stability60s,
    recommendedTiers: doc.recommendedTiers,
    contentSha256: doc.contentSha256
  });
}

canonicalEntries.sort((a, b) => b.peakGhps - a.peakGhps || a.bucketKey.localeCompare(b.bucketKey));

const generatedAtUtc = new Date().toISOString().replace(/\.\d{3}Z$/, 'Z');
const digestSource = canonicalEntries
  .map((e) => `${e.bucketKey}:${e.contentSha256}:${e.sampleCount}`)
  .join('\n');
const datasetSha256 = crypto.createHash('sha256').update(digestSource, 'utf8').digest('hex');

const output = {
  schemaVersion: 1,
  generatedAtUtc,
  totalSubmissions,
  uniqueGpuBuckets: canonicalEntries.length,
  datasetSha256,
  entries: canonicalEntries
};

fs.mkdirSync(path.dirname(outPath), { recursive: true });
fs.writeFileSync(outPath, JSON.stringify(output, null, 2) + '\n', 'utf8');
console.log(`Aggregated ${totalSubmissions} submissions into ${canonicalEntries.length} canonical buckets -> ${outPath}`);

function buildDisplayLabel(gpu) {
  let shortModel = gpu.model
    .replace(/^NVIDIA GeForce\s+/i, '')
    .replace(/^AMD Radeon\s+/i, 'RX ')
    .replace(/^RX RX\s+/i, 'RX ');
  const count = gpu.count > 1 ? ` x${gpu.count}` : '';
  const cap = gpu.powerCapBucket && gpu.powerCapBucket !== 'stock'
    ? ` (${gpu.powerCapBucket.replace('cap-', '').replace('w', 'W Cap')})`
    : '';
  return `${shortModel}${count}${cap}`;
}
