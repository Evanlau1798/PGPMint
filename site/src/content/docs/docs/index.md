---
title: PGPMint Overview
description: Hardware GPU OpenPGP v4 (Ed25519) vanity Key ID generator across Windows, macOS, and Linux.
---

PGPMint searches for OpenPGP v4 (`Ed25519`) signing keys whose 16-hex Key ID matches your custom suffix, wildcard, character class, or symmetry pattern.

## Why PGPMint

- **Zero Python or CUDA setup**: Standalone native executables with built-in **Vulkan**, **OpenCL**, **Metal**, and **DirectCompute** compute kernels.
- **CPU SHA-1 oracle verification**: Every candidate hit returned by the GPU is independently verified on the CPU before touching the encrypted vault.
- **Adaptive 4-Tier Power Efficiency**: Automatically derives `Eco`, `Balanced`, `Efficiency`, and `Max` operating points from each GPU's real power-efficiency curve, yielding smoothly when games or 3D apps run.
- **Git-Ready OpenPGP Export**: Exports passphrase-protected `.asc` keys with an optional `Cv25519` encryption subkey ready for `gpg --import` and `git commit -S`.
- **Zero-Trust Community Efficiency Curves**: Explore verified multi-GPU curves on the [GPU Efficiency Explorer](/benchmarks/) or measure and submit your own hardware in one command (`pgpmint curve`).
