interface CurvePoint {
  targetPct: number;
  actualGhps: number;
  powerMedianW: number;
  powerMinW: number;
  powerMaxW: number;
  mhpw: number;
  gpuUtilPct: number;
  grClockMhz: number | null;
  memClockMhz: number | null;
  tempC: number | null;
  pState?: string | null;
  pstate?: string | null;
  throttleFlags: string | null;
}

interface TierPoint {
  rateFraction: number;
  ghps: number;
  watts: number;
  mhpw: number;
  selectionMode: string;
}

interface CurveEntry {
  bucketKey: string;
  displayName: string;
  featured?: boolean;
  sampleCount: number;
  peakGhps: number;
  peakPowerW: number;
  peakMhpw: number;
  appVersion: string;
  measuredAtUtc: string;
  environment: { osFamily: string; osVersion: string; arch: string };
  gpu: {
    model: string;
    slug: string;
    vendor: string;
    count: number;
    backend: string;
    kernelVersion: string;
    driverVersion: string;
    vramMiB: number;
    powerLimitEnforcedW: number;
    powerLimitDefaultW: number;
    powerCapBucket: string;
  };
  curve: CurvePoint[];
  stability60s: {
    durationSeconds: number;
    meanGhps: number;
    medianGhps: number;
    cvPercent: number;
    meanPowerW: number;
    meanMhpw: number;
    tempStartC: number | null;
    tempEndC: number | null;
    tempMaxC: number | null;
    thermalThrottleSamples: number;
    powerCapSamples: number;
  };
  recommendedTiers: {
    isHighIdlePowerFloor: boolean;
    eco: TierPoint;
    balanced: TierPoint;
    efficiency: TierPoint;
    max: TierPoint;
  };
}

interface CurvesDataset {
  schemaVersion: number;
  generatedAtUtc: string;
  totalSubmissions: number;
  uniqueGpuBuckets: number;
  datasetSha256: string;
  entries: CurveEntry[];
}

interface ExplorerLabels {
  upperLeftBetter: string;
  xLabel: string;
  yLabelGhps: string;
  yLabelMhpw: string;
  fullscreenBtn: string;
  exitFullscreenBtn: string;
  selectedCount: string;
  multiGpuGroup: string;
  loadError: string;
  empty: string;
  tooltip: {
    power: string;
    throughput: string;
    efficiency: string;
    load: string;
    clock: string;
    temp: string;
    pstate: string;
    steady: string;
    tierMode: string;
  };
  tierTags: {
    eco: string;
    balanced: string;
    efficiency: string;
    max: string;
  };
}

interface EnvelopePoint {
  x: number;
  y: number;
  raw: CurvePoint;
}

const SVG_NS = 'http://www.w3.org/2000/svg';
let explorerInstanceSeq = 0;

const DARK_PALETTE: Record<string, string[]> = {
  NVIDIA: ['#34d399', '#38bdf8', '#fbbf24', '#fb7185', '#a78bfa', '#2dd4bf', '#fb923c'],
  AMD: ['#fb7185', '#fb923c', '#facc15'],
  Apple: ['#60a5fa', '#818cf8', '#38bdf8'],
  Intel: ['#38bdf8', '#22d3ee', '#94a3b8'],
  Other: ['#a78bfa', '#94a3b8'],
};

// High-contrast ink palette for Light theme (all >= 4.6:1 against #f4f4f6)
const LIGHT_PALETTE: Record<string, string[]> = {
  NVIDIA: ['#047857', '#0369a1', '#b45309', '#be123c', '#6d28d9', '#0f766e', '#c2410c'],
  AMD: ['#be123c', '#c2410c', '#a16207'],
  Apple: ['#1d4ed8', '#4338ca', '#0369a1'],
  Intel: ['#0369a1', '#0e7490', '#475569'],
  Other: ['#6d28d9', '#475569'],
};

function isLightTheme(): boolean {
  return document.documentElement.dataset.theme === 'light';
}

function createSvg<K extends keyof SVGElementTagNameMap>(
  tag: K,
  attrs: Record<string, string | number> = {}
): SVGElementTagNameMap[K] {
  const el = document.createElementNS(SVG_NS, tag);
  for (const [k, v] of Object.entries(attrs)) {
    el.setAttribute(k, String(v));
  }
  return el;
}

function assignColors(entries: CurveEntry[]): Map<string, string> {
  const palette = isLightTheme() ? LIGHT_PALETTE : DARK_PALETTE;
  const counters = new Map<string, number>();
  const colors = new Map<string, string>();
  for (const entry of entries) {
    const vendor = entry.gpu.vendor in palette ? entry.gpu.vendor : 'Other';
    const idx = counters.get(vendor) ?? 0;
    counters.set(vendor, idx + 1);
    const list = palette[vendor];
    colors.set(entry.bucketKey, list[idx % list.length]);
  }
  return colors;
}

/**
 * Pool Adjacent Violators Algorithm (PAVA): exact L2-optimal non-decreasing
 * projection that removes minor NVML sensor backtracking at a power wall
 * while keeping all 20 active load steps (5%..100%) intact and hoverable.
 */
function isotonicNonDecreasing(values: number[]): number[] {
  const blocks: Array<{ sum: number; count: number }> = [];
  for (let i = 0; i < values.length; i++) {
    blocks.push({ sum: values[i], count: 1 });
    while (blocks.length >= 2) {
      const curr = blocks[blocks.length - 1];
      const prev = blocks[blocks.length - 2];
      if (prev.sum / prev.count > curr.sum / curr.count) {
        prev.sum += curr.sum;
        prev.count += curr.count;
        blocks.pop();
      } else {
        break;
      }
    }
  }
  const out = new Array<number>(values.length);
  let idx = 0;
  for (const b of blocks) {
    const mean = b.sum / b.count;
    for (let k = 0; k < b.count; k++) {
      out[idx++] = mean;
    }
  }
  return out;
}

/**
 * Retains every active measured load step (5%..100%) in ascending load order
 * with isotonic non-decreasing power coordinates so high-load power-wall points
 * (80%..100%) stay visible on the curve and inspectable via hover/tap.
 */
function buildPowerEnvelopePoints(
  points: CurvePoint[],
  getY: (pt: CurvePoint) => number
): EnvelopePoint[] {
  const valid = points
    .filter((p) => p.targetPct > 0 && p.powerMedianW > 0 && getY(p) > 0)
    .sort((a, b) => a.targetPct - b.targetPct);
  if (valid.length === 0) return [];
  if (valid.length === 1) {
    return [{ x: valid[0].powerMedianW, y: getY(valid[0]), raw: valid[0] }];
  }

  const isoX = isotonicNonDecreasing(valid.map((p) => p.powerMedianW));
  return valid.map((p, i) => ({
    x: isoX[i],
    y: getY(p),
    raw: p,
  }));
}

