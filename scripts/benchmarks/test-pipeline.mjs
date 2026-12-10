#!/usr/bin/env node
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { computeCanonicalDigest, validateSubmission } from './curve-schema.mjs';
import { buildMonotoneCubicPath, buildPowerEnvelopePoints } from './curve-smoothing.mjs';

const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'pgpmint-bench-test-'));
try {
  const subsDir = path.join(tmpDir, 'submissions');
  const aggDir = path.join(tmpDir, 'aggregated');
  const aggFile = path.join(aggDir, 'curves.json');

  // 1. Migrate authoritative seeds (RTX 5090, RTX 3090 x2, RTX 3090)
  execFileSync(process.execPath, [path.resolve('scripts/benchmarks/migrate-legacy-docs.mjs'), path.resolve('docs'), subsDir], { stdio: 'pipe' });

  // 2. Duplicate RTX 3090 with worse CV% (6.5%) & thermal throttling to test deduplication winner ranking
  const rtx3090Dir = path.join(subsDir, 'nvidia-geforce-rtx-3090');
  const origFile = fs.readdirSync(rtx3090Dir).find((f) => f.endsWith('.json'));
  const baseDoc = JSON.parse(fs.readFileSync(path.join(rtx3090Dir, origFile), 'utf8'));
  const noisyDoc = structuredClone(baseDoc);
  noisyDoc.measuredAtUtc = '2026-12-09T01:00:00Z';
  noisyDoc.stability60s.meanGhps = 28.4; // slightly higher raw mean, but unstable + thermally throttled
  noisyDoc.stability60s.cvPercent = 6.5;
  noisyDoc.stability60s.thermalThrottleSamples = 20;
  noisyDoc.contentSha256 = computeCanonicalDigest(noisyDoc);
  assert.equal(validateSubmission(noisyDoc).valid, true);
  fs.writeFileSync(path.join(rtx3090Dir, '20261209-noisy-rtx3090.json'), JSON.stringify(noisyDoc, null, 2));

  // 2b. Add an oc-350w RTX 5070 Ti sample to verify OC bucket display label formatting & featured match
  const ocDoc = structuredClone(baseDoc);
  ocDoc.gpu.model = 'NVIDIA GeForce RTX 5070 Ti';
  ocDoc.gpu.slug = 'nvidia-geforce-rtx-5070-ti';
  ocDoc.gpu.powerLimitEnforcedW = 350;
  ocDoc.gpu.powerLimitDefaultW = 300;
  ocDoc.gpu.powerCapBucket = 'oc-350w';
  ocDoc.contentSha256 = computeCanonicalDigest(ocDoc);
  assert.equal(validateSubmission(ocDoc).valid, true);
  const rtx5070TiDir = path.join(subsDir, 'nvidia-geforce-rtx-5070-ti');
  fs.mkdirSync(rtx5070TiDir, { recursive: true });
  fs.writeFileSync(path.join(rtx5070TiDir, '20261210-rtx5070ti-oc.json'), JSON.stringify(ocDoc, null, 2));

  // 3. Aggregate and verify dedup, synthetic-eco wattage clamping, featured flags, and Dark/Light SVGs
  execFileSync(process.execPath, [path.resolve('scripts/benchmarks/aggregate-curves.mjs'), subsDir, aggFile], { stdio: 'pipe' });
  const agg = JSON.parse(fs.readFileSync(aggFile, 'utf8'));
  assert.equal(agg.totalSubmissions, 5);
  assert.equal(agg.uniqueGpuBuckets, 4);
  const rtx5070TiEntry = agg.entries.find((e) => e.gpu.slug === 'nvidia-geforce-rtx-5070-ti');
  assert.equal(rtx5070TiEntry.displayName, 'RTX 5070 Ti (350W OC)');
  assert.equal(rtx5070TiEntry.featured, true);
  const rtx3090Entry = agg.entries.find((e) => e.gpu.slug === 'nvidia-geforce-rtx-3090' && e.gpu.count === 1);
  assert.equal(rtx3090Entry.sampleCount, 2);
  assert.equal(rtx3090Entry.stability60s.thermalThrottleSamples, 0);
  assert.equal(rtx3090Entry.featured, true);
  assert.ok(rtx3090Entry.recommendedTiers.eco.watts >= 154.0, 'synthetic-eco wattage must stay >= measured minimum power');

  const darkSvg = fs.readFileSync(path.join(aggDir, 'curves-dark.svg'), 'utf8');
  const lightSvg = fs.readFileSync(path.join(aggDir, 'curves-light.svg'), 'utf8');
  assert.ok(darkSvg.includes('RTX 5090') && darkSvg.includes('<path d="M '));
  assert.ok(lightSvg.includes('RTX 3090') && lightSvg.includes('#047857'));

  // 3b. Parametric all-point curve smoothing: must retain all 20 active load steps (including 85%/90%/95% at power wall)
  const rtx5090Entry = agg.entries.find((e) => e.gpu.slug === 'nvidia-geforce-rtx-5090');
  const env5090 = buildPowerEnvelopePoints(rtx5090Entry.curve, (p) => p.actualGhps);
  assert.equal(env5090.length, 20, 'all 20 active load steps (5%..100%) must be retained');
  assert.deepEqual(
    env5090.map((p) => p.raw.targetPct),
    [5, 10, 15, 20, 25, 30, 35, 40, 45, 50, 55, 60, 65, 70, 75, 80, 85, 90, 95, 100]
  );
  for (let i = 1; i < env5090.length; i++) {
    assert.ok(env5090[i].x >= env5090[i - 1].x - 1e-9, 'isotonic power X must be non-decreasing');
  }
  const path5090 = buildMonotoneCubicPath(env5090.map((p) => ({ x: p.x, y: 400 - p.y * 4 })));
  assert.ok(!path5090.includes('NaN'), 'parametric PCHIP path must contain no NaN');
  assert.equal((path5090.match(/ C /g) || []).length, 19, 'parametric path must have 19 smooth cubic segments across 20 points');

  // 4. Negative Zero-Trust tests: tamper, contamination, sliding, PII leak, throughput regression
  const tampered = structuredClone(baseDoc);
  tampered.stability60s.meanGhps += 10;
  assert.equal(validateSubmission(tampered).valid, false);

  const contaminated = structuredClone(baseDoc);
  contaminated.contentionAudit.midrunClean = false;
  contaminated.contentSha256 = computeCanonicalDigest(contaminated);
  assert.equal(validateSubmission(contaminated).valid, false);

  const sliding = structuredClone(baseDoc);
  sliding.workload.sliding = true;
  sliding.contentSha256 = computeCanonicalDigest(sliding);
  assert.equal(validateSubmission(sliding).valid, false);

  const piiLeak = structuredClone(baseDoc);
  piiLeak.gpu.driverVersion = 'C:\\Users\\alice\\driver';
  piiLeak.contentSha256 = computeCanonicalDigest(piiLeak);
  assert.equal(validateSubmission(piiLeak).valid, false);

  const regressed = structuredClone(baseDoc);
  const pt80 = regressed.curve.find((p) => p.targetPct === 80);
  const pt75 = regressed.curve.find((p) => p.targetPct === 75);
  pt80.actualGhps = Number((pt75.actualGhps * 0.85).toFixed(3));
  pt80.mhpw = Number(((pt80.actualGhps * 1000) / pt80.powerMedianW).toFixed(2));
  regressed.contentSha256 = computeCanonicalDigest(regressed);
  assert.equal(validateSubmission(regressed).valid, false);

  console.log('ALL ZERO-TRUST BENCHMARK PIPELINE TESTS PASSED (8/8).');
} finally {
  fs.rmSync(tmpDir, { recursive: true, force: true });
}
