/**
 * Shared monotone power-envelope smoothing and Fritsch-Carlson cubic Hermite
 * SVG path generator used by both CI static README SVGs and the web explorer.
 */

export function buildPowerEnvelopePoints(points, getY) {
  const valid = points
    .filter((p) => p.targetPct > 0 && p.powerMedianW > 0 && getY(p) > 0)
    .sort((a, b) => a.targetPct - b.targetPct);
  if (valid.length <= 2) {
    return valid.map((p) => ({ x: p.powerMedianW, y: getY(p), raw: p }));
  }

  const peakPower = Math.max(...valid.map((p) => p.powerMedianW));
  const minGapW = Math.max(3.5, peakPower * 0.012);

  // Walk downward from 100% peak to 5%: eliminate horizontal backtracking / power-wall cliffs
  // where lower-load points sit at virtually the same (or higher) wattage than a faster point.
  const keptRev = [valid[valid.length - 1]];
  let frontierW = valid[valid.length - 1].powerMedianW;
  for (let i = valid.length - 2; i >= 0; i--) {
    const pt = valid[i];
    if (pt.powerMedianW <= frontierW - minGapW) {
      keptRev.push(pt);
      frontierW = pt.powerMedianW;
    }
  }
  // Always retain the lowest measured active point if its wattage is below frontier
  const lowest = valid[0];
  if (keptRev[keptRev.length - 1] !== lowest && lowest.powerMedianW < frontierW - 0.5) {
    keptRev.push(lowest);
  }

  const envelope = keptRev.reverse().map((p) => ({
    x: p.powerMedianW,
    y: getY(p),
    raw: p,
  }));

  if (envelope.length <= 3) return envelope;

  // Endpoint-preserving 1-pass weighted smoothing absorbs small NVML sensor ripple
  // while keeping start (5%) and peak (100%) coordinates exact.
  const smoothed = [envelope[0]];
  for (let i = 1; i < envelope.length - 1; i++) {
    const prev = envelope[i - 1];
    const curr = envelope[i];
    const next = envelope[i + 1];
    const sx = prev.x * 0.2 + curr.x * 0.6 + next.x * 0.2;
    const sy = prev.y * 0.2 + curr.y * 0.6 + next.y * 0.2;
    // Guarantee strict monotonic x progression
    const clampedX = Math.max(smoothed[smoothed.length - 1].x + 0.5, Math.min(next.x - 0.5, sx));
    smoothed.push({ x: clampedX, y: sy, raw: curr.raw });
  }
  smoothed.push(envelope[envelope.length - 1]);
  return smoothed;
}

/**
 * Fritsch-Carlson monotone cubic Hermite interpolation (PCHIP):
 * produces C1-continuous silky curves with zero overshoot or artificial ringing.
 */
export function buildMonotoneCubicPath(pts) {
  const n = pts.length;
  if (n === 0) return '';
  if (n === 1) return `M ${pts[0].x.toFixed(1)} ${pts[0].y.toFixed(1)}`;
  if (n === 2) {
    return `M ${pts[0].x.toFixed(1)} ${pts[0].y.toFixed(1)} L ${pts[1].x.toFixed(1)} ${pts[1].y.toFixed(1)}`;
  }

  const dx = new Array(n - 1);
  const dy = new Array(n - 1);
  const slopes = new Array(n - 1);
  for (let i = 0; i < n - 1; i++) {
    dx[i] = Math.max(0.001, pts[i + 1].x - pts[i].x);
    dy[i] = pts[i + 1].y - pts[i].y;
    slopes[i] = dy[i] / dx[i];
  }

  const tangents = new Array(n).fill(0);
  tangents[0] = slopes[0];
  tangents[n - 1] = slopes[n - 2];

  for (let i = 1; i < n - 1; i++) {
    if (slopes[i - 1] * slopes[i] <= 0) {
      tangents[i] = 0;
    } else {
      const w1 = 2 * dx[i] + dx[i - 1];
      const w2 = dx[i] + 2 * dx[i - 1];
      tangents[i] = (w1 + w2) / (w1 / slopes[i - 1] + w2 / slopes[i]);
    }
  }

  // Fritsch-Carlson overshoot guard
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

  const cmds = [`M ${pts[0].x.toFixed(1)} ${pts[0].y.toFixed(1)}`];
  for (let i = 0; i < n - 1; i++) {
    const h = dx[i] / 3;
    const cp1x = pts[i].x + h;
    const cp1y = pts[i].y + tangents[i] * h;
    const cp2x = pts[i + 1].x - h;
    const cp2y = pts[i + 1].y - tangents[i + 1] * h;
    cmds.push(
      `C ${cp1x.toFixed(1)} ${cp1y.toFixed(1)}, ${cp2x.toFixed(1)} ${cp2y.toFixed(1)}, ${pts[i + 1].x.toFixed(1)} ${pts[i + 1].y.toFixed(1)}`
    );
  }
  return cmds.join(' ');
}

export function niceTightMax(maxVal, targetTicks = 5) {
  if (maxVal <= 0) return { step: 1, max: 10 };
  const padded = maxVal * 1.07;
  const rough = padded / Math.max(1, targetTicks);
  const mag = 10 ** Math.floor(Math.log10(rough));
  const norm = rough / mag;
  const mult = norm <= 1.3 ? 1 : norm <= 2 ? 2 : norm <= 2.5 ? 2.5 : norm <= 5 ? 5 : 10;
  const step = mult * mag;
  return { step, max: Math.ceil(padded / step) * step };
}
