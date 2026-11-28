import { defineConfig } from 'vite'
import { resolve } from 'node:path'

/**
 * Standalone SSR build for the P1 smoke entry. Kept separate from
 * electron.vite.config.ts so the shipped bundles stay untouched.
 */
export default defineConfig({
  resolve: {
    alias: {
      '@shared': resolve(__dirname, '../../src/shared')
    }
  },
  build: {
    ssr: resolve(__dirname, 'launch-smoke.ts'),
    outDir: resolve(__dirname, '../../.cache/smoke'),
    emptyOutDir: true,
    target: 'node22',
    rollupOptions: {
      output: { format: 'cjs', entryFileNames: 'launch-smoke.js' }
    }
  }
})
