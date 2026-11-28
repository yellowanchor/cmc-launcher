import { afterAll, describe, expect, it } from 'vitest'
import { mkdirSync, mkdtempSync, rmSync } from 'node:fs'
import { join } from 'node:path'
import { tmpdir } from 'node:os'

/**
 * Instances are keyed by version id and their metadata lives inside the version
 * folder (`versions/<id>/CMC/instance.json`), so the test only needs a fake
 * versions tree plus an isolated data root.
 */
const dataRoot = mkdtempSync(join(tmpdir(), 'cmc-instances-'))
process.env['CMC_DATA_DIR'] = dataRoot

const paths = await import('../paths')
const instances = await import('./instances')

mkdirSync(join(paths.getPaths().versionsDir, '1.21.4'), { recursive: true })
mkdirSync(join(paths.getPaths().versionsDir, 'fabric-loader-0.16.9-1.21.4'), { recursive: true })

afterAll(() => {
  rmSync(dataRoot, { recursive: true, force: true })
})

describe('version-as-instance metadata', () => {
  it('creates metadata inside the version folder on first launch', async () => {
    const created = await instances.ensureInstance({ versionId: '1.21.4' })
    expect(created.id).toBe('1.21.4')
    expect(created.isolation).toBe(false)
    expect(instances.metaPath('1.21.4')).toBe(
      join(paths.getPaths().versionsDir, '1.21.4', 'CMC', 'instance.json')
    )
    const again = await instances.ensureInstance({ versionId: '1.21.4', name: 'ignored' })
    expect(again.name).toBe(created.name)
  })

  it('isolates modded versions by default', async () => {
    const created = await instances.ensureInstance({
      versionId: 'fabric-loader-0.16.9-1.21.4',
      loader: { type: 'fabric', version: '0.16.9' },
      mcVersion: '1.21.4'
    })
    expect(created.isolation).toBe(true)
    expect(created.loader.type).toBe('fabric')
    expect(paths.instanceGameDir(created)).toBe(join(paths.getPaths().versionsDir, created.id))
  })

  it('lists metadata for installed version folders only', async () => {
    const list = await instances.listInstances()
    const ids = list.map((i) => i.id).sort()
    expect(ids).toEqual(['1.21.4', 'fabric-loader-0.16.9-1.21.4'])
  })

  it('keeps the version folder when metadata is deleted', async () => {
    expect(await instances.deleteInstance('1.21.4')).toBe(true)
    expect(await instances.readInstance('1.21.4')).toBeNull()
    // The version folder itself must survive: it holds the jar and the worlds.
    expect(instances.metaPath('1.21.4')).toContain('1.21.4')
    const list = await instances.listInstances()
    expect(list.map((i) => i.id)).toEqual(['fabric-loader-0.16.9-1.21.4'])
  })
})
