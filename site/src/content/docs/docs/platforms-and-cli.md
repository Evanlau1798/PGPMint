---
title: Platforms & CLI Reference
description: Command-line options for pgpmint curve, search, benchmark, verify, export, sync, and diag.
---

## Simplified Curve Measurement

```bash
# Default behavior: auto-saves sanitized JSON locally, prompts GPU picker on multi-GPU,
# runs full phases on canonical single non-sliding target, and prompts to upload.
pgpmint curve

# Non-interactive scripting examples
pgpmint curve --device all --no-upload --out ./my-curve.json
pgpmint curve --upload anonymous
```

## Core Commands

| Command | Purpose |
|---|---|
| `pgpmint devices [--json]` | Enumerate hardware compute GPUs across Vulkan, OpenCL, Metal, and DirectCompute. |
| `pgpmint verify` | Validate GPU kernels against the CPU SHA-1 oracle (1-16 hex, overflow, FindOne, cancellation). |
| `pgpmint curve` | Standardized 21-point curve + 60s stability benchmark with contention guard and dual-track PR upload. |
| `pgpmint search --pattern <HEX>` | Run resumable vanity Key ID search with `--tier eco|balanced|efficiency|max` and `--max-temp 65..90`. |
| `pgpmint export` | Export matched private & public OpenPGP v4 `.asc` files with `Cv25519` subkey and optional expiration. |
| `pgpmint sync` | Export/import encrypted progress and vault sync bundles across machines. |
| `pgpmint diag` | Developer startup-peak and micro-diagnostic suite (cooldown, calibration, sensor/batch/IMAD A/B). |
