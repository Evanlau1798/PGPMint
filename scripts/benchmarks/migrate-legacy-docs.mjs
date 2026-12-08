#!/usr/bin/env node
import fs from 'node:fs';
import path from 'node:path';
import { CANONICAL_PATTERN_MASK, computeCanonicalDigest, validateSubmission } from './curve-schema.mjs';

const docsRoot = path.resolve(process.argv[2] || 'docs');
const outSubmissionsDir = path.resolve(process.argv[3] || path.join('tmp', 'seed-submissions'));

const LEGACY_SEEDS = [
  {
    dir: 'rtx5090-benchmark',
    measuredAtUtc: '2026-12-08T18:00:00Z',
    appVersion: '1.7.0',
    environment: { osFamily: 'Linux', osVersion: 'Ubuntu 22.04', arch: 'x64' },
    gpu: {
      model: 'NVIDIA GeForce RTX 5090',
      slug: 'nvidia-geforce-rtx-5090',
      vendor: 'NVIDIA',
      count: 1,
      backend: 'OpenCL',
      kernelVersion: 'opencl-sha1-four-v10',
      driverVersion: '595.91.07',
      vramMiB: 32768,
      powerLimitEnforcedW: 450.0,
      powerLimitDefaultW: 575.0,
      powerCapBucket: 'cap-450w'
    },
    isHighIdlePowerFloor: true
  },
  {
    dir: 'rtx3090x2-benchmark',
    measuredAtUtc: '2026-12-08T17:00:00Z',
    appVersion: '1.7.0',
    environment: { osFamily: 'Linux', osVersion: 'Ubuntu 22.04', arch: 'x64' },
    gpu: {
      model: 'NVIDIA GeForce RTX 3090',
      slug: 'nvidia-geforce-rtx-3090',
      vendor: 'NVIDIA',
      count: 2,
      backend: 'OpenCL',
      kernelVersion: 'opencl-sha1-four-v10',
      driverVersion: '595.99.02',
      vramMiB: 49152,
      powerLimitEnforcedW: 600.0,
      powerLimitDefaultW: 700.0,
      powerCapBucket: 'cap-600w'
    },
    isHighIdlePowerFloor: true
  },
  {
    dir: 'rtx3090-benchmark',
    measuredAtUtc: '2026-12-08T16:00:00Z',
    appVersion: '1.7.0',
    environment: { osFamily: 'Linux', osVersion: 'Ubuntu 22.04', arch: 'x64' },
    gpu: {
      model: 'NVIDIA GeForce RTX 3090',
      slug: 'nvidia-geforce-rtx-3090',
      vendor: 'NVIDIA',
      count: 1,
      backend: 'OpenCL',
      kernelVersion: 'opencl-sha1-four-v10',
      driverVersion: '595.99.02',
      vramMiB: 24576,
      powerLimitEnforcedW: 300.0,
      powerLimitDefaultW: 420.0,
      powerCapBucket: 'cap-300w'
    },
    isHighIdlePowerFloor: true
  },
  {
    dir: 'rtx3080-benchmark',
    measuredAtUtc: '2026-12-08T15:00:00Z',
    appVersion: '1.7.0',
    environment: { osFamily: 'Windows', osVersion: 'Windows 11', arch: 'x64' },
    gpu: {
      model: 'NVIDIA GeForce RTX 3080',
      slug: 'nvidia-geforce-rtx-3080',
      vendor: 'NVIDIA',
      count: 1,
      backend: 'Vulkan',
      kernelVersion: 'vulkan-sha1-four-v10',
      driverVersion: '610.88',
      vramMiB: 10240,
      powerLimitEnforcedW: 350.0,
      powerLimitDefaultW: 350.0,
      powerCapBucket: 'stock'
    },
    isHighIdlePowerFloor: false
  }
];

function parseCsv(filePath) {
  const lines = fs.readFileSync(filePath, 'utf8').trim().split(/\r?\n/);
  const headers = lines[0].split(',').map((h) => h.trim());
  return lines.slice(1).filter(Boolean).map((line) => {
    const cols = line.split(',');
    const row = {};
    headers.forEach((h, idx) => { row[h] = (cols[idx] ?? '').trim(); });
    return row;
  });
}