function computeFritschCarlsonTangents(vals: number[], ds: number[]): number[] {
  const n = vals.length;
  const slopes = new Array<number>(n - 1);
  for (let i = 0; i < n - 1; i++) {
    slopes[i] = (vals[i + 1] - vals[i]) / ds[i];
  }

  const tangents = new Array<number>(n).fill(0);
  tangents[0] = slopes[0];
  tangents[n - 1] = slopes[n - 2];

  for (let i = 1; i < n - 1; i++) {
    if (slopes[i - 1] * slopes[i] <= 0) {
      tangents[i] = 0;
    } else {
      const w1 = 2 * ds[i] + ds[i - 1];
      const w2 = ds[i] + 2 * ds[i - 1];
      tangents[i] = (w1 + w2) / (w1 / slopes[i - 1] + w2 / slopes[i]);
    }
  }

  for (let i = 0; i < n - 1; i++) {
    if (Math.abs(slopes[i]) < 1e-9) {
      tangents[i] = 0;
      tangents[i + 1] = 0;
      continue;
    }
    const alpha = tangents[i] / slopes[i];
    const beta = tangents[i + 1] / slopes[i];
    const sumSq = alpha * alpha + beta * beta;
    if (sumSq > 9) {
      const tau = 3 / Math.sqrt(sumSq);
      tangents[i] = tau * alpha * slopes[i];
      tangents[i + 1] = tau * beta * slopes[i];
    }
  }

  return tangents;
}

/**
 * Parametric chord-length Fritsch-Carlson monotone cubic Hermite (PCHIP) SVG
 * path generator: produces C1-continuous smooth curves through all 20 load
 * steps, handles vertical power-wall climbs smoothly, and prevents overshoot.
 */
function buildMonotoneCubicPath(pts: Array<{ x: number; y: number }>): string {
  const n = pts.length;
  if (n === 0) return '';
  if (n === 1) return `M ${pts[0].x.toFixed(1)} ${pts[0].y.toFixed(1)}`;
  if (n === 2) {
    return `M ${pts[0].x.toFixed(1)} ${pts[0].y.toFixed(1)} L ${pts[1].x.toFixed(1)} ${pts[1].y.toFixed(1)}`;
  }

  const ds = new Array<number>(n - 1);
  const xs = new Array<number>(n);
  const ys = new Array<number>(n);
  for (let i = 0; i < n; i++) {
    xs[i] = pts[i].x;
    ys[i] = pts[i].y;
  }
  for (let i = 0; i < n - 1; i++) {
    ds[i] = Math.max(0.001, Math.hypot(xs[i + 1] - xs[i], ys[i + 1] - ys[i]));
  }

  const tx = computeFritschCarlsonTangents(xs, ds);
  const ty = computeFritschCarlsonTangents(ys, ds);

  const d: string[] = [`M ${xs[0].toFixed(1)} ${ys[0].toFixed(1)}`];
  for (let i = 0; i < n - 1; i++) {
    const h = ds[i] / 3;
    const cp1x = xs[i] + tx[i] * h;
    const cp1y = ys[i] + ty[i] * h;
    const cp2x = xs[i + 1] - tx[i + 1] * h;
    const cp2y = ys[i + 1] - ty[i + 1] * h;
    d.push(
      `C ${cp1x.toFixed(1)} ${cp1y.toFixed(1)}, ${cp2x.toFixed(1)} ${cp2y.toFixed(1)}, ${xs[i + 1].toFixed(1)} ${ys[i + 1].toFixed(1)}`
    );
  }
  return d.join(' ');
}

function niceTightScale(maxVal: number, targetTicks: number): { step: number; max: number } {
  if (maxVal <= 0) return { step: 1, max: 10 };
  const padded = maxVal * 1.07;
  const rough = padded / Math.max(1, targetTicks);
  const mag = 10 ** Math.floor(Math.log10(rough));
  const norm = rough / mag;
  const mult = norm <= 1.3 ? 1 : norm <= 2 ? 2 : norm <= 2.5 ? 2.5 : norm <= 5 ? 5 : 10;
  const step = mult * mag;
  return { step, max: Math.ceil(padded / step) * step };
}

function relaxLabelPositions<T extends { labelY: number }>(
  items: T[],
  minY: number,
  maxY: number,
  preferredGap: number
): void {
  if (items.length === 0) return;
  items.sort((a, b) => a.labelY - b.labelY);
  const gap = items.length > 1 ? Math.min(preferredGap, (maxY - minY) / (items.length - 1)) : preferredGap;
  for (const item of items) {
    item.labelY = Math.max(minY, Math.min(maxY, item.labelY));
  }
  for (let iter = 0; iter < 12; iter++) {
    let moved = false;
    for (let i = 1; i < items.length; i++) {
      const diff = items[i].labelY - items[i - 1].labelY;
      if (diff < gap) {
        const push = (gap - diff) / 2;
        items[i - 1].labelY -= push;
        items[i].labelY += push;
        moved = true;
      }
    }
    if (items[0].labelY < minY) items[0].labelY = minY;
    for (let i = 1; i < items.length; i++) {
      if (items[i].labelY < items[i - 1].labelY + gap) {
        items[i].labelY = items[i - 1].labelY + gap;
      }
    }
    const last = items.length - 1;
    if (items[last].labelY > maxY) items[last].labelY = maxY;
    for (let i = last - 1; i >= 0; i--) {
      if (items[i].labelY > items[i + 1].labelY - gap) {
        items[i].labelY = items[i + 1].labelY - gap;
      }
    }
    if (!moved) break;
  }
}

function getFocusableElements(container: HTMLElement): HTMLElement[] {
  return Array.from(
    container.querySelectorAll<HTMLElement>(
      'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'
    )
  ).filter((el) => el.offsetParent !== null);
}

