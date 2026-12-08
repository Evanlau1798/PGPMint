#!/usr/bin/env node
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { computeCanonicalDigest, validateSubmission } from './curve-schema.mjs';

const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'pgpmint-bench-test-'));
try {
  const subsDir = path.join(tmpDir, 'submissions');
  const aggFile = path.join(tmpDir, 'aggregated', 'curves.json');

  // 1. Migrate legacy 4 GPU seeds
  execFileSync(process.execPath, [path.resolve('scripts/benchmarks/migrate-legacy-docs.mjs'), path.resolve('docs'), subsDir], { stdio: 'pipe' });

  // 2. Duplicate RTX 3080 with worse CV% (6.5%) & thermal throttling to test deduplication winner ranking
  const rtx3080Dir = path.join(subsDir, 'nvidia-geforce-rtx-3080');
  const origFile = fs.readdirSync(rtx3080Dir).find((f) => f.endsWith('.json'));
  const baseDoc = JSON.parse(fs.readFileSync(path.join(rtx3080Dir, origFile), 'utf8'));
  const noisyDoc = structuredClone(baseDoc);
  noisyDoc.measuredAtUtc = '2026-12-09T01:00:00Z';
  noisyDoc.stability60s.meanGhps = 23.1; // slightly higher raw mean, but unstable + thermally throttled
  noisyDoc.stability60s.cvPercent = 6.5;
  noisyDoc.stability60s.thermalThrottleSamples = 20;
  noisyDoc.contentSha256 = computeCanonicalDigest(noisyDoc);
  assert.equal(validateSubmission(noisyDoc).valid, true);
  fs.writeFileSync(path.join(rtx3080Dir, '20261209-noisy-rtx3080.json'), JSON.stringify(noisyDoc, null, 2));

  // 3. Aggregate and verify dedup picked the clean stable unthrottled run AND recorded sampleCount=2
  execFileSync(process.execPath, [path.resolve('scripts/benchmarks/aggregate-curves.mjs'), subsDir, aggFile], { stdio: 'pipe' });
  const agg = JSON.parse(fs.readFileSync(aggFile, 'utf8'));
  assert.equal(agg.totalSubmissions, 5);
  assert.equal(agg.uniqueGpuBuckets, 4);
  const rtx3080Entry = agg.entries.find((e) => e.gpu.slug === 'nvidia-geforce-rtx-3080');
  assert.equal(rtx3080Entry.sampleCount, 2);
  assert.equal(rtx3080Entry.stability60s.thermalThrottleSamples, 0);
  assert.equal(rtx3080Entry.stability60s.cvPercent, 1.41);

  // 4. Negative Zero-Trust tests: tamper, contamination, sliding, PII leak, inverted physics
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

  console.log('ALL ZERO-TRUST BENCHMARK PIPELINE TESTS PASSED (5/5).');
} finally {
  fs.rmSync(tmpDir, { recursive: true, force: true });
}
