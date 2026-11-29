import { mkdtemp, rm, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { createArchive } from './archive'
import { readFirstZipEntry, readZipEntry } from './zip'

let root = ''

beforeEach(async () => {
  root = await mkdtemp(join(tmpdir(), 'cmc-zip-'))
})

afterEach(async () => {
  await rm(root, { recursive: true, force: true })
})

describe('zip reader', () => {
  it('reads pack.png from a zip made by the system archiver', async () => {
    const png = Buffer.from([0x89, 0x50, 0x4e, 0x47, 1, 2, 3, 4])
    await writeFile(join(root, 'pack.png'), png)
    await writeFile(join(root, 'pack.mcmeta'), '{}')
    const archive = join(root, 'pack.zip')
    await createArchive(archive, { cwd: root, entries: ['pack.png', 'pack.mcmeta'] })

    const read = await readZipEntry(archive, 'pack.png')
    expect(read?.equals(png)).toBe(true)
    expect(await readZipEntry(archive, 'missing.png')).toBeNull()
  })

  it('picks the first preferred name case-insensitively', async () => {
    await writeFile(join(root, 'ICON.png'), Buffer.from([0x89, 0x50, 0x4e, 0x47, 9]))
    const archive = join(root, 'mod.zip')
    await createArchive(archive, { cwd: root, entries: ['ICON.png'] })

    const read = await readFirstZipEntry(archive, ['pack.png', 'icon.png'])
    expect(read?.length).toBe(5)
  })
})
