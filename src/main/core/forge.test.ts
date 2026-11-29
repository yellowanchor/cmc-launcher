import { mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterAll, beforeAll, describe, expect, it } from 'vitest'

let root = ''
let forge: typeof import('./forge')

/**
 * `getPaths()` caches the resolved root on first use, so the data directory has
 * to be in place *before* the module graph is imported.
 */
beforeAll(async () => {
  root = mkdtempSync(join(tmpdir(), 'cmc-forge-'))
  process.env['CMC_DATA_DIR'] = root
  forge = await import('./forge')
})

afterAll(() => {
  delete process.env['CMC_DATA_DIR']
})

describe('installerSource', () => {
  it('builds the Forge installer name and both mirrors', () => {
    const source = forge.installerSource('forge', '1.20.1', '47.4.29')
    expect(source.file).toBe('forge-1.20.1-47.4.29-installer.jar')
    expect(source.urls[0]).toContain('bmclapi2.bangbang93.com')
    expect(source.urls[0]).toContain('/net/minecraftforge/forge/1.20.1-47.4.29/forge-1.20.1-47.4.29-installer.jar')
    // Official maven is only a fallback: it may be blocked by the network.
    expect(source.urls[1]).toContain('maven.minecraftforge.net')
  })

  it('builds the NeoForge installer name without a Minecraft prefix', () => {
    const source = forge.installerSource('neoforge', '1.21.1', '21.1.80')
    expect(source.file).toBe('neoforge-21.1.80-installer.jar')
    expect(source.urls[0]).toContain('/net/neoforged/neoforge/21.1.80/')
    expect(source.urls[1]).toContain('maven.neoforged.net')
  })
})

describe('ensureLauncherProfiles', () => {
  it('writes a stub profile the first time and leaves it alone afterwards', async () => {
    await forge.ensureLauncherProfiles()
    const file = join(root, '.minecraft', 'launcher_profiles.json')
    const first = JSON.parse(readFileSync(file, 'utf8'))
    expect(first).toEqual({ profiles: {}, settings: {}, version: 3 })

    writeFileSync(file, JSON.stringify({ profiles: { custom: {} }, settings: {}, version: 3 }))
    await forge.ensureLauncherProfiles()
    expect(JSON.parse(readFileSync(file, 'utf8')).profiles).toHaveProperty('custom')
  })
})

describe('detectInstalledVersion', () => {
  it('finds a new version whose JSON inherits from the Minecraft version', async () => {
    const versions = join(root, '.minecraft', 'versions')
    mkdirSync(join(versions, '1.20.1'), { recursive: true })
    writeFileSync(join(versions, '1.20.1', '1.20.1.json'), JSON.stringify({ id: '1.20.1' }))

    mkdirSync(join(versions, '1.20.1-forge-47.4.29'), { recursive: true })
    writeFileSync(
      join(versions, '1.20.1-forge-47.4.29', '1.20.1-forge-47.4.29.json'),
      JSON.stringify({ id: '1.20.1-forge-47.4.29', inheritsFrom: '1.20.1', mainClass: 'cpw.mods.bootstraplauncher.BootstrapLauncher' })
    )

    const detected = await forge.detectInstalledVersion('1.20.1', 'forge', ['1.20.1'])
    expect(detected).toBe('1.20.1-forge-47.4.29')
  })

  it('ignores loader-looking directories that inherit from another version', async () => {
    const versions = join(root, '.minecraft', 'versions')
    mkdirSync(join(versions, 'neoforge-21.1.80'), { recursive: true })
    writeFileSync(
      join(versions, 'neoforge-21.1.80', 'neoforge-21.1.80.json'),
      JSON.stringify({ id: 'neoforge-21.1.80', inheritsFrom: '1.21.1' })
    )
    expect(await forge.detectInstalledVersion('1.20.1', 'neoforge', [])).toBeNull()
  })
})
