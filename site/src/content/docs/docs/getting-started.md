---
title: Install & Quick Start
description: Download PGPMint for Windows, macOS, or Linux and generate your first vanity OpenPGP Key ID.
---

## Download

Grab the latest native package from [GitHub Releases](https://github.com/Evanlau1798/PGPMint/releases/latest):

- **Windows 10/11 (x64 / ARM64)**: Standalone WinUI 3 app + `pgpmint.exe` CLI (DPAPI vault encryption).
- **macOS (Apple Silicon `arm64`)**: Signed `.dmg` / `.app` bundle with native Metal backend and Login Keychain vault unlock.
- **Linux (x64)**: Self-contained Avalonia desktop app + `pgpmint` CLI (Vulkan / OpenCL + Argon2id vault).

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
