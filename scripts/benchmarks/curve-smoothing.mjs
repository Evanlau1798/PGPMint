/**
 * Shared isotonic power-preserving point builder and parametric chord-length
 * Fritsch-Carlson monotone cubic Hermite SVG path generator used by both CI
 * static README SVGs and the web explorer.
 */

/**
 * Pool Adjacent Violators Algorithm (PAVA): exact L2-optimal non-decreasing
 * projection that removes minor NVML sensor backtracking (e.g. 0.1-1W jitter
 * at a power cap wall) while retaining every measured load step (5%..100%).
 */
export function isotonicNonDecreasing(values) {
  const blocks = [];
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
  const out = new Array(values.length);
  let idx = 0;
  for (const b of blocks) {
    const mean = b.sum / b.count;
    for (let k = 0; k < b.count; k++) {
      out[idx++] = mean;
    }
  }
  return out;
}

export function buildPowerEnvelopePoints(points, getY) {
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

function computeFritschCarlsonTangents(vals, ds) {
  const n = vals.length;
  const slopes = new Array(n - 1);
  for (let i = 0; i < n - 1; i++) {
    slopes[i] = (vals[i + 1] - vals[i]) / ds[i];
  }

  const tangents = new Array(n).fill(0);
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

  // Fritsch-Carlson overshoot guard preserves strict monotonicity on every segment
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
 * steps, handles vertical power-wall climbs cleanly, and guarantees zero
 * horizontal backtracking or artificial ringing.
 */
export function buildMonotoneCubicPath(pts) {
  const n = pts.length;
  if (n === 0) return '';
  if (n === 1) return `M ${pts[0].x.toFixed(1)} ${pts[0].y.toFixed(1)}`;
  if (n === 2) {
    return `M ${pts[0].x.toFixed(1)} ${pts[0].y.toFixed(1)} L ${pts[1].x.toFixed(1)} ${pts[1].y.toFixed(1)}`;
  }

  const ds = new Array(n - 1);
  const xs = new Array(n);
  const ys = new Array(n);
  for (let i = 0; i < n; i++) {
    xs[i] = pts[i].x;
    ys[i] = pts[i].y;
  }
  for (let i = 0; i < n - 1; i++) {
    ds[i] = Math.max(0.001, Math.hypot(xs[i + 1] - xs[i], ys[i + 1] - ys[i]));
  }

  const tx = computeFritschCarlsonTangents(xs, ds);
  const ty = computeFritschCarlsonTangents(ys, ds);

  const cmds = [`M ${xs[0].toFixed(1)} ${ys[0].toFixed(1)}`];
  for (let i = 0; i < n - 1; i++) {
    const h = ds[i] / 3;
    const cp1x = xs[i] + tx[i] * h;
    const cp1y = ys[i] + ty[i] * h;
    const cp2x = xs[i + 1] - tx[i + 1] * h;
    const cp2y = ys[i + 1] - ty[i + 1] * h;
    cmds.push(
      `C ${cp1x.toFixed(1)} ${cp1y.toFixed(1)}, ${cp2x.toFixed(1)} ${cp2y.toFixed(1)}, ${xs[i + 1].toFixed(1)} ${ys[i + 1].toFixed(1)}`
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
