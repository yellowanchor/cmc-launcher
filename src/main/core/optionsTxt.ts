import { readFile, writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import type { GameWindowSize } from './windowSize'
import { exists } from '../util/fsx'

/**
 * Minecraft persists `fullscreen:` into `options.txt` (1.20.6+ writes it even when
 * only `--fullscreen` was passed), and that saved value wins over `--width` /
 * `--height` on the next start. Result: a launcher window-size setting "works only
 * the first time". We therefore rewrite just that one line to match the requested
 * mode before spawning the game.
 *
 * `overrideWidth` / `overrideHeight` are intentionally left alone: they only apply
 * to the *fullscreen* resolution, which is a separate in-game preference.
 */
export function patchOptionsFullscreen(text: string, fullscreen: boolean): string {
  const value = fullscreen ? 'true' : 'false'
  const crlf = text.includes('\r\n')
  const lines = text.split(/\r?\n/)
  const eol = crlf ? '\r\n' : '\n'
  let patched = false
  const next = lines.map((line) => {
    if (!line.startsWith('fullscreen:')) return line
    patched = true
    return `fullscreen:${value}`
  })
  if (!patched) {
    // Keep the trailing newline semantics of the original file.
    const trailing = next.length > 0 && next[next.length - 1] === ''
    if (trailing) next.splice(next.length - 1, 0, `fullscreen:${value}`)
    else next.push(`fullscreen:${value}`)
  }
  return next.join(eol)
}

export type OptionsPatchResult = 'patched' | 'unchanged' | 'missing'

/** Make `options.txt` agree with the requested window mode. Never throws. */
export async function applyWindowPreference(gameDir: string, size: GameWindowSize): Promise<OptionsPatchResult> {
  const file = join(gameDir, 'options.txt')
  if (!(await exists(file))) return 'missing'
  const before = await readFile(file, 'utf8').catch(() => null)
  if (before === null) return 'missing'
  const after = patchOptionsFullscreen(before, size.fullscreen)
  if (after === before) return 'unchanged'
  await writeFile(file, after, 'utf8')
  return 'patched'
}

/**
 * PCL's 「游戏语言自动设置为中文」: only seed `lang:` when the file has no
 * language line yet, so a player who picked English keeps it.
 */
export function patchOptionsLanguage(text: string, lang = 'zh_cn'): string {
  const crlf = text.includes('\r\n')
  const eol = crlf ? '\r\n' : '\n'
  const lines = text.split(/\r?\n/)
  if (lines.some((line) => line.startsWith('lang:'))) return text
  const trailing = lines.length > 0 && lines[lines.length - 1] === ''
  if (trailing) lines.splice(lines.length - 1, 0, `lang:${lang}`)
  else lines.push(`lang:${lang}`)
  return lines.join(eol)
}

/** Seed the language line; never throws. */
export async function applyLanguagePreference(gameDir: string, enabled: boolean): Promise<OptionsPatchResult> {
  if (!enabled) return 'unchanged'
  const file = join(gameDir, 'options.txt')
  if (!(await exists(file))) return 'missing'
  try {
    const text = await readFile(file, 'utf8')
    const next = patchOptionsLanguage(text)
    if (next === text) return 'unchanged'
    await writeFile(file, next, 'utf8')
    return 'patched'
  } catch {
    return 'missing'
  }
}
