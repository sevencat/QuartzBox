import { defineConfig } from 'vite'
import { fileURLToPath, URL } from 'node:url'
import vue from '@vitejs/plugin-vue'
import { quasar, transformAssetUrls } from '@quasar/vite-plugin'
import { viteSingleFile } from 'vite-plugin-singlefile'

/** 后端地址：Dashboard 的 API 都在这个宿主上，开发期由 Vite 代理过去。 */
const backend = process.env.QUARTZBOX_BACKEND ?? 'http://127.0.0.1:5000'

export default defineConfig({
  // 单文件产物用相对引用，部署到任意子路径都不会出现资源 404
  base: './',
  plugins: [vue({ template: { transformAssetUrls } }), quasar(), viteSingleFile()],
  resolve: {
    alias: {
      '@': fileURLToPath(new URL('./src', import.meta.url)),
    },
  },
  build: {
    target: 'es2020',
    cssCodeSplit: false,
    // 图片/字体一律内联，保证产物只有一个 index.html
    assetsInlineLimit: Infinity,
    chunkSizeWarningLimit: 8192,
    rollupOptions: {
      output: { inlineDynamicImports: true },
    },
  },
  server: {
    port: 5174,
    strictPort: true,
    proxy: {
      '/quartz/api': { target: backend, changeOrigin: false },
    },
  },
})