function round(n, digits) {
  const f = 10 ** digits;
  return Math.round(Number(n) * f) / f;
}

function parseOptionalInt(raw) {
  if (!raw || raw === '-' || raw === 'N/A') return null;
  const n = Number(raw);
  return Number.isFinite(n) ? Math.round(n) : null;
}

function cleanThrottle(raw) {
  if (!raw) return 'None';
  return raw.replace(/\(\d+\/\d+\)/g, '').trim() || 'None';
}

function toTierPoint(t) {
  const ghps = round(Number(t.MeasuredHps) / 1e9, 3);
  const watts = round(Number(t.EstimatedWatts), 2);
  const mhpw = watts > 0 ? round((ghps * 1000) / watts, 2) : 0;
  return {
    rateFraction: round(Number(t.RateFraction), 3),
    ghps,
    watts,
    mhpw,
    selectionMode: t.SelectionMode || 'auto'
  };
}

for (const seed of LEGACY_SEEDS) {
  const baseDir = path.join(docsRoot, seed.dir);
  const curveRows = parseCsv(path.join(baseDir, 'power_curve_settled.csv'));
  const stabRows = parseCsv(path.join(baseDir, 'stability_60s.csv'));
  const profile = JSON.parse(fs.readFileSync(path.join(baseDir, 'settled_profile.json'), 'utf8'));

  const curve = curveRows.map((r) => {
    const ghps = round(Number(r.actual_ghps), 3);
    const pMed = round(Number(r.power_median_w), 2);
    const pMin = Number.isFinite(Number(r.power_min_w)) && r.power_min_w !== '' ? round(Number(r.power_min_w), 2) : pMed;
    const pMax = Number.isFinite(Number(r.power_max_w)) && r.power_max_w !== '' ? round(Number(r.power_max_w), 2) : pMed;
    const mhpw = pMed > 0 ? round((ghps * 1000) / pMed, 2) : 0;

    let grClk = parseOptionalInt(r.gr_clock_median_mhz);
    if (grClk === null && r.gpu0_clk_mhz && r.gpu1_clk_mhz) {
      grClk = Math.round((Number(r.gpu0_clk_mhz) + Number(r.gpu1_clk_mhz)) / 2);
    }
    const memClk = parseOptionalInt(r.mem_clock_median_mhz ?? r.mem_clk_mhz);
    let tempC = parseOptionalInt(r.temp_median_c);
    if (tempC === null && (r.gpu0_temp_c || r.gpu1_temp_c)) {
      tempC = Math.round(Math.max(Number(r.gpu0_temp_c || 0), Number(r.gpu1_temp_c || 0)));
    }

    return {
      targetPct: Number(r.target_pct),
      actualGhps: ghps,
      powerMedianW: pMed,
      powerMinW: pMin,
      powerMaxW: pMax,
      mhpw,
      gpuUtilPct: round(Number(r.gpu_util_median_pct || 0), 1),
      grClockMhz: grClk,
      memClockMhz: memClk,
      tempC,
      pstate: r.pstate_mode || null,
      throttleFlags: cleanThrottle(r.throttle_flags ?? r.throttle)
    };
  });

  const ghpsArr = stabRows.map((r) => Number(r.interval_ghps)).filter(Number.isFinite);
  const powerArr = stabRows.map((r) => Number(r.power_w ?? r.total_power_w)).filter(Number.isFinite);
  const tempArr = stabRows
    .map((r) => {
      if (r.temp_c !== undefined && r.temp_c !== '') return Number(r.temp_c);
      if (r.gpu0_temp || r.gpu1_temp) return Math.max(Number(r.gpu0_temp || 0), Number(r.gpu1_temp || 0));
      return NaN;
    })
    .filter(Number.isFinite);
  const meanGhps = ghpsArr.reduce((a, b) => a + b, 0) / ghpsArr.length;
  const sortedGhps = [...ghpsArr].sort((a, b) => a - b);
  const medianGhps = sortedGhps[Math.floor(sortedGhps.length / 2)];
  const variance = ghpsArr.reduce((acc, v) => acc + (v - meanGhps) ** 2, 0) / ghpsArr.length;
  const cvPercent = meanGhps > 0 ? (Math.sqrt(variance) / meanGhps) * 100 : 0;
  const meanPowerW = powerArr.length > 0 ? powerArr.reduce((a, b) => a + b, 0) / powerArr.length : 0;
  const meanMhpw = meanPowerW > 0 ? (meanGhps * 1000) / meanPowerW : 0;
  const thermalThrottleSamples = stabRows.filter((r) => /Thermal/i.test(`${r.throttle_flags || ''} ${r.gpu0_throttle || ''} ${r.gpu1_throttle || ''}`)).length;
  const powerCapSamples = stabRows.filter((r) => /PowerCap/i.test(`${r.throttle_flags || ''} ${r.gpu0_throttle || ''} ${r.gpu1_throttle || ''}`)).length;

  const fullPt = curve.find((p) => p.targetPct === 100);
  const doc = {
    schemaVersion: 1,
    appVersion: seed.appVersion,
    measuredAtUtc: seed.measuredAtUtc,
    environment: seed.environment,
    gpu: seed.gpu,
    workload: {
      patternMask: CANONICAL_PATTERN_MASK,
      sliding: false,
      settleSeconds: 3,
      measureSeconds: 5,
      stabilitySeconds: stabRows.length
    },
    contentionAudit: {
      preflightClean: true,
      midrunClean: true,
      uiIsolated: true
    },
    curve,
    stability60s: {
      durationSeconds: stabRows.length,
      meanGhps: round(meanGhps, 3),
      medianGhps: round(medianGhps, 3),
      minGhps: round(sortedGhps[0], 3),
      maxGhps: round(sortedGhps[sortedGhps.length - 1], 3),
      cvPercent: round(cvPercent, 2),
      meanPowerW: round(meanPowerW, 2),
      meanMhpw: round(meanMhpw, 2),
      tempStartC: tempArr.length ? Math.round(tempArr[0]) : null,
      tempEndC: tempArr.length ? Math.round(tempArr[tempArr.length - 1]) : null,
      tempMaxC: tempArr.length ? Math.round(Math.max(...tempArr)) : null,
      thermalThrottleSamples,
      powerCapSamples
    },
    recommendedTiers: {
      isHighIdlePowerFloor: seed.isHighIdlePowerFloor,
      eco: toTierPoint(profile.Eco),
      balanced: toTierPoint(profile.Balanced),
      efficiency: toTierPoint(profile.Efficiency),
      max: {
        rateFraction: 1.0,
        ghps: fullPt.actualGhps,
        watts: fullPt.powerMedianW,
        mhpw: fullPt.mhpw,
        selectionMode: 'full-speed'
      }
    },
    contentSha256: ''
  };

  doc.contentSha256 = computeCanonicalDigest(doc);
  const check = validateSubmission(doc);
  if (!check.valid) {
    console.error(`Seed validation failed for ${seed.dir}:`, check.errors);
    process.exit(1);
  }

  const countSuffix = seed.gpu.count > 1 ? `-x${seed.gpu.count}` : '';
  const folder = path.join(outSubmissionsDir, `${seed.gpu.slug}${countSuffix}`);
  fs.mkdirSync(folder, { recursive: true });
  const fileName = `20261208-seed-${seed.gpu.slug}${countSuffix}-${seed.gpu.backend.toLowerCase()}-${doc.contentSha256.slice(0, 8)}.json`;
  const target = path.join(folder, fileName);
  fs.writeFileSync(target, JSON.stringify(doc, null, 2) + '\n', 'utf8');
  console.log(`Seeded ${seed.dir} -> ${target} (${doc.stability60s.meanGhps} GH/s, CV ${doc.stability60s.cvPercent}%)`);
}
