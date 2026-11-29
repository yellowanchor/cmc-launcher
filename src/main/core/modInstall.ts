/**
 * Downloads a resolved Modrinth install plan into a version's game directory.
 *
 * The plan is produced by `core/modrinth.ts` (root project + required
 * dependencies); this module only knows how to place and verify files, so it
 * stays usable for mods, resource packs, shaders and data packs alike.
 */
import { join } from 'node:path'
import type { ContentInstallPlan, ContentInstallResult, ContentTarget } from '@shared/types'
import { downloadMany, type DownloadTask } from '../net/download'
import { ensureDir } from '../util/fsx'
import { log } from '../util/log'
import { loadSettings } from '../store/settings'
import { lookupZhNames } from './modNamesZh'

/** Folder inside `<gameDir>` for each resource-centre category. */
export const CONTENT_TARGET_DIR: Record<ContentTarget, string> = {
  mods: 'mods',
  resourcepacks: 'resourcepacks',
  shaderpacks: 'shaderpacks',
  datapacks: 'datapacks'
}

/** Apply the user's naming preference while keeping the original extension. */
export function targetFileName(
  original: string,
  name: string,
  format: 'bracket-full' | 'bracket' | 'name-first' | 'name-last' | 'original'
): string {
  if (format === 'original') return original
  const dot = original.lastIndexOf('.')
  const stem = dot > 0 ? original.slice(0, dot) : original
  const ext = dot > 0 ? original.slice(dot) : ''
  // Bracket characters are legal on Windows; only the shell-hostile set is
  // replaced so a Chinese title can never break the download path.
  const clean = (text: string): string => text.replace(/[\\/:*?"<>|]/g, '_').trim() || 'unnamed'
  const label = clean(name)
  const body =
    format === 'bracket-full'
      ? `【${label}】${stem}`
      : format === 'bracket'
        ? `[${label}] ${stem}`
        : format === 'name-first'
          ? `${label}-${stem}`
          : `${stem}-${label}`
  return `${body}${ext || '.jar'}`
}

export async function installContentPlan(input: {
  versionId: string
  /** Instance game dir; ignored when `dir` is given. */
  gameDir?: string
  /** Explicit destination folder (used by catalogue-agnostic installs). */
  dir?: string
  target: ContentTarget
  plan: ContentInstallPlan
  onProgress?: (done: number, total: number, bytesDone: number, bytesTotal: number, label: string) => void
  signal?: AbortSignal
}): Promise<ContentInstallResult> {
  const dir = input.dir ?? join(input.gameDir ?? '', CONTENT_TARGET_DIR[input.target])
  if (!input.dir && !input.gameDir) throw new Error('installContentPlan: gameDir or dir is required')
  await ensureDir(dir)

  const items = [input.plan.root, ...input.plan.dependencies]
  // 设置 → 社区资源 → 文件名格式. Renaming before download keeps the jar's
  // integrity hash intact (only the path changes).
  const format = (await loadSettings()).community?.fileNameFormat ?? 'original'
  // PCL2-style names put the Chinese title in front of the bracket. Look it up
  // on MC百科 once per install; a miss keeps the English title.
  const zhNames =
    format === 'original'
      ? new Map<string, string>()
      : await lookupZhNames(items.map((item) => item.title)).catch(() => new Map<string, string>())
  const tasks: DownloadTask[] = items
    .filter((item) => item.url)
    .map((item) => ({
      urls: [item.url],
      dest: join(dir, targetFileName(item.fileName, zhNames.get(item.title) ?? item.title, format)),
      sha1: item.sha1 ?? undefined,
      size: item.size > 0 ? item.size : undefined,
      label: `${input.target}/${item.fileName}`
    }))

  const missing = items.filter((item) => !item.url).map((item) => item.fileName)
  const result = await downloadMany(tasks, {
    concurrency: 6,
    onProgress: input.onProgress,
    signal: input.signal
  })

  const failed: { file: string; reason: string }[] = [
    ...result.failed.map((failure) => ({
      file: failure.task.dest.split(/[\\/]/).pop() ?? failure.task.label,
      reason: String(failure.error)
    })),
    ...missing.map((file) => ({ file, reason: '这个版本没有提供可下载的文件' }))
  ]
  const failedNames = new Set(failed.map((item) => item.file))
  const installed = items
    .map((item) => item.fileName)
    .filter((fileName) => !failedNames.has(fileName))

  log(
    'mods',
    `installed ${installed.length}/${items.length} file(s) into ${dir}` +
      (failed.length > 0 ? ` (${failed.length} failed)` : '')
  )

  return {
    versionId: input.versionId,
    target: input.target,
    installed,
    failed
  }
}
