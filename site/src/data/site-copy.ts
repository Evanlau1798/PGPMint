export type SiteLocale = 'en' | 'zh-TW' | 'ja';

export const LOCALE_PREFIX: Record<SiteLocale, string> = {
  en: '',
  'zh-TW': '/zh-tw',
  ja: '/ja',
};

export const LOCALE_META: ReadonlyArray<{
  locale: SiteLocale;
  label: string;
  hreflang: string;
  ogLocale: string;
}> = [
  { locale: 'en', label: 'English', hreflang: 'en', ogLocale: 'en_US' },
  { locale: 'zh-TW', label: '繁體中文', hreflang: 'zh-TW', ogLocale: 'zh_TW' },
  { locale: 'ja', label: '日本語', hreflang: 'ja', ogLocale: 'ja_JP' },
];

export const ECOSYSTEM = {
  siteOrigin: 'https://pgpmint.evanlau1798.com',
  hubUrl: 'https://evanlau1798.com/',
  repoUrl: 'https://github.com/Evanlau1798/PGPMint',
  releasesUrl: 'https://github.com/Evanlau1798/PGPMint/releases/latest',
  latestDownloadBase: 'https://github.com/Evanlau1798/PGPMint/releases/latest/download',
  latestReleaseApi: 'https://api.github.com/repos/Evanlau1798/PGPMint/releases/latest',
  xUrl: 'https://x.com/EvanLau1798',
  benchmarkBranchUrl: 'https://github.com/Evanlau1798/PGPMint/tree/benchmark-data',
  gputwUrl: 'https://gputw.ai/',
} as const;

export function withBase(path: string): string {
  const base = (import.meta.env.BASE_URL || '/').replace(/\/+$/, '');
  const clean = path.startsWith('/') ? path : `/${path}`;
  return `${base}${clean}` || '/';
}

export function localePath(
  locale: SiteLocale,
  subPath: '/' | '/benchmarks/' | '/docs/' | '/docs/benchmarks-guide/' | '/#download'
): string {
  const prefix = LOCALE_PREFIX[locale];
  if (subPath === '/#download') {
    return prefix ? `${prefix}/#download` : '/#download';
  }
  return prefix ? `${prefix}${subPath}` : subPath;
}

export function releaseAssetUrl(filename: string): string {
  return `${ECOSYSTEM.latestDownloadBase}/${filename}`;
}

export interface PlatformDownloadSpec {
  id: 'windows' | 'macos' | 'linux';
  primaryFile: string;
  secondaryFile: string;
}

export const DOWNLOAD_SPECS: ReadonlyArray<PlatformDownloadSpec> = [
  {
    id: 'windows',
    primaryFile: 'PGPMint-win-x64.exe',
    secondaryFile: 'PGPMint-win-arm64.exe',
  },
  {
    id: 'macos',
    primaryFile: 'PGPMint-macos-arm64.tar.gz',
    secondaryFile: 'PGPMint-macos-x64.tar.gz',
  },
  {
    id: 'linux',
    primaryFile: 'PGPMint-linux-x64.tar.gz',
    secondaryFile: 'PGPMint-linux-arm64.tar.gz',
  },
];

export const CLI_FILES = {
  winX64: 'PGPMint-cli-win-x64.exe',
  winArm64: 'PGPMint-cli-win-arm64.exe',
  checksums: 'SHA256SUMS.txt',
} as const;

