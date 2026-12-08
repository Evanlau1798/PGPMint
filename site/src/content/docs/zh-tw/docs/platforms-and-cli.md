---
title: 跨平台與 CLI 指令
description: pgpmint curve、search、benchmark、verify、export、sync 與 diag 指令速查。
---

## 最簡化能效曲線指令

```bash
# 預設行為：自動存去敏 JSON 到本機、多卡時互動詢問選擇、執行完整 phase 單目標不滑動，完成後詢問是否上傳
pgpmint curve

# 非互動腳本用法
pgpmint curve --device all --no-upload --out ./my-curve.json
pgpmint curve --upload anonymous
```

## 完整指令一覽

| 指令 | 說明 |
|---|---|
| `pgpmint devices [--json]` | 列出可用硬體運算顯卡與 Vulkan / OpenCL / Metal / DirectCompute 後端。 |
| `pgpmint verify` | 以 CPU SHA-1 Oracle 驗證 GPU 運算核心正確性（1–16 碼、溢位、FindOne、取消）。 |
| `pgpmint curve` | 標準化 21 點曲線 + 60 秒穩定度測量、占用阻擋與雙軌 PR 上傳。 |
| `pgpmint search --pattern <HEX>` | 可中斷續跑的客製化 Key ID 搜尋，支援 `--tier` 四檔能效與 `--max-temp 65..90`。 |
| `pgpmint export` | 匯出含 `Cv25519` 加密子金鑰與到期設定的標準 OpenPGP v4 `.asc` 檔案。 |
| `pgpmint sync` | 跨裝置匯出／匯入加密進度與金鑰庫同步封裝檔。 |
| `pgpmint diag` | 進階開發者診斷套件（啟動巔峰、感測器、批次與 IMAD A/B 分析）。 |
