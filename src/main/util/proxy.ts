import { session } from 'electron'

/**
 * Apply the proxy from 设置 → 网络 to the whole app.
 *
 * Empty value restores the system proxy, so users who clear the field get
 * Windows' own setting back instead of being stuck on a stale one.
 */
export async function applyProxy(proxy: string): Promise<void> {
  const rules = proxy.trim()
  if (!rules) {
    await session.defaultSession.setProxy({ mode: 'system' })
    return
  }
  await session.defaultSession.setProxy({ proxyRules: rules })
}
