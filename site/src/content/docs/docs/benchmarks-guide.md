---
title: Efficiency Curve Methodology
description: Standardized 21-point power curve, 60-second stability measurement, contention blocking, and deduplication policy.
---

Every curve displayed in the [GPU Efficiency Explorer](/benchmarks/) follows the exact same standardized measurement protocol executed by both `pgpmint curve` and the desktop **Settings -> Hardware GPUs -> Measure Curve** button.

## Standardized Phases (~4 Minutes)

1. **Pre-Flight GPU Contention Gate & Thermal Cooldown**: Inspects active third-party 3D/Compute processes (Windows PDH + NVML + D3DKMT, Linux NVML + DRM `fdinfo`, macOS `IOAccelerator` + visible window/Liquid Glass check). Any active GPU consumer blocks measurement and lists the offending process names.
2. **UI Window Isolation**: Desktop apps hide all main, settings, and HUD windows during measurement (eliminating XAML/Mica, Avalonia, and macOS Liquid Glass compositing overhead).
3. **21-Point Settled Power Curve**: Runs `0%` idle plus `100%` down to `5%` in 5% steps (`3 s` settle + `5 s` measure at 10 Hz off-worker telemetry) on the canonical single fixed non-sliding 16-hex target `1145141919810114`.
4. **60-Second Full-Load Stability**: Measures steady-state throughput mean, median, coefficient of variation (`CV%`), thermal trajectory, and power-cap/thermal-throttle counts.
5. **Live Mid-Run Contention Abort**: Continuously monitors external 3D/Compute loads off the worker thread and immediately aborts if external interference occurs so contaminated curves are never saved or uploaded.

## Deduplication & Canonical Ranking

Submissions land on the dedicated `benchmark-data` branch under `submissions/<gpu-slug>/<file>.json`. On merge, CI groups records by `GPU model + count + backend + power-cap bucket` (for example `stock` vs `cap-450w`) and deterministically selects the single most stable, unthrottled, highest-reference-value curve per bucket into `aggregated/curves.json`, signed with the project's dedicated OpenPGP key.