export const COPY = {
  en: {
    title: 'PGPMint - Hardware GPU OpenPGP Vanity Key ID Generator',
    description: 'Native Windows, macOS, and Linux GPU desktop apps and CLI for OpenPGP v4 (Ed25519) vanity Key IDs with adaptive 4-tier power pacing and hardware efficiency curves.',
    benchmarksTitle: 'GPU Efficiency Curves - PGPMint',
    benchmarksDescription: 'Interactive 21-point GPU power-efficiency curves (GH/s and MH/W) and 60-second stability metrics measured on real hardware.',
    nav: {
      primaryAria: 'Primary navigation',
      menuAria: 'Toggle navigation menu',
      download: 'Download',
      benchmarks: 'Efficiency Curves',
      docs: 'Docs',
      github: 'GitHub',
      langAria: 'Select language',
      themeToLight: 'Switch to light mode',
      themeToDark: 'Switch to dark mode',
      themeAria: 'Switch color theme',
    },
    hero: {
      headline: 'Put your idle GPU to work on a one-of-a-kind digital signature.',
      lead: 'Zero Python or CUDA setup. Native Windows, macOS, and Linux desktop applications with encrypted vaults, 4-tier GPU power control, and a full cross-platform CLI.',
      ctaDownload: 'Download PGPMint',
      ctaCurves: 'Efficiency Curves',
      ctaDocs: 'Docs',
    },
    platforms: {
      heading: 'Native across Windows, macOS, and Linux',
      cards: [
        {
          title: 'Windows 11',
          desc: 'WinUI 3 + Mica with Vulkan, OpenCL, and DirectCompute backends, DPAPI vault encryption, and floating Mini HUD.',
          img: '/images/screenshot-windows.png',
        },
        {
          title: 'macOS',
          desc: 'SwiftUI + AppKit with native Apple Silicon Metal compute, Login Keychain unlock, and menu bar readout.',
          img: '/images/screenshot-macos.png',
        },
        {
          title: 'Linux',
          desc: 'Avalonia desktop UI with Vulkan/OpenCL compute, native NVML/DRM telemetry, Argon2id vault, and headless CLI.',
          img: '/images/screenshot-linux.png',
        },
      ],
    },
    download: {
      heading: 'Download',
      latestLabel: 'Latest Release',
      detectedBadge: 'Your OS',
      platforms: {
        windows: {
          title: 'Windows',
          subtitle: 'WinUI 3 · Vulkan / OpenCL / DirectCompute',
          primaryLabel: 'Download for Windows (x64)',
          secondaryLabel: 'ARM64 (.exe)',
          note: 'Single-file desktop app. No installer or CUDA runtime required.',
        },
        macos: {
          title: 'macOS',
          subtitle: 'SwiftUI + AppKit · Metal Compute',
          primaryLabel: 'Download for Apple Silicon',
          secondaryLabel: 'Intel x64 (.tar.gz)',
          note: 'Includes native PGPMint.app and the pgpmint CLI binary.',
        },
        linux: {
          title: 'Linux',
          subtitle: 'Avalonia Desktop · Vulkan / OpenCL',
          primaryLabel: 'Download for Linux (x64)',
          secondaryLabel: 'ARM64 (.tar.gz)',
          note: 'Includes Avalonia desktop app and the pgpmint CLI binary.',
        },
      },
      cli: {
        title: 'Standalone CLI & Verification',
        desc: 'macOS and Linux archives already include the pgpmint CLI. On Windows, download the standalone CLI binary directly or verify checksums.',
        winX64Label: 'Windows CLI (x64)',
        winArm64Label: 'Windows CLI (ARM64)',
        checksumsLabel: 'SHA256SUMS.txt',
        releasesLabel: 'Release Notes',
      },
    },
    curveSection: {
      heading: 'GPU Efficiency Curves',
      openFull: 'Full Explorer',
      protocolLabel: 'Methodology',
    },
    features: {
      heading: 'Built for Speed and Efficiency',
      items: [
        {
          title: '75+ GH/s on Consumer GPUs',
          desc: 'Zero-spill 4-key SHA-1 compute kernels with Ampere IMAD offload, multi-GPU scaling, and mandatory CPU SHA-1 verification.',
        },
        {
          title: '4-Tier Adaptive Power Pacing',
          desc: 'Automatic Eco, Balanced, Efficiency, and Max operating points calibrated per GPU, with live 3D-app yielding and thermal guard.',
        },
        {
          title: 'Encrypted Vault & Git-Ready Export',
          desc: 'Private seeds stay encrypted via DPAPI, macOS Keychain, or Argon2id+AES-256-GCM. Export standard .asc keypairs with Cv25519 subkeys.',
        },
        {
          title: 'Built-In Hardware Curve Profiling',
          desc: 'Run standardized 21-point power sweeps and 60-second stability tests directly from desktop Settings or CLI with automatic 3D-contention guards.',
        },
      ],
    },
    explorerUi: {
      metricAria: 'Chart metric',
      scaleAria: 'Y-axis scale',
      chartAria: 'PGPMint GPU Efficiency Curve chart',
      modeThroughput: 'Throughput (GH/s)',
      modeEfficiency: 'Efficiency (MH/W)',
      scaleLinear: 'Linear',
      scaleLog: 'Log',
      tiersBtn: '4-Tier Points',
      guideBtn: 'Guide',
      zoomBtn: 'Zoom',
      fullscreenBtn: 'Fullscreen',
      exitFullscreenBtn: 'Exit Fullscreen',
      filterBtn: 'Filter GPUs',
      upperLeftBetter: 'Upper-Left Better',
      xLabel: 'Board Power (W)',
      yLabelGhps: 'Throughput (GH/s)',
      yLabelMhpw: 'Efficiency (MH/W)',
      drawerTitle: 'Select GPUs',
      searchPlaceholder: 'Search GPU, backend, or power cap...',
      showAll: 'Show All',
      hideAll: 'Hide All',
      selectedCount: '{0}/{1} shown',
      multiGpuGroup: 'Multi-GPU',
      zoomXLabel: 'Max Power (W)',
      zoomYLabel: 'Max Y-Axis',
      resetZoom: 'Reset',
      tableCols: {
        gpu: 'GPU / Config',
        backend: 'Backend',
        peakGhps: '100% GH/s',
        peakW: '100% Power',
        peakMhpw: 'Yield',
        steady: '60s Mean',
        cv: '60s CV',
        samples: 'Samples',
      },
      tooltip: {
        power: 'Power',
        throughput: 'Throughput',
        efficiency: 'Efficiency',
        load: 'Load Step',
        clock: 'Core Clock',
        temp: 'Temp',
        pstate: 'P-State',
        steady: '60s Mean / CV',
        tierMode: 'Tier Mode',
      },
      tierTags: {
        eco: 'Eco',
        balanced: 'Bal',
        efficiency: 'Eff',
        max: 'Max',
      },
      guideTitle: 'How to Read This Chart',
      guideBullets: [
        'Horizontal axis shows board power (W); vertical axis shows sustained throughput (GH/s) or efficiency per watt (MH/W).',
        'Curves closer to the upper-left deliver higher hash rates at lower power draw.',
        'Hover or tap any curve to inspect exact measured telemetry; click a curve or pill below to pin GPUs side by side.',
        'Enable "4-Tier Points" to reveal where PGPMint places Eco, Balanced, Efficiency, and Max on each GPU.',
      ],
      closeLabel: 'Close',
      loadError: 'Failed to load curve dataset: {0}',
      empty: 'No GPUs selected. Open "Filter GPUs" to enable curves.',
    },
    footer: {
      tagline: 'MIT Licensed · Built by Evan Lau (@Evanlau1798)',
    },
    benchmarksCredit: {
      ariaLabel: 'Acknowledgements and cloud GPU usage notice',
      url: 'https://gputw.ai/en',
      title: 'Thank you to GPUtw.ai for GPU compute',
      tagline: 'GPUtw.ai — GPU cloud, hosted in Taiwan',
      desc: 'Special thanks to GPUtw.ai for providing the GPU compute resources used for the RTX PRO 6000, RTX 5090, RTX 3090, RTX 3090 x2 NVLink, and DGX Spark 128GB (NVIDIA GB10) efficiency curve measurements on this page.',
      about: 'Dedicated GPU instances deployed in minutes and billed by the second on Taiwan-hosted machines in Tainan and Hsinchu, with end-to-end encryption in transit and at rest.',
      linkLabel: 'Visit GPUtw.ai',
      warningTitle: 'Cloud / Rented GPU Anti-Mining Risk Notice',
      warningBefore: 'PGPMint performs sustained, compute-bound GPU SHA-1 hashing across its compute kernels. To cloud infrastructure telemetry and automated abuse-detection systems, its GPU utilization, clock profile, and continuous board power draw closely resemble ',
      warningMining: 'cryptocurrency proof-of-work mining',
      warningMid: '. ',
      warningAction: 'Do not start continuous PGPMint workloads on rented or cloud GPU instances without first reviewing the provider\'s Terms of Service / Acceptable Use Policy and obtaining explicit confirmation where required',
      warningAfter: ', as unverified prolonged runs may trigger automated anti-mining enforcement and result in ',
      warningConsequence: 'account suspension or termination',
      warningEnd: '.',
    },
  },
  'zh-TW': {
    title: 'PGPMint - 硬體 GPU 加速 OpenPGP 客製化 Key ID 產生器',
    description: 'Windows、macOS 與 Linux 原生桌面應用程式與跨平台 CLI，提供數百億次/秒 GPU 算力、四檔智慧能效溫控與實測顯卡能效曲線。',
    benchmarksTitle: '顯卡能效曲線 - PGPMint',
    benchmarksDescription: '標準化 21 點實測顯示卡功耗與算力曲線（GH/s 與 MH/W）及 60 秒滿載穩定度數據。',
    nav: {
      primaryAria: '主導覽列',
      menuAria: '切換導覽選單',
      download: '下載',
      benchmarks: '能效曲線',
      docs: '文件',
      github: 'GitHub',
      langAria: '選擇顯示語言',
      themeToLight: '切換為淺色模式',
      themeToDark: '切換為深色模式',
      themeAria: '切換深淺色主題',
    },
    hero: {
      headline: '用閒置顯卡算力，打造獨一無二的數位簽名。',
      lead: '免裝 Python 與 CUDA Toolkit。原生 Windows、macOS 與 Linux 桌面應用程式，內建加密金鑰庫、四檔 GPU 智慧能效控制與完整跨平台 CLI。',
      ctaDownload: '下載 PGPMint',
      ctaCurves: '能效曲線',
      ctaDocs: '技術文件',
    },
    platforms: {
      heading: 'Windows、macOS 與 Linux 原生體驗',
      cards: [
        {
          title: 'Windows 11',
          desc: 'WinUI 3 + Mica 介面、Vulkan / OpenCL / DirectCompute 後端、DPAPI 加密金鑰庫與懸浮精簡 HUD。',
          img: '/images/screenshot-windows.png',
        },
        {
          title: 'macOS',
          desc: 'SwiftUI + AppKit 原生 Apple Silicon Metal 運算、登入鑰匙圈自動解鎖與選單列即時算力。',
          img: '/images/screenshot-macos.png',
        },
        {
          title: 'Linux',
          desc: 'Avalonia 桌面介面、Vulkan / OpenCL 運算、原生 NVML / DRM 遙測、Argon2id 金鑰庫與無介面 CLI。',
          img: '/images/screenshot-linux.png',
        },
      ],
    },
    download: {
      heading: '下載',
      latestLabel: '最新版本',
      detectedBadge: '目前系統',
      platforms: {
        windows: {
          title: 'Windows',
          subtitle: 'WinUI 3 · Vulkan / OpenCL / DirectCompute',
          primaryLabel: '下載 Windows 版 (x64)',
          secondaryLabel: 'ARM64 (.exe)',
          note: '單一可執行檔桌面程式，免安裝與免 CUDA 環境。',
        },
        macos: {
          title: 'macOS',
          subtitle: 'SwiftUI + AppKit · Metal 原生運算',
          primaryLabel: '下載 Apple Silicon 版',
          secondaryLabel: 'Intel x64 (.tar.gz)',
          note: '內含原生 PGPMint.app 與 pgpmint CLI 執行檔。',
        },
        linux: {
          title: 'Linux',
          subtitle: 'Avalonia 桌面版 · Vulkan / OpenCL',
          primaryLabel: '下載 Linux 版 (x64)',
          secondaryLabel: 'ARM64 (.tar.gz)',
          note: '內含 Avalonia 桌面程式與 pgpmint CLI 執行檔。',
        },
      },
      cli: {
        title: '獨立命令列工具（CLI）與校驗檔',
        desc: 'macOS 與 Linux 壓縮檔已內建 pgpmint CLI；Windows 使用者可直接下載獨立 CLI 執行檔或核對 SHA-256 校驗碼。',
        winX64Label: 'Windows CLI (x64)',
        winArm64Label: 'Windows CLI (ARM64)',
        checksumsLabel: 'SHA256SUMS.txt',
        releasesLabel: '版本更新紀錄',
      },
    },
    curveSection: {
      heading: '顯卡能效曲線',
      openFull: '完整檢視',
      protocolLabel: '測量規範',
    },
    features: {
      heading: '兼顧極致算力與真實能效',
      items: [
        {
          title: '消費級顯卡突破 75+ GH/s',
          desc: '零溢位 4-Key SHA-1 運算核心、Ampere IMAD 雙管線卸載、多卡擴展，每次命中皆經 CPU SHA-1 逐筆複驗。',
        },
        {
          title: '四檔自適應能效與讓道溫控',
          desc: '依每張顯卡實測曲線自動定位節能、平衡、效率與全速運作點，遇遊戲或 3D 軟體自動平滑讓道。',
        },
        {
          title: '系統級加密金鑰庫與 Git 匯出',
          desc: '私鑰透過 DPAPI、macOS 鑰匙圈或 Argon2id+AES-256-GCM 加密保管，一鍵匯出含 Cv25519 子金鑰的標準 .asc。',
        },
        {
          title: '內建標準化硬體能效實測',
          desc: '可直接由桌面版設定或 CLI 執行 21 點功耗掃描與 60 秒滿載穩定度測量，內建外部 3D 占用阻擋並可對比社群數據。',
        },
      ],
    },
    explorerUi: {
      metricAria: '圖表指標',
      scaleAria: '縱軸尺度',
      chartAria: 'PGPMint 顯示卡能效曲線圖表',
      modeThroughput: '算力 (GH/s)',
      modeEfficiency: '每瓦能效 (MH/W)',
      scaleLinear: '線性軸',
      scaleLog: '對數軸',
      tiersBtn: '四檔位標記',
      guideBtn: '判讀說明',
      zoomBtn: '縮放',
      fullscreenBtn: '全螢幕',
      exitFullscreenBtn: '離開全螢幕',
      filterBtn: '篩選顯示卡',
      upperLeftBetter: '左上更高效',
      xLabel: '整卡功耗 (W)',
      yLabelGhps: '持續算力 (GH/s)',
      yLabelMhpw: '每瓦能效 (MH/W)',
      drawerTitle: '選擇顯示卡',
      searchPlaceholder: '搜尋顯卡型號、後端或功耗上限...',
      showAll: '全部顯示',
      hideAll: '全部隱藏',
      selectedCount: '已顯示 {0}/{1}',
      multiGpuGroup: '多卡組合',
      zoomXLabel: '功耗上限 (W)',
      zoomYLabel: '縱軸上限',
      resetZoom: '重設',
      tableCols: {
        gpu: '顯示卡 / 規格',
        backend: '後端',
        peakGhps: '100% 算力',
        peakW: '100% 功耗',
        peakMhpw: '每瓦能效',
        steady: '60s 平均',
        cv: '60s 波動 CV',
        samples: '樣本數',
      },
      tooltip: {
        power: '整卡功耗',
        throughput: '實測算力',
        efficiency: '每瓦能效',
        load: '負載檔位',
        clock: '核心時脈',
        temp: '核心溫度',
        pstate: '電源狀態',
        steady: '60s 平均 / CV',
        tierMode: '選點模式',
      },
      tierTags: {
        eco: '節能',
        balanced: '平衡',
        efficiency: '效率',
        max: '全速',
      },
      guideTitle: '如何判讀能效曲線',
      guideBullets: [
        '橫軸代表整卡實測功耗（W），縱軸代表持續算力（GH/s）或每瓦能效（MH/W）。',
        '曲線越靠左上角，代表以更低功耗輸出更高算力，能效越佳。',
        '滑鼠懸停或手機點按曲線可讀取原始實測遙測數據；點擊曲線或下方圖例可釘選多張顯卡對比。',
        '開啟「四檔位標記」可檢視 PGPMint 在各顯卡曲線上自動定位的節能、平衡、效率與全速點位。',
      ],
      closeLabel: '關閉',
      loadError: '無法載入能效曲線資料：{0}',
      empty: '尚未選取顯示卡，請點擊「篩選顯示卡」開啟曲線。',
    },
    footer: {
      tagline: 'MIT 授權 · Evan Lau (@Evanlau1798)',
    },
    benchmarksCredit: {
      ariaLabel: '算力致謝與雲端 GPU 使用警示',
      url: 'https://gputw.ai/zh-TW',
      title: '感謝 GPUtw.ai 提供顯示卡算力',
      tagline: 'GPUtw.ai — 台灣 GPU 雲端平台',
      desc: '特別感謝 GPUtw.ai 提供 RTX PRO 6000、RTX 5090、RTX 3090、RTX 3090 x2 NVLink 與 DGX Spark 128GB（NVIDIA GB10）效能基準測試與算力／每瓦效率曲線量測所需的 GPU 算力支援。',
      about: '自有台南、新竹機房的台灣本地專屬 GPU 雲端平台，快速部署、按秒計費，資料不出境且傳輸與儲存皆採用端對端加密。',
      linkLabel: '造訪 GPUtw.ai',
      warningTitle: '雲端／租用 GPU 反挖礦偵測風險提醒',
      warningBefore: 'PGPMint 在搜尋 OpenPGP Key ID 時會執行長時間、高滿載的 GPU SHA-1 雜湊演算，其運算負載特徵、核心占用與持續功耗曲線與',
      warningMining: '加密貨幣挖礦（Proof-of-Work Mining）極為相似',
      warningMid: '。',
      warningAction: '請勿在未事先確認供應商服務條款（Terms of Service / Acceptable Use Policy）或取得授權的情況下，直接於租用或雲端 GPU 實例啟動長時間計算',
      warningAfter: '，否則極可能觸發供應商後台的疑似挖礦自動偵測機制而導致',
      warningConsequence: '帳號遭到封鎖或停權',
      warningEnd: '。',
    },
  },
  ja: {
    title: 'PGPMint - GPU 高速化 OpenPGP カスタム Key ID ジェネレーター',
    description: 'Windows・macOS・Linux 向けのネイティブデスクトップアプリおよび CLI。毎秒数百億回の GPU ハッシュ演算、4 段階電力制御、実測 GPU 電力効率カーブを搭載。',
    benchmarksTitle: 'GPU 電力効率カーブ - PGPMint',
    benchmarksDescription: '実機で計測した標準 21 点の GPU 消費電力・ハッシュレート曲線（GH/s・MH/W）と 60 秒連続負荷の安定性データ。',
    nav: {
      primaryAria: 'メインナビゲーション',
      menuAria: 'ナビゲーションメニューを切り替え',
      download: 'ダウンロード',
      benchmarks: '電力効率カーブ',
      docs: 'ドキュメント',
      github: 'GitHub',
      langAria: '表示言語を選択',
      themeToLight: 'ライトモードに切り替え',
      themeToDark: 'ダークモードに切り替え',
      themeAria: 'カラーテーマを切り替え',
    },
    hero: {
      headline: '余剰 GPU の力で、世界にひとつのデジタル署名を。',
      lead: 'Python や CUDA の導入は不要。暗号化ボールトと 4 段階 GPU 電力制御を備えた Windows・macOS・Linux ネイティブデスクトップアプリとクロスプラットフォーム CLI。',
      ctaDownload: 'PGPMint をダウンロード',
      ctaCurves: '電力効率カーブ',
      ctaDocs: 'ドキュメント',
    },
    platforms: {
      heading: 'Windows・macOS・Linux でネイティブ動作',
      cards: [
        {
          title: 'Windows 11',
          desc: 'WinUI 3 + Mica UI、Vulkan / OpenCL / DirectCompute バックエンド、DPAPI 暗号化ボールト、フローティング Mini HUD に対応。',
          img: '/images/screenshot-windows.png',
        },
        {
          title: 'macOS',
          desc: 'SwiftUI + AppKit による Apple Silicon Metal ネイティブ演算、ログインキーチェーン自動ロック解除、メニューバー表示に対応。',
          img: '/images/screenshot-macos.png',
        },
        {
          title: 'Linux',
          desc: 'Avalonia デスクトップ UI、Vulkan / OpenCL 演算、NVML / DRM テレメトリ、Argon2id ボールト、ヘッドレス CLI に対応。',
          img: '/images/screenshot-linux.png',
        },
      ],
    },
    download: {
      heading: 'ダウンロード',
      latestLabel: '最新リリース',
      detectedBadge: 'お使いの環境',
      platforms: {
        windows: {
          title: 'Windows',
          subtitle: 'WinUI 3 · Vulkan / OpenCL / DirectCompute',
          primaryLabel: 'Windows 版をダウンロード (x64)',
          secondaryLabel: 'ARM64 (.exe)',
          note: '単一実行ファイルのデスクトップアプリ。インストーラーや CUDA 環境は不要です。',
        },
        macos: {
          title: 'macOS',
          subtitle: 'SwiftUI + AppKit · Metal 演算',
          primaryLabel: 'Apple Silicon 版をダウンロード',
          secondaryLabel: 'Intel x64 (.tar.gz)',
          note: 'ネイティブ PGPMint.app と pgpmint CLI バイナリを同梱しています。',
        },
        linux: {
          title: 'Linux',
          subtitle: 'Avalonia デスクトップ · Vulkan / OpenCL',
          primaryLabel: 'Linux 版をダウンロード (x64)',
          secondaryLabel: 'ARM64 (.tar.gz)',
          note: 'Avalonia デスクトップアプリと pgpmint CLI バイナリを同梱しています。',
        },
      },
      cli: {
        title: 'スタンドアロン CLI・チェックサム検証',
        desc: 'macOS・Linux アーカイブには pgpmint CLI が含まれています。Windows ではスタンドアロン CLI を直接ダウンロードでき、SHA-256 で検証可能です。',
        winX64Label: 'Windows CLI (x64)',
        winArm64Label: 'Windows CLI (ARM64)',
        checksumsLabel: 'SHA256SUMS.txt',
        releasesLabel: 'リリースノート',
      },
    },
    curveSection: {
      heading: 'GPU 電力効率カーブ',
      openFull: 'フル画面で開く',
      protocolLabel: '計測仕様',
    },
    features: {
      heading: '最高速と高効率の両立',
      items: [
        {
          title: 'コンシューマー GPU で 75+ GH/s',
          desc: 'ゼロスピル 4-Key SHA-1 カーネル、Ampere IMAD オフロード、マルチ GPU 拡張に加え、すべての候補を CPU の SHA-1 で必ず再検証します。',
        },
        {
          title: '4 段階アダプティブ電力制御',
          desc: '各 GPU の実測カーブから Eco・Balanced・Efficiency・Max 動作点を自動決定し、ゲームや 3D アプリ起動時は滑らかに譲歩します。',
        },
        {
          title: '暗号化ボールトと Git 署名エクスポート',
          desc: '秘密シードは DPAPI・macOS キーチェーン・Argon2id+AES-256-GCM で保護。Cv25519 サブキー付き標準 .asc 形式でそのまま書き出せます。',
        },
        {
          title: '標準化ハードウェア効率プロファイリング',
          desc: 'デスクトップ設定画面や CLI から 21 点消費電力スイープと 60 秒安定性計測を実行可能。外部 3D 競合の自動検知を備えています。',
        },
      ],
    },
    explorerUi: {
      metricAria: 'グラフ指標',
      scaleAria: '縦軸スケール',
      chartAria: 'PGPMint GPU 電力効率カーブグラフ',
      modeThroughput: 'スループット (GH/s)',
      modeEfficiency: 'ワット効率 (MH/W)',
      scaleLinear: 'リニア',
      scaleLog: '対数',
      tiersBtn: '4 段階ポイント',
      guideBtn: '見方',
      zoomBtn: 'ズーム',
      fullscreenBtn: '全画面',
      exitFullscreenBtn: '全画面を終了',
      filterBtn: 'GPU 絞り込み',
      upperLeftBetter: '左上ほど高効率',
      xLabel: 'ボード消費電力 (W)',
      yLabelGhps: '持続スループット (GH/s)',
      yLabelMhpw: 'ワット効率 (MH/W)',
      drawerTitle: 'GPU を選択',
      searchPlaceholder: 'GPU 名・バックエンド・電力制限で検索...',
      showAll: 'すべて表示',
      hideAll: 'すべて非表示',
      selectedCount: '{0}/{1} 表示中',
      multiGpuGroup: 'マルチ GPU',
      zoomXLabel: '最大電力 (W)',
      zoomYLabel: '縦軸上限',
      resetZoom: 'リセット',
      tableCols: {
        gpu: 'GPU / 構成',
        backend: 'バックエンド',
        peakGhps: '100% 速度',
        peakW: '100% 電力',
        peakMhpw: '電力効率',
        steady: '60秒平均',
        cv: '60秒 CV',
        samples: '件数',
      },
      tooltip: {
        power: '消費電力',
        throughput: '実測速度',
        efficiency: 'ワット効率',
        load: '負荷ステップ',
        clock: 'コアクロック',
        temp: '温度',
        pstate: 'P-State',
        steady: '60秒平均 / CV',
        tierMode: '選定モード',
      },
      tierTags: {
        eco: 'Eco',
        balanced: 'Bal',
        efficiency: 'Eff',
        max: 'Max',
      },
      guideTitle: 'グラフの読み方',
      guideBullets: [
        '横軸はボード消費電力 (W)、縦軸は持続スループット (GH/s) またはワット効率 (MH/W) を示します。',
        '左上に近い曲線ほど、より低い消費電力で高いハッシュレートを達成しています。',
        'カーブにカーソルを合わせるかタップすると実測テレメトリを確認でき、クリックで複数 GPU を固定比較できます。',
        '「4 段階ポイント」を有効にすると、PGPMint が自動設定する Eco・Balanced・Efficiency・Max 動作点が表示されます。',
      ],
      closeLabel: '閉じる',
      loadError: 'カーブデータの読み込みに失敗しました: {0}',
      empty: 'GPU が選択されていません。「GPU 絞り込み」から曲線を有効にしてください。',
    },
    footer: {
      tagline: 'MIT ライセンス · Evan Lau (@Evanlau1798)',
    },
    benchmarksCredit: {
      ariaLabel: '計算リソース提供の謝辞とクラウド GPU 注意事項',
      url: 'https://gputw.ai/ja',
      title: 'GPU 計算リソース提供への謝辞：GPUtw.ai',
      tagline: 'GPUtw.ai — 台湾の GPU クラウド',
      desc: '本ページにおける RTX PRO 6000、RTX 5090、RTX 3090、RTX 3090 x2 NVLink、および DGX Spark 128GB (NVIDIA GB10) のベンチマークと電力効率カーブ計測に GPU 計算環境を提供してくださった GPUtw.ai に心より感謝いたします。',
      about: '台湾の自社データセンター（台南・新竹）で運用する専用 GPU インスタンスを数分でデプロイ・秒単位課金。通信と保存はエンドツーエンドで暗号化されます。',
      linkLabel: 'GPUtw.ai を開く',
      warningTitle: 'クラウド・レンタル GPU におけるマイニング誤検知リスクについて',
      warningBefore: 'PGPMint は OpenPGP Key ID 探索のため、長期間にわたり高負荷の GPU SHA-1 ハッシュ演算を実行します。その動作パターン・GPU 使用率・連続消費電力の挙動は',
      warningMining: '暗号資産マイニング（Proof-of-Work Mining）と極めて類似',
      warningMid: 'しています。',
      warningAction: '事前にプロバイダの利用規約（Terms of Service / Acceptable Use Policy）の確認や許可を得ることなく、レンタル・クラウド GPU 上でそのまま長時間計算を開始しないでください',
      warningAfter: '。自動化された不正利用・マイニング検知が作動し、',
      warningConsequence: 'アカウント停止または凍結',
      warningEnd: 'につながるおそれがあります。',
    },
  },
} as const;
