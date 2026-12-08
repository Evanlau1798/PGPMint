[Back to README](../README.md) | [Platforms & CLI](platforms-and-cli.md) | [Architecture & Build](architecture-and-build.md)

# Benchmarks & Power-Efficiency Data

For compute sponsorship acknowledgements and the Cloud / Rented GPU Anti-Mining Risk Notice, see [Acknowledgements & Cloud GPU Usage Notice](../README.md#acknowledgements--cloud-gpu-usage-notice).

## Multi-GPU Summary

| Device / OS | Backend | Kernel / Workgroup | Micro Median | End-to-End Coordinator (`Max`) | Notes |
|---|---|---|---:|---:|---|
| **RTX 5090 (Linux x64, 450 W Cap)** | **OpenCL** | `opencl-sha1-four-v10` / `128` | **87.76 GH/s** | **78.32–79.48 GH/s** | `174.05 MH/W` (`450 W`); `84.58 GH/s` sliding13; 60s steady `76.28 GH/s` (`CV 0.82%`) |
| RTX 5090 (Linux x64, 450 W Cap) | Vulkan | `vulkan-sha1-four-v4` / `64`–`256` | 56.75–57.42 GH/s | 54.86–55.03 GH/s | Headless EGL ICD (`nvidia_egl_icd.json`, `v1.2.1` ref) |
| **RTX 3090 x2 NVLink (Linux x64)** | **OpenCL** | `opencl-sha1-four-v4` / `128` | — | **49.43–50.41 GH/s** | Dual-GPU `600 W` combined cap (`82.54 MH/W`; `46.42 GH/s` 60s steady, `v1.2.1` ref) |
| **RTX 3090 (Linux x64)** | **OpenCL** | `opencl-sha1-four-v10` / `128` | **29.82 GH/s** | **28.16–28.54 GH/s** | `300 W` cap (`94.05 MH/W`, `+18.5%` Ampere IMAD offload); 60s `28.07 GH/s` (`CV 0.78%`) |
| **RTX 3080 (Windows 11 x64)** | **Vulkan** | `vulkan-sha1-four-v10` / `128` | **23.41 GH/s** | **22.82–23.05 GH/s** | `345.5 W` (`66.06 MH/W`); P3 `Balanced` `52.17 MH/W` (`109 W`); 60s `22.86 GH/s` (`CV 1.41%`) |
| Apple M3 (macOS 15.6.1 `macos-arm64`) | MoltenVK | `vulkan-sha1-four-v4` | — | **~2.25 GH/s** | Physical Apple Silicon verification |
| Intel Alder Lake UHD (`ADL GT2`, Rocky Linux 9.8) | Vulkan | Mesa 25.2.7 | — | **566.99 MH/s** peak | `561.90 MH/s` median calibrated |

<p align="center">
  <img src="../assets/rtx5090-power-curve.svg" alt="PGPMint GPU efficiency curve (Power W vs Throughput GH/s) comparing RTX 5090 (OpenCL, 450 W cap), RTX 3090 x2 NVLink (OpenCL, 600 W cap), RTX 3090 (OpenCL, 300 W cap), and RTX 3080 (Vulkan)" width="100%" />
</p>

---

## NVIDIA GeForce RTX 5090 (Linux x64, 450 W Enforced Cap)

Measured on an **NVIDIA GeForce RTX 5090** (32 GiB VRAM, Driver `595.91.07`, enforced **450.00 W** cap vs `575.00 W` default) using `PGPMint v1.6.0+` (`opencl-sha1-four-v10`, Ampere IMAD offload automatically disabled on Blackwell `sm_120` after A/B verification) + native `LinuxGpuTelemetrySensor` (`libnvidia-ml.so.1`) on the 13-hex suffix `***1145141919810`.

Each point (`100%` `FullSpeed`, `95%`–`5%` under PGPMint 50 ms duty-cycle pacing) settled for 3 s before 5 s steady-state NVML measurement (`0%` = 5 s idle).

| Target Load | Throughput (GH/s) | Median Power (W) | Yield (MH/W) | GPU Util (%) | Core / Mem Clock (MHz) | Temp (C) | P-State | Power Cap Flags |
|---:|---:|---:|---:|---:|---|---:|:---:|---|
| **100%** | **78.318** | **449.97** | **174.05** | 99 | 2445 / 13801 | 67 | P1 | `SwPowerCap(50/50)` |
| **95%** | 73.109 | 450.04 | 162.45 | 88 | 2610 / 13801 | 69 | P1 | `SwPowerCap(50/50)` |
| **90%** | 69.457 | 449.99 | 154.35 | 82.5 | 2655 / 13801 | 71 | P1 | `SwPowerCap(50/50)` |
| **85%** | 65.951 | 448.85 | 146.93 | 77 | 2685 / 13801 | 72 | P1 | `SwPowerCap(50/50)` |
| **80%** | 62.134 | 429.47 | 144.68 | 73 | 2700 / 13801 | 74 | P1 | `SwPowerCap(50/50)` |
| **75%** | 58.461 | 411.58 | 142.04 | 68 | 2707 / 13801 | 73 | P1 | `SwPowerCap(50/50)` |
| **70%** | 54.678 | 392.19 | 139.42 | 64 | 2715 / 13801 | 73 | P1 | `SwPowerCap(40/50)` |
| **65%** | 50.782 | 372.75 | 136.24 | 59 | 2730 / 13801 | 73 | P1 | `SwPowerCap(25/50)` |
| **60%** | 46.987 | 353.58 | 132.89 | 55 | 2737 / 13801 | 72 | P1 | `SwPowerCap(18/50)` |
| **55%** | 43.068 | 333.20 | 129.26 | 52 | 2752 / 13801 | 72 | P1 | `None` |
| **50%** | 39.012 | 312.74 | 124.74 | 45 | 2760 / 13801 | 70 | P1 | `SwPowerCap(5/50)` |
| **45%** | 35.157 | 291.13 | 120.76 | 41 | 2767 / 13801 | 70 | P1 | `None` |
| **40%** | 31.265 | 258.09 | 121.14 | 37 | 2572 / 13801 | 68 | P1 | `None` |
| **35%** | 27.264 | 235.40 | 115.82 | 33 | 2557 / 13801 | 67 | P1 | `None` |
| **30%** | 23.420 | 213.51 | 109.69 | 27 | 2550 / 13801 | 65 | P1 | `None` |
| **25%** | 19.554 | 191.15 | 102.30 | 24 | 2535 / 13801 | 64 | P1 | `None` |
| **20%** | 15.709 | 169.53 | 92.66 | 19 | 2527 / 13801 | 62 | P1 | `None` |
| **15%** | 11.741 | 148.28 | 79.18 | 14 | 2512 / 13801 | 61 | P1 | `None` |
| **10%** | 7.844 | 126.35 | 62.08 | 9 | 2505 / 13801 | 59 | P1 | `None` |
| **5%** | 3.910 | 104.91 | 37.26 | 5 | 2497 / 13801 | 57 | P1 | `None` |
| **0% (Warm P1 Idle)** | 0.000 | 82.03 | — | 0 | 2475 / 13801 | 52 | P1 | `None` (cold P8 idle: `24.12 W`) |

- **Why `100%` (`Max`) peaks at `174.05 MH/W`**: Under the 450 W power limit, continuous full load settles around `2445 MHz` with ~2.63x the RTX 3080's per-watt yield (`66.06 MH/W`). Below `100%`, PGPMint's 50 ms duty-cycle pacing keeps GDDR7 at `13801 MHz` in `P1` (~105 W static floor at 5%), while `85%–95%` short bursts boost higher (`2610–2685 MHz`) and still saturate `450 W`. At `40%`, the core drops from `2767` to `2572 MHz`, cutting `33.0 W` and forming a slight efficiency knee (`121.14 MH/W`).
- **Plotted 4-Tier Operating Points (`EfficiencyCurveSelector`)**: RTX 5090 (with high-idle-power-floor `Eco` adaptation): `Eco` (`10%`) `7.84 GH/s @ 126.35 W` (`62.08 MH/W`), `Balanced` (`40%`) `31.26 GH/s @ 258.09 W` (`121.14 MH/W`), `Efficiency` (`70%`) `54.68 GH/s @ 392.19 W` (`139.42 MH/W`), `Max` (`100%`) `78.32 GH/s @ 449.97 W` (`174.05 MH/W`); RTX 3080 (Windows Vulkan `v10`): `Eco` (`10%`) `2.26 GH/s @ 56.05 W` (`40.27 MH/W`), `Balanced` (`25%`, P3) `5.70 GH/s @ 109.30 W` (`52.17 MH/W`), `Efficiency` (`55%`) `12.48 GH/s @ 301.89 W` (`41.35 MH/W`), `Max` (`100%`) `22.82 GH/s @ 345.45 W` (`66.06 MH/W`).
- **Live 4-Tier Coordinator Validation (5 s settle + 10 s `MultiGpuCoordinator`, `v10`)**: `Max` `76.877 GH/s @ 449.99 W` (`170.84 MH/W`), `Efficiency` (`67.8%`) `53.782 GH/s @ 386.21 W` (`139.26 MH/W`), `Balanced` (`31.1%`) `24.684 GH/s @ 220.12 W` (`112.14 MH/W`), `Eco` (`12.4%`) `9.877 GH/s @ 136.92 W` (`72.14 MH/W`).
- **60-Second Sustained `Max` Stability (`v10`)**: Mean **`76.275 GH/s`** (median **`76.037 GH/s`**, `CV = 0.82%`), mean power **`449.99 W`** (**`169.50 MH/W`**), temperature stabilizing `72 C -> 79 C` (`0/60` thermal throttling, `60/60` `SwPowerCap`).

---

## NVIDIA GeForce RTX 3090 x2 NVLink & Single-GPU (OpenCL, 4x128, 300 W/GPU Cap)

### RTX 3090 x2 NVLink Multi-GPU Summary

- **Hardware & Topology**: 2x NVIDIA GeForce RTX 3090 (24 GiB each, 4-lane NVLink `NV4`, enforced `300.00 W` cap per card = `600.00 W` combined vs `350 W x2` stock), Ubuntu 22.04.5 LTS, Driver `595.99.02`.
- **Single vs Dual-GPU Scaling**: 1x RTX 3090 standalone `24.289 GH/s` (`299.1 W`, `81.20 MH/W`); 2x RTX 3090 30 s calibration `50.414 GH/s` (`GPU 0`: `25.042 GH/s`, `GPU 1`: `25.372 GH/s`, **`2.03x`** scaling on settled `Max` `49.429 GH/s @ 598.83 W` / `82.54 MH/W`).
- **4-Tier Operating Points (`power_curve_settled.csv`)**: `Eco` (`5%`, `power-floor-fallback`) `2.52 GH/s @ 277.99 W` (`9.08 MH/W`), `Balanced` (`15%`) `7.56 GH/s @ 319.29 W` (`23.68 MH/W`), `Efficiency` (`55%`) `27.06 GH/s @ 523.91 W` (`51.64 MH/W`), `Max` (`100%`) `49.43 GH/s @ 598.83 W` (`82.54 MH/W`). Because P-State `P2` keeps idle floor at `278 W` (`46.4%` of `600 W`), `IsHighIdlePowerFloor` automatically surfaces the `Max`-tier recommendation hint.
- **60-Second Sustained `Max` Stability**: Mean **`46.416 GH/s @ 550.6 W` (`84.31 MH/W`)** as stacked-slot `GPU 0` reaches thermal steady-state (`82–83 C`, `299 -> 242 W`) while `GPU 1` remains at `66 C / 299 W`.

### RTX 3090 Single-GPU Summary (`opencl-sha1-four-v10`, Ampere IMAD Offload)

- **Hardware & Power Limit**: Standalone NVIDIA GeForce RTX 3090 (24 GiB VRAM, enforced **`300.00 W`** cap vs `420.00 W` default), Driver `595.99.02`.
- **Ampere `sm_86` IMAD Dual-Pipe Offload A/B**: Paired ABBA micro-benchmarks gained **`+18.52%`** on `single13` (`25.09 -> 29.82 GH/s`, 6/6 wins), **`+17.34%`** on `sliding13_4r` (`24.38 -> 28.55 GH/s`, 6/6 wins), and **`+16.61%`** on `dec16_swar` (`24.51 -> 28.48 GH/s`, 6/6 wins).
- **Calibration & 21-Point Curve**: 30 s calibration peaked at **`28.551 GH/s`** (median **`28.541 GH/s @ 298.87 W`**); settled `100%` hit **`28.157 GH/s @ 299.39 W` (`94.05 MH/W`)** — `+10.4%` sustained throughput and `+10.1%` MH/W at the same `300 W` wall compared to `v1.2.1` (`25.511 GH/s`, `85.42 MH/W`). Compared to RTX 3080 (`22.82 GH/s @ 345.45 W` / `66.06 MH/W`), the `300 W`-capped RTX 3090 delivers **`+23.4%` throughput** at **`-46 W` lower draw** (**`+42.4%` higher yield**).
- **4-Tier Operating Points (`power_curve_settled.csv`)**: `Eco` (`5%`) `1.41 GH/s @ 154.88 W` (`9.11 MH/W`), `Balanced` (`10%`) `2.80 GH/s @ 169.62 W` (`16.49 MH/W`), `Efficiency` (`45%`) `12.57 GH/s @ 262.85 W` (`47.82 MH/W`), `Max` (`100%`) `28.16 GH/s @ 299.39 W` (`94.05 MH/W`). Because P-State `P2` pins low-load draw at `154.9 W` (`51.6%` of `300 W`), `IsHighIdlePowerFloor` automatically triggers the `Max`-tier recommendation hint.
- **60-Second Sustained `Max` Stability**: Mean **`28.068 GH/s`** (median **`28.039 GH/s`**, `CV = 0.78%`) at **`299.18 W`** (**`93.81 MH/W`**), stabilizing at **`68 -> 72 C`** with **`0/60` thermal throttling**.

---

## RTX 3080 Backend Comparison & Kernel Evolution (Windows 11 x64)

Measured on an **NVIDIA GeForce RTX 3080** (Windows 11 x64, WDDM driver `32.0.16.1088`, Release x64, `Max` tier), covering host Ed25519 key generation, SHA-1 schedule precomputation, GPU dispatch, and readback (16 warmup + 31 timed FindOne dispatches, 8-hex and 16-hex suffixes, plus 5 s end-to-end `MultiGpuCoordinator` + `KeySchedulePool`):

| Backend | Kernel | 134M Batch Median | 536M Batch Median | End-to-End Coordinator (`Max`) |
|---|---|---:|---:|---:|
| Native Vulkan (`vulkan-1.dll`) | `vulkan-sha1-four-v4` (`ubo-spirv-v4`) | **5.63–6.12 ms** (`21.93–23.82 GH/s`) | **23.11–23.14 ms** (`23.20–23.24 GH/s`) | **23.23 GH/s** |
| Native OpenCL (`OpenCL.dll`) | `opencl-sha1-four-v4` (`cmem0-v4`) | **5.68–6.27 ms** (`21.42–23.61 GH/s`) | **23.78–23.92 ms** (`22.44–22.58 GH/s`) | **23.19 GH/s** |
| DirectCompute (`D3D11 cs_5_0`) | `d3d11-sha1-four-v4` (`cb1-v4`) | **9.14–9.44 ms** (`14.21–14.69 GH/s`) | **37.33–37.38 ms** (`14.36–14.38 GH/s`) | Fallback tier |

- **Concurrent 3D / Video Contention**: Under concurrent dual-stream NVDEC hardware video decoding (3%–11% decoder load), counterbalanced 2-round `MultiGpuCoordinator` averages held **21.35 GH/s** (`-8.08%`) on Vulkan vs **18.98 GH/s** (`-18.14%`) on OpenCL, making Vulkan the default Tier-1 desktop backend.
- **Historical Baselines**: Earlier RTX 3080 iterations progressed from `v1` (`21.06 GH/s` tray / `20.00 GH/s` foreground on OpenCL `opencl-sha1-four-v1`, `13.51 GH/s` on DirectCompute `d3d11-sha1-four-v1`) through `v3` (`ad24a05`: `6.97–7.44 ms` OpenCL vs `10.40–10.74 ms` DirectCompute on 134M batches) to the `v4` zero-spill register/constant-memory design and `v5` wildcard/prefix support.

---

## Expected Average Wait Time & Comparison

### Expected Average Wait Time (at 20 GH/s)

| Pattern Fixed Length | Search Space ($16^k$) | Expected Average Time |
|---:|---:|---:|
| 8 hex chars | $4.29 \times 10^{9}$ | ~0.2 s |
| 10 hex chars | $1.10 \times 10^{12}$ | ~55 s |
| 12 hex chars | $2.81 \times 10^{14}$ | ~3.9 hours |
| 13 hex chars | $4.50 \times 10^{15}$ | ~2.6 days |
| 14 hex chars | $7.21 \times 10^{16}$ | ~41.7 days |

### Comparison with Alternatives

| Capability | PGPMint | CLI CUDA Tools | CLI OpenCL Tools | Browser WebGL/WebGPU |
|---|---|---|---|---|
| Native Desktop UI & Tray / Menu Bar | Yes (WinUI 3 / SwiftUI / Avalonia) | No | No | Browser tab (throttled in background) |
| Zero Python / CUDA Toolkit Setup | Yes (standalone exe / self-contained) | Requires CUDA | Requires runtime | Yes |
| Universal GPU Backend Fallback | Vulkan + OpenCL + DirectCompute / Metal | NVIDIA only | Needs OpenCL ICD | Browser dependent |
| Multi-GPU + Power-Efficiency Tiers | Yes (`Eco` / `Balanced` / `Efficiency` / `Max`) | Full speed only | Full speed only | Limited |
| Encrypted Vault + Git-Ready `.asc` | Yes (DPAPI / Argon2id + self-sig + `Cv25519`) | Raw export | Raw export | Manual download |
