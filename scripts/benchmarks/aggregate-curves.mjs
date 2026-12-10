#!/usr/bin/env node
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { computeBucketKey, scoreSubmission, validateSubmission } from './curve-schema.mjs';
import { writeFeaturedSvgs } from './render-readme-svgs.mjs';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const submissionsDir = path.resolve(process.argv[2] || 'submissions');
const outPath = path.resolve(process.argv[3] || path.join('aggregated', 'curves.json'));
const featuredPath = path.resolve(process.argv[4] || path.join(__dirname, 'featured-gpus.json'));

function loadFeaturedConfig(filePath) {
  if (!fs.existsSync(filePath)) {
    return { buckets: new Set(), slugs: new Set(), hasConfig: false };
  }
  const raw = JSON.parse(fs.readFileSync(filePath, 'utf8'));
  return {
    buckets: new Set((raw.featuredBuckets || []).map((s) => String(s).toLowerCase())),
    slugs: new Set((raw.featuredSlugs || []).map((s) => String(s).toLowerCase())),
    hasConfig: true,
  };
}

function isFeaturedEntry(bucketKey, gpuSlug, cfg) {
  if (!cfg.hasConfig) return true;
  if (cfg.buckets.has(String(bucketKey).toLowerCase())) return true;
  if (cfg.slugs.has(String(gpuSlug).toLowerCase())) return true;
  return false;
}

function sanitizeRecommendedTiers(doc) {
  const tiers = structuredClone(doc.recommendedTiers);
  if (!tiers || !tiers.eco) return tiers;
  const activeWatts = (doc.curve || [])
    .filter((p) => p.targetPct > 0 && p.powerMedianW > 0)
    .map((p) => p.powerMedianW);
  if (activeWatts.length > 0 && tiers.eco.selectionMode === 'synthetic-eco') {
    const minActiveW = Math.min(...activeWatts);
    if (tiers.eco.watts < minActiveW) {
      tiers.eco.watts = Number(minActiveW.toFixed(2));
      tiers.eco.mhpw = tiers.eco.watts > 0 ? Number(((tiers.eco.ghps * 1000) / tiers.eco.watts).toFixed(2)) : 0;
    }
  }
  return tiers;
}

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

const featuredCfg = loadFeaturedConfig(featuredPath);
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
    featured: isFeaturedEntry(bucketKey, doc.gpu.slug, featuredCfg),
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
    recommendedTiers: sanitizeRecommendedTiers(doc),
    contentSha256: doc.contentSha256
  });
}

canonicalEntries.sort((a, b) => b.peakGhps - a.peakGhps || a.bucketKey.localeCompare(b.bucketKey));

const generatedAtUtc = new Date().toISOString().replace(/\.\d{3}Z$/, 'Z');
const digestSource = canonicalEntries
  .map((e) => `${e.bucketKey}:${e.contentSha256}:${e.sampleCount}:${e.featured ? 1 : 0}`)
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

const outDir = path.dirname(outPath);
fs.mkdirSync(outDir, { recursive: true });
fs.writeFileSync(outPath, JSON.stringify(output, null, 2) + '\n', 'utf8');

const darkSvgPath = path.join(outDir, 'curves-dark.svg');
const lightSvgPath = path.join(outDir, 'curves-light.svg');
writeFeaturedSvgs(output, darkSvgPath, lightSvgPath);

const featuredCount = canonicalEntries.filter((e) => e.featured).length;
console.log(
  `Aggregated ${totalSubmissions} submissions into ${canonicalEntries.length} canonical buckets (${featuredCount} featured) -> ${outPath} + README SVGs`
);

function formatPowerBucketLabel(bucket) {
  if (!bucket || bucket === 'stock') return '';
  const capMatch = /^cap-(\d+)w$/i.exec(bucket);
  if (capMatch) return ` (${capMatch[1]}W Cap)`;
  const ocMatch = /^oc-(\d+)w$/i.exec(bucket);
  if (ocMatch) return ` (${ocMatch[1]}W OC)`;
  return ` (${bucket})`;
}

function buildDisplayLabel(gpu) {
  let shortModel = gpu.model
    .replace(/^NVIDIA GeForce\s+/i, '')
    .replace(/^NVIDIA\s+(RTX PRO\s+\S+)\s+Blackwell Workstation Edition$/i, '$1 WS')
    .replace(/^NVIDIA\s+(RTX PRO\s+\S+)\s+Workstation Edition$/i, '$1 WS')
    .replace(/^AMD Radeon\s+/i, 'RX ')
    .replace(/^RX RX\s+/i, 'RX ');
  const count = gpu.count > 1 ? ` x${gpu.count}` : '';
  const cap = formatPowerBucketLabel(gpu.powerCapBucket);
  return `${shortModel}${count}${cap}`;
}
