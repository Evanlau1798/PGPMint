import fs from 'node:fs';
import { buildMonotoneCubicPath, buildPowerEnvelopePoints, niceTightMax } from './curve-smoothing.mjs';

const PALETTES = {
  dark: {
    bg: '#0b0b0e',
    surface: '#111116',
    border: '#24252d',
    grid: '#1d1e26',
    axis: '#383a46',
    text: '#f4f4f6',
    textMuted: '#a1a1aa',
    accentBg: 'rgba(52,211,153,0.12)',
    accentBorder: 'rgba(52,211,153,0.38)',
    accentText: '#6ee7b7',
    series: {
      NVIDIA: ['#34d399', '#38bdf8', '#fbbf24', '#fb7185', '#a78bfa', '#2dd4bf', '#fb923c'],
      AMD: ['#fb7185', '#fb923c', '#facc15'],
      Apple: ['#60a5fa', '#818cf8', '#38bdf8'],
      Intel: ['#38bdf8', '#22d3ee', '#94a3b8'],
      Other: ['#a78bfa', '#94a3b8'],
    },
  },
  light: {
    bg: '#ffffff',
    surface: '#f8f9fb',
    border: '#dfe3ea',
    grid: '#e8ecf2',
    axis: '#b9c1ce',
    text: '#121316',
    textMuted: '#4b5262',
    accentBg: 'rgba(21,128,61,0.09)',
    accentBorder: 'rgba(21,128,61,0.35)',
    accentText: '#166534',
    series: {
      NVIDIA: ['#047857', '#0369a1', '#b45309', '#be123c', '#6d28d9', '#0f766e', '#c2410c'],
      AMD: ['#be123c', '#c2410c', '#a16207'],
      Apple: ['#1d4ed8', '#4338ca', '#0369a1'],
      Intel: ['#0369a1', '#0e7490', '#475569'],
      Other: ['#6d28d9', '#475569'],
    },
  },
};

