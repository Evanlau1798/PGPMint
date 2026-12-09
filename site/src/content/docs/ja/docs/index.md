---
title: PGPMint 概要
description: Windows・macOS・Linux 向けの GPU 高速化 OpenPGP v4 (Ed25519) カスタム Key ID ジェネレーター。
---

PGPMint は、末尾パターン・ワイルドカード・文字クラス・対称構造などの条件に一致する 16 桁（16 進数）の Key ID を持つ OpenPGP v4（`Ed25519`）署名鍵を GPU で高速探索します。

## 主な特長

- **Python・CUDA セットアップ不要**：**Vulkan**・**OpenCL**・**Metal**・**DirectCompute** カーネルを内蔵した単体ネイティブ実行ファイルとして動作します。
- **CPU SHA-1 による全件検証**：GPU が見つけたすべての候補は、暗号化ボールトに保存される前に CPU 側の SHA-1 実装で独立して検証されます。
- **4 段階アダプティブ電力効率制御**：各 GPU の実測電力効率カーブから `Eco`・`Balanced`・`Efficiency`・`Max` の動作点を自動算出し、ゲームや 3D アプリ起動時には自動で負荷を譲ります。
- **Git 署名対応エクスポート**：`Cv25519` 暗号化サブキーをオプションで付与したパスフレーズ保護 `.asc` 鍵ペアを書き出し、そのまま `gpg --import` や `git commit -S` に利用できます。
- **標準化 GPU 電力効率カーブ**：[GPU 電力効率カーブ](/ja/benchmarks/) で実測データを比較でき、デスクトップ設定画面または `pgpmint curve` からご自身の GPU を計測・投稿できます。
