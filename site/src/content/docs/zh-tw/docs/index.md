---
title: PGPMint 專案總覽
description: 跨平台硬體 GPU 加速 OpenPGP v4 (Ed25519) 客製化 Key ID 產生器。
---

PGPMint 利用顯示卡原生運算核心，以每秒數百億次雜湊算力搜尋符合自訂結尾、萬用字元、字元集或對稱結構的 OpenPGP v4 (`Ed25519`) 簽章金鑰。

## 核心特色

- **免裝 Python 與 CUDA Toolkit**：內建 **Vulkan**、**OpenCL**、**Metal** 與 **DirectCompute** 原生運算核心，開箱即用。
- **CPU SHA-1 逐筆複驗**：GPU 回傳的每一筆候選命中皆經由 CPU Oracle 獨立核對，確認完全正確才寫入加密金鑰庫。
- **四檔自適應能效控制**：依據每張顯示卡實測功耗算力曲線自動定位 `Eco`、`Balanced`、`Efficiency`、`Max` 四檔運作點，偵測到遊戲或 3D 程式時自動平滑讓道並支援溫控上限保護。
- **Git 簽章就緒匯出**：支援匯出加密保護的 `.asc` 私鑰與公鑰（可附帶 `Cv25519` 加密子金鑰與到期日），直接用於 `gpg --import` 與 `git commit -S`。
- **Zero-Trust 社群能效曲線資料庫**：可於 [互動式顯卡能效曲線](/zh-tw/benchmarks/) 比較各款顯示卡真實功耗與穩定度表現，或以 `pgpmint curve` 一鍵測量投稿。
