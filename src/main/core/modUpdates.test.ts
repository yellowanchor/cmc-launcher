import AdmZip from 'adm-zip'
import { mkdtemp, writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import { afterAll, afterEach, describe, expect, it } from 'vitest'
import { applyModUpdates, checkModUpdates, scanModJars } from './modUpdates'

const dirs: string[] = []

async function makeGameDir(): Promise<string> {
  const dir = await mkdtemp(join(process.cwd(), '.cache', 'mods-test-'))
  dirs.push(dir)
  await writeFile(join(dir, 'placeholder.txt'), '')
  return dir
}

const cacheRoot = join(process.cwd(), '.cache')

afterAll(async () => {
  const { rm } = await import('node:fs/promises')
  for (const dir of dirs) await rm(dir, { recursive: true, force: true })
})

afterEach(() => {
  cacheDir = null
})

let cacheDir: string | null = null

async function modsDir(gameDir: string): Promise<string> {
  const { mkdir } = await import('node:fs/promises')
  const dir = join(gameDir, 'mods')
  await mkdir(dir, { recursive: true })
  return dir
}

function jarWithFabricMeta(id: string, name: string, version: string): Buffer {
  const zip = new AdmZip()
  zip.addFile('fabric.mod.json', Buffer.from(JSON.stringify({ id, name, version }), 'utf8'))
  return zip.toBuffer()
}

function jarWithForgeToml(modId: string, displayName: string, version: string): Buffer {
  const zip = new AdmZip()
  const toml = [
    'modLoader="javafml"',
    'loaderVersion="[47,)"',
    '[[mods]]',
    `modId="${modId}"`,
    `version="${version}"`,
    `displayName="${displayName}"`,
    ''
  ].join('\n')
  zip.addFile('META-INF/mods.toml', Buffer.from(toml, 'utf8'))
  return zip.toBuffer()
}

describe('scanModJars', () => {
  it('reads fabric and forge metadata and skips disabled jars', async () => {
    const gameDir = await makeGameDir()
    const dir = await modsDir(gameDir)
    await writeFile(join(dir, 'sodium.jar'), jarWithFabricMeta('sodium', 'Sodium', '0.5.11'))
    await writeFile(join(dir, 'jei.jar'), jarWithForgeToml('jei', 'Just Enough Items', '15.2.0'))
    await writeFile(join(dir, 'better.jar.disabled'), jarWithFabricMeta('better', 'Better', '1.0.0'))
    await writeFile(join(dir, 'notes.txt'), 'not a mod')
    await writeFile(join(dir, 'broken.jar'), 'not a zip')

    const mods = await scanModJars(gameDir)
    expect(mods.map((mod) => mod.file)).toEqual(['jei.jar', 'sodium.jar'])
    expect(mods.find((mod) => mod.file === 'sodium.jar')).toMatchObject({
      modId: 'sodium',
      displayName: 'Sodium',
      version: '0.5.11'
    })
    expect(mods.find((mod) => mod.file === 'jei.jar')).toMatchObject({
      modId: 'jei',
      displayName: 'Just Enough Items',
      version: '15.2.0'
    })
    expect(mods.every((mod) => /^[0-9a-f]{40}$/.test(mod.hash))).toBe(true)
  })

  it('returns an empty list when the version has no mods folder', async () => {
    const gameDir = await makeGameDir()
    expect(await scanModJars(gameDir)).toEqual([])
  })
})

describe('checkModUpdates', () => {
  it('reports only jars with a newer compatible version', async () => {
    const gameDir = await makeGameDir()
    const dir = await modsDir(gameDir)
    await writeFile(join(dir, 'sodium.jar'), jarWithFabricMeta('sodium', 'Sodium', '0.5.11'))
    await writeFile(join(dir, 'lithium.jar'), jarWithFabricMeta('lithium', 'Lithium', '0.12.1'))

    const mods = await scanModJars(gameDir)
    const sodiumHash = mods.find((mod) => mod.file === 'sodium.jar')!.hash
    const lithiumHash = mods.find((mod) => mod.file === 'lithium.jar')!.hash

    const calls: string[] = []
    const realFetch = globalThis.fetch
    globalThis.fetch = (async (input: string | URL | Request) => {
      const url = String(input)
      calls.push(url)
      if (url.includes('/version_files/update')) {
        return new Response(
          JSON.stringify({
            [sodiumHash]: {
              id: 'new-sodium',
              project_id: 'proj-sodium',
              version_number: '0.6.0',
              name: 'Sodium 0.6.0',
              version_type: 'release',
              date_published: '2026-01-01T00:00:00Z',
              changelog: 'faster'
            },
            [lithiumHash]: {
              id: 'lithium-same',
              project_id: 'proj-lithium',
              version_number: '0.12.1',
              name: 'Lithium 0.12.1',
              version_type: 'release',
              date_published: '2026-01-01T00:00:00Z'
            }
          }),
          { status: 200 }
        )
      }
      if (url.includes('/version_files')) {
        return new Response(
          JSON.stringify({
            [sodiumHash]: {
              id: 'old-sodium',
              project_id: 'proj-sodium',
              version_number: '0.5.11',
              name: 'Sodium 0.5.11',
              version_type: 'release',
              date_published: '2025-01-01T00:00:00Z'
            },
            [lithiumHash]: {
              id: 'lithium-same',
              project_id: 'proj-lithium',
              version_number: '0.12.1',
              name: 'Lithium 0.12.1',
              version_type: 'release',
              date_published: '2025-01-01T00:00:00Z'
            }
          }),
          { status: 200 }
        )
      }
      if (url.includes('/projects?ids=')) {
        return new Response(
          JSON.stringify([
            { id: 'proj-sodium', slug: 'sodium', title: 'Sodium', icon_url: 'https://cdn/sodium.png' }
          ]),
          { status: 200 }
        )
      }
      return new Response('{}', { status: 404 })
    }) as typeof globalThis.fetch

    try {
      const report = await checkModUpdates({ gameDir, mcVersion: '1.21.4', loader: 'fabric' })
      expect(report.total).toBe(2)
      expect(report.known).toBe(2)
      expect(report.error).toBeNull()
      expect(report.updates).toHaveLength(1)
      expect(report.updates[0]).toMatchObject({
        file: 'sodium.jar',
        name: 'Sodium',
        currentVersion: '0.5.11',
        latestVersion: '0.6.0',
        slug: 'sodium',
        pageUrl: 'https://modrinth.com/mod/sodium/version/new-sodium'
      })
      expect(report.updates[0].iconUrl).toBe('https://cdn/sodium.png')
      // Both bulk endpoints must be used (never one request per mod).
      expect(calls.filter((url) => url.includes('/version_files'))).toHaveLength(2)
    } finally {
      globalThis.fetch = realFetch
    }
  })

  it('surfaces a network error instead of throwing', async () => {
    const gameDir = await makeGameDir()
    const dir = await modsDir(gameDir)
    await writeFile(join(dir, 'sodium.jar'), jarWithFabricMeta('sodium', 'Sodium', '0.5.11'))

    const realFetch = globalThis.fetch
    globalThis.fetch = (async () => new Response('boom', { status: 500 })) as typeof globalThis.fetch
    try {
      const report = await checkModUpdates({ gameDir, mcVersion: '1.21.4', loader: 'fabric' })
      expect(report.updates).toEqual([])
      expect(report.error).toContain('HTTP 500')
    } finally {
      globalThis.fetch = realFetch
    }
  })
})

describe('applyModUpdates', () => {
  it('downloads the replacement, verifies sha1 and backs up the old jar', async () => {
    const { createServer } = await import('node:http')
    const { readFile, mkdir } = await import('node:fs/promises')
    const { createHash } = await import('node:crypto')
    const payload = Buffer.from('new jar bytes')
    const sha1 = createHash('sha1').update(payload).digest('hex')
    const server = createServer((_req, res) => {
      res.writeHead(200, { 'content-type': 'application/java-archive' })
      res.end(payload)
    })
    await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve))
    const port = (server.address() as { port: number }).port
    const gameDir = await makeGameDir()
    await mkdir(join(gameDir, 'mods'), { recursive: true })
    await writeFile(join(gameDir, 'mods', 'old.jar'), 'old jar bytes')
    try {
      const result = await applyModUpdates(gameDir, [
        {
          file: 'old.jar',
          name: 'Old',
          iconUrl: null,
          currentVersion: '1.0',
          latestVersion: '1.1',
          releaseType: 'release',
          projectId: 'abc',
          slug: null,
          pageUrl: '',
          changelog: null,
          versionId: 'v2',
          downloadUrl: `http://127.0.0.1:${port}/new.jar`,
          fileName: 'new.jar',
          sha1,
          fileSize: payload.length
        }
      ])
      expect(result.updated).toBe(1)
      expect(result.failed).toEqual([])
      expect(result.backupDir).toBeTruthy()
      expect((await readFile(join(gameDir, 'mods', 'new.jar'))).equals(payload)).toBe(true)
      expect((await readFile(join(gameDir, 'mods', result.backupDir as string, 'old.jar'), 'utf8'))).toBe('old jar bytes')
    } finally {
      server.close()
    }
  })
})
