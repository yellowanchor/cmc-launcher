import { afterAll, describe, expect, it } from 'vitest'
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { existsSync } from 'node:fs'
import { join } from 'node:path'
import { tmpdir } from 'node:os'

/**
 * The version settings page reads and writes `versions/<id>/CMC/instance.json`
 * and toggles mods by renaming files. Both need a real directory tree, so the
 * test builds a tiny fake `.minecraft` and points CMC_DATA_DIR at it.
 */
const dataRoot = mkdtempSync(join(tmpdir(), 'cmc-versiondetail-'))
process.env['CMC_DATA_DIR'] = dataRoot

const paths = await import('../paths')
const detailStore = await import('./versionDetail')

const versionId = '1.20.1'
const versionDir = join(paths.getPaths().versionsDir, versionId)
const modsDir = join(paths.getPaths().gameDir, 'mods')

mkdirSync(versionDir, { recursive: true })
// A version is only listed when its json exists, so give it a minimal one.
writeFileSync(join(versionDir, `${versionId}.json`), JSON.stringify({ mainClass: 'net.minecraft.client.main.Main' }))
writeFileSync(join(versionDir, `${versionId}.jar`), 'jar')
mkdirSync(modsDir, { recursive: true })
writeFileSync(join(modsDir, 'sodium.jar'), 'enabled-mod')
writeFileSync(join(modsDir, 'jei.jar.disabled'), 'disabled-mod')
writeFileSync(join(modsDir, 'readme.txt'), 'not a mod')

afterAll(() => {
  rmSync(dataRoot, { recursive: true, force: true })
})

describe('mod helpers', () => {
  it('strips the jar / disabled suffix for display', () => {
    expect(detailStore.modDisplayName('sodium.jar')).toBe('sodium')
    expect(detailStore.modDisplayName('jei.jar.disabled')).toBe('jei')
    expect(detailStore.modDisplayName('weird-1.2.3.jar')).toBe('weird-1.2.3')
  })

  it('recognises mod files and ignores everything else', () => {
    expect(detailStore.isModFile('a.jar')).toBe(true)
    expect(detailStore.isModFile('a.jar.disabled')).toBe(true)
    expect(detailStore.isModFile('readme.txt')).toBe(false)
    expect(detailStore.isModFile('a.zip')).toBe(false)
  })

  it('clamps memory to a sane 512 MB grid and splits JVM args', () => {
    expect(detailStore.normalizeMemoryMB(6000)).toBe(6144)
    expect(detailStore.normalizeMemoryMB(1)).toBe(512)
    expect(detailStore.normalizeMemoryMB(Number.NaN)).toBeGreaterThanOrEqual(2048)
    expect(detailStore.parseJvmArgs('  -Xmx2G   -Dfoo=bar  ')).toEqual(['-Xmx2G', '-Dfoo=bar'])
    expect(detailStore.parseJvmArgs('')).toEqual([])
  })
})

