import { afterAll, beforeAll, describe, expect, it } from 'vitest'
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync, existsSync, readdirSync } from 'node:fs'
import { join } from 'node:path'
import { tmpdir } from 'node:os'
import { startDavMock, type DavMock } from '../testUtils/davMock'
import {
  cloudAuthOf,
  deleteRemoteSave,
  downloadSave,
  duplicateSave,
  listLocalSaves,
  listRemoteSaves,
  uploadSave,
  versionKey,
  zipSave
} from './cloudSaves'

let mock: DavMock
let root = ''
let gameDir = ''

function makeWorld(name: string, level: string): void {
  const dir = join(gameDir, 'saves', name)
  mkdirSync(join(dir, 'region'), { recursive: true })
  writeFileSync(join(dir, 'level.dat'), level)
  writeFileSync(join(dir, 'region', 'r.0.0.mca'), 'region')
}

beforeAll(async () => {
  mock = await startDavMock()
  root = mkdtempSync(join(tmpdir(), 'cmc-cloud-'))
  gameDir = join(root, '.minecraft')
  makeWorld('新世界', 'v1')
  mkdirSync(join(gameDir, 'saves', '杂项文件夹'), { recursive: true })
})

afterAll(async () => {
  await mock.stop()
  rmSync(root, { recursive: true, force: true })
})

const auth = () => cloudAuthOf({ url: mock.base, user: 'me', password: 'secret' } as never)

describe('local save discovery', () => {
  it('lists worlds, marks folders without level.dat as invalid', () => {
    const saves = listLocalSaves(gameDir)
    const world = saves.find((save) => save.name === '新世界')
    const junk = saves.find((save) => save.name === '杂项文件夹')
    expect(world).toMatchObject({ valid: true, size: 2 + 6 })
    expect(junk).toMatchObject({ valid: false })
  })

  it('zips a world with the world folder as root', async () => {
    const zip = await zipSave(gameDir, '新世界')
    expect(existsSync(zip)).toBe(true)
    expect(readFileSync(zip).subarray(0, 2).toString()).toBe('PK')
    rmSync(zip, { force: true })
  })

  it('refuses folders that are not worlds', async () => {
    await expect(zipSave(gameDir, '杂项文件夹')).rejects.toThrow('level.dat')
  })

  it('duplicates a world and rejects an existing name', async () => {
    await duplicateSave(gameDir, '新世界', '新世界副本')
    expect(existsSync(join(gameDir, 'saves', '新世界副本', 'level.dat'))).toBe(true)
    await expect(duplicateSave(gameDir, '新世界', '新世界副本')).rejects.toThrow('已存在')
  })
})

describe('upload / list / download', () => {
  it('uses a filesystem-safe folder per version', () => {
    expect(versionKey('1.20.1-Forge 47.4.29')).toBe('1.20.1-Forge_47.4.29')
  })

  it('round-trips a world and keeps the local copy as a backup', async () => {
    const version = '1.20.1-Forge 47.4.29'
    const uploaded = await uploadSave(auth(), 'mcsave', gameDir, version, '新世界')
    expect(uploaded.bytes).toBeGreaterThan(0)

    const remote = await listRemoteSaves(auth(), 'mcsave', version)
    expect(remote.map((item) => item.name)).toContain('新世界')
    expect(remote[0]?.size).toBe(uploaded.bytes)

    // Change the local world, then pull the uploaded copy back.
    writeFileSync(join(gameDir, 'saves', '新世界', 'level.dat'), 'v2')
    const restored = await downloadSave(auth(), 'mcsave', gameDir, version, '新世界')
    expect(restored.movedAside).toMatch(/新世界 \(本地备份 /)
    expect(readFileSync(join(gameDir, 'saves', '新世界', 'level.dat'), 'utf8')).toBe('v1')

    const backups = readdirSync(join(gameDir, 'saves')).filter((name) => name.includes('本地备份'))
    expect(backups).toHaveLength(1)

    await deleteRemoteSave(auth(), 'mcsave', version, '新世界')
    expect(await listRemoteSaves(auth(), 'mcsave', version)).toHaveLength(0)
  })
})
