import { mkdtemp, readFile, rm } from 'node:fs/promises'
import { join } from 'node:path'
import { afterAll, describe, expect, it } from 'vitest'
import { readJson, writeJson } from './fsx'

const base = join(process.cwd(), '.cache')
let dir = ''

async function tempDir(): Promise<string> {
  if (!dir) dir = await mkdtemp(join(base, 'fsx-test-'))
  return dir
}

afterAll(async () => {
  if (dir) await rm(dir, { recursive: true, force: true })
})

describe('writeJson', () => {
  it('writes valid JSON and reads it back', async () => {
    const file = join(await tempDir(), 'a.json')
    await writeJson(file, { hello: 'world' })
    expect(await readJson<{ hello: string } | null>(file, null)).toEqual({ hello: 'world' })
  })

  it('survives concurrent writers to the same file', async () => {
    // Regression: a shared `<file>.tmp` name made the second rename fail with
    // `ENOENT: no such file or directory, rename ... .tmp -> ... .json`, which
    // surfaced in the UI as "Error invoking remote method 'version:list'".
    const file = join(await tempDir(), 'b.json')
    await Promise.all(
      Array.from({ length: 6 }, (_, index) => writeJson(file, { index, payload: 'x'.repeat(1024) }))
    )
    const parsed = JSON.parse(await readFile(file, 'utf8')) as { index: number }
    expect(typeof parsed.index).toBe('number')
  })
})
