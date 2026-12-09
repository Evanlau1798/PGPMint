---
title: Efficiency Curve Methodology
description: Standardized 21-point power curve, 60-second stability measurement, contention blocking, and deduplication policy.
---

Every curve displayed in the [GPU Efficiency Explorer](/benchmarks/) follows the exact same standardized measurement protocol executed by both `pgpmint curve` and the desktop **Settings -> Hardware GPUs -> Measure Curve** button.

## Standardized Phases (~4 Minutes)

1. **Pre-Flight GPU Contention Gate & Thermal Cooldown**: Inspects active third-party 3D/Compute processes (Windows PDH + NVML + D3DKMT, Linux NVML + DRM `fdinfo`, macOS `IOAccelerator` + visible window/Liquid Glass check). Any active GPU consumer blocks measurement and lists the offending process names.
2. **UI Window Isolation**: Desktop apps hide all main, settings, and HUD windows during measurement (eliminating XAML/Mica, Avalonia, and macOS Liquid Glass compositing overhead).
3. **0% Idle Baseline & 60-Second Thermal-Equilibrium Full-Load Stability**: Measures the clean cold `0%` idle baseline first, then warms up at full load (`5 s`) and runs `60 s` of sustained full-load throughput (mean, median, `CV%`, thermal trajectory, and power-cap/thermal-throttle counts), capturing the final thermally settled `10 s` at 10 Hz as the canonical `100%` baseline point.
4. **95% to 5% Descending Power Curve**: Anchored directly to the thermally settled `100%` baseline, steps smoothly down from `95%` to `5%` in 5% increments (`3 s` settle + `5 s` measure at 10 Hz off-worker telemetry) on the canonical single fixed non-sliding 16-hex target `1145141919810114`.
5. **Live Mid-Run Contention Abort**: Continuously monitors external 3D/Compute loads off the worker thread and immediately aborts if external interference occurs so contaminated curves are never saved or uploaded.

## Deduplication & Canonical Ranking

Submissions land on the dedicated `benchmark-data` branch under `submissions/<gpu-slug>/<file>.json`. On merge, CI groups records by `GPU model + count + backend + power-cap bucket` (for example `stock` vs `cap-450w`) and deterministically selects the single most stable, unthrottled, highest-reference-value curve per bucket into `aggregated/curves.json`, signed with the project's dedicated OpenPGP key.