function esc(s) {
  return String(s)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

function assignColors(entries, themePalette) {
  const counters = new Map();
  const colors = new Map();
  for (const e of entries) {
    const vendor = e.gpu.vendor in themePalette.series ? e.gpu.vendor : 'Other';
    const idx = counters.get(vendor) ?? 0;
    counters.set(vendor, idx + 1);
    const list = themePalette.series[vendor];
    colors.set(e.bucketKey, list[idx % list.length]);
  }
  return colors;
}

export function renderFeaturedSvg(dataset, theme = 'dark') {
  const pal = PALETTES[theme === 'light' ? 'light' : 'dark'];
  const featured = (dataset.entries || []).filter((e) => e.featured !== false);
  const active = featured.length > 0 ? featured : (dataset.entries || []).slice(0, 6);
  const colors = assignColors(active, pal);

  const width = 980;
  const height = 430;
  const pad = { top: 26, right: 216, bottom: 52, left: 68 };
  const plotW = width - pad.left - pad.right;
  const plotH = height - pad.top - pad.bottom;

  let rawMaxW = 100;
  let rawMaxY = 10;
  for (const e of active) {
    for (const pt of e.curve) {
      if (pt.targetPct <= 0) continue;
      if (pt.powerMedianW > rawMaxW) rawMaxW = pt.powerMedianW;
      if (pt.actualGhps > rawMaxY) rawMaxY = pt.actualGhps;
    }
  }

  const xScale = niceTightMax(rawMaxW, 6);
  const yScale = niceTightMax(rawMaxY, 5);
  const mapX = (w) => pad.left + (w / xScale.max) * plotW;
  const mapY = (y) => pad.top + plotH - (y / yScale.max) * plotH;

  const lines = [];
  lines.push(`<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${width} ${height}" width="${width}" height="${height}" role="img" aria-label="PGPMint Featured GPU Efficiency Curves">`);
  lines.push(`  <defs><clipPath id="pgm-readme-clip-${theme}"><rect x="${pad.left}" y="${pad.top}" width="${plotW}" height="${plotH}" /></clipPath></defs>`);
  lines.push(`  <rect x="0.5" y="0.5" width="${width - 1}" height="${height - 1}" rx="12" fill="${pal.bg}" stroke="${pal.border}" />`);
  lines.push(`  <rect x="${pad.left}" y="${pad.top}" width="${plotW}" height="${plotH}" fill="${pal.surface}" rx="4" />`);

  // Horizontal grid & Y ticks
  for (let y = 0; y <= yScale.max + 1e-6; y += yScale.step) {
    const py = mapY(y).toFixed(1);
    lines.push(`  <line x1="${pad.left}" y1="${py}" x2="${pad.left + plotW}" y2="${py}" stroke="${pal.grid}" stroke-width="1" />`);
    lines.push(`  <text x="${pad.left - 10}" y="${(Number(py) + 4).toFixed(1)}" text-anchor="end" fill="${pal.textMuted}" font-family="ui-monospace, SFMono-Regular, Consolas, monospace" font-size="11">${Number(y.toFixed(1))}</text>`);
  }

  // Vertical grid & X ticks
  for (let x = 0; x <= xScale.max + 1e-6; x += xScale.step) {
    const px = mapX(x).toFixed(1);
    lines.push(`  <line x1="${px}" y1="${pad.top}" x2="${px}" y2="${pad.top + plotH}" stroke="${pal.grid}" stroke-width="1" />`);
    lines.push(`  <text x="${px}" y="${pad.top + plotH + 18}" text-anchor="middle" fill="${pal.textMuted}" font-family="ui-monospace, SFMono-Regular, Consolas, monospace" font-size="11">${Math.round(x)} W</text>`);
  }

  // Axes
  lines.push(`  <line x1="${pad.left}" y1="${pad.top + plotH}" x2="${pad.left + plotW}" y2="${pad.top + plotH}" stroke="${pal.axis}" stroke-width="1.2" />`);
  lines.push(`  <line x1="${pad.left}" y1="${pad.top}" x2="${pad.left}" y2="${pad.top + plotH}" stroke="${pal.axis}" stroke-width="1.2" />`);
  lines.push(`  <text x="${(pad.left + plotW / 2).toFixed(1)}" y="${height - 12}" text-anchor="middle" fill="${pal.textMuted}" font-family="-apple-system, BlinkMacSystemFont, Segoe UI, sans-serif" font-size="12" font-weight="600">Board Power (W)</text>`);
  lines.push(`  <text x="19" y="${(pad.top + plotH / 2).toFixed(1)}" text-anchor="middle" transform="rotate(-90 19 ${(pad.top + plotH / 2).toFixed(1)})" fill="${pal.textMuted}" font-family="-apple-system, BlinkMacSystemFont, Segoe UI, sans-serif" font-size="12" font-weight="600">Throughput (GH/s)</text>`);

  // Direction indicator (Upper-Left Better)
  lines.push(`  <g transform="translate(${pad.left + 14}, ${pad.top + 12})">`);
  lines.push(`    <rect width="128" height="24" rx="6" fill="${pal.accentBg}" stroke="${pal.accentBorder}" />`);
  lines.push(`    <path d="M 14 16 L 14 8 L 22 8 M 14 8 L 22 16" fill="none" stroke="${pal.accentText}" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" />`);
  lines.push(`    <text x="29" y="16" fill="${pal.accentText}" font-family="-apple-system, BlinkMacSystemFont, Segoe UI, sans-serif" font-size="11" font-weight="600">Upper-Left Better</text>`);
  lines.push(`  </g>`);

  const labelSpecs = [];
  lines.push(`  <g clip-path="url(#pgm-readme-clip-${theme})">`);
  for (const e of active) {
    const color = colors.get(e.bucketKey);
    const envPts = buildPowerEnvelopePoints(e.curve, (p) => p.actualGhps);
    if (envPts.length === 0) continue;
    const screenPts = envPts.map((p) => ({ x: mapX(p.x), y: mapY(p.y) }));
    const d = buildMonotoneCubicPath(screenPts);
    lines.push(`    <path d="${d}" fill="none" stroke="${color}" stroke-width="2.8" stroke-linecap="round" stroke-linejoin="round" />`);
    const peak = screenPts[screenPts.length - 1];
    lines.push(`    <circle cx="${peak.x.toFixed(1)}" cy="${peak.y.toFixed(1)}" r="4.5" fill="${color}" stroke="${pal.bg}" stroke-width="1.8" />`);
    labelSpecs.push({
      name: e.displayName,
      peakX: peak.x,
      peakY: peak.y,
      labelY: peak.y,
      color,
    });
  }
  lines.push('  </g>');

  // Bidirectional relaxation in right-margin label lane (keeps plot area 100% clear of text)
  const minY = pad.top + 14;
  const maxY = pad.top + plotH - 8;
  labelSpecs.sort((a, b) => a.labelY - b.labelY);
  const gap = labelSpecs.length > 1 ? Math.min(22, (maxY - minY) / (labelSpecs.length - 1)) : 22;
  for (const lbl of labelSpecs) lbl.labelY = Math.max(minY, Math.min(maxY, lbl.labelY));
  for (let iter = 0; iter < 12; iter++) {
    for (let i = 1; i < labelSpecs.length; i++) {
      const diff = labelSpecs[i].labelY - labelSpecs[i - 1].labelY;
      if (diff < gap) {
        const push = (gap - diff) / 2;
        labelSpecs[i - 1].labelY -= push;
        labelSpecs[i].labelY += push;
      }
    }
    if (labelSpecs.length > 0 && labelSpecs[0].labelY < minY) labelSpecs[0].labelY = minY;
    for (let i = 1; i < labelSpecs.length; i++) {
      if (labelSpecs[i].labelY < labelSpecs[i - 1].labelY + gap) {
        labelSpecs[i].labelY = labelSpecs[i - 1].labelY + gap;
      }
    }
    const last = labelSpecs.length - 1;
    if (last >= 0 && labelSpecs[last].labelY > maxY) labelSpecs[last].labelY = maxY;
    for (let i = last - 1; i >= 0; i--) {
      if (labelSpecs[i].labelY > labelSpecs[i + 1].labelY - gap) {
        labelSpecs[i].labelY = labelSpecs[i + 1].labelY - gap;
      }
    }
  }

  const gutterStart = pad.left + plotW + 3;
  const gutterEnd = pad.left + plotW + 14;
  const dotX = pad.left + plotW + 19;
  const textX = pad.left + plotW + 26;
  for (const lbl of labelSpecs) {
    const startX = Math.min(lbl.peakX + 6, gutterStart);
    lines.push(`  <path d="M ${startX.toFixed(1)} ${lbl.peakY.toFixed(1)} L ${gutterStart.toFixed(1)} ${lbl.peakY.toFixed(1)} L ${gutterEnd.toFixed(1)} ${lbl.labelY.toFixed(1)}" fill="none" stroke="${lbl.color}" stroke-width="1.1" stroke-dasharray="2 3" stroke-opacity="0.34" />`);
    lines.push(`  <circle cx="${dotX.toFixed(1)}" cy="${lbl.labelY.toFixed(1)}" r="3" fill="${lbl.color}" />`);
    lines.push(`  <text x="${textX.toFixed(1)}" y="${(lbl.labelY + 3.8).toFixed(1)}" fill="${lbl.color}" font-family="ui-monospace, SFMono-Regular, Consolas, monospace" font-size="11" font-weight="700">${esc(lbl.name)}</text>`);
  }

  lines.push('</svg>');
  return lines.join('\n') + '\n';
}

export function writeFeaturedSvgs(dataset, darkPath, lightPath) {
  fs.writeFileSync(darkPath, renderFeaturedSvg(dataset, 'dark'), 'utf8');
  fs.writeFileSync(lightPath, renderFeaturedSvg(dataset, 'light'), 'utf8');
}
