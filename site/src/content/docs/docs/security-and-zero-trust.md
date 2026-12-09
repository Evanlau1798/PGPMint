---
title: Security & Zero-Trust PGP
description: Vault encryption model, strict benchmark sanitization, and verifiable OpenPGP dataset signatures.
---

## Vault Security

- **Windows**: Private seeds are encrypted via `ProtectedData` (Windows DPAPI, `CurrentUser` scope) with zero plaintext seeds written to disk.
- **macOS**: Automatic Login Keychain vault unlock backed by per-vault random secrets.
- **Linux / Portable CLI**: Password-derived `Argon2id` + `AES-256-GCM` authenticated encryption.

## Zero-Trust Benchmark Pipeline

PGPMint is open-source, so **no private PGP signing key is ever embedded in client binaries**.

1. **Strict Sanitization (~4 KB JSON)**: Excludes hostnames, usernames, file paths, GPU UUIDs, PCI bus addresses, vault data, and custom patterns.
2. **Dual-Track Zero-Git Upload**:
   - **GitHub OAuth Device Flow**: Public `client_id` only; forks the repo under the contributor's account and opens a PR to `benchmark-data/submissions/`.
   - **Anonymous Relay (Cloudflare Worker)**: Rate-limited relay validates schema, SHA-256 digest, and physics, signs the Git commit object with the dedicated `PGPMint Benchmark Bot` Ed25519 key, and opens a PR.
3. **CI Verification & Dataset Signing**:
   - Every PR to `benchmark-data` must add files strictly inside `submissions/<gpu-slug>/`, pass canonical SHA-256 digest verification, anti-PII checks, contention audit checks, and physics monotonicity rules.
   - Merged datasets are aggregated into a single `aggregated/curves.json` file, signed with detached signature `aggregated/curves.json.asc`, and bundled statically into `pgpmint.evanlau1798.com` (zero runtime GitHub API calls).

## Verifying the Dataset Locally

Signing Key Fingerprint: `FB2CEEB8 4D80E17D 4FEC8F06 8A6742FF 50E4383A`

Direct static files:
- [curves.json](/data/curves.json)
- [curves.json.asc](/data/curves.json.asc)
- [SIGNING_KEY.asc](/data/SIGNING_KEY.asc)
- [benchmark-data branch](https://github.com/Evanlau1798/PGPMint/tree/benchmark-data)

```bash
curl -LO https://pgpmint.evanlau1798.com/data/SIGNING_KEY.asc
curl -LO https://pgpmint.evanlau1798.com/data/curves.json
curl -LO https://pgpmint.evanlau1798.com/data/curves.json.asc
gpg --import SIGNING_KEY.asc
gpg --verify curves.json.asc curves.json
```
