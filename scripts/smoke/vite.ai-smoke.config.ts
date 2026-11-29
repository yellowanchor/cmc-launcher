import { defineConfig } from 'vite'
import { resolve } from 'node:path'

/** SSR build for the AI crash-pipeline smoke (mirrors vite.smoke.config.ts). */
export default defineConfig({
  resolve: {
    alias: {
      '@shared': resolve(__dirname, '../../src/shared')
    }
  },
  build: {
    ssr: resolve(__dirname, 'ai-smoke.ts'),
    outDir: resolve(__dirname, '../../.cache/ai-smoke'),
    emptyOutDir: true,
    target: 'node22',
    rollupOptions: {
      output: { format: 'cjs', entryFileNames: 'ai-smoke.js' }
    }
  }
})
