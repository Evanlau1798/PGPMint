---
title: 対応プラットフォームと CLI リファレンス
description: pgpmint curve・search・benchmark・verify・export・sync・diag のコマンドオプション一覧。
---

## シンプルなカーブ計測コマンド

```bash
# デフォルト動作：匿名化 JSON をローカルに自動保存し、マルチ GPU 時は対話選択、
# 正規固定ターゲットで全フェーズを実行後、結果の投稿を確認します。
pgpmint curve

# 非対話・スクリプト実行の例
pgpmint curve --device all --no-upload --out ./my-curve.json
pgpmint curve --upload anonymous
```

## 主なコマンド

| コマンド | 用途 |
|---|---|
| `pgpmint devices [--json]` | Vulkan・OpenCL・Metal・DirectCompute 上のハードウェア GPU を列挙します。 |
| `pgpmint verify` | GPU カーネルの計算結果を CPU SHA-1 オラクルと照合検証します（1〜16 桁、オーバーフロー、FindOne、キャンセル）。 |
| `pgpmint curve` | 競合ガードとデュアルトラック PR 投稿を備えた標準 21 点カーブ＋60 秒安定性ベンチマーク。 |
| `pgpmint search --pattern <HEX>` | `--tier eco\|balanced\|efficiency\|max` および `--max-temp 65..90` に対応した再開可能な Key ID 探索。 |
| `pgpmint export` | 見つかった鍵を `Cv25519` サブキーと有効期限オプション付きの OpenPGP v4 `.asc` ファイルへ書き出します。 |
| `pgpmint sync` | 暗号化された探索進捗・ボールト同期バンドルをマシン間でエクスポート／インポートします。 |
| `pgpmint diag` | 開発者向けの起動ピークおよびマイクロ診断スイート（冷却・キャリブレーション・センサー／バッチ／IMAD A/B 比較）。 |
