import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';

export default defineConfig({
  site: process.env.PAGES_ORIGIN?.replace(/^http:/, 'https:') || 'https://pgpmint.evanlau1798.com',
  base: process.env.PAGES_BASE_PATH || '/',
  trailingSlash: 'always',
  integrations: [
    starlight({
      title: {
        en: 'PGPMint',
        'zh-TW': 'PGPMint',
      },
      description: 'Hardware GPU OpenPGP v4 (Ed25519) vanity Key ID generator with native Windows, macOS, and Linux apps.',
      favicon: '/favicon.svg',
      logo: {
        src: './src/assets/logo.svg',
        replacesTitle: false,
      },
      head: [
        {
          tag: 'meta',
          attrs: { property: 'og:image', content: 'https://pgpmint.evanlau1798.com/og-image.png' },
        },
        {
          tag: 'meta',
          attrs: { name: 'twitter:card', content: 'summary_large_image' },
        },
        {
          tag: 'meta',
          attrs: { name: 'twitter:image', content: 'https://pgpmint.evanlau1798.com/og-image.png' },
        },
      ],
      defaultLocale: 'root',
      locales: {
        root: {
          label: 'English',
          lang: 'en',
        },
        'zh-tw': {
          label: '繁體中文',
          lang: 'zh-TW',
        },
      },
      social: [
        { icon: 'github', label: 'GitHub', href: 'https://github.com/Evanlau1798/PGPMint' },
        { icon: 'x.com', label: 'X', href: 'https://x.com/EvanLau1798' },
      ],
      customCss: [
        '@fontsource-variable/geist',
        '@fontsource-variable/geist-mono',
        './src/styles/custom.css',
      ],
      sidebar: [
        {
          label: 'Start Here',
          translations: { 'zh-TW': '快速開始' },
          items: [
            { label: 'Overview', translations: { 'zh-TW': '專案總覽' }, slug: 'docs' },
            { label: 'Install & Quick Start', translations: { 'zh-TW': '安裝與快速上手' }, slug: 'docs/getting-started' },
            { label: 'Efficiency Curve Methodology', translations: { 'zh-TW': '能效曲線測量規範' }, slug: 'docs/benchmarks-guide' },
          ],
        },
        {
          label: 'Reference',
          translations: { 'zh-TW': '技術參考' },
          items: [
            { label: 'Platforms & CLI', translations: { 'zh-TW': '跨平台與 CLI 指令' }, slug: 'docs/platforms-and-cli' },
            { label: 'Security & Zero-Trust PGP', translations: { 'zh-TW': '安全性與 Zero-Trust 簽章' }, slug: 'docs/security-and-zero-trust' },
          ],
        },
        {
          label: 'Interactive Tools',
          translations: { 'zh-TW': '互動工具與站群' },
          items: [
            { label: 'GPU Efficiency Explorer', translations: { 'zh-TW': '互動式顯卡能效曲線' }, link: '/benchmarks/' },
            { label: 'evanlau1798.com', link: 'https://evanlau1798.com/' },
            { label: 'NBTExplorerCLI', link: 'https://nbtcli.evanlau1798.com/' },
          ],
        },
      ],
    }),
  ],
});
