import AdmZip from 'adm-zip'
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { afterAll, describe, expect, it } from 'vitest'
import { inspectModpack, stageDroppedPack, toModpackInfo } from './modpack'

const root = mkdtempSync(join(process.cwd(), '.cache', 'modpack-test-'))

afterAll(() => {
  rmSync(root, { recursive: true, force: true })
})

/** Write a zip built from `{ [entryName]: content }`. */
function makeZip(name: string, entries: Record<string, string>): string {
  const zip = new AdmZip()
  for (const [entry, content] of Object.entries(entries)) {
    zip.addFile(entry, Buffer.from(content, 'utf8'))
  }
  const path = join(root, name)
  writeFileSync(path, zip.toBuffer())
  return path
}

describe('inspectModpack', () => {
  it('reads a Modrinth .mrpack with loader and required files', async () => {
    const path = makeZip('pack.mrpack', {
      'modrinth.index.json': JSON.stringify({
        formatVersion: 1,
        name: 'Neo 26.3 整合包',
        versionId: '1.0.0',
        dependencies: { minecraft: '26.3', 'neoforge': '21.1.80' },
        files: [
          {
            path: 'mods/sodium.jar',
            hashes: { sha1: 'abc' },
            downloads: ['https://cdn.modrinth.com/data/sodium.jar'],
            fileSize: 1234
          },
          {
            path: 'mods/server-only.jar',
            downloads: ['https://example.invalid/x.jar'],
            env: { client: 'unsupported' }
          }
        ]
      }),
      'overrides/config/better.json': '{}'
    })

    const descriptor = await inspectModpack(path)
    expect(descriptor.format).toBe('modrinth')
    expect(descriptor.name).toBe('Neo 26.3 整合包')
    expect(descriptor.mcVersion).toBe('26.3')
    expect(descriptor.loader).toEqual({ type: 'neoforge', version: '21.1.80' })
    expect(descriptor.files).toHaveLength(1)
    expect(descriptor.files[0]).toMatchObject({ path: 'mods/sodium.jar', sha1: 'abc', size: 1234 })
    expect(descriptor.overrideDirs).toContain('overrides')
  })

  it('reads a MultiMC mmc-pack.json and keeps the instance name', async () => {
    const path = makeZip('prism.zip', {
      'mmc-pack.json': JSON.stringify({
        components: [
          { uid: 'net.minecraft', version: '1.21.4' },
          { uid: 'net.fabricmc.fabric-loader', version: '0.16.9' }
        ]
      }),
      'instance.cfg': 'InstanceType=OneSix\nname=我的整合包\n',
      '.minecraft/mods/example.jar': 'x'
    })

    const descriptor = await inspectModpack(path)
    expect(descriptor.format).toBe('multimc')
    expect(descriptor.name).toBe('我的整合包')
    expect(descriptor.mcVersion).toBe('1.21.4')
    expect(descriptor.loader).toEqual({ type: 'fabric', version: '0.16.9' })
    expect(descriptor.copyEverything).toBe(true)
    expect(descriptor.overrideDirs).toEqual(['.minecraft'])
  })

  it('falls back to the version JSON for generic .minecraft archives', async () => {
    const path = makeZip('generic.zip', {
      'versions/1.20.1-forge-47.2.0/1.20.1-forge-47.2.0.json': JSON.stringify({
        id: '1.20.1-forge-47.2.0',
        inheritsFrom: '1.20.1'
      }),
      'mods/jei.jar': 'x'
    })

    const descriptor = await inspectModpack(path)
    expect(descriptor.format).toBe('generic')
    expect(descriptor.mcVersion).toBe('1.20.1')
    expect(descriptor.loader).toEqual({ type: 'forge', version: '47.2.0' })
    expect(descriptor.warnings).toEqual([])
  })

  it('warns when the archive does not look like a pack at all', async () => {
    const path = makeZip('random.zip', { 'readme.txt': 'hello' })
    const descriptor = await inspectModpack(path)
    expect(descriptor.format).toBe('generic')
    expect(descriptor.mcVersion).toBeNull()
    expect(descriptor.warnings.join(' ')).toContain('可能不是整合包')
  })

  it('exposes a safe summary for the dialog', async () => {
    const path = makeZip('summary.mrpack', {
      'modrinth.index.json': JSON.stringify({
        name: 'Demo',
        dependencies: { minecraft: '1.21.1', 'fabric-loader': '0.16.5' },
        files: [
          { path: 'mods/a.jar', downloads: ['https://example.invalid/a.jar'] },
          { path: 'mods/b.jar', downloads: [] }
        ]
      })
    })
    const descriptor = await inspectModpack(path)
    const info = toModpackInfo(path, descriptor)
    expect(info.fileName).toBe('summary.mrpack')
    expect(info.fileCount).toBe(2)
    expect(info.unresolvedCount).toBe(1)
    expect(info.loader).toEqual({ type: 'fabric', version: '0.16.5' })
  })

  it('rejects a missing archive', async () => {
    await expect(inspectModpack(join(root, 'nope.zip'))).rejects.toThrow(/整合包不存在/)
  })
})

describe('stageDroppedPack', () => {
  it('stages dropped bytes and inspects the staged copy', async () => {
    const zip = new AdmZip()
    zip.addFile(
      'modrinth.index.json',
      Buffer.from(
        JSON.stringify({
          name: 'Dropped',
          dependencies: { minecraft: '1.21.4', 'fabric-loader': '0.19.3' },
          files: []
        }),
        'utf8'
      )
    )
    const buffer = zip.toBuffer()
    const data = new Uint8Array(buffer).buffer
    const staged = await stageDroppedPack('拖入 的包.zip', data)
    expect(staged).toMatch(/包\.zip$/i)
    const descriptor = await inspectModpack(staged)
    expect(descriptor.format).toBe('modrinth')
    expect(descriptor.mcVersion).toBe('1.21.4')
  })

  it('rejects empty data and unsupported extensions', async () => {
    await expect(stageDroppedPack('pack.zip', new ArrayBuffer(0))).rejects.toThrow(/空的/)
    await expect(stageDroppedPack('pack.rar', new ArrayBuffer(4))).rejects.toThrow(/zip \/ \.mrpack/)
  })
})
