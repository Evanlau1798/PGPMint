---
title: 安裝與快速上手
description: 下載 Windows、macOS 或 Linux 版本 PGPMint 並產生你的第一把客製化 OpenPGP Key ID。
---

## 下載安裝

前往 [GitHub Releases](https://github.com/Evanlau1798/PGPMint/releases/latest) 下載對應平台的原生套件：

- **Windows 10/11 (x64 / ARM64)**：獨立 WinUI 3 桌面應用與 `pgpmint.exe` CLI（使用 DPAPI 金鑰庫加密）。
- **macOS (Apple Silicon `arm64`)**：原生 SwiftUI / Metal `.app` 套件，透過系統登入鑰匙圈自動解鎖金鑰庫。
- **Linux (x64)**：自包含 Avalonia 桌面應用與 `pgpmint` CLI（支援 Vulkan / OpenCL 與 Argon2id 金鑰庫）。

## 常用 CLI 指令

```bash
# 列出偵測到的硬體顯示卡與運算後端
pgpmint devices

# 對照 CPU SHA-1 Oracle 驗證顯示卡核心正確性
pgpmint verify

# 測量並選擇性上傳顯卡能效曲線（無需任何參數）
pgpmint curve

# 以效率檔搜尋 8 碼結尾 Key ID
pgpmint search --pattern DEADBEEF --tier efficiency

# 匯出已命中的金鑰供 Git 簽章使用
pgpmint export --key <KEYID> --name "Your Name" --email "you@example.com" --output ./exported
```

## 設定為 Git Commit 簽章金鑰

```bash
gpg --import ./exported/<KEYID>.secret.asc
git config --global user.signingkey <40碼完整指紋>
git config --global commit.gpgsign true
```