export function initCurveExplorer(root: HTMLElement): void {
  const clipId = `pgm-plot-clip-${++explorerInstanceSeq}`;
  const dataUrl = root.dataset.url || '/data/curves.json';
  const labels: ExplorerLabels = JSON.parse(root.dataset.labels || '{}');

  const stage = root.querySelector<HTMLElement>('[data-stage]')!;
  const svg = root.querySelector<SVGSVGElement>('[data-svg]')!;
  const tooltip = root.querySelector<HTMLElement>('[data-tooltip]')!;
  const legendEl = root.querySelector<HTMLElement>('[data-legend]')!;
  const tableBody = root.querySelector<HTMLElement>('[data-table-body]');
  const drawerBackdrop = root.querySelector<HTMLElement>('[data-drawer-backdrop]')!;
  const drawerDialog = drawerBackdrop.querySelector<HTMLElement>('[role="dialog"]')!;
  const drawerBody = root.querySelector<HTMLElement>('[data-drawer-body]')!;
  const drawerSearch = root.querySelector<HTMLInputElement>('[data-drawer-search]')!;
  const drawerCount = root.querySelector<HTMLElement>('[data-drawer-count]')!;
  const modalBackdrop = root.querySelector<HTMLElement>('[data-guide-backdrop]')!;
  const modalDialog = modalBackdrop.querySelector<HTMLElement>('[role="dialog"]')!;
  const zoomBar = root.querySelector<HTMLElement>('[data-zoom-bar]')!;
  const zoomXInput = root.querySelector<HTMLInputElement>('[data-zoom-x]')!;
  const zoomYInput = root.querySelector<HTMLInputElement>('[data-zoom-y]')!;
  const zoomXVal = root.querySelector<HTMLElement>('[data-zoom-x-val]')!;
  const zoomYVal = root.querySelector<HTMLElement>('[data-zoom-y-val]')!;
  const fsBtn = root.querySelector<HTMLButtonElement>('[data-toggle-fullscreen]');
  const openDrawerBtn = root.querySelector<HTMLButtonElement>('[data-open-drawer]');
  const openGuideBtn = root.querySelector<HTMLButtonElement>('[data-open-guide]');
  const closeGuideBtn = root.querySelector<HTMLButtonElement>('[data-close-guide]');

  let dataset: CurvesDataset | null = null;
  let colors = new Map<string, string>();
  const visibleKeys = new Set<string>();
  const pinnedKeys = new Set<string>();
  let hoveredKey: string | null = null;
  let metricMode: 'ghps' | 'mhpw' = 'ghps';
  let scaleMode: 'linear' | 'log' = 'linear';
  let showTiers = false;
  let xZoomFactor = 1.0;
  let yZoomFactor = 1.0;
  let lastTriggerEl: HTMLElement | null = null;

  const getY = (pt: CurvePoint): number => (metricMode === 'ghps' ? pt.actualGhps : pt.mhpw);

  function getActiveFocusKeys(): Set<string> | null {
    if (pinnedKeys.size > 0) {
      const merged = new Set(pinnedKeys);
      if (hoveredKey) merged.add(hoveredKey);
      return merged;
    }
    if (hoveredKey) return new Set([hoveredKey]);
    return null;
  }

  function updateFocusClasses(): void {
    const focus = getActiveFocusKeys();
    svg.querySelectorAll<SVGGElement>('.pgm-curve-group').forEach((g) => {
      const key = g.dataset.key || '';
      const active = !focus || focus.has(key);
      g.classList.toggle('is-dimmed', !active);
      g.classList.toggle('is-active', Boolean(focus && focus.has(key)));
    });
    legendEl.querySelectorAll<HTMLButtonElement>('.pgm-legend-pill').forEach((pill) => {
      const key = pill.dataset.key || '';
      const active = !focus || focus.has(key);
      pill.classList.toggle('is-dimmed', !active);
      pill.classList.toggle('is-pinned', pinnedKeys.has(key));
      pill.setAttribute('aria-pressed', String(pinnedKeys.has(key)));
    });
  }

  function hideTooltip(): void {
    tooltip.classList.remove('is-visible');
  }

  function showTooltip(
    entry: CurveEntry,
    pt: CurvePoint,
    px: number,
    py: number,
    tierInfo?: { label: string; selectionMode: string }
  ): void {
    const color = colors.get(entry.bucketKey) || '#34d399';
    const t = labels.tooltip;
    tooltip.textContent = '';

    const head = document.createElement('div');
    head.className = 'pgm-tooltip-head';
    const dot = document.createElement('span');
    dot.className = 'pgm-dot';
    dot.style.backgroundColor = color;
    const title = document.createElement('span');
    title.textContent = tierInfo ? `${entry.displayName} (${tierInfo.label})` : entry.displayName;
    head.append(dot, title);

    const grid = document.createElement('div');
    grid.className = 'pgm-tooltip-grid';
    const rows: Array<[string, string]> = [
      [t.power, `${pt.powerMedianW.toFixed(1)} W`],
      [t.throughput, `${pt.actualGhps.toFixed(2)} GH/s`],
      [t.efficiency, `${pt.mhpw.toFixed(1)} MH/W`],
      [t.load, `${pt.targetPct}%`],
      [t.clock, pt.grClockMhz ? `${pt.grClockMhz} MHz` : '-'],
      [t.temp, pt.tempC !== null ? `${pt.tempC} C` : '-'],
      [t.pstate, pt.pState || pt.pstate || '-'],
      [t.steady, `${entry.stability60s.meanGhps.toFixed(2)} GH/s (${entry.stability60s.cvPercent.toFixed(2)}%)`],
    ];
    if (tierInfo) {
      rows.push([t.tierMode, tierInfo.selectionMode]);
    }
    for (const [k, v] of rows) {
      const kEl = document.createElement('span');
      kEl.textContent = k;
      const vEl = document.createElement('span');
      vEl.textContent = v;
      grid.append(kEl, vEl);
    }

    tooltip.append(head, grid);
    tooltip.classList.add('is-visible');

    const stageRect = stage.getBoundingClientRect();
    const tipRect = tooltip.getBoundingClientRect();
    let left = px + 14;
    if (left + tipRect.width > stageRect.width - 8) left = px - tipRect.width - 14;
    left = Math.max(8, Math.min(stageRect.width - tipRect.width - 8, left));
    let top = py - tipRect.height / 2;
    top = Math.max(8, Math.min(stageRect.height - tipRect.height - 8, top));
    tooltip.style.left = `${left}px`;
    tooltip.style.top = `${top}px`;
  }

  function renderChart(): void {
    if (!dataset) return;
    svg.textContent = '';
    hideTooltip();

    const activeEntries = dataset.entries.filter((e) => visibleKeys.has(e.bucketKey));
    const stageWidth = Math.max(320, stage.clientWidth || 980);
    const isFullscreen = root.classList.contains('is-fullscreen');
    const isMobile = !isFullscreen && stageWidth < 640;

    let width: number;
    let height: number;
    if (isFullscreen) {
      const stageHeight = Math.max(360, stage.clientHeight || 620);
      width = Math.max(760, Math.round(stageWidth));
      height = Math.max(360, Math.round(stageHeight));
    } else if (isMobile) {
      width = 500;
      height = 370;
    } else {
      width = 980;
      height = 445;
    }

    svg.setAttribute('viewBox', `0 0 ${width} ${height}`);

    if (activeEntries.length === 0) {
      const msg = createSvg('text', {
        x: width / 2,
        y: height / 2,
        'text-anchor': 'middle',
        fill: 'var(--pgm-text-secondary)',
        'font-size': isMobile ? 13 : 14,
      });
      msg.textContent = labels.empty;
      svg.appendChild(msg);
      return;
    }

    const pad = isMobile
      ? { top: 24, right: 18, bottom: 48, left: 52 }
      : { top: 24, right: 216, bottom: 52, left: 68 };
    const plotW = Math.max(120, width - pad.left - pad.right);
    const plotH = Math.max(120, height - pad.top - pad.bottom);

    let rawMaxW = 100;
    let rawMaxY = 10;
    let rawMinPosY = Infinity;
    for (const e of activeEntries) {
      for (const pt of e.curve) {
        if (pt.targetPct <= 0) continue;
        if (pt.powerMedianW > rawMaxW) rawMaxW = pt.powerMedianW;
        const yv = getY(pt);
        if (yv > rawMaxY) rawMaxY = yv;
        if (yv > 0 && yv < rawMinPosY) rawMinPosY = yv;
      }
    }
    if (!Number.isFinite(rawMinPosY)) rawMinPosY = 1;

    const xTight = niceTightScale(rawMaxW, isMobile ? 4 : 6);
    const yTight = niceTightScale(rawMaxY, isMobile ? 4 : 5);
    const xMax = Math.max(50, xTight.max * xZoomFactor);
    const yMax = Math.max(1, yTight.max * yZoomFactor);
    const yMinLog = Math.max(0.5, Math.min(rawMinPosY * 0.75, yMax * 0.05));

    zoomXVal.textContent = `${Math.round(xMax)} W`;
    zoomYVal.textContent = metricMode === 'ghps' ? `${yMax.toFixed(1)} GH/s` : `${Math.round(yMax)} MH/W`;

    const mapX = (w: number): number => pad.left + (w / xMax) * plotW;
    const mapY = (v: number): number => {
      if (scaleMode === 'log') {
        const clamped = Math.max(yMinLog, v);
        const ratio = (Math.log10(clamped) - Math.log10(yMinLog)) / Math.max(0.01, Math.log10(yMax) - Math.log10(yMinLog));
        return pad.top + plotH - ratio * plotH;
      }
      return pad.top + plotH - (v / yMax) * plotH;
    };

    const defs = createSvg('defs');
    const clip = createSvg('clipPath', { id: clipId });
    clip.appendChild(createSvg('rect', { x: pad.left, y: pad.top, width: plotW, height: plotH }));
    defs.appendChild(clip);
    svg.appendChild(defs);

    const gridGroup = createSvg('g');
    const tickFontSize = isMobile ? 10.5 : 11;

    // Horizontal grid & Y ticks
    if (scaleMode === 'linear') {
      const yStep = niceTightScale(yMax / 1.07, isMobile ? 4 : 5).step;
      for (let y = 0; y <= yMax + 1e-6; y += yStep) {
        const py = mapY(y);
        if (py < pad.top - 1 || py > pad.top + plotH + 1) continue;
        gridGroup.appendChild(createSvg('line', {
          x1: pad.left,
          x2: pad.left + plotW,
          y1: py,
          y2: py,
          stroke: 'var(--pgm-grid)',
          'stroke-width': 1,
        }));
        const txt = createSvg('text', {
          x: pad.left - 8,
          y: py + 4,
          'text-anchor': 'end',
          fill: 'var(--pgm-text-dim)',
          'font-size': tickFontSize,
          'font-family': 'var(--sl-font-mono)',
        });
        txt.textContent = metricMode === 'ghps' ? String(Number(y.toFixed(1))) : String(Math.round(y));
        gridGroup.appendChild(txt);
      }
    } else {
      const logTicks = [0.5, 1, 2, 5, 10, 20, 40, 80, 150, 300, 600, 1000].filter((v) => v >= yMinLog * 0.9 && v <= yMax * 1.02);
      for (const y of logTicks) {
        const py = mapY(y);
        if (py < pad.top - 1 || py > pad.top + plotH + 1) continue;
        gridGroup.appendChild(createSvg('line', {
          x1: pad.left,
          x2: pad.left + plotW,
          y1: py,
          y2: py,
          stroke: 'var(--pgm-grid)',
          'stroke-width': 1,
        }));
        const txt = createSvg('text', {
          x: pad.left - 8,
          y: py + 4,
          'text-anchor': 'end',
          fill: 'var(--pgm-text-dim)',
          'font-size': tickFontSize,
          'font-family': 'var(--sl-font-mono)',
        });
        txt.textContent = String(y);
        gridGroup.appendChild(txt);
      }
    }

    // Vertical grid & X ticks
    const xStep = niceTightScale(xMax / 1.07, isMobile ? 4 : 6).step;
    for (let x = 0; x <= xMax + 1e-6; x += xStep) {
      const px = mapX(x);
      if (px < pad.left - 1 || px > pad.left + plotW + 1) continue;
      gridGroup.appendChild(createSvg('line', {
        x1: px,
        x2: px,
        y1: pad.top,
        y2: pad.top + plotH,
        stroke: 'var(--pgm-grid)',
        'stroke-width': 1,
      }));
      const txt = createSvg('text', {
        x: px,
        y: pad.top + plotH + 17,
        'text-anchor': 'middle',
        fill: 'var(--pgm-text-dim)',
        'font-size': tickFontSize,
        'font-family': 'var(--sl-font-mono)',
      });
      txt.textContent = `${Math.round(x)}W`;
      gridGroup.appendChild(txt);
    }

    // Axes & titles
    gridGroup.appendChild(createSvg('line', {
      x1: pad.left,
      x2: pad.left + plotW,
      y1: pad.top + plotH,
      y2: pad.top + plotH,
      stroke: 'var(--pgm-grid-strong)',
      'stroke-width': 1.2,
    }));
    gridGroup.appendChild(createSvg('line', {
      x1: pad.left,
      x2: pad.left,
      y1: pad.top,
      y2: pad.top + plotH,
      stroke: 'var(--pgm-grid-strong)',
      'stroke-width': 1.2,
    }));

    const xTitle = createSvg('text', {
      x: pad.left + plotW / 2,
      y: height - 10,
      'text-anchor': 'middle',
      fill: 'var(--pgm-text-secondary)',
      'font-size': isMobile ? 11.5 : 12,
      'font-weight': 600,
    });
    xTitle.textContent = labels.xLabel;
    gridGroup.appendChild(xTitle);

    const yTitle = createSvg('text', {
      x: isMobile ? 15 : 18,
      y: pad.top + plotH / 2,
      'text-anchor': 'middle',
      transform: `rotate(-90 ${isMobile ? 15 : 18} ${pad.top + plotH / 2})`,
      fill: 'var(--pgm-text-secondary)',
      'font-size': isMobile ? 11.5 : 12,
      'font-weight': 600,
    });
    yTitle.textContent = metricMode === 'ghps' ? labels.yLabelGhps : labels.yLabelMhpw;
    gridGroup.appendChild(yTitle);

    // Direction badge ("Upper-Left Better")
    const dirG = createSvg('g', { transform: `translate(${pad.left + 12}, ${pad.top + 10})` });
    const dirW = isMobile ? 112 : 124;
    dirG.appendChild(createSvg('rect', {
      x: 0,
      y: 0,
      width: dirW,
      height: 24,
      rx: 6,
      fill: 'var(--pgm-accent-bg)',
      stroke: 'var(--pgm-accent)',
      'stroke-opacity': 0.35,
    }));
    dirG.appendChild(createSvg('path', {
      d: 'M 12 16 L 12 8 L 20 8 M 12 8 L 20 16',
      fill: 'none',
      stroke: 'var(--pgm-accent)',
      'stroke-width': 1.8,
      'stroke-linecap': 'round',
      'stroke-linejoin': 'round',
    }));
    const dirTxt = createSvg('text', {
      x: 27,
      y: 16,
      fill: 'var(--pgm-accent-text)',
      'font-size': isMobile ? 10.5 : 11,
      'font-weight': 600,
    });
    dirTxt.textContent = labels.upperLeftBetter;
    dirG.appendChild(dirTxt);
    gridGroup.appendChild(dirG);
    svg.appendChild(gridGroup);

    const crossV = createSvg('line', {
      x1: 0, x2: 0, y1: pad.top, y2: pad.top + plotH,
      stroke: 'var(--pgm-text-dim)', 'stroke-dasharray': '3 3', 'stroke-opacity': 0.6, visibility: 'hidden',
    });
    const crossH = createSvg('line', {
      x1: pad.left, x2: pad.left + plotW, y1: 0, y2: 0,
      stroke: 'var(--pgm-text-dim)', 'stroke-dasharray': '3 3', 'stroke-opacity': 0.6, visibility: 'hidden',
    });
    const crossDot = createSvg('circle', {
      cx: 0, cy: 0, r: 5, fill: 'var(--pgm-accent)', stroke: 'var(--pgm-bg)', 'stroke-width': 2, visibility: 'hidden',
    });

    interface HitPoint {
      entry: CurveEntry;
      pt: CurvePoint;
      x: number;
      y: number;
      tierInfo?: { label: string; selectionMode: string };
    }

    const labelSpecs: Array<{
      entry: CurveEntry;
      peakX: number;
      peakY: number;
      labelY: number;
      inPlot: boolean;
      color: string;
    }> = [];
    const hitPoints: HitPoint[] = [];
    const curvesLayer = createSvg('g');

    for (const entry of activeEntries) {
      const color = colors.get(entry.bucketKey) || '#34d399';
      const envPts = buildPowerEnvelopePoints(entry.curve, getY);
      if (envPts.length === 0) continue;

      const coords = envPts.map((ep) => {
        const sx = mapX(ep.x);
        const sy = mapY(ep.y);
        hitPoints.push({ entry, pt: ep.raw, x: sx, y: sy });
        return { x: sx, y: sy, raw: ep.raw };
      });

      const g = createSvg('g', { class: 'pgm-curve-group', 'data-key': entry.bucketKey });
      const clipped = createSvg('g', { 'clip-path': `url(#${clipId})` });

      // Silky-smooth monotone cubic curve (intermediate sample dots hidden for clean readability)
      clipped.appendChild(createSvg('path', {
        class: 'pgm-curve-path',
        d: buildMonotoneCubicPath(coords),
        fill: 'none',
        stroke: color,
        'stroke-width': isMobile ? 2.5 : 2.7,
        'stroke-linecap': 'round',
        'stroke-linejoin': 'round',
      }));

      // Endpoint dot at 100% peak
      const peak = coords[coords.length - 1];
      clipped.appendChild(createSvg('circle', {
        cx: peak.x.toFixed(1),
        cy: peak.y.toFixed(1),
        r: isMobile ? 4 : 4.4,
        fill: color,
        stroke: 'var(--pgm-surface-code)',
        'stroke-width': 1.6,
      }));

      // All 4 operating tier markers (Eco, Balanced, Efficiency, Max) when toggled on
      if (showTiers) {
        const minActiveW = Math.min(...envPts.map((p) => p.x));
        const tiers: Array<[string, TierPoint]> = [
          [labels.tierTags.eco, entry.recommendedTiers.eco],
          [labels.tierTags.balanced, entry.recommendedTiers.balanced],
          [labels.tierTags.efficiency, entry.recommendedTiers.efficiency],
          [labels.tierTags.max, entry.recommendedTiers.max],
        ];
        let prevTierX = -999;
        let prevTierY = -999;
        for (const [tag, tp] of tiers) {
          if (!tp || tp.watts <= 0) continue;
          const clampedW = tp.selectionMode === 'synthetic-eco' ? Math.max(tp.watts, minActiveW) : tp.watts;
          const clampedMhpw = clampedW > 0 ? (tp.ghps * 1000) / clampedW : tp.mhpw;
          const tx = mapX(clampedW);
          const ty = mapY(metricMode === 'ghps' ? tp.ghps : clampedMhpw);
          const isSynthetic = tp.selectionMode.startsWith('synthetic');

          clipped.appendChild(createSvg('rect', {
            x: (tx - 4).toFixed(1),
            y: (ty - 4).toFixed(1),
            width: 8,
            height: 8,
            rx: 2,
            fill: 'var(--pgm-bg)',
            stroke: color,
            'stroke-width': 2,
            'stroke-dasharray': isSynthetic ? '2 1.5' : 'none',
          }));

          // Offset label vertically if two tier markers are close horizontally
          const yOffset = Math.hypot(tx - prevTierX, ty - prevTierY) < 26 ? 16 : -9;
          prevTierX = tx;
          prevTierY = ty;

          const tLbl = createSvg('text', {
            class: 'pgm-tier-label',
            x: tx.toFixed(1),
            y: (ty + yOffset).toFixed(1),
            'text-anchor': 'middle',
            fill: color,
            'font-size': isMobile ? 9 : 10,
            'font-family': 'var(--sl-font-mono)',
            'font-weight': 700,
          });
          tLbl.textContent = tag;
          clipped.appendChild(tLbl);

          // Add hit target for tier tooltip (with selectionMode)
          const nearestRaw = entry.curve.reduce((a, b) =>
            Math.abs(b.targetPct / 100 - tp.rateFraction) < Math.abs(a.targetPct / 100 - tp.rateFraction) ? b : a
          );
          hitPoints.push({
            entry,
            pt: {
              ...nearestRaw,
              targetPct: Math.round(tp.rateFraction * 100),
              actualGhps: tp.ghps,
              powerMedianW: clampedW,
              mhpw: clampedMhpw,
            },
            x: tx,
            y: ty,
            tierInfo: { label: tag, selectionMode: tp.selectionMode },
          });
        }
      }

      g.appendChild(clipped);
      curvesLayer.appendChild(g);
      const inPlot =
        peak.x >= pad.left - 1 &&
        peak.x <= pad.left + plotW + 1 &&
        peak.y >= pad.top - 1 &&
        peak.y <= pad.top + plotH + 1;
      labelSpecs.push({
        entry,
        peakX: peak.x,
        peakY: peak.y,
        labelY: peak.y,
        inPlot,
        color,
      });
    }

    // Desktop right-margin direct labeling (keeps plot area 100% unobstructed; mobile relies on legend pills below)
    if (!isMobile) {
      const marginMinY = pad.top + 12;
      const marginMaxY = pad.top + plotH - 8;
      relaxLabelPositions(labelSpecs, marginMinY, marginMaxY, 20);

      const gutterStart = pad.left + plotW + 3;
      const gutterEnd = pad.left + plotW + 14;
      const dotX = pad.left + plotW + 19;
      const textX = pad.left + plotW + 26;

      for (const spec of labelSpecs) {
        const g = curvesLayer.querySelector<SVGGElement>(
          `.pgm-curve-group[data-key="${CSS.escape(spec.entry.bucketKey)}"]`
        );
        if (!g) continue;

        if (spec.inPlot) {
          const lineStartX = Math.min(spec.peakX + 6, gutterStart);
          const leaderPath = `M ${lineStartX.toFixed(1)} ${spec.peakY.toFixed(1)} L ${gutterStart.toFixed(1)} ${spec.peakY.toFixed(1)} L ${gutterEnd.toFixed(1)} ${spec.labelY.toFixed(1)}`;
          g.appendChild(createSvg('path', {
            class: 'pgm-leader-line',
            d: leaderPath,
            fill: 'none',
            stroke: spec.color,
            'stroke-width': 1.1,
            'stroke-dasharray': '2 3',
            'stroke-opacity': 0.3,
          }));
        }

        const labelHit = createSvg('g', {
          class: 'pgm-end-label',
          style: 'cursor: pointer;',
        });
        labelHit.appendChild(createSvg('rect', {
          x: (gutterEnd - 2).toFixed(1),
          y: (spec.labelY - 9).toFixed(1),
          width: (pad.right - 12).toFixed(1),
          height: 18,
          fill: 'transparent',
        }));
        labelHit.appendChild(createSvg('circle', {
          cx: dotX.toFixed(1),
          cy: spec.labelY.toFixed(1),
          r: 3,
          fill: spec.color,
        }));
        const lbl = createSvg('text', {
          x: textX.toFixed(1),
          y: (spec.labelY + 3.8).toFixed(1),
          'text-anchor': 'start',
          fill: spec.color,
          'font-size': 11,
          'font-weight': 700,
          'font-family': 'var(--sl-font-mono)',
        });
        lbl.textContent = spec.entry.displayName;
        labelHit.appendChild(lbl);

        const key = spec.entry.bucketKey;
        labelHit.addEventListener('pointerenter', () => {
          hoveredKey = key;
          updateFocusClasses();
        });
        labelHit.addEventListener('pointerleave', () => {
          if (hoveredKey === key) {
            hoveredKey = null;
            updateFocusClasses();
          }
        });
        labelHit.addEventListener('click', () => {
          if (pinnedKeys.has(key)) pinnedKeys.delete(key);
          else pinnedKeys.add(key);
          updateFocusClasses();
        });

        g.appendChild(labelHit);
      }
    }

    svg.appendChild(curvesLayer);
    svg.append(crossV, crossH, crossDot);

    // Interactive nearest-point crosshair + curve hover highlight + click/tap pinning
    const overlay = createSvg('rect', {
      x: pad.left,
      y: pad.top,
      width: plotW,
      height: plotH,
      fill: 'transparent',
      style: 'cursor: crosshair;',
    });

    const findNearest = (clientX: number, clientY: number, respectFocus: boolean): HitPoint | null => {
      const rect = svg.getBoundingClientRect();
      if (rect.width <= 0 || rect.height <= 0) return null;
      const sx = ((clientX - rect.left) / rect.width) * width;
      const sy = ((clientY - rect.top) / rect.height) * height;
      const focus = respectFocus && pinnedKeys.size > 0 ? pinnedKeys : null;
      let best: HitPoint | null = null;
      let bestDist = isMobile ? 54 : 44;
      for (const hp of hitPoints) {
        if (focus && !focus.has(hp.entry.bucketKey)) continue;
        const dist = Math.hypot(hp.x - sx, hp.y - sy);
        if (dist < bestDist) {
          bestDist = dist;
          best = hp;
        }
      }
      return best;
    };

    const showCrosshairFor = (best: HitPoint, clientX: number, clientY: number): void => {
      crossV.setAttribute('x1', String(best.x));
      crossV.setAttribute('x2', String(best.x));
      crossV.setAttribute('visibility', 'visible');
      crossH.setAttribute('y1', String(best.y));
      crossH.setAttribute('y2', String(best.y));
      crossH.setAttribute('visibility', 'visible');
      crossDot.setAttribute('cx', String(best.x));
      crossDot.setAttribute('cy', String(best.y));
      crossDot.setAttribute('fill', colors.get(best.entry.bucketKey) || '#34d399');
      crossDot.setAttribute('visibility', 'visible');

      const stageRect = stage.getBoundingClientRect();
      showTooltip(best.entry, best.pt, clientX - stageRect.left, clientY - stageRect.top, best.tierInfo);
    };

    const clearHover = (): void => {
      crossV.setAttribute('visibility', 'hidden');
      crossH.setAttribute('visibility', 'hidden');
      crossDot.setAttribute('visibility', 'hidden');
      hideTooltip();
      if (hoveredKey !== null) {
        hoveredKey = null;
        updateFocusClasses();
      }
    };

    overlay.addEventListener('pointermove', (ev) => {
      const best = findNearest(ev.clientX, ev.clientY, false);
      if (!best) {
        clearHover();
        return;
      }
      if (hoveredKey !== best.entry.bucketKey) {
        hoveredKey = best.entry.bucketKey;
        updateFocusClasses();
      }
      showCrosshairFor(best, ev.clientX, ev.clientY);
    });

    overlay.addEventListener('pointerdown', (ev) => {
      if (ev.pointerType === 'mouse') return;
      const best = findNearest(ev.clientX, ev.clientY, false);
      if (!best) {
        clearHover();
        return;
      }
      hoveredKey = best.entry.bucketKey;
      updateFocusClasses();
      showCrosshairFor(best, ev.clientX, ev.clientY);
    });

    overlay.addEventListener('click', (ev) => {
      const best = findNearest(ev.clientX, ev.clientY, false);
      if (!best) return;
      togglePin(best.entry.bucketKey);
    });

    overlay.addEventListener('pointerleave', () => {
      clearHover();
    });

    svg.appendChild(overlay);
    updateFocusClasses();
  }

  function togglePin(key: string): void {
    if (pinnedKeys.has(key)) pinnedKeys.delete(key);
    else pinnedKeys.add(key);
    updateFocusClasses();
  }

  function renderLegend(): void {
    if (!dataset) return;
    legendEl.textContent = '';
    for (const entry of dataset.entries) {
      if (!visibleKeys.has(entry.bucketKey)) continue;
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'pgm-legend-pill';
      btn.dataset.key = entry.bucketKey;
      btn.setAttribute('aria-pressed', String(pinnedKeys.has(entry.bucketKey)));
      const dot = document.createElement('span');
      dot.className = 'pgm-dot';
      dot.style.backgroundColor = colors.get(entry.bucketKey) || '#34d399';
      const txt = document.createElement('span');
      txt.textContent = entry.displayName;
      btn.append(dot, txt);
      btn.addEventListener('mouseenter', () => {
        hoveredKey = entry.bucketKey;
        updateFocusClasses();
      });
      btn.addEventListener('mouseleave', () => {
        hoveredKey = null;
        updateFocusClasses();
      });
      btn.addEventListener('click', () => togglePin(entry.bucketKey));
      legendEl.appendChild(btn);
    }
    updateFocusClasses();
  }

  function renderTable(): void {
    if (!dataset || !tableBody) return;
    tableBody.textContent = '';
    for (const entry of dataset.entries) {
      if (!visibleKeys.has(entry.bucketKey)) continue;
      const tr = document.createElement('tr');
      const cells: Array<[string, boolean]> = [
        [entry.displayName, false],
        [`${entry.gpu.backend} (${entry.environment.osFamily})`, false],
        [`${entry.peakGhps.toFixed(2)} GH/s`, true],
        [`${entry.peakPowerW.toFixed(1)} W`, true],
        [`${entry.peakMhpw.toFixed(1)} MH/W`, true],
        [`${entry.stability60s.meanGhps.toFixed(2)} GH/s`, true],
        [`${entry.stability60s.cvPercent.toFixed(2)}%`, true],
        [String(entry.sampleCount), true],
      ];
      cells.forEach(([text, isNum], idx) => {
        const td = document.createElement('td');
        if (isNum) td.className = 'num';
        if (idx === 0) {
          const wrap = document.createElement('span');
          wrap.className = 'pgm-table-gpu';
          const dot = document.createElement('span');
          dot.className = 'pgm-dot';
          dot.style.backgroundColor = colors.get(entry.bucketKey) || '#34d399';
          const lbl = document.createElement('strong');
          lbl.textContent = text;
          wrap.append(dot, lbl);
          td.appendChild(wrap);
        } else {
          td.textContent = text;
        }
        tr.appendChild(td);
      });
      tableBody.appendChild(tr);
    }
  }

  function renderDrawer(query = ''): void {
    if (!dataset) return;
    drawerBody.textContent = '';
    drawerCount.textContent = labels.selectedCount
      .replace('{0}', String(visibleKeys.size))
      .replace('{1}', String(dataset.entries.length));

    const q = query.trim().toLowerCase();
    const byVendor = new Map<string, CurveEntry[]>();
    for (const e of dataset.entries) {
      const hay = `${e.displayName} ${e.gpu.model} ${e.gpu.backend} ${e.gpu.powerCapBucket} ${e.environment.osFamily}`.toLowerCase();
      if (q && !hay.includes(q)) continue;
      const groupKey = e.gpu.count > 1 ? labels.multiGpuGroup : e.gpu.vendor;
      if (!byVendor.has(groupKey)) byVendor.set(groupKey, []);
      byVendor.get(groupKey)!.push(e);
    }

    for (const [vendor, items] of byVendor.entries()) {
      const sec = document.createElement('div');
      sec.className = 'pgm-vendor-group';
      const h4 = document.createElement('h4');
      h4.textContent = `${vendor} (${items.length})`;
      sec.appendChild(h4);

      for (const e of items) {
        const row = document.createElement('div');
        row.className = 'pgm-filter-item';
        const lbl = document.createElement('label');
        const cb = document.createElement('input');
        cb.type = 'checkbox';
        cb.checked = visibleKeys.has(e.bucketKey);
        cb.addEventListener('change', () => {
          if (cb.checked) visibleKeys.add(e.bucketKey);
          else {
            visibleKeys.delete(e.bucketKey);
            pinnedKeys.delete(e.bucketKey);
          }
          renderDrawer(drawerSearch.value);
          renderAll();
        });
        const dot = document.createElement('span');
        dot.className = 'pgm-dot';
        dot.style.backgroundColor = colors.get(e.bucketKey) || '#34d399';
        const name = document.createElement('span');
        name.textContent = e.displayName;
        lbl.append(cb, dot, name);

        const meta = document.createElement('span');
        meta.className = 'pgm-filter-meta';
        meta.textContent = `${e.peakGhps.toFixed(1)} GH/s`;

        row.append(lbl, meta);
        sec.appendChild(row);
      }
      drawerBody.appendChild(sec);
    }
  }

  function renderAll(): void {
    if (!dataset) return;
    colors = assignColors(dataset.entries);
    renderChart();
    renderLegend();
    renderTable();
  }

  // Accessible modal/drawer open & close with focus trap and focus restore
  function closeDrawer(): void {
    if (!drawerBackdrop.classList.contains('is-open')) return;
    drawerBackdrop.classList.remove('is-open');
    lastTriggerEl?.focus();
    lastTriggerEl = null;
  }

  function closeGuide(): void {
    if (!modalBackdrop.classList.contains('is-open')) return;
    modalBackdrop.classList.remove('is-open');
    lastTriggerEl?.focus();
    lastTriggerEl = null;
  }

  function setFullscreen(active: boolean): void {
    root.classList.toggle('is-fullscreen', active);
    document.body.classList.toggle('pgm-fs-lock', active);
    if (fsBtn) {
      fsBtn.textContent = active ? labels.exitFullscreenBtn : labels.fullscreenBtn;
      fsBtn.setAttribute('aria-pressed', String(active));
    }
    requestAnimationFrame(() => renderChart());
  }

  function trapFocus(ev: KeyboardEvent, dialog: HTMLElement): void {
    if (ev.key !== 'Tab') return;
    const focusables = getFocusableElements(dialog);
    if (focusables.length === 0) return;
    const first = focusables[0];
    const last = focusables[focusables.length - 1];
    if (ev.shiftKey && document.activeElement === first) {
      ev.preventDefault();
      last.focus();
    } else if (!ev.shiftKey && document.activeElement === last) {
      ev.preventDefault();
      first.focus();
    }
  }

  // Wire toolbar controls
  root.querySelectorAll<HTMLButtonElement>('[data-metric]').forEach((btn) => {
    btn.addEventListener('click', () => {
      metricMode = btn.dataset.metric === 'mhpw' ? 'mhpw' : 'ghps';
      root.querySelectorAll<HTMLButtonElement>('[data-metric]').forEach((b) =>
        b.setAttribute('aria-pressed', String(b === btn))
      );
      renderChart();
    });
  });

  root.querySelectorAll<HTMLButtonElement>('[data-scale]').forEach((btn) => {
    btn.addEventListener('click', () => {
      scaleMode = btn.dataset.scale === 'log' ? 'log' : 'linear';
      root.querySelectorAll<HTMLButtonElement>('[data-scale]').forEach((b) =>
        b.setAttribute('aria-pressed', String(b === btn))
      );
      renderChart();
    });
  });

  const tiersBtn = root.querySelector<HTMLButtonElement>('[data-toggle-tiers]');
  tiersBtn?.addEventListener('click', () => {
    showTiers = !showTiers;
    tiersBtn.setAttribute('aria-pressed', String(showTiers));
    renderChart();
  });

  const zoomBtn = root.querySelector<HTMLButtonElement>('[data-toggle-zoom]');
  zoomBtn?.addEventListener('click', () => {
    const open = zoomBar.classList.toggle('is-open');
    zoomBtn.setAttribute('aria-pressed', String(open));
    if (root.classList.contains('is-fullscreen')) {
      requestAnimationFrame(() => renderChart());
    }
  });

  zoomXInput.addEventListener('input', () => {
    xZoomFactor = Number(zoomXInput.value) / 100;
    renderChart();
  });
  zoomYInput.addEventListener('input', () => {
    yZoomFactor = Number(zoomYInput.value) / 100;
    renderChart();
  });
  root.querySelector<HTMLButtonElement>('[data-reset-zoom]')?.addEventListener('click', () => {
    xZoomFactor = 1.0;
    yZoomFactor = 1.0;
    zoomXInput.value = '100';
    zoomYInput.value = '100';
    renderChart();
  });

  fsBtn?.addEventListener('click', () => {
    const next = !root.classList.contains('is-fullscreen');
    setFullscreen(next);
  });

  openDrawerBtn?.addEventListener('click', () => {
    lastTriggerEl = openDrawerBtn;
    renderDrawer(drawerSearch.value);
    drawerBackdrop.classList.add('is-open');
    drawerSearch.focus();
  });
  root.querySelector<HTMLButtonElement>('[data-close-drawer]')?.addEventListener('click', closeDrawer);
  drawerBackdrop.addEventListener('click', (e) => {
    if (e.target === drawerBackdrop) closeDrawer();
  });
  drawerDialog.addEventListener('keydown', (ev) => trapFocus(ev, drawerDialog));
  drawerSearch.addEventListener('input', () => renderDrawer(drawerSearch.value));

  root.querySelector<HTMLButtonElement>('[data-show-all]')?.addEventListener('click', () => {
    if (!dataset) return;
    dataset.entries.forEach((e) => visibleKeys.add(e.bucketKey));
    renderDrawer(drawerSearch.value);
    renderAll();
  });
  root.querySelector<HTMLButtonElement>('[data-hide-all]')?.addEventListener('click', () => {
    visibleKeys.clear();
    pinnedKeys.clear();
    renderDrawer(drawerSearch.value);
    renderAll();
  });

  openGuideBtn?.addEventListener('click', () => {
    lastTriggerEl = openGuideBtn;
    modalBackdrop.classList.add('is-open');
    (closeGuideBtn ?? modalDialog).focus();
  });
  closeGuideBtn?.addEventListener('click', closeGuide);
  modalBackdrop.addEventListener('click', (e) => {
    if (e.target === modalBackdrop) closeGuide();
  });
  modalDialog.addEventListener('keydown', (ev) => trapFocus(ev, modalDialog));

  // Global Escape handler for dialogs and fullscreen
  document.addEventListener('keydown', (ev) => {
    if (ev.key !== 'Escape') return;
    if (modalBackdrop.classList.contains('is-open')) {
      ev.preventDefault();
      closeGuide();
    } else if (drawerBackdrop.classList.contains('is-open')) {
      ev.preventDefault();
      closeDrawer();
    } else if (root.classList.contains('is-fullscreen')) {
      ev.preventDefault();
      setFullscreen(false);
      fsBtn?.focus();
    }
  });

  // React to Dark/Light theme switches immediately with accessible palette repaint
  const onThemeChange = () => {
    if (dataset) {
      renderAll();
      if (drawerBackdrop.classList.contains('is-open')) renderDrawer(drawerSearch.value);
    }
  };
  window.addEventListener('pgm-theme-change', onThemeChange);
  const themeObserver = new MutationObserver(onThemeChange);
  themeObserver.observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] });

  // Re-render responsively when crossing desktop/mobile or resizing fullscreen viewport
  let lastStageW = stage.clientWidth;
  let lastStageH = stage.clientHeight;
  if (typeof ResizeObserver !== 'undefined') {
    const ro = new ResizeObserver(() => {
      const w = stage.clientWidth;
      const h = stage.clientHeight;
      if (Math.abs(w - lastStageW) > 12 || (root.classList.contains('is-fullscreen') && Math.abs(h - lastStageH) > 12)) {
        lastStageW = w;
        lastStageH = h;
        renderChart();
      }
    });
    ro.observe(stage);
  }

  // Load static same-origin /data/curves.json (zero runtime GitHub API calls)
  fetch(dataUrl)
    .then((r) => {
      if (!r.ok) throw new Error(`HTTP ${r.status}`);
      return r.json() as Promise<CurvesDataset>;
    })
    .then((data) => {
      dataset = data;
      const featured = data.entries.filter((e) => e.featured !== false);
      const initial = featured.length > 0 ? featured : data.entries;
      for (const e of initial) visibleKeys.add(e.bucketKey);
      renderAll();
    })
    .catch((err) => {
      svg.textContent = '';
      const msg = createSvg('text', {
        x: 490,
        y: 220,
        'text-anchor': 'middle',
        fill: 'var(--pgm-text-secondary)',
        'font-size': 14,
      });
      msg.textContent = (labels.loadError || 'Failed to load curve dataset: {0}').replace('{0}', String(err.message || err));
      svg.appendChild(msg);
    });
}
