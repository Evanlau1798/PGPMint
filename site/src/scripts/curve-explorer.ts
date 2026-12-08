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
  pstate: string | null;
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
  empty: string;
}

const SVG_NS = 'http://www.w3.org/2000/svg';

const PALETTE: Record<string, string[]> = {
  NVIDIA: ['#34d399', '#38bdf8', '#fbbf24', '#fb7185', '#a78bfa', '#2dd4bf', '#f97316'],
  AMD: ['#f43f5e', '#fb923c', '#facc15'],
  Apple: ['#60a5fa', '#818cf8', '#38bdf8'],
  Intel: ['#38bdf8', '#22d3ee', '#94a3b8'],
  Other: ['#a78bfa', '#94a3b8'],
};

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
  const counters = new Map<string, number>();
  const colors = new Map<string, string>();
  for (const entry of entries) {
    const vendor = entry.gpu.vendor in PALETTE ? entry.gpu.vendor : 'Other';
    const idx = counters.get(vendor) ?? 0;
    counters.set(vendor, idx + 1);
    const list = PALETTE[vendor];
    colors.set(entry.bucketKey, list[idx % list.length]);
  }
  return colors;
}

/**
 * Generates a smooth monotone SVG path (Fritsch-Carlson / midpoint Hermite)
 * so efficiency curves look sleek like SocPK without artificial cubic overshoot.
 */
function buildSmoothPath(pts: Array<{ x: number; y: number }>): string {
  if (pts.length === 0) return '';
  if (pts.length === 1) return `M ${pts[0].x.toFixed(1)} ${pts[0].y.toFixed(1)}`;
  const d: string[] = [`M ${pts[0].x.toFixed(1)} ${pts[0].y.toFixed(1)}`];
  for (let i = 0; i < pts.length - 1; i++) {
    const p0 = pts[Math.max(0, i - 1)];
    const p1 = pts[i];
    const p2 = pts[i + 1];
    const p3 = pts[Math.min(pts.length - 1, i + 2)];
    const tension = 0.22;
    const cp1x = p1.x + (p2.x - p0.x) * tension;
    const cp1y = p1.y + (p2.y - p0.y) * tension;
    const cp2x = p2.x - (p3.x - p1.x) * tension;
    const cp2y = p2.y - (p3.y - p1.y) * tension;
    d.push(
      `C ${cp1x.toFixed(1)} ${cp1y.toFixed(1)}, ${cp2x.toFixed(1)} ${cp2y.toFixed(1)}, ${p2.x.toFixed(1)} ${p2.y.toFixed(1)}`
    );
  }
  return d.join(' ');
}

function niceStep(maxVal: number, targetTicks: number): number {
  if (maxVal <= 0) return 1;
  const rough = maxVal / Math.max(1, targetTicks);
  const mag = 10 ** Math.floor(Math.log10(rough));
  const norm = rough / mag;
  const mult = norm <= 1 ? 1 : norm <= 2 ? 2 : norm <= 5 ? 5 : 10;
  return mult * mag;
}