describe('version detail', () => {
  it('reads a version with its mods and falls back to the version id as name', async () => {
    const detail = await detailStore.readVersionDetail(versionId)
    expect(detail?.id).toBe(versionId)
    expect(detail?.name).toBe(versionId)
    expect(detail?.loader.type).toBe('vanilla')
    // Enabled mods first; the .txt file is not a mod.
    expect(detail?.mods.map((m) => m.file)).toEqual(['sodium.jar', 'jei.jar.disabled'])
    expect(detail?.mods[0]?.enabled).toBe(true)
    expect(detail?.mods[1]?.enabled).toBe(false)
  })

  it('returns null for a version that is not on disk', async () => {
    expect(await detailStore.readVersionDetail('9.9.9')).toBeNull()
  })

  it('persists name, description, memory, java and jvm args', async () => {
    const updated = await detailStore.updateVersionSettings(versionId, {
      name: '  我的整合包  ',
      description: '主玩科技整合',
      memoryMB: 6000,
      javaPath: 'C:/Java/bin/java.exe',
      jvmArgs: ['-Dfile.encoding=UTF-8', ' ', '-Xss1M'],
      isolation: true
    })
    expect(updated?.name).toBe('我的整合包')
    expect(updated?.description).toBe('主玩科技整合')
    expect(updated?.memoryMB).toBe(6144)
    expect(updated?.javaPath).toBe('C:/Java/bin/java.exe')
    expect(updated?.jvmArgs).toEqual(['-Dfile.encoding=UTF-8', '-Xss1M'])
    expect(updated?.isolation).toBe(true)

    const reread = await detailStore.readVersionDetail(versionId)
    expect(reread?.name).toBe('我的整合包')
    expect(reread?.memoryMB).toBe(6144)
  })

  it('ignores an empty name so the version cannot lose its label', async () => {
    const updated = await detailStore.updateVersionSettings(versionId, { name: '   ' })
    expect(updated?.name).toBe('我的整合包')
  })

  it('moves the game dir into the version folder when isolation is on', async () => {
    const isolated = await detailStore.readVersionDetail(versionId)
    expect(isolated?.isolation).toBe(true)
    expect(isolated?.gameDir).toBe(versionDir)
  })

  it('toggles a mod by renaming it on disk', async () => {
    // Mods for isolated versions live in `versions/<id>/mods`; switch back to the
    // shared `.minecraft/mods` folder so the toggling below hits the fake files.
    await detailStore.updateVersionSettings(versionId, { isolation: false })

    const disabled = await detailStore.toggleMod(versionId, 'sodium.jar', false)
    expect(disabled?.file).toBe('sodium.jar.disabled')
    expect(existsSync(join(modsDir, 'sodium.jar'))).toBe(false)
    expect(existsSync(join(modsDir, 'sodium.jar.disabled'))).toBe(true)

    const enabled = await detailStore.toggleMod(versionId, 'sodium.jar.disabled', true)
    expect(enabled?.file).toBe('sodium.jar')
    expect(existsSync(join(modsDir, 'sodium.jar'))).toBe(true)
  })

  it('refuses to toggle a missing mod', async () => {
    expect(await detailStore.toggleMod(versionId, 'nope.jar', true)).toBeNull()
  })

  it('lists and toggles resource pack zips the same way as mods', async () => {
    await detailStore.updateVersionSettings(versionId, { isolation: false })
    const packsDir = join(paths.getPaths().gameDir, 'resourcepacks')
    mkdirSync(packsDir, { recursive: true })
    writeFileSync(join(packsDir, 'VanillaTweaks.zip'), 'zip')

    const listed = await detailStore.listFolderFiles(paths.getPaths().gameDir, 'resourcepacks')
    expect(listed.map((file) => file.file)).toEqual(['VanillaTweaks.zip'])
    expect(listed[0].name).toBe('VanillaTweaks')

    const disabled = await detailStore.toggleFolderFile(versionId, 'resourcepacks', 'VanillaTweaks.zip', false)
    expect(disabled?.file).toBe('VanillaTweaks.zip.disabled')

    // A jar in the resourcepack folder is not a pack and must be ignored.
    writeFileSync(join(packsDir, 'stray.jar'), 'jar')
    const again = await detailStore.listFolderFiles(paths.getPaths().gameDir, 'resourcepacks')
    expect(again.map((file) => file.file)).toEqual(['VanillaTweaks.zip.disabled'])
  })
})

describe('window preference', () => {
  it('inherits the global window setting until the version overrides it', async () => {
    const settingsStore = await import('./settings')
    const base = await settingsStore.loadSettings()
    await settingsStore.saveSettings({
      ...base,
      windowMode: 'custom',
      windowWidth: 1280,
      windowHeight: 720
    })

    const inherited = await detailStore.readVersionDetail(versionId)
    expect(inherited?.windowFollowsGlobal).toBe(true)
    expect(inherited?.window).toEqual({ mode: 'custom', width: 1280, height: 720 })
    expect(inherited?.globalWindow.mode).toBe('custom')

    // A version-level choice always wins over the global one.
    const overridden = await detailStore.updateVersionSettings(versionId, {
      window: { mode: 'fullscreen', width: 1280, height: 720 }
    })
    expect(overridden?.windowFollowsGlobal).toBe(false)
    expect(overridden?.window.mode).toBe('fullscreen')
    expect((await detailStore.readVersionDetail(versionId))?.window.mode).toBe('fullscreen')

    // null clears the override and falls back to the global choice again.
    const cleared = await detailStore.updateVersionSettings(versionId, { window: null })
    expect(cleared?.windowFollowsGlobal).toBe(true)
    expect(cleared?.window.mode).toBe('custom')
  })
})
