import { defineConfig } from 'vitest/config'
import { resolve } from 'node:path'

export default defineConfig({
  resolve: {
    alias: {
      '@shared': resolve(__dirname, 'src/shared'),
      // Main-process modules import electron for app paths / window events;
      // unit tests only exercise pure logic, so a stub is enough.
      electron: resolve(__dirname, 'scripts/smoke/electron-stub.ts')
    }
  },
  test: {
    include: ['src/**/*.test.ts'],
    environment: 'node'
  }
})
