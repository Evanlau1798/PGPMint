---
title: 安全性與 Zero-Trust 簽章
description: 本機金鑰庫加密設計、去敏標準與社群曲線資料集的 OpenPGP 驗證方式。
---

## 本機金鑰庫加密

- **Windows**：透過 Windows DPAPI（`CurrentUser` 範圍）加密私鑰種子，磁碟絕不落盤明文私鑰。
- **macOS**：由系統登入鑰匙圈保管金鑰庫隨機密鑰並自動解鎖。
- **Linux / 可攜式 CLI**：以 `Argon2id` 衍生密鑰搭配 `AES-256-GCM` 驗證加密。

## Zero-Trust 社群能效曲線管線

因為 PGPMint 是開源軟體，**Client 執行檔絕不內嵌任何私鑰**。

1. **嚴格去敏（約 4 KB JSON）**：剔除主機名、使用者名稱、本機檔案路徑、GPU UUID、PCI 位址、Vault 與自訂 Pattern。
2. **雙軌免懂 Git 一鍵上傳**：
   - **GitHub OAuth Device Flow**：僅使用公開 `client_id`，瀏覽器授權後自動 Fork 並開 PR 至 `benchmark-data/submissions/`。
   - **免帳號中繼服務（Cloudflare Worker）**：經 IP 限流、Schema / SHA-256 驗證後，由 Worker 以專案專屬 `PGPMint Benchmark Bot` Ed25519 金鑰簽署 Git Commit 並代開 PR。
3. **CI 驗證與資料集簽章**：
   - 每個指向 `benchmark-data` 的 PR 皆受路徑隔離（只允許新增 `submissions/` 下的 JSON）、SHA-256 摘要驗證、反 PII 掃描、無干擾稽核與物理單調性檢查。
   - 合併後由 CI 整理為單檔 `aggregated/curves.json` 並以專屬金鑰簽署 `aggregated/curves.json.asc`，網站建置時直接靜態打包成同源 `/data/` 檔案（零執行期 GitHub API 呼叫）。

## 本機獨立驗簽教學

專案專屬簽署公鑰指紋：`FB2CEEB8 4D80E17D 4FEC8F06 8A6742FF 50E4383A`

靜態資料與簽章檔案：
- [curves.json](/data/curves.json)
- [curves.json.asc](/data/curves.json.asc)
- [SIGNING_KEY.asc](/data/SIGNING_KEY.asc)
- [benchmark-data 分支](https://github.com/Evanlau1798/PGPMint/tree/benchmark-data)

```bash
curl -LO https://pgpmint.evanlau1798.com/data/SIGNING_KEY.asc
curl -LO https://pgpmint.evanlau1798.com/data/curves.json
curl -LO https://pgpmint.evanlau1798.com/data/curves.json.asc
gpg --import SIGNING_KEY.asc
gpg --verify curves.json.asc curves.json
```
