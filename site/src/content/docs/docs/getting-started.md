---
title: Install & Quick Start
description: Download PGPMint for Windows, macOS, or Linux and generate your first vanity OpenPGP Key ID.
---

## Download

Grab the latest native package from the [Download section](/#download) or [GitHub Releases](https://github.com/Evanlau1798/PGPMint/releases/latest):

- **Windows 10/11 (x64 / ARM64)**: Single-file WinUI 3 desktop app (DPAPI vault encryption) plus standalone CLI binaries (`PGPMint-cli-win-*.exe`).
- **macOS (Apple Silicon `arm64` / Intel `x64`)**: Native `PGPMint.app` bundle with Metal compute, Login Keychain unlock, and bundled `pgpmint` CLI.
- **Linux (x64 / ARM64)**: Self-contained Avalonia desktop app with Vulkan / OpenCL, Argon2id vault, and bundled `pgpmint` CLI.

## Quick CLI Commands

```bash
# List detected hardware GPUs and compute backends
pgpmint devices

# Verify GPU kernel accuracy against the CPU SHA-1 oracle
pgpmint verify

# Measure and optionally submit your GPU efficiency curve (zero flags needed)
pgpmint curve

# Search for a custom 8-hex suffix in Efficiency tier
pgpmint search --pattern DEADBEEF --tier efficiency

# Export a matched key for Git commit signing
pgpmint export --key <KEYID> --name "Your Name" --email "you@example.com" --output ./exported
```

## Using Exported Keys with Git

```bash
gpg --import ./exported/<KEYID>.secret.asc
git config --global user.signingkey <FULL_40_HEX_FINGERPRINT>
git config --global commit.gpgsign true
```
