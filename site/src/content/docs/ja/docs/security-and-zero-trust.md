---
title: セキュリティと Zero-Trust OpenPGP
description: ボールト暗号化モデル、厳格なベンチマーク匿名化、および OpenPGP データセット署名の検証手順。
---

## ボールトのセキュリティ

- **Windows**：秘密シードは `ProtectedData`（Windows DPAPI、`CurrentUser` スコープ）で暗号化され、平文のシードがディスクに書き込まれることはありません。
- **macOS**：ボールトごとのランダムシークレットをログインキーチェーンに保管し、自動的にロック解除します。
- **Linux / ポータブル CLI**：パスワード導出の `Argon2id` + `AES-256-GCM` 認証付き暗号化で保護します。

## Zero-Trust ベンチマークパイプライン

PGPMint はオープンソースのため、**クライアントバイナリに秘密の PGP 署名鍵を埋め込むことは一切ありません**。

1. **厳格な匿名化（約 4 KB の JSON）**：ホスト名・ユーザー名・ファイルパス・GPU UUID・PCI バスアドレス・ボールト内容・カスタム探索パターンをすべて除外します。
2. **Git 不要のデュアルトラック投稿**：
   - **GitHub OAuth Device Flow**：公開 `client_id` のみを使用し、投稿者アカウントにリポジトリをフォークして `benchmark-data/submissions/` へ PR を作成します。
   - **匿名リレー（Cloudflare Worker）**：レート制限付きリレーがスキーマ・SHA-256 ダイジェスト・物理整合性を検証し、専用の `PGPMint Benchmark Bot` Ed25519 鍵で Git コミットに署名して PR を作成します。
3. **CI 検証とデータセット署名**：
   - `benchmark-data` へのすべての PR は `submissions/<gpu-slug>/` 配下への追加のみ許可され、正規 SHA-256 ダイジェスト・PII 検査・競合監査・物理単調性チェックを通過する必要があります。
   - マージされたデータは単一の `aggregated/curves.json` に集約され、分離署名 `aggregated/curves.json.asc` を付与したうえで `pgpmint.evanlau1798.com` に静的バンドルされます（実行時の GitHub API 呼び出しゼロ）。

## ローカルでのデータセット署名検証

署名鍵フィンガープリント：`FB2CEEB8 4D80E17D 4FEC8F06 8A6742FF 50E4383A`

静的ファイルへの直接リンク：
- [curves.json](/data/curves.json)
- [curves.json.asc](/data/curves.json.asc)
- [SIGNING_KEY.asc](/data/SIGNING_KEY.asc)
- [benchmark-data ブランチ](https://github.com/Evanlau1798/PGPMint/tree/benchmark-data)

```bash
curl -LO https://pgpmint.evanlau1798.com/data/SIGNING_KEY.asc
curl -LO https://pgpmint.evanlau1798.com/data/curves.json
curl -LO https://pgpmint.evanlau1798.com/data/curves.json.asc
gpg --import SIGNING_KEY.asc
gpg --verify curves.json.asc curves.json
```
