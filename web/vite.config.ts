/// <reference types="vitest/config" />
import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

// 兩種打包方式：
//   npm run build          → 正式版，放進 API 的 wwwroot，跟 API 一起由 dotnet run 提供
//   npm run build:preview  → 預覽版，用假資料、不連 API，輸出到 dist-preview（可以直接放上網頁看）
export default defineConfig(({ mode }) => ({
  plugins: [react()],
  base: './',
  build: mode === 'preview'
    ? { outDir: 'dist-preview', emptyOutDir: true, minify: false }
    : { outDir: '../src/Pperp.Api/wwwroot', emptyOutDir: true },
  server: {
    port: 5173,
    // 開發時：畫面跑在 5173，/api 的請求轉給本機的 API（5080）
    proxy: { '/api': 'http://localhost:5080' },
  },
  test: {
    environment: 'jsdom',
    globals: true,
    setupFiles: ['./src/test/setup.ts'],
  },
}))