export function initCurveExplorer(root: HTMLElement): void {
  const dataUrl = root.dataset.url || '/data/curves.json';
  const labels: ExplorerLabels = JSON.parse(root.dataset.labels || '{}');

  const stage = root.querySelector<HTMLElement>('[data-stage]')!;
  const svg = root.querySelector<SVGSVGElement>('[data-svg]')!;
  const tooltip = root.querySelector<HTMLElement>('[data-tooltip]')!;
  const legendEl = root.querySelector<HTMLElement>('[data-legend]')!;
  const tableBody = root.querySelector<HTMLElement>('[data-table-body]');
  const metaEl = root.querySelector<HTMLElement>('[data-dataset-meta]');
  const drawerBackdrop = root.querySelector<HTMLElement>('[data-drawer-backdrop]')!;
  const drawerBody = root.querySelector<HTMLElement>('[data-drawer-body]')!;
  const drawerSearch = root.querySelector<HTMLInputElement>('[data-drawer-search]')!;
  const drawerCount = root.querySelector<HTMLElement>('[data-drawer-count]')!;
  const modalBackdrop = root.querySelector<HTMLElement>('[data-guide-backdrop]')!;
  const zoomBar = root.querySelector<HTMLElement>('[data-zoom-bar]')!;
  const zoomXInput = root.querySelector<HTMLInputElement>('[data-zoom-x]')!;
  const zoomYInput = root.querySelector<HTMLInputElement>('[data-zoom-y]')!;
  const zoomXVal = root.querySelector<HTMLElement>('[data-zoom-x-val]')!;
  const zoomYVal = root.querySelector<HTMLElement>('[data-zoom-y-val]')!;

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

  const getY = (pt: CurvePoint): number => (metricMode === 'ghps' ? pt.actualGhps : pt.mhpw);

  function getActiveFocusKeys(): Set<string> | null {
    if (hoveredKey) {
      const s = new Set(pinnedKeys);
      s.add(hoveredKey);
      return s;
    }
    return pinnedKeys.size > 0 ? pinnedKeys : null;
  }

  function updateFocusClasses(): void {
    const focus = getActiveFocusKeys();
    svg.querySelectorAll<SVGGElement>('.pgm-curve-group').forEach((g) => {
      const key = g.dataset.key || '';
      const active = focus ? focus.has(key) : false;
      const dimmed = focus ? !focus.has(key) : false;
      g.classList.toggle('is-active', active);
      g.classList.toggle('is-dimmed', dimmed);
    });
    legendEl.querySelectorAll<HTMLButtonElement>('.pgm-legend-pill').forEach((pill) => {
      const key = pill.dataset.key || '';
      pill.classList.toggle('is-pinned', pinnedKeys.has(key));
      pill.classList.toggle('is-dimmed', Boolean(focus && !focus.has(key)));
    });
  }

  function showTooltip(entry: CurveEntry, pt: CurvePoint, px: number, py: number): void {
    tooltip.textContent = '';
    const head = document.createElement('div');
    head.className = 'pgm-tooltip-head';
    const dot = document.createElement('span');
    dot.className = 'pgm-dot';
    dot.style.backgroundColor = colors.get(entry.bucketKey) || '#34d399';
    const title = document.createElement('span');
    title.textContent = `${entry.displayName} (${pt.targetPct}%)`;
    head.append(dot, title);

    const grid = document.createElement('div');
    grid.className = 'pgm-tooltip-grid';
    const rows: Array<[string, string]> = [
      ['Throughput', `${pt.actualGhps.toFixed(3)} GH/s`],
      ['Board Power', `${pt.powerMedianW.toFixed(1)} W`],
      ['Yield', `${pt.mhpw.toFixed(2)} MH/W`],
      ['Core / Mem', pt.grClockMhz ? `${pt.grClockMhz} / ${pt.memClockMhz ?? '-'} MHz` : '-'],
      ['Temp / P-State', `${pt.tempC !== null ? `${pt.tempC} C` : '-'} · ${pt.pstate ?? '-'}`],
      ['60s Stability', `${entry.stability60s.meanGhps.toFixed(2)} GH/s (CV ${entry.stability60s.cvPercent.toFixed(2)}%)`],
      ['Backend', `${entry.gpu.backend} · n=${entry.sampleCount}`],
    ];
    for (const [k, v] of rows) {
      const kEl = document.createElement('span');
      kEl.textContent = k;
      const vEl = document.createElement('span');
      vEl.textContent = v;
      grid.append(kEl, vEl);
    }

    tooltip.append(head, grid);
    tooltip.classList.add('is-visible');

    const rect = stage.getBoundingClientRect();
    const tw = tooltip.offsetWidth || 240;
    const th = tooltip.offsetHeight || 160;
    const left = px + 16 + tw > rect.width ? Math.max(8, px - tw - 16) : px + 16;
    const top = Math.min(Math.max(8, py - th / 2), Math.max(8, rect.height - th - 8));
    tooltip.style.left = `${left}px`;
    tooltip.style.top = `${top}px`;
  }

  function hideTooltip(): void {
    tooltip.classList.remove('is-visible');
  }

  function renderChart(): void {
    if (!dataset) return;
    const activeEntries = dataset.entries.filter((e) => visibleKeys.has(e.bucketKey));
    svg.textContent = '';

    const width = 980;
    const height = root.classList.contains('is-fullscreen') ? 540 : 450;
    svg.setAttribute('viewBox', `0 0 ${width} ${height}`);

    if (activeEntries.length === 0) {
      const msg = createSvg('text', {
        x: width / 2,
        y: height / 2,
        'text-anchor': 'middle',
        fill: 'var(--pgm-text-secondary)',
        'font-size': 15,
      });
      msg.textContent = labels.empty;
      svg.appendChild(msg);
      return;
    }

    const pad = { top: 26, right: 176, bottom: 52, left: 70 };
    const plotW = width - pad.left - pad.right;
    const plotH = height - pad.top - pad.bottom;

    let rawMaxX = 0;
    let rawMaxY = 0;
    for (const entry of activeEntries) {
      for (const pt of entry.curve) {
        if (pt.targetPct === 0) continue;
        if (pt.powerMedianW > rawMaxX) rawMaxX = pt.powerMedianW;
        const yv = getY(pt);
        if (yv > rawMaxY) rawMaxY = yv;
      }
    }

    const xStep = niceStep(rawMaxX * 1.06 * xZoomFactor, 6);
    const maxX = Math.max(xStep, Math.ceil((rawMaxX * 1.06 * xZoomFactor) / xStep) * xStep);
    const yStep = niceStep(rawMaxY * 1.1 * yZoomFactor, 6);
    const maxY = Math.max(yStep, Math.ceil((rawMaxY * 1.1 * yZoomFactor) / yStep) * yStep);
    const minLogY = metricMode === 'ghps' ? 0.5 : 5;

    zoomXVal.textContent = `${Math.round(maxX)} W`;
    zoomYVal.textContent = metricMode === 'ghps' ? `${maxY.toFixed(0)} GH/s` : `${maxY.toFixed(0)} MH/W`;

    const mapX = (w: number): number => pad.left + (Math.min(Math.max(w, 0), maxX) / maxX) * plotW;
    const mapY = (v: number): number => {
      if (scaleMode === 'log') {
        const clamped = Math.max(minLogY, Math.min(v, maxY));
        const norm = (Math.log10(clamped) - Math.log10(minLogY)) / Math.max(0.01, Math.log10(maxY) - Math.log10(minLogY));
        return pad.top + plotH - norm * plotH;
      }
      return pad.top + plotH - (Math.min(Math.max(v, 0), maxY) / maxY) * plotH;
    };

    // Clip region for zoomed curves
    const defs = createSvg('defs');
    const clip = createSvg('clipPath', { id: 'pgm-plot-clip' });
    clip.appendChild(createSvg('rect', { x: pad.left, y: pad.top, width: plotW, height: plotH }));
    defs.appendChild(clip);
    svg.appendChild(defs);

    // Horizontal gridlines & Y ticks
    const gridGroup = createSvg('g');
    const yTicks: number[] = [];
    if (scaleMode === 'log') {
      const candidates = [0.5, 1, 2, 5, 10, 20, 40, 80, 150, 250, 500];
      for (const t of candidates) {
        if (t >= minLogY && t <= maxY) yTicks.push(t);
      }
      if (yTicks.length === 0) yTicks.push(minLogY, maxY);
    } else {
      for (let y = 0; y <= maxY + 1e-6; y += yStep) yTicks.push(Number(y.toFixed(2)));
    }

    for (const tick of yTicks) {
      const py = mapY(tick);
      gridGroup.appendChild(createSvg('line', {
        x1: pad.left,
        x2: pad.left + plotW,
        y1: py,
        y2: py,
        stroke: tick === 0 ? 'var(--pgm-grid-strong)' : 'var(--pgm-grid)',
        'stroke-width': tick === 0 ? 1.2 : 1,
      }));
      const lbl = createSvg('text', {
        x: pad.left - 10,
        y: py + 4,
        'text-anchor': 'end',
        fill: 'var(--pgm-text-dim)',
        'font-size': 11.5,
        'font-family': 'var(--sl-font-mono)',
      });
      lbl.textContent = String(tick);
      gridGroup.appendChild(lbl);
    }

    // Vertical X ticks
    for (let x = 0; x <= maxX + 1e-6; x += xStep) {
      const px = mapX(x);
      gridGroup.appendChild(createSvg('line', {
        x1: px,
        x2: px,
        y1: pad.top + plotH,
        y2: pad.top + plotH + 5,
        stroke: 'var(--pgm-grid-strong)',
      }));
      const lbl = createSvg('text', {
        x: px,
        y: pad.top + plotH + 20,
        'text-anchor': 'middle',
        fill: 'var(--pgm-text-dim)',
        'font-size': 11.5,
        'font-family': 'var(--sl-font-mono)',
      });
      lbl.textContent = `${Math.round(x)} W`;
      gridGroup.appendChild(lbl);
    }

    // Y axis spine & titles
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
      'font-size': 12,
      'font-weight': 600,
    });
    xTitle.textContent = labels.xLabel;
    gridGroup.appendChild(xTitle);

    const yTitle = createSvg('text', {
      x: 16,
      y: pad.top + plotH / 2,
      'text-anchor': 'middle',
      fill: 'var(--pgm-text-secondary)',
      'font-size': 12,
      'font-weight': 600,
      transform: `rotate(-90 16 ${pad.top + plotH / 2})`,
    });
    yTitle.textContent = metricMode === 'ghps' ? labels.yLabelGhps : labels.yLabelMhpw;
    gridGroup.appendChild(yTitle);

    // Upper-left directional efficiency indicator (clean geometric badge)
    const dirG = createSvg('g', { transform: `translate(${pad.left + 14}, ${pad.top + 12})` });
    dirG.appendChild(createSvg('rect', {
      x: 0,
      y: 0,
      width: 126,
      height: 24,
      rx: 6,
      fill: 'var(--pgm-accent-bg)',
      stroke: 'var(--pgm-accent)',
      'stroke-opacity': 0.35,
    }));
    dirG.appendChild(createSvg('path', {
      d: 'M 14 16 L 14 8 L 22 8 M 14 8 L 22 16',
      fill: 'none',
      stroke: 'var(--pgm-accent)',
      'stroke-width': 1.8,
      'stroke-linecap': 'round',
      'stroke-linejoin': 'round',
    }));
    const dirTxt = createSvg('text', {
      x: 29,
      y: 16,
      fill: 'var(--pgm-accent-text)',
      'font-size': 11,
      'font-weight': 600,
    });
    dirTxt.textContent = labels.upperLeftBetter;
    dirG.appendChild(dirTxt);
    gridGroup.appendChild(dirG);
    svg.appendChild(gridGroup);

    // Crosshair lines (updated on mousemove)
    const crossV = createSvg('line', {
      x1: 0, x2: 0, y1: pad.top, y2: pad.top + plotH,
      stroke: 'var(--pgm-text-dim)', 'stroke-dasharray': '3 3', 'stroke-opacity': 0.55, visibility: 'hidden',
    });
    const crossH = createSvg('line', {
      x1: pad.left, x2: pad.left + plotW, y1: 0, y2: 0,
      stroke: 'var(--pgm-text-dim)', 'stroke-dasharray': '3 3', 'stroke-opacity': 0.55, visibility: 'hidden',
    });
    const crossDot = createSvg('circle', {
      cx: 0, cy: 0, r: 5, fill: 'var(--pgm-accent)', stroke: 'var(--pgm-bg)', 'stroke-width': 2, visibility: 'hidden',
    });

    // Compute curve geometry and end-of-curve label collision positions
    const labelSpecs: Array<{ entry: CurveEntry; x: number; y: number; color: string }> = [];
    const hitPoints: Array<{ entry: CurveEntry; pt: CurvePoint; x: number; y: number }> = [];

    const curvesLayer = createSvg('g');
    for (const entry of activeEntries) {
      const color = colors.get(entry.bucketKey) || '#34d399';
      const sortedPts = entry.curve
        .filter((p) => p.targetPct > 0 && p.powerMedianW > 0 && getY(p) > 0)
        .sort((a, b) => a.targetPct - b.targetPct);
      if (sortedPts.length === 0) continue;

      const coords = sortedPts.map((p) => {
        const cx = mapX(p.powerMedianW);
        const cy = mapY(getY(p));
        hitPoints.push({ entry, pt: p, x: cx, y: cy });
        return { x: cx, y: cy, raw: p };
      });

      const g = createSvg('g', { class: 'pgm-curve-group', 'data-key': entry.bucketKey });
      const clipped = createSvg('g', { 'clip-path': 'url(#pgm-plot-clip)' });

      clipped.appendChild(createSvg('path', {
        class: 'pgm-curve-path',
        d: buildSmoothPath(coords),
        fill: 'none',
        stroke: color,
        'stroke-width': 2.4,
        'stroke-linecap': 'round',
        'stroke-linejoin': 'round',
      }));

      for (const c of coords) {
        clipped.appendChild(createSvg('circle', {
          cx: c.x.toFixed(1),
          cy: c.y.toFixed(1),
          r: c.raw.targetPct === 100 ? 4.2 : 2.3,
          fill: color,
          stroke: 'var(--pgm-surface-code)',
          'stroke-width': 1,
        }));
      }

      if (showTiers) {
        const tiers: Array<[string, TierPoint]> = [
          ['Eco', entry.recommendedTiers.eco],
          ['Bal', entry.recommendedTiers.balanced],
          ['Eff', entry.recommendedTiers.efficiency],
        ];
        for (const [tag, t] of tiers) {
          if (t.watts <= 0) continue;
          const tx = mapX(t.watts);
          const ty = mapY(metricMode === 'ghps' ? t.ghps : t.mhpw);
          clipped.appendChild(createSvg('rect', {
            x: tx - 4,
            y: ty - 4,
            width: 8,
            height: 8,
            rx: 2,
            fill: 'var(--pgm-bg)',
            stroke: color,
            'stroke-width': 2,
          }));
          const tLbl = createSvg('text', {
            x: tx,
            y: ty - 8,
            'text-anchor': 'middle',
            fill: color,
            'font-size': 9.5,
            'font-family': 'var(--sl-font-mono)',
            'font-weight': 700,
          });
          tLbl.textContent = tag;
          clipped.appendChild(tLbl);
        }
      }

      g.appendChild(clipped);
      g.addEventListener('mouseenter', () => {
        hoveredKey = entry.bucketKey;
        updateFocusClasses();
      });
      g.addEventListener('mouseleave', () => {
        hoveredKey = null;
        updateFocusClasses();
      });
      g.addEventListener('click', () => {
        togglePin(entry.bucketKey);
      });

      curvesLayer.appendChild(g);
      const peak = coords[coords.length - 1];
      labelSpecs.push({ entry, x: Math.min(peak.x + 8, pad.left + plotW + 8), y: peak.y, color });
    }

    // End-of-curve vertical collision avoidance (minimum 16px separation)
    labelSpecs.sort((a, b) => a.y - b.y);
    for (let i = 1; i < labelSpecs.length; i++) {
      if (labelSpecs[i].y - labelSpecs[i - 1].y < 16) {
        labelSpecs[i].y = labelSpecs[i - 1].y + 16;
      }
    }

    for (const spec of labelSpecs) {
      const g = curvesLayer.querySelector<SVGGElement>(`.pgm-curve-group[data-key="${CSS.escape(spec.entry.bucketKey)}"]`);
      if (!g) continue;
      const lbl = createSvg('text', {
        x: spec.x,
        y: Math.min(pad.top + plotH - 4, Math.max(pad.top + 12, spec.y + 4)),
        fill: spec.color,
        'font-size': 11.5,
        'font-weight': 600,
        'font-family': 'var(--sl-font-mono)',
      });
      lbl.textContent = spec.entry.displayName;
      g.appendChild(lbl);
    }

    svg.appendChild(curvesLayer);
    svg.append(crossV, crossH, crossDot);

    // Interactive nearest-point crosshair overlay
    const overlay = createSvg('rect', {
      x: pad.left,
      y: pad.top,
      width: plotW,
      height: plotH,
      fill: 'transparent',
    });
    overlay.addEventListener('mousemove', (ev) => {
      const rect = svg.getBoundingClientRect();
      const sx = ((ev.clientX - rect.left) / rect.width) * width;
      const sy = ((ev.clientY - rect.top) / rect.height) * height;
      const focus = getActiveFocusKeys();
      let best: { entry: CurveEntry; pt: CurvePoint; x: number; y: number } | null = null;
      let bestDist = 42;
      for (const hp of hitPoints) {
        if (focus && !focus.has(hp.entry.bucketKey)) continue;
        const d = Math.hypot(hp.x - sx, hp.y - sy);
        if (d < bestDist) {
          bestDist = d;
          best = hp;
        }
      }
      if (!best) {
        crossV.setAttribute('visibility', 'hidden');
        crossH.setAttribute('visibility', 'hidden');
        crossDot.setAttribute('visibility', 'hidden');
        hideTooltip();
        return;
      }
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
      showTooltip(best.entry, best.pt, ev.clientX - stageRect.left, ev.clientY - stageRect.top);
    });
    overlay.addEventListener('mouseleave', () => {
      crossV.setAttribute('visibility', 'hidden');
      crossH.setAttribute('visibility', 'hidden');
      crossDot.setAttribute('visibility', 'hidden');
      hideTooltip();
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
          wrap.style.display = 'inline-flex';
          wrap.style.alignItems = 'center';
          wrap.style.gap = '8px';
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
      const groupKey = e.gpu.count > 1 ? 'Multi-GPU' : e.gpu.vendor;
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
        meta.style.fontFamily = 'var(--sl-font-mono)';
        meta.style.fontSize = '0.75rem';
        meta.style.color = 'var(--pgm-text-dim)';
        meta.textContent = `${e.peakGhps.toFixed(1)} GH/s`;

        row.append(lbl, meta);
        sec.appendChild(row);
      }
      drawerBody.appendChild(sec);
    }
  }

  function renderAll(): void {
    renderChart();
    renderLegend();
    renderTable();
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

  const fsBtn = root.querySelector<HTMLButtonElement>('[data-toggle-fullscreen]');
  fsBtn?.addEventListener('click', () => {
    const active = root.classList.toggle('is-fullscreen');
    fsBtn.textContent = active ? labels.exitFullscreenBtn : labels.fullscreenBtn;
    if (active) zoomBar.classList.add('is-open');
    renderChart();
  });

  root.querySelector<HTMLButtonElement>('[data-open-drawer]')?.addEventListener('click', () => {
    renderDrawer(drawerSearch.value);
    drawerBackdrop.classList.add('is-open');
  });
  root.querySelector<HTMLButtonElement>('[data-close-drawer]')?.addEventListener('click', () => {
    drawerBackdrop.classList.remove('is-open');
  });
  drawerBackdrop.addEventListener('click', (e) => {
    if (e.target === drawerBackdrop) drawerBackdrop.classList.remove('is-open');
  });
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

  root.querySelector<HTMLButtonElement>('[data-open-guide]')?.addEventListener('click', () => {
    modalBackdrop.classList.add('is-open');
  });
  root.querySelector<HTMLButtonElement>('[data-close-guide]')?.addEventListener('click', () => {
    modalBackdrop.classList.remove('is-open');
  });
  modalBackdrop.addEventListener('click', (e) => {
    if (e.target === modalBackdrop) modalBackdrop.classList.remove('is-open');
  });

  // Load static same-origin /data/curves.json (zero GitHub API 429 risk!)
  fetch(dataUrl)
    .then((r) => {
      if (!r.ok) throw new Error(`HTTP ${r.status}`);
      return r.json() as Promise<CurvesDataset>;
    })
    .then((data) => {
      dataset = data;
      colors = assignColors(data.entries);
      for (const e of data.entries) visibleKeys.add(e.bucketKey);
      if (metaEl) {
        metaEl.textContent = `${data.uniqueGpuBuckets} GPUs · ${data.totalSubmissions} verified runs · SHA-256 ${data.datasetSha256.slice(0, 16)}... · ${data.generatedAtUtc.slice(0, 10)}`;
      }
      renderAll();
    })
    .catch((err) => {
      svg.textContent = '';
      const msg = createSvg('text', {
        x: 490, y: 220, 'text-anchor': 'middle', fill: 'var(--pgm-text-secondary)', 'font-size': 14,
      });
      msg.textContent = `Failed to load curves dataset: ${err.message}`;
      svg.appendChild(msg);
    });
}
