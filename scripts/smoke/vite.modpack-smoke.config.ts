import { defineConfig } from 'vite'
import { resolve } from 'node:path'

/** SSR build for the modpack inspector smoke (mirrors vite.ai-smoke.config.ts). */
export default defineConfig({
  resolve: {
    alias: {
      '@shared': resolve(__dirname, '../../src/shared')
    }
  },
  build: {
    ssr: resolve(__dirname, 'modpack-smoke.ts'),
    outDir: resolve(__dirname, '../../.cache/modpack-smoke'),
    emptyOutDir: true,
    target: 'node22',
    rollupOptions: {
      output: { format: 'cjs', entryFileNames: 'modpack-smoke.js' }
    }
  }
})
