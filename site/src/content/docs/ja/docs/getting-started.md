---
title: インストールとクイックスタート
description: Windows・macOS・Linux 版 PGPMint をダウンロードして最初のカスタム OpenPGP Key ID を作成します。
---

## ダウンロード

[ダウンロードページ](/ja/#download) または [GitHub Releases](https://github.com/Evanlau1798/PGPMint/releases/latest) から最新のネイティブパッケージを取得できます。

- **Windows 10/11（x64 / ARM64）**：単一実行ファイルの WinUI 3 デスクトップアプリ（DPAPI 暗号化ボールト）および独立 CLI バイナリ（`PGPMint-cli-win-*.exe`）。
- **macOS（Apple Silicon `arm64` / Intel `x64`）**：ネイティブ Metal バックエンドとログインキーチェーン自動ロック解除を備えた `PGPMint.app` と `pgpmint` CLI 同梱アーカイブ。
- **Linux（x64 / ARM64）**：自己完結型の Avalonia デスクトップアプリと `pgpmint` CLI 同梱アーカイブ（Vulkan / OpenCL + Argon2id ボールト）。

## 基本的な CLI コマンド

```bash
# 検出されたハードウェア GPU と演算バックエンドを一覧表示
pgpmint devices

# GPU カーネルの演算精度を CPU SHA-1 オラクルと照合検証
pgpmint verify

# GPU 電力効率カーブを計測し、必要に応じて結果を投稿（オプション不要）
pgpmint curve

# Efficiency モードでカスタム 8 桁サフィックスを探索
pgpmint search --pattern DEADBEEF --tier efficiency

# 見つかった鍵を Git コミット署名用にエクスポート
pgpmint export --key <KEYID> --name "Your Name" --email "you@example.com" --output ./exported
```

## エクスポートした鍵を Git で使用する

```bash
gpg --import ./exported/<KEYID>.secret.asc
git config --global user.signingkey <FULL_40_HEX_FINGERPRINT>
git config --global commit.gpgsign true
```
